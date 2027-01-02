using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>What started a run: <c>sync now</c> (<see cref="Manual"/>) or the background timer (<see cref="Timer"/>).</summary>
public enum GitSyncRunKind
{
    Manual,
    Timer,
}

/// <summary>
/// What a run does: <see cref="Full"/> pulls and pushes, <see cref="PullOnly"/> pushes nothing (#183),
/// <see cref="FullKeepingDuplicates"/> pulls and pushes but removes no duplicate memory's record (#424).
/// </summary>
public enum GitSyncRunMode
{
    Full,
    PullOnly,
    FullKeepingDuplicates,
}

/// <summary>
/// <see cref="OneShot"/>: every run does the whole preflight and disposes what it opened (<c>sync now</c>).
/// <see cref="LongLived"/>: the server's runner (git sync milestone 2 part 1, D2).
/// </summary>
public enum GitSyncRunnerLifetime
{
    OneShot,
    LongLived,
}

/// <param name="Lifetime">See <see cref="GitSyncRunnerLifetime"/>.</param>
/// <param name="CycleLockWait">How long the cycle waits for the sync lock.</param>
/// <param name="LogLabel">The label of a logged exception: <c>"&lt;LogLabel&gt; (&lt;phase&gt;)"</c>.</param>
/// <param name="MachineLabel">The machine name written to commits; null: <see cref="Environment.MachineName"/>.</param>
/// <param name="OwnedProbe">Disposed with the runner.</param>
/// <param name="Errors">The runner's own lines; null: <see cref="Console.Error"/>.</param>
public sealed record GitSyncRunnerOptions(
    GitSyncRunnerLifetime Lifetime,
    TimeSpan CycleLockWait,
    string LogLabel,
    string? MachineLabel = null,
    IDisposable? OwnedProbe = null,
    TextWriter? Errors = null);

/// <summary>
/// The result of one run (D1): the <see cref="Ending"/> Core named, and exactly one of <see cref="Stop"/> (a preflight
/// refusal, with <see cref="StopText"/>) and <see cref="Cycle"/> (the raw cycle outcome), except a paused timer run,
/// which has neither (D6). <see cref="RetryNotBefore"/>: the end of the ten-minute pause a stored network failure asks for,
/// set only by a long-lived runner's timer run (null for every other run).
/// </summary>
public sealed record GitSyncRunResult(
    SyncRunner.RunEnding Ending,
    SyncSetup.Refusal? Stop,
    string? StopText,
    CycleOutcome? Cycle,
    DateTimeOffset? RetryNotBefore);

/// <summary>How <see cref="GitSyncRunner.TryExclusiveAsync{T}"/> ended (#185).</summary>
internal enum ExclusiveState
{
    Ran,
    Busy,
    Retired,
}

/// <summary>
/// The part of <see cref="GitSyncRunner"/> a session start or end uses (#184): a run under way can be joined, and one full
/// cycle can wait behind it. The runs it starts never run on the caller's thread.
/// </summary>
internal interface IGitSessionRunner
{
    /// <summary>
    /// The run under way (<paramref name="joined"/> true, whatever its mode), else a run of its own in
    /// <paramref name="mode"/>, queued when the gate is held by a run that has not published itself yet. The task never
    /// faults; a cancelled or disposed runner gives the cancelled result.
    /// </summary>
    Task<GitSyncRunResult> StartOrJoin(GitSyncRunMode mode, out bool joined);

    /// <summary>
    /// A full cycle after <paramref name="previous"/>. At most one is pending: a caller while it has not started shares
    /// its task. Null when the cycle never started: the runner was cancelled before, or it was dropped because no sharer
    /// passed <paramref name="onlyIfDone"/> false and no sharer's previous run ended done. A <c>Cancel</c> that lands after
    /// the pending cycle started gives the cancelled result, not null. The cycle removes duplicate memories' records when
    /// any sharer passed <paramref name="removeDuplicates"/> (#424).
    /// </summary>
    Task<GitSyncRunResult?> RunAfter(Task<GitSyncRunResult> previous, bool onlyIfDone, bool removeDuplicates = true);

    /// <summary>The progress of the run under way, idle between runs.</summary>
    SyncProgressSnapshot Progress();

    /// <summary>Sets <see cref="GitSyncRunner.Pacing"/>.</summary>
    void Hold(ApplyPacing? pacing);
}

/// <summary>
/// Git sync milestone 2 part 1 (#182), D1 to D3: the one composer of a <see cref="GitSyncCycle"/>. A run refuses before it
/// creates anything when the settings, the storage mode, the remote, the branch, the database or this machine's identity
/// (read-only, with no git client) say this machine cannot sync; then it finds git, takes the sync lock, migrates the
/// database and runs the public-repository check, releases the lock (the cycle takes it itself), makes the embedder and
/// runs the cycle once, then the caller's hook on the same connection. Runs are serialised by a gate; the sync lock is
/// released on every path, and a one-shot run disposes its connection and embedder. A long-lived runner keeps a setup
/// that reached the end (later runs go straight to the cycle), retries one that stopped, asks the public check once and
/// stores a no-git or public-repo ending for every later run. A long-lived runner's timer run within ten minutes of a stored network failure
/// is skipped before any read-write open, lock or git (D6). <see cref="RunAsync"/> never
/// throws except <see cref="OutOfMemoryException"/>: a cancel and any other exception are stops.
/// Every run is published while it holds the gate, so it can be joined, and <see cref="Cancel"/> retires the runner (#184).
/// </summary>
public sealed class GitSyncRunner(ReviewEnvironment env, GitSyncRunnerOptions options)
    : IGitSyncRunner, IGitSessionRunner, IDisposable
{
    internal const string CancelText = "the sync was stopped; nothing was recorded and the next sync starts over";
    internal const string BusyText = "another total-recall process is syncing this database: try again in a moment";

    /// <summary>The one line a <see cref="Dispose"/> writes when a run still holds the gate (D10); it closes nothing then.</summary>
    internal const string StillRunningText =
        "[total-recall] git sync: a sync was still running at shutdown; its database connection is left open";

    /// <summary>The preflight's wait for the sync lock (the setup's, not the cycle's).</summary>
    internal static readonly TimeSpan PreflightLockWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Test seam: when set, called with the cycle token instead of the built cycle's <c>RunAsync</c>, after the whole
    /// setup (the cycle is still built).
    /// </summary>
    internal Func<CancellationToken, Task<CycleOutcome>>? RunCycle { get; set; }

    /// <summary>Test seam: like <see cref="RunCycle"/>, also given the run's options; it takes precedence when set.</summary>
    internal Func<CancellationToken, CycleRunOptions, Task<CycleOutcome>>? RunCycleWith { get; set; }

    private readonly Lock _pacingGate = new();
    private ApplyPacing? _pacing;

    // completed, and replaced, each time Pacing changes: it releases the wait under way
    private TaskCompletionSource _pacingChanged = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The wait every run of this runner makes before each entry it applies (#183); null (the default) never waits. It
    /// is read at each entry, so setting it also holds a run already under way. Clearing or replacing it releases a wait
    /// that has begun; a replacement is asked from the next entry on. It may be set and read from any thread.
    /// </summary>
    public ApplyPacing? Pacing
    {
        get
        {
            lock (_pacingGate)
                return _pacing;
        }
        set
        {
            TaskCompletionSource changed;
            lock (_pacingGate)
            {
                if (Equals(_pacing, value))
                    return;
                _pacing = value;
                changed = _pacingChanged;
                _pacingChanged = NewSignal();
            }

            changed.TrySetResult();
        }
    }

    /// <summary>The progress of the run under way, idle between runs (#183). It may be read from any thread.</summary>
    public SyncProgress Progress { get; } = NewProgress(env, options);

    // the lines carry no prefix: the server's report action has its own, the one of sync now prints bare
    private static SyncProgress NewProgress(ReviewEnvironment env, GitSyncRunnerOptions options) =>
        new(
            env.Setup.Clock,
            options.Lifetime == GitSyncRunnerLifetime.OneShot
                ? line => env.Setup.Report("[total-recall] sync: " + line)
                : env.Setup.Report);

    // the one delegate every run is given: it looks the property up at each call
    private Task PaceAsync(CancellationToken ct)
    {
        ApplyPacing? pacing;
        Task changed;
        lock (_pacingGate)
        {
            pacing = _pacing;
            changed = _pacingChanged.Task;
        }

        return pacing is null ? Task.CompletedTask : WaitOrChangedAsync(pacing(ct), changed);
    }

    // the delegate's wait, given up when the property changes; a failure of a wait that was given up is nobody's
    private static async Task WaitOrChangedAsync(Task held, Task changed)
    {
        if (await Task.WhenAny(held, changed).ConfigureAwait(false) == held)
            await held.ConfigureAwait(false);
        else
            _ = held.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
    }

    private volatile bool _connectionOpen;

    /// <summary>Test seam: true while the runner holds an open read-write connection (during a run, and for a cached long-lived setup).</summary>
    internal bool ConnectionOpen => _connectionOpen;

    private readonly SemaphoreSlim _gate = new(1, 1);

    // ---- the published run, the pending cycle and the idle count (#184): guarded by _runs, which is never held across a wait ----

    private readonly Lock _runs = new();

    // the run holding the gate, once published; cleared before its task completes
    private TaskCompletionSource<GitSyncRunResult>? _current;

    // the one full cycle waiting behind the run under way, until it starts
    private PendingCycle? _pending;

    // set by Cancel
    private volatile bool _cancelled;

    // runs under way, queued or pending; _idle completes when it returns to 0
    private int _outstanding;
    private TaskCompletionSource _idle = NewSignal();

    /// <summary>Test seam: called by <see cref="RunAsync"/> once it holds the gate, before it publishes its run.</summary>
    internal Action? GateTaken { get; set; }

    /// <summary>Test seam: called when a run's task has completed and the gate is not yet released.</summary>
    internal Action? RunCompleted { get; set; }

    /// <summary>Test seam: called when the pending cycle gives the gate back to wait for a sharer's previous run.</summary>
    internal Action? PendingWaits { get; set; }

    /// <summary>True once the runner was cancelled or disposed.</summary>
    internal bool Stopped => _disposed || _cancelled;

    // linked into every run token; the runner's shutdown (D10) cancels it
    private readonly CancellationTokenSource _lifetime = new();

    // set by Dispose; read from any thread
    private volatile bool _disposed;

    // 1 while a Dispose call is in progress (a concurrent one returns at once)
    private int _disposing;

    // 1 once the still-running line was written (once per runner)
    private int _stillRunningWritten;

    // the cached connection, the owned probe and the lifetime source were closed; touched only by a Dispose holding the gate
    private bool _closed;

    // ---- long-lived state: read and written only by the run holding the gate (the semaphore orders the accesses) ----

    // a setup that reached the end, kept for the life of the runner
    private CachedSetup? _cached;

    // a no-git or public-repo ending, returned at once by every later run
    private GitSyncRunResult? _stored;

    // the public check returned a private, unknown or skipped verdict: later setups skip it
    private bool _publicChecked;

    // the embedder, taken once from the environment and never disposed by a long-lived runner
    private IEmbedder? _embedder;

    // the current phase, for the failure text of an unexpected exception; runs are serialised by the gate
    private string _phase = "starting";

    private bool LongLived => options.Lifetime == GitSyncRunnerLifetime.LongLived;

    public async Task<GitSyncRunResult> RunAsync(
        GitSyncRunKind kind,
        CancellationToken ct,
        Action<MsSqliteConnection, SyncStatusSource>? afterCycle = null,
        GitSyncRunMode mode = GitSyncRunMode.Full)
    {
        lock (_runs)
        {
            if (Stopped)
                return Cancelled();
            Enter();
        }

        try
        {
            if (!await WaitForGateAsync(ct).ConfigureAwait(false))
                return Cancelled();
            GateTaken?.Invoke();
            var run = NewRun();
            lock (_runs)
                _current = run;
            return await ExecuteAsync(run, kind, ct, afterCycle, mode).ConfigureAwait(false);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Null when a run holds the gate (the caller skips, nothing is queued); else the same run as <see cref="RunAsync"/>.</summary>
    public Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, CancellationToken ct) =>
        TryRunAsync(kind, GitSyncRunMode.Full, ct);

    /// <summary><see cref="TryRunAsync(GitSyncRunKind, CancellationToken)"/> with the run's mode.</summary>
    public async Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, GitSyncRunMode mode, CancellationToken ct)
    {
        var run = NewRun();
        lock (_runs)
        {
            if (Stopped)
                return Cancelled();
            if (!_gate.Wait(0))
                return null;
            _current = run;
            Enter();
        }

        try
        {
            return await ExecuteAsync(run, kind, ct, null, mode).ConfigureAwait(false);
        }
        finally
        {
            Leave();
        }
    }

    // ---- other work under the gate (#185) ----

    /// <summary>
    /// Runs <paramref name="work"/> while holding the gate, waiting at most <paramref name="wait"/> for it: <c>Busy</c> when
    /// it stayed held, <c>Retired</c> when the runner was cancelled or disposed, before or during the wait or the work. The
    /// work is outstanding (<see cref="Idle"/> waits for it) and its token also ends with the runner; it is not a run, so it
    /// is not published, and a stored no-git or public-repo ending does not stop it. A cancel by <paramref name="ct"/> alone
    /// throws <see cref="OperationCanceledException"/>. The work holds the gate without setting the current run, so a
    /// <c>StartOrJoin</c> call meanwhile queues a run of its own; that is accepted.
    /// </summary>
    internal async Task<(ExclusiveState State, T? Value)> TryExclusiveAsync<T>(
        TimeSpan wait, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        lock (_runs)
        {
            if (Stopped)
                return (ExclusiveState.Retired, default);
            Enter();
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            if (!await _gate.WaitAsync(wait, linked.Token).ConfigureAwait(false))
                return (ExclusiveState.Busy, default);
            try
            {
                if (Stopped)
                    return (ExclusiveState.Retired, default);
                return (ExclusiveState.Ran, await work(linked.Token).ConfigureAwait(false));
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (Stopped)
        {
            return (ExclusiveState.Retired, default);
        }
        catch (ObjectDisposedException) when (Stopped)
        {
            // a Dispose with the gate free completed between the check above and the wait
            return (ExclusiveState.Retired, default);
        }
        finally
        {
            Leave();
        }
    }

    // ---- joining a run, and the one cycle behind it (#184) ----

    private static TaskCompletionSource<GitSyncRunResult> NewRun() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    Task<GitSyncRunResult> IGitSessionRunner.StartOrJoin(GitSyncRunMode mode, out bool joined)
    {
        joined = false;
        var run = NewRun();
        bool holdsGate;
        lock (_runs)
        {
            if (Stopped)
                return Task.FromResult(Cancelled());
            if (_current is { } current)
            {
                joined = true;
                return current.Task;
            }
            holdsGate = _gate.Wait(0);
            if (holdsGate)
                _current = run;
            Enter();
        }

        _ = Task.Run(() => StartedAsync(run, holdsGate, mode));
        return run.Task;
    }

    // a run StartOrJoin started: it holds the gate and is published, or queues for the gate first
    private async Task StartedAsync(TaskCompletionSource<GitSyncRunResult> run, bool holdsGate, GitSyncRunMode mode)
    {
        try
        {
            if (!holdsGate)
            {
                if (!await WaitForGateAsync(default).ConfigureAwait(false))
                {
                    run.TrySetResult(Cancelled());
                    return;
                }
                lock (_runs)
                    _current = run;
            }
            await ExecuteAsync(run, GitSyncRunKind.Manual, default, null, mode).ConfigureAwait(false);
        }
        finally
        {
            Leave();
        }
    }

    Task<GitSyncRunResult?> IGitSessionRunner.RunAfter(Task<GitSyncRunResult> previous, bool onlyIfDone, bool removeDuplicates)
    {
        PendingCycle pending;
        lock (_runs)
        {
            if (Stopped)
                return Task.FromResult<GitSyncRunResult?>(null);
            if (_pending is { } waiting)
            {
                waiting.Share(previous, onlyIfDone, removeDuplicates);
                return waiting.Result.Task;
            }
            pending = new PendingCycle(previous);
            pending.Share(previous, onlyIfDone, removeDuplicates);
            _pending = pending;
            Enter();
        }

        _ = Task.Run(() => RunPendingAsync(pending));
        return pending.Result.Task;
    }

    // waits for the previous run, then for the gate; whether it runs is decided once it holds the gate and, for a
    // conditional cycle, every sharer's previous run has ended (one still queued for the gate is waited for without it)
    private async Task RunPendingAsync(PendingCycle pending)
    {
        GitSyncRunResult? result = null;
        try
        {
            await EndedOrStoppedAsync(pending.First).ConfigureAwait(false);

            var run = NewRun();
            bool runs;
            var mode = GitSyncRunMode.Full;
            while (true)
            {
                if (!await WaitForGateAsync(default).ConfigureAwait(false))
                    return;
                Task unended;
                lock (_runs)
                {
                    unended = Stopped ? Task.CompletedTask : pending.Unended();
                    if (unended.IsCompleted)
                    {
                        // started: a later caller gets the next cycle
                        if (_pending == pending)
                            _pending = null;
                        runs = !Stopped && pending.ShouldRun;
                        mode = pending.Mode;
                        if (runs)
                            _current = run;
                        break;
                    }
                }

                // still pending, so still shared
                _gate.Release();
                PendingWaits?.Invoke();
                await EndedOrStoppedAsync(unended).ConfigureAwait(false);
            }

            if (!runs)
            {
                _gate.Release();
                return;
            }
            result = await ExecuteAsync(run, GitSyncRunKind.Manual, default, null, mode).ConfigureAwait(false);
        }
        finally
        {
            lock (_runs)
            {
                if (_pending == pending)
                    _pending = null;
            }
            pending.Result.TrySetResult(result);
            Leave();
        }
    }

    // returns when the task ended (however it did) or the runner was stopped
    private async Task EndedOrStoppedAsync(Task task)
    {
        try
        {
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            await task.WaitAsync(stopped.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // cancelled, or a run that did not end well: the caller decides
        }
    }

    SyncProgressSnapshot IGitSessionRunner.Progress() => Progress.Snapshot();

    void IGitSessionRunner.Hold(ApplyPacing? pacing) => Pacing = pacing;

    // false: the wait ended by the caller's token or the runner's shutdown, and the gate is not held
    private async Task<bool> WaitForGateAsync(CancellationToken ct)
    {
        try
        {
            // the wait also ends at shutdown, so a run queued behind one that ignores its token does not wait forever
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            // a Dispose with the gate free completed between the caller's check and the wait
            return false;
        }
    }

    // called under _runs
    private void Enter()
    {
        if (_outstanding++ == 0)
            _idle = NewSignal();
    }

    private void Leave()
    {
        TaskCompletionSource? idle = null;
        lock (_runs)
        {
            if (--_outstanding == 0)
                idle = _idle;
        }
        idle?.TrySetResult();
    }

    /// <summary>Completes when no run is under way, queued or pending.</summary>
    internal Task Idle
    {
        get
        {
            lock (_runs)
                return _outstanding == 0 ? Task.CompletedTask : _idle.Task;
        }
    }

    /// <summary>
    /// Retires the runner: cancels the lifetime token every run is linked to, refuses every later start and drops the
    /// pending cycle. It waits for nothing (<see cref="Idle"/> does) and closes nothing (<see cref="Dispose"/> does).
    /// </summary>
    internal void Cancel()
    {
        lock (_runs)
        {
            _cancelled = true;
            _pending = null;
        }
        CancelLifetime();
    }

    void IGitSyncRunner.Cancel() => Cancel();

    Task IGitSyncRunner.Idle => Idle;

    private void CancelLifetime()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // already disposed by a Dispose, or a callback threw: the token is cancelled either way
        }
    }

    // at most one at a time; its fields are read and written under _runs
    private sealed class PendingCycle(Task<GitSyncRunResult> first)
    {
        private readonly List<Task<GitSyncRunResult>> _conditions = [];
        private bool _unconditional;
        private bool _removes;

        public Task<GitSyncRunResult> First { get; } = first;

        public TaskCompletionSource<GitSyncRunResult?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GitSyncRunMode Mode => _removes ? GitSyncRunMode.Full : GitSyncRunMode.FullKeepingDuplicates;

        public void Share(Task<GitSyncRunResult> previous, bool onlyIfDone, bool removeDuplicates)
        {
            _removes |= removeDuplicates;
            if (onlyIfDone)
                _conditions.Add(previous);
            else
                _unconditional = true;
        }

        // completed once every condition has ended; completed at once for an unconditional cycle
        public Task Unended() => _unconditional ? Task.CompletedTask : Task.WhenAll(_conditions);

        public bool ShouldRun => _unconditional || _conditions.Any(p => p.IsCompletedSuccessfully && p.Result.Ending.IsDone);
    }

    /// <summary>
    /// D10: later runs are the cancelled result and the lifetime token is cancelled. With the gate free, the cached
    /// connection, the owned probe and the lifetime source are closed (once); with a run holding it, nothing is closed and
    /// <see cref="StillRunningText"/> is written once, and a later <c>Dispose</c> with the gate free closes them. Never throws.
    /// A run that holds the gate only for the instant between <c>_disposed = true</c> and <c>Wait(0)</c> (it then returns
    /// the cancelled result) is taken for a running one: the line is written and nothing is closed until a later Dispose.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposing, 1, 0) != 0)
            return;
        try
        {
            _disposed = true;
            CancelLifetime();

            if (_gate.Wait(0))
            {
                try
                {
                    CloseAll();
                }
                finally
                {
                    // a later run gets the gate and returns the cancelled result
                    _gate.Release();
                }
            }
            else if (Interlocked.Exchange(ref _stillRunningWritten, 1) == 0)
            {
                try
                {
                    Errors.WriteLine(StillRunningText);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // the writer is gone at shutdown: nothing else to tell
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // never throws
        }
        finally
        {
            Volatile.Write(ref _disposing, 0);
        }
    }

    // the caller holds the gate, so no run uses the connection; each part is closed once and a failure does not stop the next
    private void CloseAll()
    {
        if (_closed)
            return;
        _closed = true;
        try
        {
            if (_cached is { } cached)
            {
                _cached = null;
                Close(cached);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShutdown("closing the database", ex);
        }
        try
        {
            options.OwnedProbe?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShutdown("closing the public-repository probe", ex);
        }
        try
        {
            _lifetime.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShutdown("releasing the lifetime token", ex);
        }
    }

    private void LogShutdown(string phase, Exception ex)
    {
        try
        {
            ExceptionLogger.LogChain(Errors, $"{options.LogLabel} ({phase})", ex);
        }
        catch (Exception logEx) when (logEx is not OutOfMemoryException)
        {
            // the writer is gone at shutdown
        }
    }

    private TextWriter Errors => options.Errors ?? Console.Error;

    // the caller holds the gate and published the run: it is unpublished and completed, then the gate is released
    private async Task<GitSyncRunResult> ExecuteAsync(
        TaskCompletionSource<GitSyncRunResult> run,
        GitSyncRunKind kind,
        CancellationToken ct,
        Action<MsSqliteConnection, SyncStatusSource>? afterCycle,
        GitSyncRunMode mode)
    {
        GitSyncRunResult? result = null;
        try
        {
            result = await RunGuardedAsync(kind, ct, afterCycle, mode).ConfigureAwait(false);
            return result;
        }
        finally
        {
            lock (_runs)
                _current = null;
            // the published task never faults: only an OutOfMemoryException leaves no result
            run.TrySetResult(result ?? Stop(SyncSetup.Refusal.Failed, "the sync ended unexpectedly"));
            RunCompleted?.Invoke();
            _gate.Release();
        }
    }

    private async Task<GitSyncRunResult> RunGuardedAsync(
        GitSyncRunKind kind, CancellationToken ct, Action<MsSqliteConnection, SyncStatusSource>? afterCycle, GitSyncRunMode mode)
    {
        if (Stopped)
            return Cancelled();
        _phase = "starting";
        try
        {
            // the lifetime is not disposed while a run holds the gate
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            return await RunCoreAsync(kind, linked.Token, afterCycle, mode).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Errors, $"{options.LogLabel} ({_phase})", ex);
            return WithRetry(kind, Stop(SyncSetup.Refusal.Failed, GitSyncStatusReader.Sanitise($"{_phase}: {ex.Message}")), _cached);
        }
    }

    private async Task<GitSyncRunResult> RunCoreAsync(
        GitSyncRunKind kind, CancellationToken ct, Action<MsSqliteConnection, SyncStatusSource>? afterCycle, GitSyncRunMode mode)
    {
        if (!LongLived)
        {
            // a one-shot run (sync now) never pauses and reads no retry time: nothing past the run is read
            var (stop, setup) = await SetupAsync(ct).ConfigureAwait(false);
            if (setup is null)
                return stop!;
            try
            {
                if (Stopped)
                    return Cancelled();
                return await CycleAsync(setup, ct, afterCycle, mode).ConfigureAwait(false);
            }
            finally
            {
                Close(setup);
            }
        }

        if (_stored is not null)
            return _stored;
        if (kind == GitSyncRunKind.Timer && PausedUntil() is { } until)
            return Paused(until);
        if (_cached is null)
        {
            var (stop, setup) = await SetupAsync(ct).ConfigureAwait(false);
            if (setup is null)
                return Keep(WithRetry(kind, stop!, null));
            if (Stopped)
            {
                Close(setup);
                return Cancelled();
            }
            _cached = setup;
        }
        return Keep(WithRetry(kind, await CycleAsync(_cached, ct, afterCycle, mode).ConfigureAwait(false), _cached));
    }

    // ---- the ten-minute pause after a network failure (D6), read from the stored last error ----

    /// <summary>
    /// The end of the pause a stored network failure asks for, read before any setup step (D3): on the cached setup's
    /// connection, else through a short read-only open (no file, an unknown open or any read error: no pause), so a paused
    /// run opens no read-write connection, takes no lock and runs no git.
    /// </summary>
    private DateTimeOffset? PausedUntil()
    {
        try
        {
            return RetryAt(_cached);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Errors, $"{options.LogLabel} (reading the pause)", ex);
            return null;
        }
    }

    private GitSyncRunResult Paused(DateTimeOffset until) =>
        new(SyncRunner.endingOf(SyncRunner.RunFacts.NewPaused(SyncRunner.pausedLine(until))), null, null, null, until);

    /// <summary>
    /// The result with <see cref="GitSyncRunResult.RetryNotBefore"/> read from the stored last error; a failed read is logged
    /// and null. Only a long-lived timer run (the scheduler's) reads it: any other run returns the result as it is.
    /// </summary>
    private GitSyncRunResult WithRetry(GitSyncRunKind kind, GitSyncRunResult result, CachedSetup? setup)
    {
        if (!LongLived || kind != GitSyncRunKind.Timer)
            return result;
        try
        {
            return result with { RetryNotBefore = RetryAt(setup) };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Errors, $"{options.LogLabel} (reading the last error)", ex);
            return result;
        }
    }

    // networkRetryAt over the stored last error, read on the setup's connection or, with none, read-only
    private DateTimeOffset? RetryAt(CachedSetup? setup)
    {
        var line = setup is not null ? new ReadOnlyMeta(setup.Connection).GetMeta(SyncIdentity.MetaKeys.LastError) : ReadLastErrorReadOnly();
        var at = SyncRunner.networkRetryAt(
            env.Setup.Clock(),
            line is null ? FSharpOption<string>.None : FSharpOption<string>.Some(line));
        return FSharpOption<DateTimeOffset>.get_IsSome(at) ? at.Value : null;
    }

    // the stored last error through a short read-only open; no file or an unknown open is null; the connection is always closed
    private string? ReadLastErrorReadOnly()
    {
        var open = ReadOnlyDatabase.Open(env.Setup.DatabasePath);
        try
        {
            if (open.Unknown is not null || open.Connection is null)
                return null;
            return new ReadOnlyMeta(open.Connection).GetMeta(SyncIdentity.MetaKeys.LastError);
        }
        finally
        {
            open.Connection?.Dispose();
        }
    }

    // a long-lived runner stores an ending that stops it (no-git, public-repo) for every later run
    private GitSyncRunResult Keep(GitSyncRunResult result)
    {
        if (SyncRunner.stopsRunner(result.Ending))
            _stored = result;
        return result;
    }

    // closes a setup that is not (or no longer) kept; a long-lived runner keeps its embedder
    private void Close(CachedSetup setup)
    {
        try
        {
            if (!LongLived)
                (setup.Embedder as IDisposable)?.Dispose();
        }
        finally
        {
            setup.Connection.Dispose();
            _connectionOpen = false;
        }
    }

    /// <summary>
    /// Steps 1 to 9: a stop (and nothing left open) or a setup that reached the end, with its connection open and the
    /// sync lock released.
    /// </summary>
    private async Task<(GitSyncRunResult? Stop, CachedSetup? Setup)> SetupAsync(CancellationToken ct)
    {
        var setup = env.Setup;

        // 1. the settings
        _phase = "reading the settings";
        if (setup.LoadError is not null)
            return (Stop(SyncSetup.Refusal.Failed, setup.LoadError), null);

        // 2. the storage mode (what stops a sync after sync leave, which keeps the identity)
        _phase = "checking the storage mode";
        if (!string.Equals(setup.EffectiveMode, "git", StringComparison.Ordinal))
        {
            return (Stop(
                SyncSetup.Refusal.WrongMode,
                $"sync now runs only in git mode; storage.mode is \"{setup.EffectiveMode}\": `total-recall sync join <address>` turns it on"), null);
        }

        // 3. the remote and the branch
        _phase = "checking the remote";
        if (!FSharpOption<string>.get_IsSome(setup.Settings.Remote))
            return (NotJoined(SyncIdentity.NotJoinedReason.NotConfigured), null);
        var remote = setup.Settings.Remote.Value;
        var usable = SyncGit.validateRemote(OperatingSystem.IsWindows(), remote);
        if (usable.IsError)
            return (Stop(SyncSetup.Refusal.BadRemote, usable.ErrorValue), null);
        if (!FSharpOption<string>.get_IsSome(setup.Settings.Branch))
            return (Stop(SyncSetup.Refusal.BadBranch, "the configured git_sync.branch is not a usable branch name"), null);
        var branch = setup.Settings.Branch.Value;

        // 4. the database (nothing is opened or created when it is missing)
        _phase = "looking for the database";
        if (!File.Exists(setup.DatabasePath))
            return (NotJoined(SyncIdentity.NotJoinedReason.NeverJoined), null);

        // 5. the local identity, read-only, before anything is created
        _phase = "checking this machine's identity";
        if (await EarlyIdentityAsync(ct).ConfigureAwait(false) is { } early)
            return (early, null);

        // 6. git
        _phase = "looking for git";
        var executable = GitExecutable.TryFind(setup.PathVariable);
        if (executable is null)
            return (Stop(SyncSetup.Refusal.NoGit, "git was not found on the PATH: install git 2.28 or newer"), null);
        var paths = GitSyncPaths.For(setup.DatabasePath, remote, setup.CaseInsensitive);
        var client = new GitClient(setup.Process, executable, paths, setup.GitOptions);
        var version = await client.VersionAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return (Stop(SyncSetup.Refusal.Cancelled, CancelText), null);
        if (!version.IsOk)
        {
            var kind = version.Failure.Failure;
            if (kind is { IsGitTooOld: true })
                return (Stop(SyncSetup.Refusal.GitTooOld, "git is older than 2.28: update git"), null);
            if (kind is { IsNoGit: true })
                return (Stop(SyncSetup.Refusal.NoGit, "git could not be started: install git 2.28 or newer"), null);
            return (Stop(SyncSetup.Refusal.Failed, "git did not report a usable version"), null);
        }

        // 7. the lock, then the database
        _phase = "taking the sync lock";
        paths.EnsureCreated();
        var handle = await SyncLock.TryAcquireAsync(paths.LockPath, PreflightLockWait, ct).ConfigureAwait(false);
        if (handle is null)
            return (Stop(SyncSetup.Refusal.Busy, BusyText), null);

        MsSqliteConnection? connection = null;
        SqliteStore store;
        RepoGuard guard;
        var keepConnection = false;
        try
        {
            _phase = "checking the database";
            var legacy = LegacyDatabaseProbe.Check(setup.DatabasePath);
            if (legacy is not null)
                return (Stop(SyncSetup.Refusal.Failed, legacy), null);

            _phase = "opening the database";
            connection = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(setup.DatabasePath, pooling: false);
            _connectionOpen = true;
            MigrationRunner.RunMigrations(connection);
            store = new SqliteStore(connection); // borrowed: it does not own the connection and runs no orphan sweep
            guard = new RepoGuard(setup.Settings, store, client, setup.Host, setup.Probe, setup.Clock);

            // 8. the public check (the cycle has none); a long-lived runner asks once
            _phase = "checking whether the repository is public";
            if (!(LongLived && _publicChecked))
            {
                var pub = await guard.CheckPublicAsync(ct).ConfigureAwait(false);
                if (LongLived && !pub.Verdict.IsPublic)
                    _publicChecked = true; // kept at once, so a setup that stops later is retried without asking again
                if (pub.Notice is not null)
                    setup.Report(pub.Notice);
                const string publicText =
                    "this repository is public: memories must not be synced to a public repository. Make it private, or use another one";
                // a long-lived runner keeps a public verdict the moment the check returns (D3), before a cancel is looked at;
                // a one-shot run (sync now) keeps its old order: the token first, then the verdict
                if (LongLived && pub.Verdict.IsPublic)
                    return (Stop(SyncSetup.Refusal.PublicRepo, publicText), null);
                ct.ThrowIfCancellationRequested();
                if (pub.Verdict.IsPublic)
                    return (Stop(SyncSetup.Refusal.PublicRepo, publicText), null);
            }
            keepConnection = true;
        }
        finally
        {
            // every path releases the lock here: a refusal, a throw, and (9) success, because the cycle takes the lock
            // itself and a second exclusive open in this process would fail
            try
            {
                if (!keepConnection)
                {
                    connection?.Dispose();
                    _connectionOpen = false;
                }
            }
            finally
            {
                handle.Dispose();
            }
        }

        // 9. the embedder and the cycle
        IEmbedder? embedder = null;
        var kept = false;
        try
        {
            setup.Report($"syncing with {SyncSetup.displayRemote(remote)} (branch {branch})...");
            _phase = "creating the embedder";
            try
            {
                embedder = LongLived ? _embedder ??= env.Embedder() : env.Embedder();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return (Stop(SyncSetup.Refusal.Failed, "the embedder could not be created: " + GitSyncStatusReader.Sanitise(ex.Message)), null);
            }

            _phase = "running the sync";
            var cycle = new GitSyncCycle(
                client,
                guard,
                store,
                embedder,
                paths,
                new CycleSettings(
                    remote,
                    branch,
                    options.MachineLabel ?? Environment.MachineName,
                    env.HotMaxContentChars,
                    options.CycleLockWait,
                    setup.Settings.DeleteGuardPercent),
                setup.Clock,
                () => setup.Clock().ToUnixTimeMilliseconds(),
                Progress);
            kept = true;
            return (null, new CachedSetup(paths, client, connection, store, guard, embedder, cycle, remote, branch));
        }
        finally
        {
            if (!kept)
            {
                try
                {
                    if (!LongLived)
                        (embedder as IDisposable)?.Dispose();
                }
                finally
                {
                    connection.Dispose();
                    _connectionOpen = false;
                }
            }
        }
    }

    /// <summary>
    /// Per run after the setup: the cycle (the run's token is linked to the runner's lifetime), then the caller's hook on the same
    /// connection, then the ending. The cycle catches everything itself.
    /// </summary>
    private async Task<GitSyncRunResult> CycleAsync(
        CachedSetup setup, CancellationToken ct, Action<MsSqliteConnection, SyncStatusSource>? afterCycle, GitSyncRunMode mode)
    {
        _phase = "running the sync";
        CycleOutcome outcome;
        var run = new CycleRunOptions(
            mode != GitSyncRunMode.PullOnly, PaceAsync, mode == GitSyncRunMode.Full);
        outcome = await (RunCycleWith?.Invoke(ct, run)
            ?? RunCycle?.Invoke(ct)
            ?? setup.Cycle.RunAsync(ct, run)).ConfigureAwait(false);

        // 10. the caller's hook, on the same connection, then the ending
        _phase = "reading the sync state";
        try
        {
            afterCycle?.Invoke(setup.Connection, new SyncStatusSource(setup.Remote, setup.Branch, setup.Paths.CloneDirectory));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Errors, $"{options.LogLabel} (reading the sync state)", ex);
        }
        return FromCycle(outcome);
    }

    /// <summary>What a setup that reached the end opened and built (a long-lived runner keeps it, D3).</summary>
    private sealed class CachedSetup(
        GitSyncPaths paths,
        GitClient client,
        MsSqliteConnection connection,
        SqliteStore store,
        RepoGuard guard,
        IEmbedder embedder,
        GitSyncCycle cycle,
        string remote,
        string branch)
    {
        public GitSyncPaths Paths { get; } = paths;
        public GitClient Client { get; } = client;
        public MsSqliteConnection Connection { get; } = connection;
        public SqliteStore Store { get; } = store;
        public RepoGuard Guard { get; } = guard;
        public IEmbedder Embedder { get; } = embedder;
        public GitSyncCycle Cycle { get; } = cycle;
        public string Remote { get; } = remote;
        public string Branch { get; } = branch;
    }

    /// <summary>
    /// Step 5: the join state from a read-only open with no git client. Null when this machine may go on: joined, or the
    /// check skipped because the database could not be opened read-only (a pending write-ahead log, an open error) or a
    /// read threw; the cycle's own check under the lock stays the authority. The read-only connection is always closed.
    /// </summary>
    private async Task<GitSyncRunResult?> EarlyIdentityAsync(CancellationToken ct)
    {
        var setup = env.Setup;
        var open = ReadOnlyDatabase.Open(setup.DatabasePath);
        try
        {
            if (open.Unknown is not null)
                return null;
            var guard = new RepoGuard(setup.Settings, new ReadOnlyMeta(open.Connection), null, setup.Host, setup.Probe, setup.Clock);
            var verdict = await guard.EvaluateIdentityAsync(null, ct).ConfigureAwait(false);
            if (verdict.Join is SyncIdentity.JoinState.NotJoined notJoined)
                return NotJoined(notJoined.Item);
            if (verdict.HostUnverified)
                return Stop(SyncSetup.Refusal.HostUnverified, "this machine's identity could not be determined, so it could never sync");
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            open.Connection?.Dispose();
        }
    }

    // ---- the result ----

    private static GitSyncRunResult FromCycle(CycleOutcome outcome)
    {
        SyncRunner.RunFacts facts = outcome switch
        {
            CycleOutcome.Done => SyncRunner.RunFacts.CycleDone,
            CycleOutcome.NotJoined => SyncRunner.RunFacts.CycleNotJoined,
            CycleOutcome.Refused refused => SyncRunner.RunFacts.NewCycleRefused(GitSyncStatusReader.Sanitise(refused.Reason), refused.Step),
            CycleOutcome.Busy => SyncRunner.RunFacts.NewCycleBusy(BusyText),
            CycleOutcome.Failed failed => SyncRunner.RunFacts.NewCycleFailed(
                failed.Step, failed.Kind, GitSyncStatusReader.Sanitise(failed.Message)),
            CycleOutcome.Cancelled => SyncRunner.RunFacts.CycleCancelled,
            _ => throw new InvalidOperationException("unknown cycle outcome " + outcome.GetType().Name),
        };
        return new GitSyncRunResult(SyncRunner.endingOf(facts), null, null, outcome, null);
    }

    private static GitSyncRunResult Cancelled() => Stop(SyncSetup.Refusal.Cancelled, CancelText);

    private static GitSyncRunResult Stop(SyncSetup.Refusal refusal, string text) =>
        new(SyncRunner.endingOf(SyncRunner.RunFacts.NewStopped(refusal, text)), refusal, text, null, null);

    private static GitSyncRunResult NotJoined(SyncIdentity.NotJoinedReason reason) =>
        Stop(SyncSetup.Refusal.NotJoined, SyncIdentity.reasonText(reason));
}

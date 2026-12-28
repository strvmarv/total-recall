// src/TotalRecall.Infrastructure/GitSync/GitSyncFollower.cs
//
// #354: a running MCP server follows the storage mode and [git_sync] settings of config.toml. The follower holds the
// git sync timer (or none) and every CheckInterval asks ConfigFileWatch for a new write; a plan with another key
// retires the timer and starts one for the new settings. A timer that stopped itself and a failed git mode are
// replaced on any new write. A configuration that cannot be loaded changes nothing and writes one line per distinct
// content. Retiring cancels the timer and every run of its runner and disposes the scheduler once they have ended. Nothing here writes to standard
// output, runs git or makes a network request.

using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// What a configuration asks of a running server. <see cref="Key"/>: what is compared ("same settings").
/// <see cref="StorageName"/>: sqlite | git | sqlite (git failed).
/// </summary>
public sealed record GitSyncPlan(
    object Key, string StorageName, Func<IGitSyncScheduler>? CreateScheduler, Func<SyncReport.Block>? Status, string? Problem);

/// <summary>See the file header.</summary>
public sealed class GitSyncFollower : IGitSyncScheduler
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private const string FailedName = "sqlite (git failed)";

    /// <summary>The name, the status reader and the plan's problem, published together.</summary>
    private sealed record Published(string Storage, Func<SyncReport.Block>? Sync, string? Problem);

    private readonly ConfigFileWatch _watch;
    private readonly Func<GitSyncPlan> _loadPlan;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TextWriter? _errors;

    // guards everything below: the swap and Dispose share it, so no timer is started after Dispose
    private readonly object _gate = new();
    private readonly List<Task> _retired = [];
    private readonly HashSet<string> _failedContents = new(StringComparer.Ordinal);
    private Published _published;
    private object _key;
    private IGitSyncScheduler? _scheduler;
    private GitSyncSchedulerRun? _run;
    private CancellationTokenSource? _cts;
    private Task? _completion;
    private bool _disposed;

    public GitSyncFollower(
        GitSyncPlan initial,
        ConfigFileWatch watch,
        Func<GitSyncPlan> loadPlan,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TextWriter? errors = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _watch = watch;
        _loadPlan = loadPlan;
        _delay = delay ?? ((t, c) => Task.Delay(t, c));
        _errors = errors;
        _key = initial.Key;
        // the composition has already written the initial Problem
        _scheduler = Create(initial, out _published);
    }

    /// <summary>The storage name and the sync status reader, as one snapshot.</summary>
    public (string Storage, Func<SyncReport.Block>? Sync) Current
    {
        get
        {
            var published = Volatile.Read(ref _published);
            return (published.Storage, published.Sync);
        }
    }

    /// <summary>The timer of the current plan, or null. Replaced when the settings change.</summary>
    public IGitSyncScheduler? Scheduler
    {
        get
        {
            lock (_gate)
                return _scheduler;
        }
    }

    /// <summary>The session sync of the current plan, or null outside exact git mode. Read it once per call.</summary>
    public IGitSessionSync? Session
    {
        get
        {
            lock (_gate)
                return _scheduler?.Session;
        }
    }

    /// <summary>The review seam of the current plan, or null outside exact git mode. Read it once per call.</summary>
    public IGitReview? Review
    {
        get
        {
            lock (_gate)
                return _scheduler?.Review;
        }
    }

    /// <summary>Why the current plan could not sync, or null.</summary>
    public string? Problem => Volatile.Read(ref _published).Problem;

    public string StorageName => Volatile.Read(ref _published).Storage;

    public Func<SyncReport.Block>? Status => Volatile.Read(ref _published).Sync;

    /// <summary>The check loop, the current scheduler and the retired ones.</summary>
    public Task Completion
    {
        get
        {
            lock (_gate)
                return _completion ?? SchedulersCompletion();
        }
    }

    public GitSyncSchedulerRun? Start()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || _cts is not null)
                    return null;
                var cts = new CancellationTokenSource();
                var token = cts.Token;
                _cts = cts;
                // the token is cancelled first, so no swap follows; then the current scheduler (a retired one already is)
                token.Register(() =>
                {
                    lock (_gate)
                        _run?.Cancel();
                });
                _run = _scheduler?.Start();
                _completion = RunAsync(Task.Run(() => LoopAsync(token)));
                return new GitSyncSchedulerRun(_completion, cts, _delay);
            }
        }
        catch (Exception ex)
        {
            Write("[total-recall] git sync timer not started: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Cancels the check loop, the timer and every run of the current scheduler. Disposes nothing.</summary>
    public void Cancel()
    {
        CancellationTokenSource? cts;
        IGitSyncScheduler? scheduler;
        lock (_gate)
            (cts, scheduler) = (_cts, _scheduler);
        try
        {
            // the token first, so no swap follows
            cts?.Cancel();
            scheduler?.Cancel();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // shutdown is best effort
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        IGitSyncScheduler? scheduler;
        GitSyncSchedulerRun? run;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            (cts, scheduler, run) = (_cts, _scheduler, _run);
        }
        try
        {
            cts?.Cancel();
            run?.Cancel();
            scheduler?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // shutdown is best effort
        }
    }

    // called under the gate
    private Task SchedulersCompletion() => Task.WhenAll([.. _retired, _scheduler?.Completion ?? Task.CompletedTask]);

    // the loop ends only by cancellation, and no swap follows that: the set of schedulers is final here
    private async Task RunAsync(Task loop)
    {
        await loop.ConfigureAwait(false);
        Task schedulers;
        lock (_gate)
            schedulers = SchedulersCompletion();
        await schedulers.ConfigureAwait(false);
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (true)
        {
            try
            {
                await _delay(CheckInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (token.IsCancellationRequested)
                return;

            try
            {
                Check(token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Write("[total-recall] config.toml check failed: " + ex.GetType().Name);
            }
        }
    }

    private void Check(CancellationToken token)
    {
        var taken = _watch.TryTake(out var content);
        if (_watch.TakeReadFailure() is { } failure)
            Write("[total-recall] config.toml could not be applied: " + failure);
        if (!taken)
            return;

        GitSyncPlan? plan = null;
        Exception? error = null;
        try
        {
            plan = _loadPlan();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = ex;
        }
        // the load read the file again: a write that started in between may have been read half-written
        if (!_watch.StillHolds(content))
            return;
        if (plan is null)
        {
            var ex = error!;
            // only an I/O message is safe: any other one may quote the file, which can hold credentials
            if (_failedContents.Add(content ?? ""))
                Write("[total-recall] config.toml could not be applied: " + ex.GetType().Name
                    + (ex is IOException or UnauthorizedAccessException ? ": " + ex.Message : ""));
            return;
        }

        lock (_gate)
        {
            if (_disposed || token.IsCancellationRequested)
                return;
            // a run that completed without the follower cancelling it (a null run, interval 0, never counts)
            var stopped = _run is { Completion.IsCompleted: true };
            if (Equals(plan.Key, _key) && !stopped && StorageName != FailedName)
                return;
            Replace(plan);
        }
    }

    // called under the gate
    private void Replace(GitSyncPlan plan)
    {
        var next = Create(plan, out var published);
        // Create can dispose the follower on this thread
        if (_disposed)
        {
            next?.Dispose();
            return;
        }

        var old = _scheduler;
        var oldRun = _run;
        _key = plan.Key;
        _scheduler = next;
        _run = null;
        Volatile.Write(ref _published, published);
        if (plan.Problem is not null)
            Write("[total-recall] git storage failed, falling back to sqlite: " + plan.Problem);

        _retired.RemoveAll(t => t.IsCompleted);
        if (old is not null)
            _retired.Add(RetireAsync(old, oldRun));
        _run = next?.Start();
    }

    private IGitSyncScheduler? Create(GitSyncPlan plan, out Published published)
    {
        try
        {
            var scheduler = plan.CreateScheduler?.Invoke();
            published = new Published(plan.StorageName, plan.Status, plan.Problem);
            return scheduler;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            published = new Published(FailedName, null, plan.Problem);
            // the type only: the message could carry the remote address
            Write("[total-recall] git storage failed, falling back to sqlite: " + ex.GetType().Name);
            return null;
        }
    }

    // the loop and every run are cancelled first; the scheduler's database connection is closed once they have ended
    private static async Task RetireAsync(IGitSyncScheduler scheduler, GitSyncSchedulerRun? run)
    {
        run?.Cancel();
        scheduler.Cancel();
        if (run is not null)
            await EndedAsync(run.Completion).ConfigureAwait(false);
        await EndedAsync(scheduler.Completion).ConfigureAwait(false);
        scheduler.Dispose();
    }

    private static async Task EndedAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // a faulted run has ended too
        }
    }

    private void Write(string line)
    {
        try
        {
            (_errors ?? Console.Error).WriteLine(line);
        }
        catch
        {
            // nowhere left to report it
        }
    }
}

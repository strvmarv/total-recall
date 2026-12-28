// src/TotalRecall.Infrastructure/GitSync/GitSyncScheduler.cs
//
// Git sync milestone 2 part 1 (#182), D10: the background timer of the MCP server. It is started only by
// GitSyncFollower (#354), which is itself started only in Program.RunServeAsync, and runs a timer sync through the
// long-lived GitSyncRunner every interval_seconds, the first one interval after start (never at start). A tick that finds a run holding the runner's gate is skipped,
// not queued. Every ending but done and cancelled writes one line `[total-recall] git sync: <state>: <line>` to the
// error writer; a public-repo or no-git ending adds `; the timer is stopped for this process` and ends the loop. The
// next wait is the interval, or until the result's RetryNotBefore when that is later. Nothing here writes to standard
// output, and neither Start nor the loop throws. Shutdown: GitSyncSchedulerRun.Dispose cancels the loop and waits for
// it at most ShutdownWait through the injected delay; GitSyncScheduler.Dispose also cancels it and disposes the runner
// and the session.

using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>The part of <see cref="GitSyncRunner"/> the scheduler uses (a seam for fakes).</summary>
internal interface IGitSyncRunner : IDisposable
{
    Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, CancellationToken ct);

    /// <summary>Cancels the run under way, drops the pending one and refuses every later start.</summary>
    void Cancel();

    /// <summary>Completes when no run is under way or pending.</summary>
    Task Idle { get; }
}

/// <summary>The background git sync timer of the MCP server.</summary>
public interface IGitSyncScheduler : IDisposable
{
    /// <summary>Starts the loop, or returns null (off, already started, or not startable). Never throws.</summary>
    GitSyncSchedulerRun? Start();

    /// <summary>
    /// The started loop (complete when none was started) and any run of its runner, a session's included. Both can be
    /// inside the embedder, so shutdown waits for it after <see cref="IDisposable.Dispose"/> has cancelled them.
    /// </summary>
    Task Completion { get; }

    /// <summary>The session start and end sync over this timer's runner, or null.</summary>
    IGitSessionSync? Session => null;

    /// <summary>The review seam over this timer's runner (#185), or null.</summary>
    IGitReview? Review => null;

    /// <summary>Cancels every run of its runner and refuses later ones (before it is retired). Never throws.</summary>
    void Cancel()
    {
    }
}

/// <summary>The running loop. <see cref="Dispose"/> cancels it and waits for it at most <see cref="GitSyncScheduler.ShutdownWait"/>.</summary>
public sealed class GitSyncSchedulerRun : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    internal GitSyncSchedulerRun(Task completion, CancellationTokenSource cts, Func<TimeSpan, CancellationToken, Task> delay)
    {
        Completion = completion;
        _cts = cts;
        _delay = delay;
        Token = cts.Token;
    }

    public Task Completion { get; }

    /// <summary>Test seam: the loop token.</summary>
    internal CancellationToken Token { get; }

    /// <summary>Cancels the loop; never throws. The source is never disposed, so this stays safe after <see cref="Dispose"/>.</summary>
    internal void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // a registered callback threw: the token is cancelled all the same
        }
    }

    /// <summary>Cancels the loop, then waits for it at most <see cref="GitSyncScheduler.ShutdownWait"/>. Writes nothing, never throws.</summary>
    public void Dispose()
    {
        Cancel();
        try
        {
            Task.WhenAny(Completion, _delay(GitSyncScheduler.ShutdownWait, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch
        {
            // the wait is best effort
        }
    }
}

/// <summary>See the file header.</summary>
public sealed class GitSyncScheduler : IGitSyncScheduler
{
    internal static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    internal const string StoppedSuffix = "; the timer is stopped for this process";

    private readonly IGitSyncRunner _runner;
    private readonly int _intervalSeconds;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TextWriter? _errors;

    private int _started;
    private int _disposed;
    private GitSyncSchedulerRun? _run;

    public GitSyncScheduler(
        GitSyncRunner runner,
        int intervalSeconds,
        Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TextWriter? errors = null,
        IGitSessionSync? session = null,
        IGitReview? review = null)
        : this((IGitSyncRunner)runner, intervalSeconds, now, delay, errors, session, review)
    {
    }

    internal GitSyncScheduler(
        IGitSyncRunner runner,
        int intervalSeconds,
        Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TextWriter? errors = null,
        IGitSessionSync? session = null,
        IGitReview? review = null)
    {
        Session = session;
        Review = review;
        _runner = runner;
        _intervalSeconds = intervalSeconds;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((t, c) => Task.Delay(t, c));
        _errors = errors;
    }

    /// <inheritdoc />
    public IGitSessionSync? Session { get; }

    /// <inheritdoc />
    public IGitReview? Review { get; }

    public Task Completion
    {
        get
        {
            var loop = Volatile.Read(ref _run)?.Completion ?? Task.CompletedTask;
            var idle = _runner.Idle;
            return idle.IsCompleted ? loop : Task.WhenAll(loop, idle);
        }
    }

    /// <inheritdoc />
    public void Cancel()
    {
        try
        {
            _runner.Cancel();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // the runner's Cancel never throws; belt and braces
        }
    }

    // resolved at each write
    private TextWriter Errors => _errors ?? Console.Error;

    public GitSyncSchedulerRun? Start()
    {
        try
        {
            if (_intervalSeconds <= 0)
                return null;
            if (Interlocked.Exchange(ref _started, 1) == 1)
                return null;
            if (Volatile.Read(ref _disposed) == 1)
                return null;

            var interval = TimeSpan.FromSeconds(_intervalSeconds);
            var cts = new CancellationTokenSource();
            Task task;
            try
            {
                var token = cts.Token;
                task = Task.Run(() => LoopAsync(interval, token));
            }
            catch
            {
                cts.Dispose();
                throw;
            }
            var run = new GitSyncSchedulerRun(task, cts, _delay);
            Interlocked.Exchange(ref _run, run);
            // a Dispose that ran between the check above and the write must still end the loop
            if (Volatile.Read(ref _disposed) == 1)
                run.Cancel();
            return run;
        }
        catch (Exception ex)
        {
            try
            {
                Errors.WriteLine("[total-recall] git sync timer not started: " + ex.GetType().Name + ": " + ex.Message);
            }
            catch
            {
                // nowhere left to report it
            }
            return null;
        }
    }

    private async Task LoopAsync(TimeSpan interval, CancellationToken token)
    {
        var wait = interval;
        while (true)
        {
            // outside the tick's try: a delay that fails otherwise faults the loop instead of spinning it
            try
            {
                await _delay(wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (token.IsCancellationRequested)
                return;

            wait = interval;
            var stop = false;
            try
            {
                var result = await _runner.TryRunAsync(GitSyncRunKind.Timer, token).ConfigureAwait(false);
                if (result is null)
                    continue; // a run holds the gate: this tick is skipped

                var ending = result.Ending;
                stop = SyncRunner.stopsRunner(ending);
                if (!ending.IsDone && !ending.IsCancelled)
                {
                    var line = "[total-recall] git sync: " + SyncRunner.stateName(ending) + ": " + SyncRunner.lineOf(ending)?.Value;
                    Errors.WriteLine(stop ? line + StoppedSuffix : line);
                }
                if (stop)
                    return;

                if (result.RetryNotBefore is { } retry)
                {
                    var untilRetry = retry - _now();
                    if (untilRetry > wait)
                        wait = untilRetry;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    ExceptionLogger.LogChain(Errors, "[total-recall] git sync timer tick", ex);
                }
                catch
                {
                    // nowhere left to report it
                }
                if (stop)
                    return;
            }
        }
    }

    /// <summary>
    /// Cancels the started loop (even when its run handle was not disposed) and disposes the runner and the session, once.
    /// Never throws.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        try
        {
            Volatile.Read(ref _run)?.Cancel();
        }
        catch
        {
            // Cancel never throws; belt and braces
        }
        try
        {
            _runner.Dispose();
        }
        catch
        {
            // the runner's Dispose never throws; belt and braces
        }
        try
        {
            (Session as IDisposable)?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // shutdown is best effort
        }
    }
}

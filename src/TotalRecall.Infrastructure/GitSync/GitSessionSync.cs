using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>What <see cref="GitSessionSync"/> reads and writes on the request connection.</summary>
internal interface ISessionSyncReader
{
    /// <summary>The stored last-error line as it is, or null.</summary>
    string? LastErrorLine();

    SessionSyncReport Read();

    SyncReport.Block ReadBlock();

    void ClearArrivals(string readValue);
}

/// <summary>
/// Git sync at session start and end (#184): follows a run of the long-lived runner, applies the wait budget
/// (<see cref="SyncBudget"/>) and holds a handed-over pull until the response is built. A run is never cancelled here.
/// It disposes the reader, if that is disposable, and nothing else.
/// </summary>
internal sealed class GitSessionSync(
    IGitSessionRunner runner,
    Core.Config.GitSyncConfig settings,
    ISessionSyncReader reader,
    Func<DateTimeOffset> clock,
    Func<TimeSpan, CancellationToken, Task> delay,
    TextWriter? errors = null) : IGitSessionSync, IDisposable
{
    private readonly IGitSessionRunner _runner = runner;

    internal const string SettingsChangedText = "the sync settings changed";
    private const string Continuing = "continuing";

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan MessageInterval = TimeSpan.FromSeconds(2);

    private TextWriter Errors => errors ?? Console.Error;

    public async Task<ISessionSyncStart> StartAsync(CancellationToken ct, Action<string>? progress = null)
    {
        var errorLine = LastErrorLine();
        var priorError = Shown(errorLine);
        if (settings.SessionStart.IsOff)
            return new Start(this, new SessionSyncOutcome("off", null, 0, null, null, priorError), false, null);

        var waitStart = clock();
        var lastMessage = waitStart;
        try
        {
            var run = _runner.StartOrJoin(GitSyncRunMode.PullOnly, out var joined);
            SessionSyncOutcome? early = null;
            var background = settings.SessionStart.IsBackground || NetworkFailedRecently(errorLine);
            while (true)
            {
                if (run.IsCompleted)
                {
                    var result = await run.ConfigureAwait(false);
                    if (joined && PulledNothing(result))
                    {
                        run = _runner.StartOrJoin(GitSyncRunMode.PullOnly, out joined);
                        continue;
                    }

                    return new Start(this, Ended(result, waitStart, priorError), PastSoft(waitStart), run);
                }

                if (background || HandOverDue(waitStart))
                    break;
                var snapshot = _runner.Progress();
                var left = SecondsLeft(snapshot);
                early = CannotFinish(snapshot, left, waitStart, priorError);
                if (early is not null)
                    break;
                if (progress is not null && clock() - lastMessage >= MessageInterval)
                {
                    lastMessage = clock();
                    Send(progress, snapshot, left);
                }

                await PollAsync(run, ct).ConfigureAwait(false);
            }

            var outcome = early ?? StillRunning(_runner.Progress(), waitStart, priorError);
            var pastSoft = PastSoft(waitStart);
            // a joined run may yet end paused; the pull that then follows it is the one the follow-up waits for
            if (joined)
                run = PullIfPausedAsync(run);
            // last, so nothing that can fail leaves the run held without a start to release it
            Hold(ct, out var release);
            return new Start(this, outcome, pastSoft, run, release);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            return new Start(this, Threw(ex, "git sync at session start", waitStart, priorError), PastSoft(waitStart), null);
        }
    }

    public async Task<SessionSyncOutcome> EndAsync(bool waitAllowed, CancellationToken ct)
    {
        var errorLine = LastErrorLine();
        var priorError = Shown(errorLine);
        if (!settings.SessionEnd)
            return new SessionSyncOutcome("off", null, 0, null, null, priorError);

        var waitStart = clock();
        try
        {
            var run = _runner.StartOrJoin(GitSyncRunMode.Full, out var joined);
            // a joined run may have started before the session's last change: a cycle of its own follows it
            var own = joined ? _runner.RunAfter(run, onlyIfDone: false) : Widen(run);
            if (!waitAllowed || NetworkFailedRecently(errorLine))
                return StillRunning(_runner.Progress(), waitStart, priorError);

            var limit = TimeSpan.FromSeconds(settings.SessionEndSeconds);
            while (!own.IsCompleted)
            {
                if (clock() - waitStart >= limit)
                    return StillRunning(_runner.Progress(), waitStart, priorError);
                await PollAsync(own, ct).ConfigureAwait(false);
            }

            var result = await own.ConfigureAwait(false);
            // null: the runner was retired before the cycle started
            return result is null
                ? new SessionSyncOutcome("skipped", SettingsChangedText, Since(waitStart), null, null, priorError)
                : Ended(result, waitStart, priorError);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            return Threw(ex, "git sync at session end", waitStart, priorError);
        }
    }

    public SessionSyncReport ReadReport() => reader.Read();

    public SyncReport.Block ReadBlock() => reader.ReadBlock();

    public void ClearArrivals(string? readValue)
    {
        if (readValue is not null)
            reader.ClearArrivals(readValue);
    }

    public void Dispose() => (reader as IDisposable)?.Dispose();

    // a timer run inside the network pause pulled nothing
    private static bool PulledNothing(GitSyncRunResult result) =>
        result is { Cycle: null, Stop: null, Ending.IsSkipped: true };

    // for a joined run handed over before it ended: nobody waits for it, and it never faults
    private async Task<GitSyncRunResult> PullIfPausedAsync(Task<GitSyncRunResult> run)
    {
        var result = await run.ConfigureAwait(false);
        try
        {
            var joined = true;
            while (joined && PulledNothing(result))
                result = await _runner.StartOrJoin(GitSyncRunMode.PullOnly, out joined).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("git sync after a paused run", ex);
        }

        return result;
    }

    private static async Task<GitSyncRunResult?> Widen(Task<GitSyncRunResult> run) => await run.ConfigureAwait(false);

    // ---- waiting ----

    private bool HandOverDue(DateTimeOffset waitStart)
    {
        var now = clock();
        var progress = _runner.Progress();
        // the preflight reports no progress, and an idle snapshot is of an earlier run
        var since = progress.LastProgressAt > waitStart ? progress.LastProgressAt : waitStart;
        return SyncBudget.shouldHandOver(
            now - waitStart, now - since, progress.Phase == SyncPhase.Lock,
            settings.SessionStartStallSeconds, settings.SessionStartMaxSeconds);
    }

    // the time left in the counted step that is running; null: no projection
    private double? SecondsLeft(SyncProgressSnapshot progress) =>
        progress is { Step: not SyncEta.SyncStep.Uncounted, FirstAt: { } first }
            ? SyncEta.secondsLeft(progress.Done, progress.Total, progress.FirstDone, clock() - first)
            : null;

    // past the soft limit, a step that alone ends after the ceiling is not waited for
    private SessionSyncOutcome? CannotFinish(
        SyncProgressSnapshot progress, double? left, DateTimeOffset waitStart, string? priorError)
    {
        if (left is not { } seconds || !SyncEta.cannotFinish(
                clock() - waitStart, seconds, settings.SessionStartSoftSeconds, settings.SessionStartMaxSeconds))
            return null;

        return StillRunning(progress, waitStart, priorError) with
        {
            Reason = progress.Step == SyncEta.SyncStep.Download ? "slow connection" : "many changes",
            EtaSeconds = (long)Math.Ceiling(seconds),
        };
    }

    private static void Send(Action<string> send, SyncProgressSnapshot progress, double? left)
    {
        var activity = progress.Phase switch
        {
            SyncPhase.Lock => SyncEta.SyncActivity.Waiting,
            SyncPhase.Check => SyncEta.SyncActivity.Checking,
            SyncPhase.Fetch => SyncEta.SyncActivity.Fetching,
            SyncPhase.Apply => SyncEta.SyncActivity.Applying,
            SyncPhase.Send => SyncEta.SyncActivity.Sending,
            _ => SyncEta.SyncActivity.Starting,
        };
        try
        {
            send(SyncEta.message(
                activity, progress.Step, progress.Done, progress.Total, progress.BytesReceived, left));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A progress message is best effort: it never fails the call or the sync.
        }
    }

    private async Task PollAsync(Task run, CancellationToken ct)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(run, delay(Step, step.Token)).ConfigureAwait(false);
        step.Cancel();
        ct.ThrowIfCancellationRequested();
    }

    // every entry the run applies waits for the one hold task: released, timed out, or the request cancelled
    private void Hold(CancellationToken ct, out TaskCompletionSource release)
    {
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = HoldAsync(release.Task, ct);
        _runner.Hold(runToken => hold.WaitAsync(runToken));
    }

    private async Task HoldAsync(Task released, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(released, delay(HoldLimit, limit.Token)).ConfigureAwait(false);
        limit.Cancel();
    }

    // ---- outcomes ----

    private double Since(DateTimeOffset waitStart) => (clock() - waitStart).TotalSeconds;

    private bool PastSoft(DateTimeOffset waitStart) =>
        SyncBudget.waitedPastSoft(clock() - waitStart, settings.SessionStartSoftSeconds);

    private bool NetworkFailedRecently(string? errorLine) =>
        FSharpOption<DateTimeOffset>.get_IsSome(SyncRunner.networkRetryAt(
            clock(), errorLine is null ? FSharpOption<string>.None : FSharpOption<string>.Some(errorLine)));

    private SessionSyncOutcome StillRunning(
        SyncProgressSnapshot progress, DateTimeOffset waitStart, string? priorError)
    {
        // only entries being applied are left to apply; a total of 0 is not counted yet, not nothing left
        long? remaining = progress.Step == SyncEta.SyncStep.ApplyEntries && progress.Total > 0
            ? Math.Max(0, progress.Total - progress.Done)
            : null;
        return new SessionSyncOutcome(Continuing, null, Since(waitStart), null, remaining, priorError);
    }

    private SessionSyncOutcome Ended(GitSyncRunResult result, DateTimeOffset waitStart, string? priorError)
    {
        var ending = result.Ending;
        if (ending.IsCancelled)
            return new SessionSyncOutcome("skipped", SettingsChangedText, Since(waitStart), null, null, priorError);

        var line = SyncRunner.lineOf(ending);
        int? applied = null;
        if (result.Cycle is CycleOutcome.Done done)
        {
            var apply = done.Summary.Apply;
            applied = apply is null ? 0 : apply.Inserted + apply.Updated + apply.Deleted.Count;
        }

        return new SessionSyncOutcome(
            SyncRunner.stateName(ending),
            FSharpOption<string>.get_IsSome(line) ? Shown(line.Value) : null,
            Since(waitStart), applied, null, priorError);
    }

    // ---- failures ----

    private static bool IsFailure(Exception ex, CancellationToken ct) =>
        ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    private SessionSyncOutcome Threw(Exception ex, string label, DateTimeOffset waitStart, string? priorError)
    {
        Log(label, ex);
        return new SessionSyncOutcome("failed", Shown(ex.Message), Since(waitStart), null, null, priorError);
    }

    private void Log(string label, Exception ex) => ExceptionLogger.LogChain(Errors, "[total-recall] " + label, ex);

    private string? LastErrorLine()
    {
        try
        {
            return reader.LastErrorLine();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("git sync: reading the last error", ex);
            return null;
        }
    }

    private static string? Shown(string? text)
    {
        var shown = GitSyncStatusReader.Sanitise(text!);
        return shown.Length == 0 ? null : shown;
    }

    private sealed class Start(
        GitSessionSync owner,
        SessionSyncOutcome outcome,
        bool waitedPastSoft,
        Task<GitSyncRunResult>? run,
        TaskCompletionSource? release = null) : ISessionSyncStart
    {
        private int _disposed;

        public SessionSyncOutcome Outcome => outcome;

        public bool WaitedPastSoft => waitedPastSoft;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                if (release is not null)
                {
                    release.TrySetResult();
                    owner._runner.Hold(null);
                }

                // not awaited: the task never faults, and the runner's Idle covers it
                if (run is not null)
                    _ = owner._runner.RunAfter(run, onlyIfDone: true, removeDuplicates: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                owner.Log("git sync after session start", ex);
            }
        }
    }
}

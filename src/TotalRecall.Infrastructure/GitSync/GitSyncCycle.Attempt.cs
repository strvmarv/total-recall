using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;

namespace TotalRecall.Infrastructure.GitSync;

public sealed partial class GitSyncCycle
{
    /// <summary>What one run knows as it goes; the step name is what an unexpected exception is reported under.</summary>
    private sealed class RunState(CycleRunOptions options)
    {
        public readonly CycleRunOptions Options = options;
        public string Step = "identity";
        public int Attempts;
        public ScanSummary Scan = ScanSummary.Empty;
        public FetchResult? Fetch;
        public ApplySummary? Apply;
        public PushOutcome? Push;
        public string? PushSkipped;
        public bool Cloned;
        public string? SidelinedClone;

        /// <summary>Whether a push of this cycle succeeded, the removal of a duplicate's record included.</summary>
        public bool Published;

        /// <summary>Whether a push of this cycle removed the record of a duplicate memory.</summary>
        public bool RemovalPushed;

        // What earlier attempts pushed, applied and merged (#424): a retry must not lose it.
        private PushSummary? _pushedBefore;
        private ApplySummary? _applyBefore;

        /// <summary>Keeps what the attempt that just ran did and clears its results for the next one.</summary>
        public void StartAttempt()
        {
            _applyBefore = AllApplied();
            if (Push is PushOutcome.Pushed pushed)
                _pushedBefore = Add(_pushedBefore, pushed.Summary);
            Fetch = null;
            Apply = null;
            Push = null;
            PushSkipped = null;
        }

        public CycleSummary ToSummary()
        {
            var push = _pushedBefore is null
                ? Push
                : new PushOutcome.Pushed(Push switch
                {
                    PushOutcome.Pushed p => Add(_pushedBefore, p.Summary),
                    PushOutcome.NothingToPush n => Add(_pushedBefore, n.Summary),
                    _ => _pushedBefore,
                });
            return new(Attempts, Scan, Fetch, AllApplied(), push, PushSkipped, Cloned, SidelinedClone, RemovalPushed);
        }

        /// <summary>What the earlier attempts and this one applied, as one (<see cref="Combine"/>).</summary>
        private ApplySummary? AllApplied() =>
            Apply is not { } last ? _applyBefore
            : _applyBefore is { } before ? Combine(before, last)
            : last;

        /// <summary>
        /// The records written and removed of both pushes, with the later commit; what is blocked, deferred, skipped or
        /// unchanged is the later push's.
        /// </summary>
        private static PushSummary Add(PushSummary? earlier, PushSummary later) =>
            earlier is null
                ? later
                : later with
                {
                    Commit = later.Commit ?? earlier.Commit,
                    New = earlier.New + later.New,
                    Changed = earlier.Changed + later.Changed,
                    Written = [.. earlier.Written.Union(later.Written, StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                    Removed = [.. earlier.Removed.Union(later.Removed, StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                };
    }

    private static CycleOutcome Cancelled() => new CycleOutcome.Cancelled();

    /// <summary>Starts a step: names it, tells <see cref="OnStep"/> and checks the token (decision 11: checked before each step).</summary>
    private void Enter(RunState state, SyncCycle.Step step, CancellationToken ct)
    {
        state.Step = SyncCycle.stepName(step);
        OnStep?.Invoke(state.Step);
        ct.ThrowIfCancellationRequested();
    }

    private static CycleOutcome.Failed Fail(string step, string kind, string message) =>
        new(step, kind, message, SyncPush.Published.No);

    private static CycleOutcome.Failed Fail(string step, string kind, string message, SyncPush.Published published) =>
        new(step, kind, message, published);

    /// <summary>Everything under the lock: decisions 3 and 4, the identity check, the stale lock files, then the attempts.</summary>
    private async Task<CycleOutcome> RunLockedAsync(CycleRunOptions run, CancellationToken ct)
    {
        var state = new RunState(run);
        try
        {
            Enter(state, SyncCycle.Step.Identity, ct);
            var identity = await _fetcher.CheckIdentityAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return Cancelled();
            switch (identity)
            {
                case IdentityCheck.NotJoined:
                    return new CycleOutcome.NotJoined();
                case IdentityCheck.Refused refused:
                    return new CycleOutcome.Refused(refused.Text, state.Step);
            }

            Enter(state, SyncCycle.Step.Locks, ct);
            try
            {
                _client.RemoveStaleLocks();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                // best effort (decision 2): a lock file that cannot be removed fails the step that needs the clone, not this one
            }

            while (true)
            {
                if (ct.IsCancellationRequested)
                    return AfterPublication(state, Cancelled());
                if (await AttemptAsync(state, ct).ConfigureAwait(false) is { } outcome)
                    return AfterPublication(state, outcome);
                // null: a damaged clone was replaced, or a push lost the race; run again from the scan
            }
        }
        catch (OperationCanceledException)
        {
            return AfterPublication(state, Cancelled());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] sync cycle", ex);
            var published = state.Step == SyncCycle.stepName(SyncCycle.Step.Push) ? SyncPush.Published.Unknown : SyncPush.Published.No;
            return AfterPublication(state, Fail(state.Step, "Unexpected", ex.Message, published));
        }
    }

    /// <summary>
    /// Decision 11 for everything that follows a successful push (a retry, the removal of a duplicate's record, the apply
    /// after it): a cancellation ends the cycle as done, and a failure says that something was published.
    /// </summary>
    private static CycleOutcome AfterPublication(RunState state, CycleOutcome outcome) =>
        !state.Published
            ? outcome
            : outcome switch
            {
                CycleOutcome.Cancelled => new CycleOutcome.Done(state.ToSummary()),
                CycleOutcome.Failed failed => failed with { Published = SyncPush.Published.Yes },
                _ => outcome,
            };

    /// <summary>
    /// One attempt, from the scan to the push (decision 4). Returns the outcome that ends the cycle, or null to run
    /// another attempt from the scan (a clone was recovered). Every part's result is read only after the token was
    /// checked (decision 5).
    /// </summary>
    private async Task<CycleOutcome?> AttemptAsync(RunState state, CancellationToken ct)
    {
        state.StartAttempt();
        _progress?.Enter(SyncPhase.Check, "checking"); // again after a recovered clone or a lost push
        Enter(state, SyncCycle.Step.Scan, ct);
        var scan = new GitSyncScanner(_store.Connection, _nowMs).Scan();
        if (ct.IsCancellationRequested)
            return Cancelled();
        switch (scan)
        {
            case ScanOutcome.NotJoined:
                return new CycleOutcome.NotJoined();
            case ScanOutcome.Failed failed:
                return Fail(state.Step, "Store", failed.Reason);
            case ScanOutcome.Done done:
                state.Scan = done.Summary;
                break;
        }

        if (await EnsureCloneAsync(state, ct).ConfigureAwait(false) is { } cloneStop)
            return cloneStop;
        if (ct.IsCancellationRequested)
            return Cancelled();

        // the fetch
        Enter(state, SyncCycle.Step.Fetch, ct);
        _progress?.Enter(SyncPhase.Fetch, "fetching");
        var fetched = await _fetcher.FetchAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Cancelled();
        FetchResult pulled;
        switch (fetched)
        {
            case FetchOutcome.Fetched f:
                pulled = f.Result;
                break;
            case FetchOutcome.NothingNew n:
                pulled = n.Result;
                break;
            case FetchOutcome.Refused refused:
                return new CycleOutcome.Refused(refused.Reason, state.Step);
            case FetchOutcome.Failed failed:
            {
                var kind = SyncCycle.parseKind(failed.Kind);
                if (kind.IsCancelled)
                    return Cancelled();
                if (await IsDamageAsync(kind, ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                        return Cancelled();
                    Enter(state, SyncCycle.Step.Clone, ct);
                    // null on success: another attempt from the scan; otherwise the outcome that ends the cycle
                    return await ReplaceDamagedCloneAsync(state, ct).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested) // a probe cut short by the token says nothing: decision 11
                    return Cancelled();
                return Fail(state.Step, failed.Kind, failed.Message);
            }
            default:
                return Fail(state.Step, "Unexpected", "the fetch returned no outcome");
        }
        state.Fetch = pulled;

        // the apply, after both a fetch and a "nothing new" (it retries deferred and failed entries)
        Enter(state, SyncCycle.Step.Apply, ct);
        _progress?.Enter(SyncPhase.Apply, "applying entries");
        var applied = await NewApplier(state).ApplyAsync(pulled, state.Scan, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Cancelled();
        if (applied is ApplyOutcome.Failed applyFailed)
            return Fail(state.Step, "Apply", applyFailed.Reason);
        state.Apply = ((ApplyOutcome.Done)applied).Summary;

        // the push gate
        var gate = SyncCycle.pushGate(state.Options.PushAllowed, true, true, state.Apply.Complete);
        if (gate is SyncCycle.PushGate.Skip skip)
        {
            state.PushSkipped = skip.reason;
            return new CycleOutcome.Done(state.ToSummary());
        }

        return await PushAsync(state, ct).ConfigureAwait(false);
    }

    /// <summary>The applier of one apply of this run, with its pacing, its progress and the test seam.</summary>
    private GitSyncApplier NewApplier(RunState state)
    {
        var applier = new GitSyncApplier(_client, _store, _embedder, new ApplyOptions(_settings.HotMaxContentChars, _settings.DeleteGuardPercent), _nowMs);
        applier.Pacing = state.Options.Pacing;
        applier.Progress = _progress;
        ConfigureApplier?.Invoke(applier);
        return applier;
    }
}

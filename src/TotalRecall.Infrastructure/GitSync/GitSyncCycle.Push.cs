using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

public sealed partial class GitSyncCycle
{
    /// <summary>Test seam: called with the pusher the cycle builds for its push, before it runs.</summary>
    internal Action<GitSyncPusher>? ConfigurePusher { get; set; }

    /// <summary>
    /// The push step (decision 6), followed after a successful or an empty push by the removal of duplicate memories'
    /// records (<see cref="RemoveDuplicatesAsync"/>). Returns the outcome that ends the cycle, or null to run another attempt from the scan
    /// (another machine won the race for the branch, or the push found the clone damaged and it was replaced).
    /// </summary>
    private async Task<CycleOutcome?> PushAsync(RunState state, CancellationToken ct)
    {
        Enter(state, SyncCycle.Step.Push, ct);
        state.Attempts++;
        var pusher = new GitSyncPusher(_client, _store, _settings.Branch, _settings.MachineLabel);
        pusher.Sending = () => _progress?.Enter(SyncPhase.Send, "sending changes");
        ConfigurePusher?.Invoke(pusher);
        var result = await pusher.PushAsync(state.Apply!, state.Scan, ct).ConfigureAwait(false);
        state.Push = result;

        // Once the push command has succeeded the push has finalized whatever the token says: that is a Done, and a
        // failure after it (published Yes) is reported as the failure it is, never as a cancel (decision 11).
        if (result is PushOutcome.Pushed)
        {
            state.Published = true;
            return await RemoveDuplicatesAsync(state, pusher, ct).ConfigureAwait(false);
        }
        if (ct.IsCancellationRequested && result is not PushOutcome.Failed { Published.IsYes: true })
            return Cancelled();
        if (result is PushOutcome.NothingToPush)
            return await RemoveDuplicatesAsync(state, pusher, ct).ConfigureAwait(false);

        var step = SyncCycle.stepName(SyncCycle.Step.Push);
        switch (result)
        {
            case PushOutcome.NotReady notReady:
                return Fail(step, "NotReady", notReady.Reason);

            case PushOutcome.NonFastForward:
                return SyncCycle.nextAfterPush(state.Attempts, SyncCycle.PushKind.NonFastForward).IsRetry
                    ? null
                    : Fail(
                        step,
                        "NonFastForward",
                        $"another machine pushed first on every one of {SyncCycle.maxAttempts} tries; every change is still pending and the next cycle tries again");

            case PushOutcome.Failed failed:
            {
                var kind = SyncCycle.parseKind(failed.Kind);
                if (kind.IsCancelled && !failed.Published.IsYes)
                    return Cancelled();
                // the push's own reset, clean or HEAD check failed: damage when a local probe says so (the kind maps to Other)
                if (failed.Kind == "Clone" && await IsDamageAsync(SyncGit.FailureKind.Other, ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                        return Cancelled();
                    state.Attempts--; // no push command was made: a recovery is not an attempt
                    Enter(state, SyncCycle.Step.Clone, ct);
                    return await ReplaceDamagedCloneAsync(state, ct).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested && !failed.Published.IsYes) // a probe cut short by the token says nothing: decision 11
                    return Cancelled();
                return Fail(step, failed.Kind, failed.Message, failed.Published);
            }

            default:
                return Fail(step, "Unexpected", "the push returned no outcome", SyncPush.Published.Unknown);
        }
    }

    /// <summary>
    /// The legacy alias pass (#424), after an ordinary push that succeeded or had nothing to send: the records of the
    /// removable duplicates are removed in a push of their own and the new head is applied, which merges the two memories
    /// here. Returns the outcome that ends the cycle, or null to run another attempt from the scan (the removal lost the
    /// race for the branch). A cancellation and a failure after a push are corrected by <see cref="AfterPublication"/>.
    /// </summary>
    private async Task<CycleOutcome?> RemoveDuplicatesAsync(RunState state, GitSyncPusher pusher, CancellationToken ct)
    {
        CycleOutcome Finished() => new CycleOutcome.Done(state.ToSummary());

        var apply = state.Apply!;
        if (!state.Options.PushAllowed || !state.Options.RemoveDuplicates || !apply.Complete || !apply.Proven)
            return Finished();
        if (_store.GetMeta(SyncIdentity.MetaKeys.LastSha) is not { } previous)
            return Finished();

        var removal = await pusher.RemoveAliasedAsync(previous, ct).ConfigureAwait(false);
        var step = SyncCycle.stepName(SyncCycle.Step.Push);
        switch (removal)
        {
            case null:
                return Finished();
            case PushOutcome.NonFastForward:
                // the ordinary push already succeeded, so running out of tries is not a failure
                return SyncCycle.nextAfterPush(state.Attempts, SyncCycle.PushKind.NonFastForward).IsRetry ? null : Finished();
            case PushOutcome.Failed failed:
                if (SyncCycle.parseKind(failed.Kind).IsCancelled && !failed.Published.IsYes)
                    return Cancelled();
                return Fail(step, failed.Kind, failed.Message, failed.Published);
            case PushOutcome.Pushed:
                state.Published = true;
                state.RemovalPushed = true;
                break;
            default:
                return Fail(step, "Unexpected", "the removal returned no outcome", SyncPush.Published.Unknown);
        }

        // The removal is not part of the push summary; the apply of its commit merges the memories.
        Enter(state, SyncCycle.Step.Apply, ct);
        _progress?.Enter(SyncPhase.Apply, "applying entries");
        if (_store.GetMeta(SyncIdentity.MetaKeys.LastSha) is not { } commit)
            return Fail(state.Step, "Store", "the last synced commit is not recorded");
        var head = new FetchResult(commit, previous, Proven: true, NothingNew: false);
        var applied = await NewApplier(state).ApplyAsync(head, state.Scan, ct).ConfigureAwait(false);
        if (applied is ApplyOutcome.Done done)
        {
            state.Apply = Combine(apply, done.Summary);
            return Finished();
        }
        if (ct.IsCancellationRequested)
            return Cancelled();
        return Fail(state.Step, "Apply", ((ApplyOutcome.Failed)applied).Reason);
    }

    /// <summary>
    /// Two applies of one run as one: the counts added and the lists merged by id, the later entry winning. What
    /// failed, was deferred or was not attempted is the later apply's alone, as it tries those again.
    /// </summary>
    internal static ApplySummary Combine(ApplySummary first, ApplySummary second)
    {
        return second with
        {
            Inserted = first.Inserted + second.Inserted,
            Updated = first.Updated + second.Updated,
            RowsDropped = first.RowsDropped + second.RowsDropped,
            Unchanged = first.Unchanged + second.Unchanged,
            Merged = first.Merged + second.Merged,
            Complete = first.Complete && second.Complete,
            Proven = first.Proven && second.Proven,
            Rejected = ById(first.Rejected, second.Rejected, r => r.Key),
            Skipped = ById(first.Skipped, second.Skipped, s => s.Id),
            ColderTier = ById(first.ColderTier, second.ColderTier, i => i),
            Deleted = ById(first.Deleted, second.Deleted, i => i),
            Held = ById([.. first.Held.Where(h => !second.ClosedHeld.Contains(h.Id))], second.Held, h => h.Id),
            GuardTripped = ById(first.GuardTripped, second.GuardTripped, g => g.Direction),
            PushDeletions = ById(first.PushDeletions, second.PushDeletions, i => i),
            ClosedHeld = ById(first.ClosedHeld, second.ClosedHeld, i => i),
            Notes = ById(first.Notes, second.Notes, n => n.Id),
            RepushMarked = ById(first.RepushMarked, second.RepushMarked, r => r.Id),
        };

        static IReadOnlyList<T> ById<T>(IReadOnlyList<T> earlier, IReadOnlyList<T> later, Func<T, string> id)
        {
            var replaced = later.Select(id).ToHashSet(StringComparer.Ordinal);
            return earlier.Where(e => !replaced.Contains(id(e))).Concat(later).OrderBy(id, StringComparer.Ordinal).ToList();
        }
    }
}


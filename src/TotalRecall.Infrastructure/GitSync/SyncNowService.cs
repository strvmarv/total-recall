using Microsoft.FSharp.Core;
using TotalRecall.Core;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// <c>sync now</c> (milestone 1b-iii part 6, spec D1; git sync milestone 2 part 1, D7): one sync run through the git sync
/// runner, reduced to <see cref="SyncReport.NowFacts"/>, which Core renders and maps to the exit code (D2, D3). The runner
/// refuses before it creates anything when this machine cannot sync, holds the sync lock only for its preflight and
/// disposes the connection and the embedder; after the run, on the run's connection, the <c>sync</c> block is read. A
/// preflight stop becomes the stop it names, a cycle outcome is mapped with its counts and that block. An instance is
/// single-use: call <see cref="RunAsync"/> once.
/// </summary>
public sealed class SyncNowService(ReviewEnvironment env, string? machineLabel = null)
{
    internal const string CancelText = GitSyncRunner.CancelText;

    /// <summary>Test seam: the reader of the <c>sync</c> block after the cycle.</summary>
    internal Func<MsSqliteConnection, SyncStatusSource, SyncReport.Block> ReadStatus { get; set; } = GitSyncStatusReader.Read;

    public async Task<SetupResult> RunAsync(CancellationToken ct = default)
    {
        SyncReport.Block? block = null;
        GitSyncRunResult result;
        using (var runner = new GitSyncRunner(
                   env, new GitSyncRunnerOptions(GitSyncRunnerLifetime.OneShot, TimeSpan.FromSeconds(3), "sync now", machineLabel)))
        {
            result = await runner
                .RunAsync(GitSyncRunKind.Manual, ct, (c, s) => block = ReadBlock(c, s, s.Remote!, s.Branch!))
                .ConfigureAwait(false);
        }

        // The mapping below cannot throw. A run that returns a cycle outcome always ran the status hook, and ReadBlock
        // never throws except on OutOfMemoryException, so `block!` is set whenever Cycle is; a run result always carries
        // exactly one of Stop and Cycle, so the last arm is unreachable.
        var facts = result switch
        {
            { Cycle: { } cycle } => Facts(cycle, block!),
            { Stop: { IsNotJoined: true } } => NotJoined(result.StopText!),
            { Stop: { } refusal } => Stop(refusal, result.StopText!),
            _ => throw new InvalidOperationException("a sync run ended with neither a stop nor a cycle"),
        };

        var refusalOption = SyncReport.nowRefusal(facts);
        var some = FSharpOption<Tuple<SyncSetup.Refusal, string>>.get_IsSome(refusalOption);
        var setup = env.Setup;
        return new SetupResult(
            SyncReport.nowExitCode(facts),
            some ? refusalOption.Value.Item1 : null,
            some ? refusalOption.Value.Item2 : null,
            [.. SyncReport.renderNow(facts)],
            [.. SyncReport.nowNotes(facts)])
        {
            Facts = new NowSyncFacts(facts),
            Next = SyncNext.For(SyncReport.nowStatus(facts), setup, FSharpOption<SyncReport.Block>.get_IsSome(facts.Block) ? facts.Block.Value : null),
        };
    }

    private SyncReport.Block ReadBlock(MsSqliteConnection connection, SyncStatusSource source, string remote, string branch)
    {
        try
        {
            return ReadStatus(connection, source);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return SyncReport.unreadable(
                FSharpOption<string>.Some(SyncSetup.displayRemote(remote)),
                FSharpOption<string>.Some(branch),
                GitSyncStatusReader.Sanitise(ex.Message));
        }
    }

    // ---- the ending ----

    private static SyncReport.NowFacts Facts(CycleOutcome outcome, SyncReport.Block block)
    {
        var read = FSharpOption<SyncReport.Block>.Some(block);
        var none = FSharpOption<SyncReport.NowSummary>.None;
        return outcome switch
        {
            CycleOutcome.Done done => new SyncReport.NowFacts(
                SyncReport.NowEnding.Finished, FSharpOption<SyncReport.NowSummary>.Some(Summary(done.Summary)), false, read),
            CycleOutcome.NotJoined => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewNotJoinedEnd(SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined)), none, false, read),
            CycleOutcome.Refused refused => new SyncReport.NowFacts(
                SyncReport.refusedEnding(GitSyncStatusReader.Sanitise(refused.Reason), refused.Step), none, false, read),
            CycleOutcome.Busy => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewStopped(SyncSetup.Refusal.Busy, GitSyncRunner.BusyText), none, false, read),
            CycleOutcome.Failed failed => new SyncReport.NowFacts(
                SyncReport.failedEnding(
                    failed.Step, failed.Kind, GitSyncStatusReader.Sanitise($"{failed.Step} {failed.Kind}: {failed.Message}")),
                none,
                failed.Published.IsYes || failed.Published.IsUnknown,
                read),
            CycleOutcome.Cancelled => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewStopped(SyncSetup.Refusal.Cancelled, CancelText), none, false, read),
            _ => throw new InvalidOperationException("unknown cycle outcome " + outcome.GetType().Name),
        };
    }

    /// <summary>The counts <c>sync now</c> prints (D3): no memory text, tag, project, scope or id.</summary>
    internal static SyncReport.NowSummary Summary(CycleSummary s)
    {
        var apply = s.Apply;
        var (pushReport, pushSummary) = s.Push switch
        {
            PushOutcome.Pushed pushed => (SyncReport.PushReport.NewPushedCommit(pushed.Summary.Commit ?? ""), pushed.Summary),
            PushOutcome.NothingToPush nothing => (SyncReport.PushReport.NothingPushed, nothing.Summary),
            _ => (SyncReport.PushReport.PushNotRun, null),
        };
        var pushedAnything = s.Push is PushOutcome.Pushed;
        return new SyncReport.NowSummary(
            cloned: s.Cloned,
            sidelinedClone: s.SidelinedClone is null ? FSharpOption<string>.None : FSharpOption<string>.Some(s.SidelinedClone),
            localNew: s.Scan.New,
            localContent: s.Scan.Content,
            localTags: s.Scan.Tags,
            localSticky: s.Scan.Sticky,
            localTier: s.Scan.Tier,
            localDeleted: s.Scan.LocalDeletions.Count,
            newlyBlocked: s.Scan.Blocked.Count,
            nothingNew: s.Fetch?.NothingNew ?? false,
            pulledNew: apply?.Inserted ?? 0,
            pulledUpdated: apply?.Updated ?? 0,
            pulledDeleted: apply?.Deleted.Count ?? 0,
            pulledColder: apply?.ColderTier.Count ?? 0,
            merged: apply?.Merged ?? 0,
            held: apply?.Held.Count ?? 0,
            guardTripped: (apply?.GuardTripped.Count ?? 0) > 0,
            proven: apply?.Proven ?? true,
            applyFailed: apply?.Failed.Count ?? 0,
            rejected: apply?.Rejected.Count ?? 0,
            pullDeferred: apply?.Deferred.Count ?? 0,
            push: pushReport,
            pushedNew: pushedAnything ? pushSummary!.New : 0,
            pushedChanged: pushedAnything ? pushSummary!.Changed : 0,
            pushedRemoved: pushedAnything ? pushSummary!.Removed.Count : 0,
            pushBlocked: pushSummary?.Blocked.Count ?? 0,
            pushDeferred: pushSummary?.Deferred.Count ?? 0,
            attempts: s.Attempts,
            removalPushed: s.RemovalPushed,
            pushSkipped: s.PushSkipped is not null);
    }

    private static SyncReport.NowFacts Stop(SyncSetup.Refusal refusal, string text) =>
        new(SyncReport.NowEnding.NewStopped(refusal, text), FSharpOption<SyncReport.NowSummary>.None, false,
            FSharpOption<SyncReport.Block>.None);

    private static SyncReport.NowFacts NotJoined(string reasonText) =>
        new(SyncReport.NowEnding.NewNotJoinedEnd(reasonText), FSharpOption<SyncReport.NowSummary>.None, false,
            FSharpOption<SyncReport.Block>.None);
}

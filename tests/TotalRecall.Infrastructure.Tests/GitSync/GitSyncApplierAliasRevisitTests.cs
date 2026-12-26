using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using Xunit;
using SyncRecordModule = TotalRecall.Core.SyncRecord;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// #381: a record skipped as the alias of a local memory is looked at again once no local memory holds its import origin,
/// so removing that memory never leaves this machine with neither.
/// </summary>
public sealed class GitSyncApplierAliasRevisitTests
{
    // Ordinal: Kept < Twin < Twin2 < Twin3.
    private const string Kept = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string Twin = "3f9c2a7e-0000-4000-8000-0000000000b2";
    private const string Twin2 = "3f9c2a7e-0000-4000-8000-0000000000c3";

    private const string Twin3 = "3f9c2a7e-0000-4000-8000-0000000000d4";

    private const long Now = 1_800_000_000_000L;

    private static readonly string H = AliasTestSupport.Hash("host file");

    private static (PullRig Rig, GitSyncApplier Applier) NewPull()
    {
        var rig = new PullRig();
        rig.Join();
        rig.PutManifest();
        rig.Commit("manifest");
        rig.Clone();
        return (rig, new GitSyncApplier(rig.Client, rig.Store, new CountingEmbedder(), new ApplyOptions(0), () => Now));
    }

    private static async Task<ApplySummary> Pull(PullRig rig, GitSyncApplier applier)
    {
        var result = await rig.Fetcher().FetchAsync() switch
        {
            FetchOutcome.Fetched f => f.Result,
            FetchOutcome.NothingNew n => n.Result,
            var other => throw new Xunit.Sdk.XunitException("the fetch did not succeed: " + other),
        };
        var scan = Assert.IsType<ScanOutcome.Done>(new GitSyncScanner(rig.Connection, () => Now).Scan()).Summary;
        var summary = Assert.IsType<ApplyOutcome.Done>(await applier.ApplyAsync(result, scan)).Summary;
        Assert.Empty(summary.GuardTripped);
        return summary;
    }

    private static SyncRecordModule.SyncRecord Rec(string id, Tier? tier = null) =>
        ApplyRig.Rec(id, "Use bun.", tier: tier, originHash: H, writtenBy: ApplyRig.OtherMachine);

    private static bool Has(PullRig rig, string id) =>
        new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Any(t => rig.Store.Get(t, ContentType.Memory, id) is not null);

    private static IReadOnlyList<string> Aliases(PullRig rig) => AliasTestSupport.AliasRows(rig.Connection);

    /// <summary>Syncs <paramref name="id"/> and gives it the <c>import_log</c> row its host import left.</summary>
    private static async Task Synced(PullRig rig, GitSyncApplier applier, string id)
    {
        rig.PutRecord(Rec(id));
        rig.Commit("add " + id);
        await Pull(rig, applier);
        Assert.True(Has(rig, id));
        new ImportLog(rig.Connection).LogImport("claude-code", "/home/u/.claude/memory/" + id + ".md", H, id, Tier.Warm, ContentType.Memory);
    }

    private static async Task Skipped(PullRig rig, GitSyncApplier applier, params string[] ids)
    {
        foreach (var id in ids)
            rig.PutRecord(Rec(id));
        rig.Commit("add twins");
        await Pull(rig, applier);
        Assert.All(ids, id => Assert.False(Has(rig, id)));
    }

    private static void Remove(PullRig rig, string id)
    {
        rig.Remove(SyncValidation.recordPath(id));
        rig.Commit("remove " + id);
    }

    private static void Unprove(PullRig rig) => rig.CloneGit("update-ref", "-d", "refs/total-recall/last-synced");

    [GitTheory]
    [InlineData("sticky", false)]
    [InlineData("sticky", true)]
    [InlineData("unproven", false)]
    [InlineData("unproven", true)]
    public async Task AHeldRemovalThatIsAccepted_IsFollowedByTheTwin(string cause, bool together)
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        if (!together)
            await Skipped(rig, applier, Twin);
        if (cause == "sticky")
        {
            rig.Store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, Kept); // a pin lives in the hot tier
            rig.Store.SetSticky(ContentType.Memory, Kept, true);
        }

        if (together)
            rig.PutRecord(Rec(Twin));
        Remove(rig, Kept);
        if (cause == "unproven")
            Unprove(rig);
        var held = await Pull(rig, applier);
        Assert.Equal(cause, Assert.Single(held.Held).Cause);
        await Pull(rig, applier);
        Assert.True(Has(rig, Kept));
        Assert.False(Has(rig, Twin));

        var accepted = await ReviewServices.For(rig.DbPath, () => Now).AcceptAsync(Kept, null);
        Assert.Equal(0, accepted.ExitCode);
        await Pull(rig, applier);

        Assert.False(Has(rig, Kept));
        Assert.True(Has(rig, Twin));
    }

    [GitFact]
    public async Task ARemovalThatFailed_IsFollowedByTheTwin_AfterTheRetry()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        rig.PutRecord(Rec(Twin));
        Remove(rig, Kept);
        applier.BeforeEntryStep = (id, step) =>
        {
            if (id == Kept && step == "row")
                throw new InvalidOperationException("boom");
        };
        Assert.Equal(Kept, Assert.Single((await Pull(rig, applier)).Failed).Id);
        Assert.False(Has(rig, Twin));
        applier.BeforeEntryStep = null;

        await Pull(rig, applier);
        Assert.False(Has(rig, Kept));
        await Pull(rig, applier);

        Assert.True(Has(rig, Twin));
    }

    [GitFact]
    public async Task ARemovalInALaterPull_IsFollowedByExactlyOneOfTheTwins()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        await Skipped(rig, applier, Twin, Twin2);

        Remove(rig, Kept);
        await Pull(rig, applier);
        for (var i = 0; i < 3; i++)
            await Pull(rig, applier);

        Assert.False(Has(rig, Kept));
        Assert.True(Has(rig, Twin));
        Assert.False(Has(rig, Twin2));
    }

    [GitFact]
    public async Task ALocalDeletionThatIsHeld_AddsNoTwin_UntilItHasSynced()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        await Skipped(rig, applier, Twin, Twin2);

        rig.Store.Delete(Tier.Warm, ContentType.Memory, Kept);
        Unprove(rig);
        Assert.Equal("local", Assert.Single((await Pull(rig, applier)).Held).Direction); // the hold this same pull makes
        await Pull(rig, applier);
        Assert.False(Has(rig, Twin));
        Assert.False(Has(rig, Twin2));

        Remove(rig, Kept); // what the push of the answered deletion leaves
        await Pull(rig, applier);
        await Pull(rig, applier);

        Assert.True(Has(rig, Twin));
        Assert.False(Has(rig, Twin2));
    }

    [GitFact]
    public async Task ATwinAddedAfterAPostponedRemoval_IsRemovedWhenAnotherMachineRemovesIt()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        rig.PutRecord(Rec(Twin));
        Remove(rig, Kept);
        var edited = false;
        applier.BeforeTransaction = id =>
        {
            if (id != Kept || edited)
                return;
            edited = true;
            rig.Store.Update(Tier.Warm, ContentType.Memory, Kept, new UpdateEntryOpts { Tags = new[] { "late" } });
        };
        Assert.Equal(Kept, Assert.Single((await Pull(rig, applier)).Deferred).Id);
        Assert.Equal([$"{Kept}|{Twin}|{H}|open"], Aliases(rig));

        await Pull(rig, applier);
        await Pull(rig, applier);
        Assert.False(Has(rig, Kept));
        Assert.True(Has(rig, Twin));
        Assert.Equal([$"{Kept}|{Twin}|{H}|abandoned"], Aliases(rig));

        Remove(rig, Twin);
        await Pull(rig, applier);

        Assert.False(Has(rig, Twin));
    }

    [GitFact]
    public async Task ATwinAddedWhileTheCanonicalRecordStillWaits_ConvergesOntoIt_WhenItIsRemoved()
    {
        const string canonical = Kept, waiting = Twin, local = Twin2; // canonical < waiting < local
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, local);
        rig.PutRecord(Rec(canonical));
        rig.PutRecord(Rec(waiting, Tier.Hot)); // hot is visited before warm, so the higher twin is the one added
        rig.Commit("add twins");
        await Pull(rig, applier);

        rig.Store.Delete(Tier.Warm, ContentType.Memory, local);
        Remove(rig, local);
        await Pull(rig, applier);
        await Pull(rig, applier);
        Assert.True(Has(rig, waiting));
        Assert.False(Has(rig, canonical));
        Assert.Contains($"{canonical}|{waiting}|{H}|open", Aliases(rig));

        Remove(rig, waiting);
        var summary = await Pull(rig, applier);

        Assert.Empty(summary.Deleted);
        Assert.True(Has(rig, canonical));
        Assert.False(Has(rig, waiting));
    }

    [GitFact]
    public async Task TheLowerTwinThatWasAdded_ThenRemoved_IsKeptAsTheOtherTwin()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        await Skipped(rig, applier, Twin, Twin2);
        Remove(rig, Kept);
        await Pull(rig, applier);
        await Pull(rig, applier);
        Assert.True(Has(rig, Twin));

        Remove(rig, Twin);
        var summary = await Pull(rig, applier);

        Assert.Empty(summary.Deleted);
        Assert.False(Has(rig, Twin));
        Assert.True(Has(rig, Twin2));

        Remove(rig, Twin2); // the last copy
        await Pull(rig, applier);
        Assert.False(Has(rig, Twin2));
    }

    [GitFact]
    public async Task ARecordThatReturnedAfterConverging_IsAdded_WhenTheCanonicalMemoryIsRemoved()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Twin);
        await Skipped(rig, applier, Kept);
        Remove(rig, Twin);
        await Pull(rig, applier);
        Assert.True(Has(rig, Kept)); // converged
        await Skipped(rig, applier, Twin); // the old record returns

        Remove(rig, Kept);
        await Pull(rig, applier);
        await Pull(rig, applier);

        Assert.False(Has(rig, Kept));
        Assert.True(Has(rig, Twin));
    }

    [GitFact]
    public async Task ANewTwinArrivingWhileADeletionWaits_IsAddedOnlyOnceItHasSynced()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        rig.Store.Delete(Tier.Warm, ContentType.Memory, Kept);
        Unprove(rig);
        rig.PutRecord(Rec(Twin));
        rig.Commit("add twin");
        Assert.Equal("local", Assert.Single((await Pull(rig, applier)).Held).Direction);
        await Pull(rig, applier);
        Assert.False(Has(rig, Twin));

        Remove(rig, Kept); // what the push of the answered deletion leaves
        await Pull(rig, applier);
        await Pull(rig, applier);

        Assert.True(Has(rig, Twin));
    }

    [GitFact]
    public async Task FourCopiesRemovedOneAtATime_LeaveTheLastOne_ThenNone()
    {
        var (rig, applier) = NewPull();
        using var pullRig = rig;
        await Synced(rig, applier, Kept);
        await Skipped(rig, applier, Twin, Twin2, Twin3);
        Remove(rig, Kept);
        await Pull(rig, applier);
        await Pull(rig, applier);
        Remove(rig, Twin);
        await Pull(rig, applier);
        Assert.True(Has(rig, Twin2));

        Remove(rig, Twin2);
        await Pull(rig, applier);
        await Pull(rig, applier);
        Assert.False(Has(rig, Twin2));
        Assert.True(Has(rig, Twin3));

        Remove(rig, Twin3);
        await Pull(rig, applier);
        Assert.False(Has(rig, Twin3));
    }
}

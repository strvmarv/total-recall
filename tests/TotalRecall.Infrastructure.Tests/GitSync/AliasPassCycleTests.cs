using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Milestone 5 of #93 (the legacy alias pass, #424): the step of the cycle that removes the record of a duplicate, over
/// machines on one local bare repository. <see cref="IdA"/> sorts before <see cref="IdB"/> before <see cref="IdC"/>.
/// </summary>
public sealed class AliasPassCycleTests : IDisposable
{
    private const string IdA = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string IdB = "3f9c2a7e-0000-4000-8000-0000000000b2";
    private const string IdC = "3f9c2a7e-0000-4000-8000-0000000000c3";
    private const string Text = "Use bun, not npm.";

    private static readonly string H = AliasTestSupport.Hash("~/.claude/memory/use-bun.md");

    private readonly TwoMachineRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // ---- helpers ----

    private static CycleSummary Done(CycleOutcome outcome) => Assert.IsType<CycleOutcome.Done>(outcome).Summary;

    private static void SeedLegacy(CycleRig machine, string id, string text = Text) =>
        AliasTestSupport.SeedLegacy(machine.Pull.Store, machine.Pull.Connection, id, text, H, Tier.Warm);

    private async Task<CycleSummary> Run(CycleRig machine)
    {
        machine.Push.Now += 60_000;
        return Done(await machine.Run());
    }

    private async Task<CycleSummary> PullOnly(CycleRig machine)
    {
        machine.Push.Now += 60_000;
        return Done(await machine.Cycle().RunAsync(default, new CycleRunOptions(PushAllowed: false)));
    }

    /// <summary>
    /// A holds <paramref name="onA"/>, B holds <paramref name="onB"/>: two legacy copies of one host file. Both have synced
    /// once before, as a first sync is unproven and removes nothing.
    /// </summary>
    private async Task Pair(string onA = IdA, string onB = IdB)
    {
        _rig.Seed();
        _rig.JoinB();
        await Run(_rig.A);
        await Run(_rig.B);
        SeedLegacy(_rig.A, onA);
        SeedLegacy(_rig.B, onB);
    }

    /// <summary>Every memory of the machine as <c>id|tier</c>, ordinal by id.</summary>
    private static List<string> Memories(CycleRig machine)
    {
        var all = new List<string>();
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
            foreach (var entry in machine.Pull.Store.List(tier, ContentType.Memory))
                all.Add($"{entry.Id}|{(tier.IsHot ? "hot" : tier.IsWarm ? "warm" : "cold")}");
        all.Sort(StringComparer.Ordinal);
        return all;
    }

    private static List<string> Ids(CycleRig machine) => [.. Memories(machine).Select(m => m.Split('|')[0])];

    private static Entry Found(CycleRig machine, string id)
    {
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
            if (machine.Pull.Store.Get(tier, ContentType.Memory, id) is { } entry)
                return entry;
        throw new Xunit.Sdk.XunitException("the memory " + id + " is not stored");
    }

    private static void Delete(CycleRig machine, string id)
    {
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
            if (machine.Pull.Store.Get(tier, ContentType.Memory, id) is not null)
                machine.Pull.Store.Delete(tier, ContentType.Memory, id);
    }

    /// <summary>The ids that have a record on the remote's branch.</summary>
    private List<string> Records()
    {
        var files = _rig.A.Push.Remote.Git("ls-tree", "-r", "--name-only", "main");
        return [.. new[] { IdA, IdB, IdC }.Where(id => files.Contains(SyncValidation.recordPath(id), StringComparison.Ordinal))];
    }

    /// <summary>Another writer adds a file to the remote's branch by an ordinary commit from a fresh clone.</summary>
    private void MoveRemote(string file)
    {
        var env = _rig.A.Pull.Source.Env;
        var dir = Path.Combine(env.Root, "mover-" + Guid.NewGuid().ToString("N"));
        env.RunGit(env.Root, "clone", _rig.A.Push.Remote.Url, dir);
        File.WriteAllText(Path.Combine(dir, file), "another machine");
        env.RunGit(dir, "add", file);
        env.RunGit(dir, "-c", "user.name=Other", "-c", "user.email=other@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "add " + file);
        env.RunGit(dir, "push", "-q", "origin", "HEAD:main");
    }

    private static void NoReviewItem(CycleRig machine)
    {
        var conn = machine.Pull.Connection;
        Assert.Empty(GitSyncReviews.ReadOpenHeld(conn));
        Assert.Empty(GitSyncReviews.ReadPinItems(conn));
        Assert.Empty(GitSyncReviews.ReadConflictItems(conn));
    }

    /// <summary>One run of <paramref name="machine"/> with <paramref name="beforePush"/> called before every push command (numbered from 1).</summary>
    private static async Task<CycleOutcome> RunWithPushHook(CycleRig machine, Action<int> beforePush)
    {
        machine.Push.Now += 60_000;
        var calls = 0;
        var cycle = machine.Cycle();
        cycle.ConfigurePusher = pusher => pusher.BeforePush = () => beforePush(++calls);
        return await cycle.RunAsync();
    }

    private static void Wait(Task task) => Task.Run(() => task).GetAwaiter().GetResult();

    // ---- a pair ----

    [GitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APair_EndsAsOneMemory_UnderTheLowerId(bool lowerOnA)
    {
        await Pair(lowerOnA ? IdA : IdB, lowerOnA ? IdB : IdA);

        await Run(_rig.A);
        await Run(_rig.B);
        await Run(_rig.A);
        await Run(_rig.B);

        Assert.Equal([IdA], Ids(_rig.A));
        Assert.Equal([IdA], Ids(_rig.B));
        Assert.Equal([IdA], Records());
        NoReviewItem(_rig.A);
        NoReviewItem(_rig.B);
    }

    [GitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APairImportedBeforeAnyFirstSync_EndsAsOneMemory_UnderTheLowerId(bool lowerOnA)
    {
        _rig.Seed();
        _rig.JoinB();
        SeedLegacy(_rig.A, lowerOnA ? IdA : IdB);
        SeedLegacy(_rig.B, lowerOnA ? IdB : IdA);

        await Run(_rig.A);
        await Run(_rig.B);
        await Run(_rig.A);
        await Run(_rig.B);

        Assert.Equal([IdA], Ids(_rig.A));
        Assert.Equal([IdA], Ids(_rig.B));
        Assert.Equal([IdA], Records());
        NoReviewItem(_rig.A);
        NoReviewItem(_rig.B);
    }

    [GitFact]
    public async Task TagsTierAndALocalPin_AreKept()
    {
        await Pair();
        _rig.B.Push.Edit(Tier.Warm, IdB, new UpdateEntryOpts { Tags = ["b-local"] });
        _rig.B.Pull.Store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, IdB);
        _rig.B.Pull.Store.SetSticky(ContentType.Memory, IdB, true);

        await Run(_rig.A);
        await Run(_rig.B);

        Assert.Equal([$"{IdA}|hot"], Memories(_rig.B));
        Assert.Contains("b-local", Found(_rig.B, IdA).Tags);
        Assert.True(_rig.B.Pull.Store.IsSticky(ContentType.Memory, IdA));
        Assert.Empty(GitSyncReviews.ReadOpenHeld(_rig.B.Pull.Connection));

        await Run(_rig.B); // the merged tags, tier and pin reach the repository

        var path = SyncValidation.recordPath(IdA);
        var record = RecordReader.Parse(System.Text.Encoding.UTF8.GetBytes(_rig.A.Push.RemoteFile(path)), path).Parsed!.Record;
        Assert.Contains("b-local", record.Tags);
        Assert.True(record.Placement.Sticky);
        Assert.Equal([IdA], Records());
    }

    [GitFact]
    public async Task AnEditToTheMergedAwayCopy_BecomesAConflictOnTheSurvivor()
    {
        const string edit = "Use bun, never npm.";
        await Pair();
        await Run(_rig.B); // B publishes IdB
        await Run(_rig.A); // A publishes IdA and records the alias
        _rig.B.Push.Now += 60_000;
        _rig.B.Push.Edit(Tier.Warm, IdB, new UpdateEntryOpts { Content = edit });

        await Run(_rig.B);

        Assert.Equal([IdA], Ids(_rig.B));
        Assert.Equal(Text, Found(_rig.B, IdA).Content);
        var item = GitSyncReviews.ReadConflictItem(_rig.B.Pull.Connection, IdA)!;
        Assert.Equal(edit, Assert.Single(GitSyncReviews.ReadConflictLosers(item.PayloadJson)).Text);
        Assert.Equal([IdA], Records());
    }

    // ---- stops and failures ----

    [GitFact]
    public async Task AStopAfterTheRemovalPush_IsFinishedByTheNextCycle()
    {
        await Pair();
        await Run(_rig.A);
        var applies = 0;
        _rig.B.ConfigureApplier = _ =>
        {
            if (++applies == 2)
                throw new InvalidOperationException("stopped before the local merge");
        };

        _rig.B.Push.Now += 60_000;
        var failed = Assert.IsType<CycleOutcome.Failed>(await _rig.B.Run());

        Assert.Equal("apply", failed.Step);
        Assert.True(failed.Published.IsYes);
        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdA], Records());

        _rig.B.ConfigureApplier = null;
        await Run(_rig.B);

        Assert.Equal([IdA], Ids(_rig.B));
        Assert.Empty(GitSyncReviews.ReadOpenHeld(_rig.B.Pull.Connection));
    }

    [GitFact]
    public async Task ACancelAfterTheRemovalPush_EndsAsDone()
    {
        await Pair();
        await Run(_rig.A);
        using var cts = new CancellationTokenSource();
        var applies = 0;
        _rig.B.ConfigureApplier = _ =>
        {
            if (++applies == 2)
                cts.Cancel();
        };

        _rig.B.Push.Now += 60_000;
        var summary = Done(await _rig.B.Run(cts.Token));

        Assert.Equal([IdB], Assert.IsType<PushOutcome.Pushed>(summary.Push).Summary.Written);
        Assert.Equal(0, summary.Apply!.Merged);
        Assert.True(summary.RemovalPushed);
        Assert.Equal([IdA], Records());
    }

    [GitFact]
    public async Task AFailedRemovalPush_IsReportedAsPublished_WhenTheOrdinaryPushWentOut()
    {
        await Pair();
        await Run(_rig.A);
        var pushes = 0;
        _rig.B.Pull.Fault = command =>
            command.IsPush && ++pushes == 2
                ? new GitResult(128, [], "fatal: unable to access: Could not resolve host: example.com", SyncGit.FailureKind.Network, TimeSpan.Zero)
                : null;

        _rig.B.Push.Now += 60_000;
        var failed = Assert.IsType<CycleOutcome.Failed>(await _rig.B.Run());

        Assert.Equal("push", failed.Step);
        Assert.True(failed.Published.IsYes);
        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdA, IdB], Records());
    }

    [GitFact]
    public async Task RemovalsRejectedOnEveryTry_EndAsDone_AndKeepTheMemory()
    {
        await Pair();
        await Run(_rig.B); // B's later runs have nothing of their own to push
        await Run(_rig.A);

        var outcome = await RunWithPushHook(_rig.B, call => MoveRemote($"other-{call}.txt"));

        var summary = Done(outcome);
        Assert.Equal(SyncCycle.maxAttempts, summary.Attempts);
        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdA, IdB], Records());
    }

    [GitFact]
    public async Task ARejectedRemoval_KeepsWhatTheEarlierAttemptApplied()
    {
        await Pair();
        await Run(_rig.A); // publishes IdA
        _rig.A.Push.AddMemory(Tier.Warm, IdC, "An unrelated memory.");
        await Run(_rig.A);

        var outcome = await RunWithPushHook(_rig.B, call =>
        {
            if (call == 2) // 1: B's own record; 2: the removal
                MoveRemote("other.txt");
        });

        var summary = Done(outcome);
        Assert.Equal(2, summary.Attempts);
        Assert.Equal(1, summary.Apply!.Inserted);
        Assert.Equal(1, summary.Apply.Merged);
        Assert.Equal([IdA, IdC], Ids(_rig.B));
    }

    // ---- the canonical id deleted ----

    [GitFact]
    public async Task TheCanonicalDeletedAndSyncedFirst_TheOtherStays()
    {
        await Pair();
        await Run(_rig.B); // publishes IdB
        await Run(_rig.A); // publishes IdA
        await PullOnly(_rig.B); // records the alias
        Delete(_rig.A, IdA);
        await Run(_rig.A);

        await Run(_rig.B);

        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdB], Records());
        Assert.Empty(GitSyncReviews.ReadOpenHeld(_rig.B.Pull.Connection));
    }

    [GitFact]
    public async Task ACanonicalDeletedDuringARejectedRemoval_LosesNothing()
    {
        await Pair();
        await Run(_rig.A); // publishes IdA

        var outcome = await RunWithPushHook(_rig.B, call =>
        {
            if (call != 2) // 1: B's own record; 2: the removal
                return;
            Delete(_rig.A, IdA);
            Wait(Run(_rig.A));
        });

        var summary = Done(outcome);
        Assert.Equal([IdB], Assert.IsType<PushOutcome.Pushed>(summary.Push).Summary.Written);
        Assert.Equal(2, summary.Attempts);
        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdB], Records());
        Assert.Empty(GitSyncReviews.ReadOpenHeld(_rig.B.Pull.Connection));
    }

    [GitFact]
    public async Task AfterTheRemoval_DeletingTheSurvivor_OnAMachineThatNeverSawIt_DeletesTheOther()
    {
        await Pair();
        await Run(_rig.B); // publishes IdB
        _rig.JoinT();
        await Run(_rig.T); // T holds IdB and never sees IdA
        await Run(_rig.A);
        await Run(_rig.B); // removes IdB's record and merges
        Assert.Equal([IdA], Ids(_rig.B));
        Delete(_rig.B, IdA);
        await Run(_rig.B);
        Assert.Empty(Records());

        await Run(_rig.T);

        Assert.Empty(Ids(_rig.T));
        Assert.Empty(GitSyncReviews.ReadOpenHeld(_rig.T.Pull.Connection));
    }

    // ---- more machines ----

    [GitFact]
    public async Task TwoHoldersOfTheOther_EndWithOneMemoryEach()
    {
        await Pair();
        await Run(_rig.B); // publishes IdB
        _rig.JoinT();
        await Run(_rig.T);
        await Run(_rig.A);
        await PullOnly(_rig.T);
        await PullOnly(_rig.B);

        // T removes the record and merges while B's removal is on its way
        var outcome = await RunWithPushHook(_rig.B, call =>
        {
            if (call == 1)
                Wait(Run(_rig.T));
        });

        Done(outcome);
        Assert.Equal([IdA], Ids(_rig.B));
        Assert.Equal([IdA], Ids(_rig.T));
        Assert.Equal([IdA], Records());
        NoReviewItem(_rig.B);
        NoReviewItem(_rig.T);
    }

    [GitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AThirdMachine_EndsWithOneMemory(bool joinsBeforeTheMerge)
    {
        await Pair();
        await Run(_rig.B);
        if (joinsBeforeTheMerge)
        {
            _rig.JoinT();
            await Run(_rig.T);
            Assert.Equal([IdB], Ids(_rig.T));
        }
        await Run(_rig.A);
        await Run(_rig.B);
        if (!joinsBeforeTheMerge)
            _rig.JoinT();

        await Run(_rig.T);

        Assert.Equal([IdA], Ids(_rig.T));
        Assert.Equal([IdA], Records());
        NoReviewItem(_rig.T);
    }

    [GitFact]
    public async Task ANewMachineThatReceivesTheHigherIdFirst_EndsUnderTheLowerId()
    {
        await Pair();
        // IdB hot and IdA warm, neither pinned: a new machine applies IdB first
        _rig.B.Pull.Store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, IdB);
        await Run(_rig.B);
        await Run(_rig.A);
        Assert.Equal([IdA, IdB], Records());
        _rig.JoinT();

        // the first sync of a new machine is unproven: it takes IdB, skips IdA and removes nothing
        await Run(_rig.T);
        Assert.Equal([$"{IdB}|hot"], Memories(_rig.T));
        Assert.Equal([IdA, IdB], Records());

        var summary = await Run(_rig.T);

        Assert.Equal(1, summary.Apply!.Merged);
        Assert.Equal([$"{IdA}|hot"], Memories(_rig.T));
        Assert.Equal([IdA], Records());
        NoReviewItem(_rig.T);
    }

    // ---- a group of three ----

    /// <summary>IdC on T, IdB on B and IdA on A, all three records published: each machine skips the lower ids' arrivals.</summary>
    private async Task ThreeRecords()
    {
        await Pair();
        _rig.JoinT();
        await Run(_rig.T);
        SeedLegacy(_rig.T, IdC);
        await Run(_rig.T);
        await Run(_rig.B);
        await Run(_rig.A);
        Assert.Equal([IdA, IdB, IdC], Records());
    }

    [GitFact]
    public async Task AGroupOfThree_EndsAsOne()
    {
        await ThreeRecords();

        for (var round = 0; round < 2; round++)
        {
            await Run(_rig.B);
            await Run(_rig.T);
            await Run(_rig.A);
        }

        Assert.Equal([IdA], Records());
        foreach (var machine in new[] { _rig.A, _rig.B, _rig.T })
        {
            Assert.Equal([IdA], Ids(machine));
            NoReviewItem(machine);
        }
    }

    [GitFact]
    public async Task AGroupOfThree_WithTheCanonicalRecordDeleted_RemovesNoLastRecord()
    {
        await ThreeRecords();
        Delete(_rig.A, IdA);
        await Run(_rig.A);

        for (var round = 0; round < 2; round++)
        {
            await Run(_rig.B);
            await Run(_rig.T);
        }

        Assert.Equal([IdB], Records());
        foreach (var machine in new[] { _rig.B, _rig.T })
        {
            Assert.Equal([IdB], Ids(machine));
            Assert.Empty(GitSyncReviews.ReadOpenHeld(machine.Pull.Connection));
        }
    }

    // ---- when nothing is removed, and the count ----

    [GitFact]
    public async Task APullOnlyRun_RemovesNothing()
    {
        await Pair();
        await Run(_rig.B);
        await Run(_rig.A);
        var pushes = _rig.B.PushCalls();

        var summary = await PullOnly(_rig.B);

        Assert.Equal("pull-only", summary.PushSkipped);
        Assert.Equal(pushes, _rig.B.PushCalls());
        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdA, IdB], Records());
    }

    [GitFact]
    public async Task ARunKeepingDuplicates_PushesButRemovesNothing()
    {
        await Pair();
        await Run(_rig.B);
        await Run(_rig.A);

        _rig.B.Push.Now += 60_000;
        var kept = Done(await _rig.B.Cycle().RunAsync(default, new CycleRunOptions(RemoveDuplicates: false)));

        Assert.Null(kept.PushSkipped);
        Assert.False(kept.RemovalPushed);
        Assert.Equal([IdB], Ids(_rig.B));
        Assert.Equal([IdA, IdB], Records());
    }

    [GitFact]
    public async Task ARunKeepingDuplicates_StillAppliesAMergeStartedElsewhere()
    {
        await Pair();
        _rig.JoinT();
        await Run(_rig.T);
        await Run(_rig.B);
        await Run(_rig.T);
        await Run(_rig.A);
        await Run(_rig.B); // removes IdB's record
        var before = Ids(_rig.T);

        _rig.T.Push.Now += 60_000;
        var kept = Done(await _rig.T.Cycle().RunAsync(default, new CycleRunOptions(RemoveDuplicates: false)));

        Assert.Equal([IdB], before);
        Assert.Equal(1, kept.Apply!.Merged);
        Assert.Equal([IdA], Ids(_rig.T));
    }

    [GitFact]
    public async Task TheSummaryCountsTheMerge()
    {
        await Pair();
        await Run(_rig.A);

        var summary = await Run(_rig.B);

        Assert.Equal(1, summary.Apply!.Merged);
        Assert.True(summary.Apply.Complete);
        Assert.Equal([IdB], Assert.IsType<PushOutcome.Pushed>(summary.Push).Summary.Written);
        Assert.Empty(Assert.IsType<PushOutcome.Pushed>(summary.Push).Summary.Removed);
        Assert.Equal(Records(), [IdA]);
    }
}

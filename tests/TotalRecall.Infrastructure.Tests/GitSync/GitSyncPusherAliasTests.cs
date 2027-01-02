using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The legacy alias pass (#424): <see cref="GitSyncPusher.RemoveAliasedAsync"/> removes the record of the higher id of an
/// alias pair and nothing else. The pair is built with a pull and an ordinary push per machine, never a full cycle.
/// </summary>
public sealed class GitSyncPusherAliasTests : IDisposable
{
    private const string Id0 = "3f9c2a7e-0000-4000-8000-000000000001";
    private const string IdA = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string IdB = "3f9c2a7e-0000-4000-8000-0000000000b2";

    private static readonly string H = AliasTestSupport.Hash("~/.claude/memory/use-bun.md");

    private readonly TwoMachineRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // ---- helpers ----

    private PushRig B => _rig.B.Push;

    private static void Seed(CycleRig machine, string id, string hash) =>
        AliasTestSupport.SeedLegacy(machine.Pull.Store, machine.Pull.Connection, id, "Use bun, not npm.", hash, Tier.Warm);

    /// <summary>A pull and the ordinary push, which never runs the removal.</summary>
    private static async Task Sync(CycleRig machine)
    {
        var (apply, scan) = await machine.Push.PullAsync();
        Assert.True(await machine.Push.Push(apply, scan) is PushOutcome.Pushed or PushOutcome.NothingToPush);
    }

    private async Task BuildPairs(params (string A, string B, string Hash)[] pairs)
    {
        _rig.Seed();
        _rig.JoinB();
        foreach (var (a, b, hash) in pairs)
        {
            Seed(_rig.A, a, hash);
            Seed(_rig.B, b, hash);
        }
        await Sync(_rig.A);
        await Sync(_rig.B);
        await Sync(_rig.A);
    }

    private Task BuildPair() => BuildPairs((IdA, IdB, H));

    private Task<PushOutcome?> Remove(CycleRig machine) =>
        machine.Push.Pusher().RemoveAliasedAsync(machine.Pull.Last!, CancellationToken.None);

    private bool OnRemote(string id) =>
        _rig.A.Push.Remote.Git("ls-tree", "-r", "--name-only", "main").Split('\n').Contains(SyncValidation.recordPath(id));

    private async Task AssertNothing(CycleRig machine)
    {
        var head = _rig.A.Push.Remote_Head();
        var pushes = machine.PushCalls();
        Assert.Null(await Remove(machine));
        Assert.Equal(pushes, machine.PushCalls());
        Assert.Equal(head, _rig.A.Push.Remote_Head());
    }

    /// <summary>Another machine commits a file with this text at a path of the shared remote.</summary>
    private void WriteOnRemote(string path, string text)
    {
        var env = _rig.A.Pull.Source.Env;
        var dir = Path.Combine(env.Root, "writer-" + Guid.NewGuid().ToString("N"));
        env.RunGit(env.Root, "clone", _rig.A.Push.Remote.Url, dir);
        var file = Path.Combine(dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        env.RunGit(dir, "add", path);
        env.RunGit(dir, "-c", "user.name=Other", "-c", "user.email=other@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "write " + path);
        env.RunGit(dir, "push", "-q", "origin", "HEAD:main");
    }

    private GitSyncRow Row(string id) => GitSyncRows.Read(B.Pull.Connection, id)!;

    private void WriteRow(GitSyncRow row) => GitSyncRows.Write(B.Pull.Connection, row);

    /// <summary>Every read of the id's record blob, as it is at <c>L</c>, answers <paramref name="result"/>.</summary>
    private void FaultBlob(string id, GitResult result)
    {
        var sha = B.Pull.CloneGit("rev-parse", B.Pull.Last + ":" + SyncValidation.recordPath(id)).Trim();
        B.Pull.Fault = c => c.IsCatBlob && ((SyncGit.GitCommand.CatBlob)c).sha == sha ? result : null;
    }

    private static ParsedRecord? Parse(string id, string json) =>
        RecordReader.Parse(System.Text.Encoding.UTF8.GetBytes(json), SyncValidation.recordPath(id)).Parsed;

    private SyncStamp.Stamp SyncedStamp(string id) => Parse(id, Row(id).BaseJson!)!.Record.ContentStamp;

    // ---- removing ----

    [GitFact]
    public async Task Removes_TheHigherIdsRecord_AndKeepsItsRowActive()
    {
        await BuildPair();
        var before = B.RowDump().Split('\n').Single(l => l.StartsWith(IdB, StringComparison.Ordinal));

        var pushed = Assert.IsType<PushOutcome.Pushed>(await Remove(_rig.B));

        Assert.Equal([IdB], pushed.Summary.Removed);
        Assert.Empty(pushed.Summary.Written);
        Assert.True(OnRemote(IdA));
        Assert.False(OnRemote(IdB));
        Assert.Equal(SyncMerge.RowState.Active, Row(IdB).State);
        Assert.NotNull(Row(IdB).BaseJson);
        Assert.Equal(before, B.RowDump().Split('\n').Single(l => l.StartsWith(IdB, StringComparison.Ordinal)));
        Assert.NotNull(B.Store.Get(Tier.Warm, ContentType.Memory, IdB));
        Assert.Null(B.Store.Get(Tier.Warm, ContentType.Memory, IdA));
        Assert.Equal(_rig.A.Push.Remote_Head(), B.Pull.Last);
        Assert.Equal(pushed.Summary.Commit, B.Pull.Last);
    }

    [GitFact]
    public async Task AnEntryMovedToColdAfterItsPush_IsStillRemoved()
    {
        await BuildPair();
        B.Store.Move(Tier.Warm, ContentType.Memory, Tier.Cold, ContentType.Memory, IdB);
        await Sync(_rig.B); // the scan records the move

        var pushed = Assert.IsType<PushOutcome.Pushed>(await Remove(_rig.B));

        Assert.Equal([IdB], pushed.Summary.Removed);
    }

    [GitFact]
    public async Task Nothing_OnTheHolderOfTheLowerId()
    {
        await BuildPair();
        await AssertNothing(_rig.A);
    }

    // ---- the other id is not clean ----

    [GitTheory]
    [InlineData("content-stamp")]
    [InlineData("text-not-scanned")]
    [InlineData("tags-no-stamp")]
    [InlineData("pushing")]
    [InlineData("repush")]
    [InlineData("blocked")]
    [InlineData("new-pin-open")]
    [InlineData("pin-edit-unseen")]
    [InlineData("held-delete")]
    [InlineData("apply-failed")]
    [InlineData("content-stamp-only")]
    [InlineData("sticky-stamp")]
    [InlineData("tier-stamp")]
    [InlineData("row-not-active")]
    public async Task Nothing_WhenTheOtherIsNotClean(string state)
    {
        await BuildPair();
        var conn = B.Pull.Connection;
        switch (state)
        {
            case "content-stamp":
                B.Now += 60_000;
                B.Edit(Tier.Warm, IdB, new UpdateEntryOpts { Content = "Use bun only." });
                B.Scan();
                Assert.NotNull(Row(IdB).ContentStamp);
                break;
            case "text-not-scanned":
                B.Edit(Tier.Warm, IdB, new UpdateEntryOpts { Content = "Use bun only." });
                break;
            case "tags-no-stamp":
                B.Edit(Tier.Warm, IdB, new UpdateEntryOpts { Tags = ["local"] });
                B.Scan();
                Assert.Null(Row(IdB).ContentStamp);
                break;
            case "pushing":
                WriteRow(Row(IdB) with { PushingStamps = "x" });
                break;
            case "repush":
                WriteRow(Row(IdB) with { RepushGroups = "content" });
                break;
            case "blocked":
                WriteRow(Row(IdB) with { BlockedReason = "secret-detected" });
                break;
            case "new-pin-open":
                GitSyncReviews.UpsertPinItem(conn, new PinItem(IdB, "new-pin", "open", "h", "m", 1));
                break;
            case "pin-edit-unseen":
                GitSyncReviews.UpsertPinItem(conn, new PinItem(IdB, "pin-edit", "unseen", "h", "m", 1));
                break;
            case "held-delete":
                GitSyncReviews.UpsertHeld(conn, new HeldItem(IdB, "local", null, null, 1));
                break;
            case "apply-failed":
                GitSyncIssues.Upsert(conn, IdB, GitSyncIssues.ApplyFailed, null, 1, "x");
                break;
            case "content-stamp-only":
                WriteRow(Row(IdB) with { ContentStamp = SyncedStamp(IdB) });
                break;
            case "sticky-stamp":
                WriteRow(Row(IdB) with { StickyStamp = SyncedStamp(IdB) });
                break;
            case "tier-stamp":
                WriteRow(Row(IdB) with { TierStamp = SyncedStamp(IdB) });
                break;
            case "row-not-active":
                WriteRow(Row(IdB) with { State = SyncMerge.RowState.Forgotten });
                break;
        }

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    [GitFact]
    public async Task Nothing_WhenTheOtherIsPinnedButNotScanned()
    {
        await BuildPair();
        B.Store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, IdB);
        await Sync(_rig.B); // the row now says hot and not sticky
        B.Store.SetSticky(ContentType.Memory, IdB, true);

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    // ---- the other record ----

    [GitFact]
    public async Task Nothing_WhenTheOthersRecordDiffersFromItsBase()
    {
        await BuildPair();
        // an unknown field only: every other check still agrees
        WriteRow(Row(IdB) with { BaseJson = "{\"x_extra\":1," + Row(IdB).BaseJson![1..] });
        Assert.NotNull(Parse(IdB, Row(IdB).BaseJson!));

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    [GitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_WhenTheOthersRecordCannotBeUsed(bool readable)
    {
        await BuildPair();
        var result = readable
            ? new GitResult(0, "not a record\n"u8.ToArray(), "", null, TimeSpan.Zero)
            : new GitResult(128, [], "fatal", SyncGit.FailureKind.Other, TimeSpan.Zero);
        FaultBlob(IdB, result);

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    // ---- the canonical record ----

    [GitFact]
    public async Task Nothing_WhenTheCanonicalRecordIsAbsent()
    {
        await BuildPair();
        _rig.RemoveOnRemote(IdA);
        await B.PullAsync();

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    [GitFact]
    public async Task Nothing_WhenTheCanonicalRecordDoesNotParse()
    {
        await BuildPair();
        WriteOnRemote(SyncValidation.recordPath(IdA), "not a record\n");
        await B.PullAsync();

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    [GitFact]
    public async Task Nothing_WhenTheCanonicalIsHeldHere()
    {
        await BuildPair();
        B.AddMemory(Tier.Warm, IdA);

        await AssertNothing(_rig.B);
    }

    [GitFact]
    public async Task Nothing_ThroughAHigherRow_WhenTheLowerTargetIsNotFree()
    {
        await BuildPair();
        _rig.A.Push.AddMemory(Tier.Warm, Id0, "Another memory.");
        await Sync(_rig.A);
        await Sync(_rig.B);
        Assert.NotNull(B.Store.Get(Tier.Warm, ContentType.Memory, Id0));
        GitSyncAliases.InsertOpen(B.Pull.Connection, Id0, IdB, H);

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    [GitFact]
    public async Task Nothing_WhenALowerCanonicalRecordCannotBeRead()
    {
        const string idM = "3f9c2a7e-0000-4000-8000-0000000000a5"; // between IdA and IdB
        await BuildPair();
        _rig.JoinT();
        Seed(_rig.T, idM, H);
        await Sync(_rig.T);
        await Sync(_rig.B);
        GitSyncAliases.InsertOpen(B.Pull.Connection, idM, IdB, H);
        FaultBlob(IdA, new GitResult(128, [], "fatal", SyncGit.FailureKind.Other, TimeSpan.Zero));

        await AssertNothing(_rig.B);

        B.Pull.Fault = _ => null;
        Assert.Equal([IdB], Assert.IsType<PushOutcome.Pushed>(await Remove(_rig.B)).Summary.Removed);
    }

    // ---- the canonical id held here ----

    [GitTheory]
    [InlineData("sync-row")]
    [InlineData("review-item")]
    [InlineData("knowledge")]
    public async Task Nothing_WhenTheCanonicalHasOtherLocalState(string state)
    {
        await BuildPair();
        switch (state)
        {
            case "sync-row":
                WriteRow(Row(IdB) with { EntryId = IdA, State = SyncMerge.RowState.Forgotten });
                break;
            case "review-item":
                GitSyncReviews.UpsertPinItem(B.Pull.Connection, new PinItem(IdA, "new-pin", "open", "h", "m", 1));
                break;
            case "knowledge":
                B.Store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts(Content: "A document.", Id: IdA));
                break;
        }

        await AssertNothing(_rig.B);
        Assert.True(OnRemote(IdB));
    }

    // ---- the head ----

    [GitFact]
    public async Task Nothing_WhenTheHeadIsNotTheLastSyncedCommit()
    {
        await BuildPair();
        var head = B.Pull.Last!;
        B.Pull.SetLast(B.Pull.CloneGit("rev-parse", head + "~1").Trim());
        var pushes = _rig.B.PushCalls();

        Assert.Null(await B.Pusher().RemoveAliasedAsync(head, CancellationToken.None));

        Assert.Equal(pushes, _rig.B.PushCalls());
        Assert.True(OnRemote(IdB));
    }

    // ---- the cap and the rejected push ----

    [GitFact]
    public async Task RemovesAtMostTwenty_InIdOrder()
    {
        var pairs = Enumerable.Range(10, 21)
            .Select(n => (
                A: $"3f9c2a7e-0000-4000-8000-000000000a{n}",
                B: $"3f9c2a7e-0000-4000-8000-000000000b{n}",
                Hash: AliasTestSupport.Hash("file-" + n)))
            .ToArray();
        await BuildPairs(pairs);

        var pushed = Assert.IsType<PushOutcome.Pushed>(await Remove(_rig.B));

        Assert.Equal(GitSyncPusher.AliasRemovalLimit, pushed.Summary.Removed.Count);
        Assert.Equal(pairs.Take(20).Select(p => p.B), pushed.Summary.Removed);
        Assert.True(OnRemote(pairs[20].B));
    }

    [GitFact]
    public async Task ARejectedPush_RemovesNothing()
    {
        await BuildPair();
        var last = B.Pull.Last;
        var pusher = B.Pusher();
        pusher.BeforePush = () => WriteOnRemote("other.txt", "another machine");

        var outcome = await pusher.RemoveAliasedAsync(last!, CancellationToken.None);

        Assert.IsType<PushOutcome.NonFastForward>(outcome);
        Assert.True(OnRemote(IdA));
        Assert.True(OnRemote(IdB));
        Assert.Equal(last, B.Pull.Last);
    }
}

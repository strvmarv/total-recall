using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Milestone 1b-iii part 6 (#166), D1, D2 and D3 end to end: <see cref="SyncNowService"/> over real git against one bare
/// remote that two machines share. Each scenario asserts the exit code, the refusal (name and text where it matters) and
/// that no credential of the remote reaches the report.
/// </summary>
public sealed class SyncNowServiceCycleTests
{
    private const string Secret = "tokenSECRET";
    private const string Marker = "MARKER-7f3a9c";
    private const string HeldNote = "note: deletions-held: 11 deletions wait for your answer: total-recall sync review list";
    private const string HeldLine = "11 deletions held for your answer (the delete guard stopped them)";
    private const string WaitingLine = "waiting for you: 11 held deletions: total-recall sync review list";

    // ---- helpers ----

    /// <summary>
    /// AC 14 and D3: no credential, no memory text and no memory id reaches the report (lines, notes, refusal text) or what
    /// the rigs were told (<see cref="SetupRig.Reported"/>). Every memory of this suite carries <see cref="Marker"/> in its
    /// text (a marker the secret scan does not flag, so the memory still moves), and every id it inserted is checked.
    /// </summary>
    private static void AssertClean(SetupResult result, NowRig[] rigs)
    {
        string[] banned = [Secret, Marker, .. rigs.SelectMany(r => r.Inserted).Distinct(StringComparer.Ordinal)];
        string[] texts = [result.RefusalText ?? "", .. result.Lines, .. result.Notes, .. rigs.SelectMany(r => r.Rig.Reported)];
        foreach (var text in texts)
            foreach (var word in banned)
                Assert.False(text.Contains(word, StringComparison.Ordinal), $"'{word}' leaked into: {text}");
    }

    private static void AssertDone(SetupResult result, NowRig[] rigs, int code = 0)
    {
        Assert.True(code == result.ExitCode, $"exit {result.ExitCode}: {FSharpText.Of(result.Refusal)} {result.RefusalText} | {string.Join(" | ", result.Lines)}");
        Assert.Null(result.Refusal);
        AssertClean(result, rigs);
    }

    private static void AssertRefused(SetupResult result, NowRig[] rigs, int code, string name, string? text = null)
    {
        Assert.True(code == result.ExitCode, $"exit {result.ExitCode}: {FSharpText.Of(result.Refusal)} {result.RefusalText} | {string.Join(" | ", result.Lines)}");
        Assert.NotNull(result.Refusal);
        Assert.Equal(name, SyncSetup.refusalName(result.Refusal));
        if (text is not null)
            Assert.Equal(text, result.RefusalText);
        AssertClean(result, rigs);
    }

    private static string[] Ids(string prefix, int count) => [.. Enumerable.Range(0, count).Select(i => $"{prefix}-{i:x2}")];

    private static int Count(NowRig now, string id)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        var store = new SqliteStore(conn);
        return new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Sum(t => store.List(t, ContentType.Memory).Count(e => e.Id == id));
    }

    private static int Memories(NowRig now)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        var store = new SqliteStore(conn);
        return new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Sum(t => store.Count(t, ContentType.Memory));
    }

    private static Tier? TierOf(NowRig now, string id)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        var store = new SqliteStore(conn);
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
            if (store.Get(tier, ContentType.Memory, id) is not null)
                return tier;
        return null;
    }

    private static void Forget(NowRig now, string id)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        var store = new SqliteStore(conn);
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
            if (store.Get(tier, ContentType.Memory, id) is not null)
                store.Delete(tier, ContentType.Memory, id);
    }

    private static void Edit(NowRig now, string id, string text)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        new SqliteStore(conn).Update(TierOf(now, id)!, ContentType.Memory, id, new UpdateEntryOpts { Content = text });
    }

    /// <summary>The <c>git_sync_entry</c> rows by entry id.</summary>
    private static Dictionary<string, GitSyncRow> Rows(NowRig now)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        return GitSyncRows.ReadAll(conn);
    }

    private static SyncReport.Block Block(NowRig now)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        return GitSyncStatusReader.Read(conn, new SyncStatusSource(now.Remote.Url, "main", now.ClonePath));
    }

    /// <summary>The rig's settings with another delete guard percentage (the record is F#, so it is rebuilt).</summary>
    private static TotalRecall.Core.Config.GitSyncConfig WithGuardPercent(TotalRecall.Core.Config.GitSyncConfig s, int percent) =>
        new(
            s.Remote,
            s.Branch,
            s.IntervalSeconds,
            s.SessionStart,
            s.SessionStartSoftSeconds,
            s.SessionStartMaxSeconds,
            s.SessionStartStallSeconds,
            s.SessionEnd,
            s.SessionEndSeconds,
            percent,
            s.Warnings,
            s.RemoteRejected);

    /// <summary>Two machines on one remote; B is disposed first, as A owns the remote.</summary>
    private sealed class Pair : IDisposable
    {
        public NowRig A { get; } = new();
        public NowRig B { get; }
        public string[] Ids { get; set; } = [];
        public NowRig[] All => [A, B];

        public Pair()
        {
            B = new NowRig(A.Remote) { Seed = 9 };
        }

        public void Dispose()
        {
            try
            {
                B.Dispose();
            }
            finally
            {
                A.Dispose();
            }
        }
    }

    /// <summary>
    /// A and B hold 11 synced memories; B (whose guard allows 100 percent) deletes all 11 and pushes the removals; A's next
    /// pull then holds the 11 remote deletions behind its guard (limit 10). A has not synced since.
    /// </summary>
    private static async Task<Pair> GuardTripped()
    {
        var pair = new Pair();
        try
        {
            pair.Ids = Ids("eeeeee", 11);
            await pair.A.InitAsync();
            foreach (var id in pair.Ids)
                pair.A.Insert(id, "Remember the guard memory " + Marker + " " + id + ".");
            AssertDone(await pair.A.Now(), pair.All);
            await pair.B.JoinAsync();
            pair.B.Rig.Settings = WithGuardPercent(pair.B.Rig.Settings, 100);
            AssertDone(await pair.B.Now(), pair.All);
            Assert.All(pair.Ids, id => Assert.True(pair.B.Has(id), id));

            foreach (var id in pair.Ids)
                Forget(pair.B, id);
            var removed = await pair.B.Now();
            AssertDone(removed, pair.All);
            Assert.Contains(removed.Lines, l => l.StartsWith("pushed ", StringComparison.Ordinal) && l.EndsWith(": 11 removed", StringComparison.Ordinal));
            return pair;
        }
        catch
        {
            pair.Dispose();
            throw;
        }
    }

    // ---- two machines (AC 1, 2) ----

    [GitFact]
    public async Task ARunThatMergesADuplicate_ReportsIt()
    {
        using var a = new NowRig();
        using var b = new NowRig(a.Remote) { Seed = 7 };
        await a.InitAsync();
        await b.JoinAsync();
        await a.Now();
        await b.Now(); // a first sync is unproven and removes nothing
        string[] ids = ["3f9c2a7e-0000-4000-8000-0000000000a1", "3f9c2a7e-0000-4000-8000-0000000000b2"];
        foreach (var (rig, id) in new[] { (a, ids[0]), (b, ids[1]) })
        {
            rig.Inserted.Add(id);
            using var conn = SyncDb.OpenMigrated(rig.DbPath);
            AliasTestSupport.SeedLegacy(
                new SqliteStore(conn), conn, id, "Use bun. " + Marker, AliasTestSupport.Hash("use-bun.md"));
        }
        await a.Now();

        var result = await b.Now();

        AssertDone(result, [a, b]);
        Assert.Contains("merged 1 duplicate memory", result.Lines);
        Assert.Equal(1, Assert.IsType<NowSyncFacts>(result.Facts).Now.Summary.Value.Merged);
    }

    [GitFact]
    public async Task TwoMachines_PushAndPullThroughSyncNow()
    {
        using var pair = new Pair();
        var (a, b) = (pair.A, pair.B);
        await a.InitAsync();
        a.Insert("a1000001", "Remember the first machine's memory " + Marker + ".");
        await b.JoinAsync();
        b.Insert("b2000002", "Remember the second machine's memory " + Marker + ".");

        var first = await a.Now();
        AssertDone(first, pair.All);
        Assert.Contains(first.Lines, l => l.StartsWith("pushed ", StringComparison.Ordinal) && l.EndsWith(": 1 new", StringComparison.Ordinal));
        Assert.Contains($"syncing with {a.Remote.Url} (branch main)...", a.Rig.Reported);

        var second = await b.Now();
        AssertDone(second, pair.All);
        Assert.Contains("pulled: 1 new", second.Lines);
        Assert.Contains(second.Lines, l => l.StartsWith("pushed ", StringComparison.Ordinal) && l.EndsWith(": 1 new", StringComparison.Ordinal));
        Assert.Contains($"syncing with {b.Remote.Url} (branch main)...", b.Rig.Reported);

        var third = await a.Now();
        AssertDone(third, pair.All);
        Assert.Contains("pulled: 1 new", third.Lines);

        foreach (var machine in new[] { a, b })
        {
            Assert.True(machine.Has("a1000001"));
            Assert.True(machine.Has("b2000002"));
            Assert.Equal(1, Count(machine, "a1000001"));
            Assert.Equal(1, Count(machine, "b2000002"));
            Assert.Equal(2, Memories(machine));
        }
    }

    // ---- the newer format (AC 4) ----

    [GitFact]
    public async Task ANewerManifest_ExitsFour_AndChangesNothing()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Insert("c3000003", "Remember the newer format test " + Marker + ".");
        now.Insert("c3000013", "Remember the untouched memory of the newer format test " + Marker + ".");
        AssertDone(await now.Now(), [now]);
        var repoId = now.Meta(SyncIdentity.MetaKeys.RepoId)!;
        now.ReplaceManifestOnRemote(PullRig.ManifestBytes(repoId: repoId, format: "total-recall/v999"));
        Edit(now, "c3000003", "Remember the newer format test " + Marker + ", edited here.");
        var head = now.Remote.Head();
        var lastOk = now.Meta(SyncIdentity.MetaKeys.LastOk);
        var rows = Rows(now);

        var result = await now.Now();

        AssertRefused(result, [now], 4, "format-too-new");
        Assert.Contains("update total-recall", result.RefusalText, StringComparison.Ordinal);
        // the scan before the fetch may stamp the edited row (spec D4); nothing was applied, pushed or recorded as a success
        Assert.Equal(head, now.Remote.Head());
        Assert.Equal(lastOk, now.Meta(SyncIdentity.MetaKeys.LastOk));
        Assert.Equal(2, Memories(now));
        Assert.Equal("Remember the newer format test " + Marker + ", edited here.", Content(now, "c3000003"));
        var after = Rows(now);
        Assert.Equal(rows.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(rows["c3000013"], after["c3000013"]); // an untouched row is unchanged
        Assert.All(rows, kv => Assert.Equal((kv.Value.State, kv.Value.BaseJson), (after[kv.Key].State, after[kv.Key].BaseJson))); // nothing applied or pushed
        var block = Block(now);
        Assert.True(block.FormatTooNew);
        Assert.Contains(
            "repository format: newer than this build: update total-recall",
            SyncReport.renderBlock(DateTimeOffset.UtcNow, block));
    }

    private static string? Content(NowRig now, string id)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        var store = new SqliteStore(conn);
        return new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Select(t => store.Get(t, ContentType.Memory, id)).FirstOrDefault(e => e is not null)?.Content;
    }

    // ---- a recreated repository (AC 5) ----

    [GitFact]
    public async Task ARecreatedRepository_IsNotJoined_ExitFive()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Insert("d4000004", "Remember the recreated repository test " + Marker + ".");
        AssertDone(await now.Now(), [now]);
        now.ReplaceManifestOnRemote(PullRig.ManifestBytes(repoId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));

        var result = await now.Now();

        AssertRefused(result, [now], 5, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.RepositoryReplaced));
    }

    // ---- a damaged clone (AC 10) ----

    [GitFact]
    public async Task ADamagedClone_IsMovedAside_ClonedAgain_ReportedAndCounted()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var ids = Ids("dadada", 3);
        foreach (var id in ids)
            now.Insert(id, "Remember the damaged clone memory " + Marker + " " + id + ".");
        AssertDone(await now.Now(), [now]);
        now.CorruptClone();

        var result = await now.Now();

        AssertDone(result, [now]);
        var parent = Path.GetDirectoryName(now.ClonePath)!;
        var moved = Assert.Single(Directory.GetDirectories(parent, Path.GetFileName(now.ClonePath) + ".broken-*"));
        Assert.Contains(
            $"the local copy of the repository was damaged: moved aside to {moved}, nothing deleted; cloned again",
            result.Lines);
        Assert.Equal("garbage, not a ref\n", File.ReadAllText(Path.Combine(moved, ".git", "HEAD")));
        Assert.True(Directory.Exists(Path.Combine(now.ClonePath, ".git")));
        Assert.All(ids, id => Assert.True(now.Has(id), id));
        Assert.Equal(1, Block(now).SidelinedClones);
    }

    // ---- held deletions (AC 3, O1) ----

    [GitFact]
    public async Task AGuardTrippedRemoteDeletion_ExitsThree_AndAfterAcceptAndAnotherSync_ExitsZero()
    {
        using var pair = await GuardTripped();
        var a = pair.A;

        var held = await a.Now();

        AssertDone(held, pair.All, 3);
        Assert.Equal([HeldNote], held.Notes);
        Assert.Contains(HeldLine, held.Lines);
        Assert.Equal(WaitingLine, held.Lines[^1]);
        Assert.All(pair.Ids, id => Assert.True(a.Has(id), id));

        using (var review = new ReviewService(a.Env()))
        {
            foreach (var id in pair.Ids)
            {
                var accepted = await review.AcceptAsync(id, null);
                Assert.True(accepted.ExitCode == 0, $"{id}: {FSharpText.Of(accepted.Refusal)} {accepted.RefusalText}");
            }
        }

        var after = await a.Now();

        AssertDone(after, pair.All);
        Assert.Empty(after.Notes);
        Assert.DoesNotContain(after.Lines, l => l.StartsWith("waiting for you", StringComparison.Ordinal));
        Assert.All(pair.Ids, id => Assert.False(a.Has(id), id));
    }

    [GitTheory]
    [InlineData("failed")]
    [InlineData("refused")]
    [InlineData("busy")]
    public async Task AFailedRefusedOrBusyCycle_WithOpenHeldDeletions_ExitsOne(string which)
    {
        using var pair = await GuardTripped();
        var a = pair.A;
        AssertDone(await a.Now(), pair.All, 3); // the 11 held deletions are open on A
        a.Insert("f6000006", "Remember the O1 test " + Marker + "."); // a change, so the cycle has something to do

        SetupResult result;
        switch (which)
        {
            case "failed":
                a.MoveRemoteAway();
                try
                {
                    result = await a.Now();
                }
                finally
                {
                    a.RestoreRemote();
                }
                AssertRefused(result, pair.All, 1, "unreachable");
                Assert.Equal(WaitingLine, result.Lines[^1]);
                break;
            case "refused":
                a.ReplaceManifestOnRemote(null);
                result = await a.Now();
                AssertRefused(result, pair.All, 1, "failed", "the repository has no manifest.json");
                Assert.Equal(WaitingLine, result.Lines[^1]);
                break;
            case "busy":
                using (var lockHeld = await SyncLock.TryAcquireAsync(a.LockPath, TimeSpan.Zero))
                {
                    Assert.NotNull(lockHeld);
                    result = await a.Now();
                }
                AssertRefused(result, pair.All, 1, "busy");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(which), which, null);
        }

        Assert.DoesNotContain(result.Notes, n => n.Contains("deletions-held", StringComparison.Ordinal));
    }

    // ---- Ctrl-C (AC 9) ----

    [GitFact]
    public async Task ACancelDuringTheFirstEmbed_IsCancelled_RecordsNothing_AndFreesTheLock()
    {
        using var pair = new Pair();
        var (a, b) = (pair.A, pair.B);
        await a.InitAsync();
        a.Insert("c4000007", "Remember the cancel test " + Marker + ".");
        AssertDone(await a.Now(), pair.All);
        await b.JoinAsync();
        var lastOk = b.Meta(SyncIdentity.MetaKeys.LastOk);
        var lastError = b.Meta(SyncIdentity.MetaKeys.LastError);
        using var cts = new CancellationTokenSource();
        var embedder = new CancelOnFirstEmbed(cts);

        var result = await new SyncNowService(b.Env(embedder)).RunAsync(cts.Token);

        AssertRefused(result, pair.All, 1, "cancelled", SyncNowService.CancelText);
        Assert.Equal(1, embedder.Calls);
        Assert.Equal(lastOk, b.Meta(SyncIdentity.MetaKeys.LastOk));
        Assert.Equal(lastError, b.Meta(SyncIdentity.MetaKeys.LastError));

        var again = await b.Now();
        Assert.NotEqual("busy", again.Refusal is null ? null : SyncSetup.refusalName(again.Refusal));
        AssertDone(again, pair.All);
        Assert.True(b.Has("c4000007"));
    }

    private sealed class CancelOnFirstEmbed(CancellationTokenSource cts) : IEmbedder
    {
        private readonly FakeEmbedder _inner = new();

        public int Calls { get; private set; }

        public EmbedderDescriptor Descriptor => _inner.Descriptor;

        public float[] Embed(string text)
        {
            if (++Calls == 1)
                cts.Cancel();
            return _inner.Embed(text);
        }
    }

    // ---- an unreadable block ----

    [GitFact]
    public async Task AnUnreadableBlockAfterDone_ExitsZero_WithANote()
    {
        using var pair = await GuardTripped();

        var result = await pair.A.Now(configure: s => s.ReadStatus = (_, _) => SyncReport.unreadable(null, null, "disk I/O error"));

        AssertDone(result, pair.All);
        Assert.Equal(["note: the waiting counts could not be read: disk I/O error"], result.Notes);
        Assert.Contains(HeldLine, result.Lines);
        Assert.DoesNotContain(result.Lines, l => l.StartsWith("waiting for you", StringComparison.Ordinal));
    }

    // ---- the hot limit ----

    [GitFact]
    public async Task AHotMemoryOverTheHotLimit_IsPulledIntoWarm_AndReportedAsColder()
    {
        using var pair = new Pair();
        var (a, b) = (pair.A, pair.B);
        await a.InitAsync();
        var head = "Remember the hot limit test " + Marker + ": ";
        var text = head + new string('h', 80 - head.Length);
        Assert.Equal(80, text.Length);
        a.Insert("a8000008", text, Tier.Hot);
        AssertDone(await a.Now(), pair.All);
        await b.JoinAsync();

        var result = await new SyncNowService(b.Env(hotMax: 50)).RunAsync();

        AssertDone(result, pair.All);
        Assert.Contains("pulled: 1 new, 1 moved to a colder tier", result.Lines);
        Assert.Equal(Tier.Warm, TierOf(b, "a8000008"));
    }

    // ---- credentials (AC 14) ----

    [GitFact]
    public async Task ARemoteWithCredentials_IsNeverInTheReportOrTheNotices()
    {
        const string remote = "https://user:" + Secret + "@127.0.0.1:1/o/r";
        using var now = new NowRig();
        now.SeedJoinedIdentity(remote);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(remote);
        now.Insert("c9000009", "Remember the credentials test " + Marker + ".");

        var result = await now.Now();

        // the clone fails (nothing listens on port 1) after the start line, so the redacting path ran
        AssertRefused(result, [now], 1, "unreachable");
        Assert.Contains("syncing with https://***@127.0.0.1:1/o/r (branch main)...", now.Rig.Reported);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// Retention in the <c>session_start</c> archive pass (sub-spec section 3, call 5, tests 3 and 5): with
/// <c>retention_days</c> set the pass prunes, before ingestion, the sessions whose last activity is before the floor (in
/// batches of 50 under a budget, one checkpoint when rows went) and does not ingest a file last modified before it. A
/// file-backed archive, fixture session files and an embedder that is never ready (the embed step does nothing). In the
/// process-environment collection because the failing-prune test writes to <see cref="Console.Error"/>.
/// </summary>
[Collection("process-environment")]
public sealed class ArchivePassRetentionTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly EmbedBudget NoBudget = new(null, null);
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private const int Days = 30;
    private static readonly DateTimeOffset Floor = Now.AddDays(-Days);

    private readonly IngestHarness _h = new();
    private readonly List<ArchivePass> _passes = new();

    public void Dispose()
    {
        foreach (var p in _passes)
        {
            p.Dispose();
            try { p.WaitIdleAsync().Wait(Wait); } catch { /* best effort */ }
        }
        _h.Dispose();
    }

    private TranscriptTestDb Db => _h.Db;
    private ClaudeFixtureHome Home => _h.Home;

    // ------------------------------------------------------------------
    // Helpers (the construction of ArchivePassTests)
    // ------------------------------------------------------------------

    private static string Iso(DateTimeOffset t) => TranscriptTime.Iso(t);

    private static Core.Config.EmbeddingConfig Embedding() => new(
        "bge-small-en-v1.5", 384,
        FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None,
        FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None);

    private static TranscriptsSettings Settings(int retentionDays) => new(true, string.Empty, null, retentionDays, false);

    /// <summary>An embedder that is never ready: the embed step stops at the gate and builds nothing.</summary>
    private static EmbedderInspectionResult NotReady(Core.Config.EmbeddingConfig cfg, int? threads) =>
        new(null, null, new EmbedderReadiness(false, "test: no model"), "test: no model");

    private TranscriptLocation Location => new(Db.Path, IsMainDatabase: false);

    private ClaudeCodeAdapter Claude() => new(Home.ProjectsDir);

    private ArchivePassContext Context(int retentionDays, IReadOnlyList<ITranscriptAdapter>? adapters = null) =>
        new(Settings(retentionDays), Location, "sqlite", Embedding(), NotReady, () => false,
            () => adapters ?? Array.Empty<ITranscriptAdapter>());

    private ArchivePass Pass(Func<ArchivePassContext?> context, TimeProvider time, ArchivePassOptions? options = null)
    {
        var p = new ArchivePass(context, () => true,
            options ?? new ArchivePassOptions(EmbedBudget: NoBudget, MinInterval: TimeSpan.Zero), time);
        _passes.Add(p);
        return p;
    }

    private static async Task<ArchivePassResult> Run(ArchivePass p)
    {
        p.Kick();
        await p.WaitIdleAsync().WaitAsync(Wait);
        Assert.NotNull(p.Last);
        return p.Last!;
    }

    /// <summary>A stored session whose last activity is <paramref name="ended"/>, with one chunk.</summary>
    private long Stored(string id, DateTimeOffset ended)
    {
        var row = Db.AddSession(IngestHarness.Host, id);
        Db.Exec($"UPDATE tx_session SET started_at = '{Iso(ended.AddHours(-1))}', ended_at = '{Iso(ended)}' WHERE id = {row}");
        Db.AddChunk(row, "chunk of " + id);
        return row;
    }

    private long Sessions(string where = "1 = 1") => Db.Scalar($"SELECT count(*) FROM tx_session WHERE {where}");
    private long PrunedRows() => Db.Scalar("SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND pruned = 1");

    // ------------------------------------------------------------------
    // Tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task RetentionZero_PrunesAndSkipsNothing()
    {
        Stored("old-1", Now.AddDays(-400));
        var s = Home.Place("decision", _h.Cwd, "old-file");
        Home.SetMtime(s, Now.AddDays(-400));
        var clock = new ManualTimeProvider(Now);

        var result = await Run(Pass(() => Context(0, new ITranscriptAdapter[] { Claude() }), clock));

        Assert.Equal(ArchivePass.OutcomeDone, result.Outcome);
        Assert.Null(result.LastPrune);
        Assert.Equal(1, Sessions("host_session_id = 'old-1'"));
        Assert.Equal(1, Sessions("host_session_id = 'old-file'"));
        Assert.Equal(0, PrunedRows());
    }

    [Fact]
    public async Task NothingToPrune_NoCheckpoint()
    {
        Stored("recent-1", Now.AddDays(-1));
        var clock = new ManualTimeProvider(Now);

        var result = await Run(Pass(() => Context(Days), clock));

        Assert.NotNull(result.LastPrune);
        Assert.Equal(0, result.LastPrune!.Sessions);
        Assert.False(result.LastPrune.Checkpointed);
        Assert.Equal(1, Sessions());
        Assert.Equal(0, PrunedRows());
    }

    [Fact]
    public async Task Backlog120_PrunedInOnePass_ThreeBatchesOneCheckpoint()
    {
        for (var i = 0; i < 120; i++)
            Stored("bulk-" + i.ToString(CultureInfo.InvariantCulture), Floor.AddDays(-1 - i));
        var clock = new ManualTimeProvider(Now);

        var result = await Run(Pass(() => Context(Days), clock));

        var prune = result.LastPrune;
        Assert.NotNull(prune);
        Assert.Equal(120, prune!.Sessions);
        Assert.Equal(120, prune.Chunks);
        Assert.Equal(3, prune.Batches);
        Assert.True(prune.Checkpointed);
        Assert.True(prune.WalTruncated);
        Assert.Equal(0, prune.Left);
        Assert.Equal(0, Sessions());
        Assert.Equal(120, PrunedRows());
    }

    [Fact]
    public async Task BudgetRunsOut_RestLeftToNextPass()
    {
        for (var i = 0; i < 120; i++)
            Stored("bulk-" + i.ToString(CultureInfo.InvariantCulture), Floor.AddDays(-1 - i));
        var clock = new ManualTimeProvider(Now);
        var pass = Pass(() => Context(Days), clock,
            new ArchivePassOptions(EmbedBudget: NoBudget, RetentionBudget: TimeSpan.Zero));

        var first = await Run(pass);
        Assert.Equal(50, first.LastPrune!.Sessions);
        Assert.Equal(1, first.LastPrune.Batches);
        Assert.Equal(70, first.LastPrune.Left);
        Assert.Equal(70, Sessions());

        // Within the minimum interval no pass runs; past it the next one prunes the next batch.
        pass.Kick();
        await pass.WaitIdleAsync().WaitAsync(Wait);
        Assert.Equal(70, Sessions());

        clock.Advance(ArchivePass.DefaultMinInterval + TimeSpan.FromMinutes(1));
        var second = await Run(pass);
        Assert.Equal(50, second.LastPrune!.Sessions);
        Assert.Equal(20, second.LastPrune.Left);
        Assert.Equal(20, Sessions());
    }

    [Fact]
    public async Task OldFile_NotIngested_RecentSessionUntouched()
    {
        var recent = Stored("recent-1", Now.AddDays(-1));
        var old = Home.Place("decision", _h.Cwd, "old-file");
        Home.SetMtime(old, Floor.AddDays(-1));
        var adapter = _h.Adapter();
        var before = ArchiveSnapshot.Read(Db.Path, includeIds: true);
        var clock = new ManualTimeProvider(Now);

        var result = await Run(Pass(() => Context(Days, new ITranscriptAdapter[] { adapter }), clock));

        Assert.Equal(ArchivePass.OutcomeDone, result.Outcome);
        Assert.Equal(0, result.SessionsIngested);
        Assert.Equal(0, adapter.ReadHeadCalls);
        Assert.Equal(0, Sessions("host_session_id = 'old-file'"));
        Assert.Equal(0, PrunedRows());
        IngestHarness.AssertSame(before, ArchiveSnapshot.Read(Db.Path, includeIds: true), "the recent session");
        Assert.Equal(1, Sessions($"id = {recent}"));
    }

    [Fact]
    public async Task Retention_ActiveSessionArchivedBeforeFloor_KeepsRecordsAfterFloor()
    {
        // Review Focus 1: archived with its last activity before the floor, then written again after it.
        var now = Home.BaseTime.AddDays(40);
        var floor = now.AddDays(-Days);   // BaseTime + 10 days
        var s = Home.Place("decision", _h.Cwd, "active-1");
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);
        Assert.True(string.CompareOrdinal(Db.Text("SELECT ended_at FROM tx_session WHERE host_session_id = 'active-1'"), Iso(floor)) < 0);

        Home.AppendExchange(s, "A question after the floor. zqxkeep1", "An answer after the floor. zqxkeep2", 20 * 86400);
        Home.SetMtime(s, Home.BaseTime.AddDays(20).AddSeconds(5));
        var clock = new ManualTimeProvider(now);

        var result = await Run(Pass(() => Context(Days, new ITranscriptAdapter[] { Claude() }), clock));

        Assert.Equal(ArchivePass.OutcomeDone, result.Outcome);
        Assert.Equal(1, result.LastPrune!.Sessions);
        Assert.Equal(1, result.SessionsIngested);
        Assert.Equal(Iso(floor), Db.Text("SELECT at FROM tx_forgotten WHERE host_session_id = 'active-1' AND pruned = 1"));
        var contents = IngestHarness.Contents(Db);
        Assert.Contains(contents, c => c.Contains("zqxkeep1"));
        Assert.Contains(contents, c => c.Contains("zqxkeep2"));
        Assert.DoesNotContain(contents, c => c.Contains("Please look at the schema migration"));
        Assert.Equal(Iso(floor), Db.Text("SELECT built_under_cutoff FROM tx_session WHERE host_session_id = 'active-1'"));
        Assert.Equal(Iso(Home.BaseTime.AddDays(20)), Db.Text("SELECT started_at FROM tx_session WHERE host_session_id = 'active-1'"));
    }

    [Fact]
    public async Task Retention_WritesPrunedRows()
    {
        Stored("old-1", Floor.AddDays(-3));
        Stored("old-2", Floor.AddSeconds(-1));
        Stored("kept", Floor.AddSeconds(1));
        var clock = new ManualTimeProvider(Now);

        var result = await Run(Pass(() => Context(Days), clock));

        Assert.Equal(2, result.LastPrune!.Sessions);
        Assert.Equal(1, Sessions());
        Assert.Equal(1, Sessions("host_session_id = 'kept'"));
        Assert.Equal(2, PrunedRows());
        foreach (var id in new[] { "old-1", "old-2" })
            Assert.Equal(Iso(Floor), Db.Text($"SELECT at FROM tx_forgotten WHERE host_session_id = '{id}' AND pruned = 1"));
        Assert.False(Db.Store.IsExcluded(IngestHarness.Host, "old-1", null, null));
    }

    [Fact]
    public async Task PruneThrows_PassStillIngests()
    {
        Stored("old-1", Floor.AddDays(-3));
        Db.Exec("CREATE TRIGGER test_no_session_delete BEFORE DELETE ON tx_session BEGIN SELECT RAISE(ABORT, 'test'); END");
        var s = Home.Place("decision", _h.Cwd, "new-file");
        Home.SetMtime(s, Now.AddDays(-1));
        var clock = new ManualTimeProvider(Now);

        var result = await Run(Pass(() => Context(Days, new ITranscriptAdapter[] { Claude() }), clock));

        Assert.Equal(ArchivePass.OutcomeDone, result.Outcome);
        Assert.Null(result.LastPrune);
        Assert.Equal(1, result.SessionsIngested);
        Assert.Equal(1, Sessions("host_session_id = 'old-1'"));
        Assert.Equal(1, Sessions("host_session_id = 'new-file'"));
        Assert.Equal(0, PrunedRows());
    }

    [Fact]
    public async Task PrunedSession_HostFilePresent_PassStoresNothing()
    {
        // Every record of the file is before the floor while the file itself was touched after it.
        var now = Home.BaseTime.AddDays(40);
        var s = Home.Place("decision", _h.Cwd, "pruned-1");
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);
        Home.SetMtime(s, now.AddDays(-1));
        var clock = new ManualTimeProvider(now);
        var pass = Pass(() => Context(Days, new ITranscriptAdapter[] { Claude() }), clock);

        var first = await Run(pass);
        Assert.Equal(1, first.LastPrune!.Sessions);
        Assert.Equal(0, first.SessionsIngested);
        Assert.Equal(0, Sessions());
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_chunk"));

        var second = await Run(pass);
        Assert.Equal(0, second.LastPrune!.Sessions);
        Assert.Equal(0, second.SessionsIngested);
        Assert.Equal(0, Sessions());
        Assert.Equal(1, PrunedRows());
    }
}

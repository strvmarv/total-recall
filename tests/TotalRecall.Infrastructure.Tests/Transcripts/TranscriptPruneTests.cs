using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// <see cref="ITranscriptStore.PruneOlderThan"/> and <see cref="ITranscriptStore.CountOlderThan"/> (sub-spec section 2,
/// calls 2 and 3, test 2): exactly the sessions whose last activity is before the cutoff go, with their chunks, text
/// index entries and vectors; each leaves a pruned row whose <c>at</c> is the cutoff; batches of 50 and a budget.
/// </summary>
public sealed class TranscriptPruneTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset OlderThan = Now.AddDays(-30);
    private static readonly EmbedGateResult Ready = new(EmbedState.Ready, "ready");

    private readonly TranscriptTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static string Iso(DateTimeOffset t) => TranscriptTime.Iso(t);

    private long Session(string id, DateTimeOffset? ended = null, DateTimeOffset? started = null, long? mtimeMs = null,
        string kind = "interactive")
    {
        var row = _db.AddSession("claude-code", id, kind: kind);
        _db.Exec("UPDATE tx_session SET " +
                 $"ended_at = {Lit(ended)}, started_at = {Lit(started)}, " +
                 $"source_mtime = {(mtimeMs is { } m ? m.ToString(CultureInfo.InvariantCulture) : "NULL")} " +
                 $"WHERE id = {row}");
        return row;
    }

    private static string Lit(DateTimeOffset? t) => t is { } v ? "'" + Iso(v) + "'" : "NULL";

    private long Sessions(string where = "1 = 1") => _db.Scalar($"SELECT count(*) FROM tx_session WHERE {where}");

    private void EmbedAll()
    {
        var embedder = new RecordingEmbedder("local", 384);
        var d = embedder.Descriptor;
        new TranscriptEmbedWorker(_db.Store, embedder, new ManualTimeProvider(Now), "host-a", 100, (_, _) => true)
            .Run(Ready, new ArchiveFingerprint(d.Provider, d.Model, d.Revision, d.Dimensions), new EmbedBudget(null, null),
                CancellationToken.None);
    }

    private static List<string> Without(IEnumerable<string> rows, params string[] ids) =>
        rows.Where(r => !ids.Any(id => r.Contains("host_session_id=" + id + " ", StringComparison.Ordinal)
                                      || r.Contains("session_host_id=" + id + " ", StringComparison.Ordinal))).ToList();

    // ------------------------------------------------------------------

    [Fact]
    public void Prune_ExactlyOlderSessions_ChunksFtsVectorsGo_OthersUnchanged()
    {
        var old1 = Session("old-1", ended: OlderThan.AddDays(-5));
        var old2 = Session("old-2", started: OlderThan.AddDays(-1));
        var keep1 = Session("keep-1", ended: OlderThan.AddDays(1));
        var keep2 = Session("keep-2", started: OlderThan.AddDays(-9), ended: OlderThan.AddHours(1));
        var prunedChunks = new List<long>
        {
            _db.AddChunk(old1, "zqxoldwordone first"),
            _db.AddChunk(old1, "zqxoldwordone second", exchangeStart: 1),
            _db.AddChunk(old2, "zqxoldwordtwo only"),
        };
        _db.AddChunk(keep1, "kept text one");
        _db.AddChunk(keep2, "kept text two");
        EmbedAll();
        Assert.Equal(5, _db.Scalar("SELECT count(*) FROM tx_chunk_vec"));

        var before = ArchiveSnapshot.Read(_db.Path);
        var result = _db.Store.PruneOlderThan(OlderThan, null);
        var after = ArchiveSnapshot.Read(_db.Path);

        Assert.Equal(2, result.Sessions);
        Assert.Equal(3, result.Chunks);
        Assert.Equal(0, result.Left);
        Assert.True(result.WalTruncated);
        Assert.Equal(Without(before.Sessions, "old-1", "old-2"), after.Sessions);
        Assert.Equal(Without(before.Chunks, "old-1", "old-2"), after.Chunks);
        Assert.Equal(2, after.Sessions.Count);
        Assert.Equal(0, _db.Scalar("SELECT count(*) FROM tx_chunk_fts WHERE tx_chunk_fts MATCH 'zqxoldwordone'"));
        Assert.Equal(0, _db.Scalar("SELECT count(*) FROM tx_chunk_fts WHERE tx_chunk_fts MATCH 'zqxoldwordtwo'"));
        Assert.Equal(1, _db.Scalar("SELECT count(*) FROM tx_chunk_fts WHERE tx_chunk_fts MATCH 'one'"));
        Assert.Equal(0, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE rowid IN ({string.Join(",", prunedChunks)})"));
        Assert.Equal(2, _db.Scalar("SELECT count(*) FROM tx_chunk_vec"));
    }

    [Fact]
    public void Prune_EqualToOlderThan_Stays()
    {
        Session("equal", ended: OlderThan);
        Session("tick-before", ended: OlderThan.AddTicks(-10));

        var result = _db.Store.PruneOlderThan(OlderThan, null);

        Assert.Equal(1, result.Sessions);
        Assert.Equal(1, Sessions("host_session_id = 'equal'"));
        Assert.Equal(0, Sessions("host_session_id = 'tick-before'"));
    }

    [Theory]
    [InlineData(-1, null, null, true)]    // ended old
    [InlineData(1, -1, null, false)]      // ended recent wins over an old start
    [InlineData(null, -1, null, true)]    // no end: the start
    [InlineData(null, 1, -1, false)]      // a start wins over an old mtime
    [InlineData(null, null, -1, true)]    // neither: the mtime
    [InlineData(null, null, 1, false)]
    public void Prune_LastActivity_EndedElseStartedElseMtime(int? endedDays, int? startedDays, int? mtimeDays, bool pruned)
    {
        Session("s",
            ended: endedDays is { } e ? OlderThan.AddDays(e) : null,
            started: startedDays is { } st ? OlderThan.AddDays(st) : null,
            mtimeMs: mtimeDays is { } m ? OlderThan.AddDays(m).ToUnixTimeMilliseconds() : null);

        Assert.Equal(pruned ? 1 : 0, _db.Store.CountOlderThan(OlderThan).Sessions);
        var result = _db.Store.PruneOlderThan(OlderThan, null);

        Assert.Equal(pruned ? 1 : 0, result.Sessions);
        Assert.Equal(pruned ? 0 : 1, Sessions());
    }

    [Fact]
    public void Prune_NoActivityNoMtime_NeverPruned()
    {
        var id = Session("timeless");
        _db.AddChunk(id, "no time at all");

        var count = _db.Store.CountOlderThan(DateTimeOffset.MaxValue);
        var result = _db.Store.PruneOlderThan(DateTimeOffset.MaxValue, null);
        var again = _db.Store.PruneOlderThan(Now.AddYears(100), TimeSpan.Zero);

        Assert.Equal(0, count.Sessions);
        Assert.Equal(0, result.Sessions);
        Assert.Equal(0, again.Sessions);
        Assert.Equal(1, Sessions());
        Assert.Equal(0, _db.Scalar("SELECT count(*) FROM tx_forgotten"));
    }

    [Fact]
    public void Prune_MinValueAndIntMaxRetention_NothingNoThrow()
    {
        Session("ancient", ended: new DateTimeOffset(1970, 1, 2, 0, 0, 0, TimeSpan.Zero));
        Session("ancient-mtime", mtimeMs: 0);

        Assert.True(TranscriptRetention.TryParseAge("9999y", out var age));
        var huge = TranscriptRetention.OlderThan(Now, age);
        var floor = TranscriptRetention.Floor(Now, int.MaxValue)!.Value;

        foreach (var cutoff in new[] { huge, floor, DateTimeOffset.MinValue })
        {
            Assert.Equal(0, _db.Store.CountOlderThan(cutoff).Sessions);
            var result = _db.Store.PruneOlderThan(cutoff, TimeSpan.FromSeconds(3));
            Assert.Equal(0, result.Sessions);
            Assert.True(result.WalTruncated);
        }
        Assert.Equal(2, Sessions());
    }

    [Fact]
    public void Prune_WritesPrunedRows_AtIsOlderThan()
    {
        Session("p1", ended: OlderThan.AddDays(-2));
        Session("p2", started: OlderThan.AddDays(-3));

        _db.Store.PruneOlderThan(OlderThan, null);

        Assert.Equal(2, _db.Scalar(
            $"SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND pruned = 1 AND at = '{Iso(OlderThan)}' " +
            "AND host = 'claude-code' AND host_session_id IN ('p1', 'p2') AND project_key IS NULL AND roots IS NULL"));
        Assert.Equal(Iso(OlderThan), _db.Store.SessionCutoff("claude-code", "p1"));
        Assert.False(_db.Store.IsExcluded("claude-code", "p1", null, null));
        Assert.Equal(2, _db.Store.Status().PrunedSessions);
        Assert.Empty(_db.Store.Status().ForgottenSessions);
    }

    [Fact]
    public void Prune_ExistingPrunedRow_CutoffMovesToTheNewPrune()
    {
        _db.Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) " +
                 $"VALUES ('session', 'claude-code', 'again', '{Iso(OlderThan.AddDays(-100))}', 1)");
        Session("again", ended: OlderThan.AddDays(-1));

        _db.Store.PruneOlderThan(OlderThan, null);

        Assert.Equal(Iso(OlderThan), _db.Store.SessionCutoff("claude-code", "again"));
        Assert.Equal(1, _db.Scalar("SELECT count(*) FROM tx_forgotten"));
    }

    [Fact]
    public void Prune_ExistingForgottenRow_NotDowngraded()
    {
        var at = Iso(Now.AddDays(-1));
        _db.Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) " +
                 $"VALUES ('session', 'claude-code', 'raced', '{at}', 0)");
        Session("raced", ended: OlderThan.AddDays(-1));

        var result = _db.Store.PruneOlderThan(OlderThan, null);

        Assert.Equal(1, result.Sessions);
        Assert.Equal(0, Sessions());
        Assert.Equal(0, _db.Scalar("SELECT pruned FROM tx_forgotten WHERE host_session_id = 'raced'"));
        Assert.Equal(at, _db.Text("SELECT at FROM tx_forgotten WHERE host_session_id = 'raced'"));
        Assert.True(_db.Store.IsExcluded("claude-code", "raced", null, null));
    }

    [Fact]
    public void Prune_ZeroBudget_OneBatch_LeftReported()
    {
        for (var i = 0; i < 120; i++)
            Session("bulk-" + i.ToString(CultureInfo.InvariantCulture), ended: OlderThan.AddDays(-1 - i));

        var result = _db.Store.PruneOlderThan(OlderThan, TimeSpan.Zero);

        Assert.Equal(50, result.Sessions);
        Assert.Equal(70, result.Left);
        Assert.Equal(1, result.Batches);
        Assert.True(result.Checkpointed);
        Assert.Equal(70, Sessions());

        var rest = _db.Store.PruneOlderThan(OlderThan, null);
        Assert.Equal(70, rest.Sessions);
        Assert.Equal(0, rest.Left);
        Assert.Equal(2, rest.Batches);
        Assert.Equal(120, _db.Scalar("SELECT count(*) FROM tx_forgotten WHERE pruned = 1"));
    }

    [Fact]
    public void Prune_NothingOlder_NoCheckpoint()
    {
        Session("recent", ended: Now.AddDays(-1));

        var result = _db.Store.PruneOlderThan(OlderThan, TimeSpan.FromSeconds(3));

        Assert.Equal(0, result.Sessions);
        Assert.Equal(0, result.Batches);
        Assert.Equal(0, result.Left);
        Assert.False(result.Checkpointed);
        Assert.True(result.WalTruncated);
        Assert.Null(result.Warning);
    }

    [Fact]
    public void Prune_WalTruncated_PlantedTextGone()
    {
        var planted = "zqxplanted" + Guid.NewGuid().ToString("N");
        var old = Session("leaky", ended: OlderThan.AddDays(-3));
        _db.AddChunk(old, "before " + planted + " after");
        var keep = Session("clean", ended: Now);
        _db.AddChunk(keep, "nothing to see");
        LeakScan.AssertStored(_db.Path, planted);

        var result = _db.Store.PruneOlderThan(OlderThan, null);

        Assert.True(result.Checkpointed);
        Assert.True(result.WalTruncated);
        LeakScan.AssertNotStored(_db.Path, planted);
    }

    [Fact]
    public void Prune_BlockedCheckpoint_ReportsWarning()
    {
        Session("blocked", ended: OlderThan.AddDays(-3));
        using var reader = _db.Connect();
        using var tx = reader.BeginTransaction(deferred: true);
        using (var cmd = reader.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM tx_chunk";
            cmd.ExecuteScalar();
        }

        var result = _db.Store.PruneOlderThan(OlderThan, null);

        Assert.Equal(1, result.Sessions);
        Assert.True(result.Checkpointed);
        Assert.False(result.WalTruncated);
        Assert.Contains("write-ahead log", result.Warning);
        tx.Rollback();
    }

    [Fact]
    public void CountOlderThan_SessionsChunksInteractive()
    {
        var a = Session("a", ended: OlderThan.AddDays(-1));
        var b = Session("b", ended: OlderThan.AddDays(-2), kind: "automated");
        var c = Session("c", ended: Now);
        _db.AddChunk(a, "one");
        _db.AddChunk(a, "two", exchangeStart: 1);
        _db.AddChunk(b, "three");
        _db.AddChunk(c, "four");

        var count = _db.Store.CountOlderThan(OlderThan);

        Assert.Equal(new PruneCount(2, 3, 1), count);
        Assert.Equal(3, Sessions());
    }
}

/// <summary>A prune with the host's file still present, and a prune followed by a resume and a forget (test 2).</summary>
public sealed class TranscriptPruneIngestTests : IDisposable
{
    private const string Host = IngestHarness.Host;

    private readonly IngestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private TranscriptTestDb Db => _h.Db;
    private ClaudeFixtureHome Home => _h.Home;

    private BackfillSummary Backfill() =>
        new TranscriptBackfill(Db.Store, new ClaudeCodeAdapter(Home.ProjectsDir), new ProjectResolver(), _h.UserHome)
            .Run(CancellationToken.None);

    [Fact]
    public void Prune_HostFilePresent_BackfillStoresNothing()
    {
        var s = Home.Place("decision", _h.Cwd, "pruned-present");
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);
        Assert.Equal(1, _h.Sessions(Db));

        var result = Db.Store.PruneOlderThan(Home.BaseTime.AddDays(1), null);
        Assert.Equal(1, result.Sessions);

        Backfill();
        Backfill();

        Assert.Equal(0, _h.Sessions(Db));
        Assert.Equal(0, _h.Chunks(Db));
        Assert.Equal(TranscriptTime.Iso(Home.BaseTime.AddDays(1)), Db.Store.SessionCutoff(Host, s.Id));
    }

    [Fact]
    public void Prune_ThenResume_ThenForgetSession_RowPrunedZero_BackfillStoresNothing()
    {
        var s = Home.Place("decision", _h.Cwd, "pruned-resumed");
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);
        Db.Store.PruneOlderThan(Home.BaseTime.AddDays(1), null);
        Home.AppendExchange(s, "A question after the prune. zqxresume1", "An answer. zqxresume2", 2 * 86400);

        var forgot = Db.Store.ForgetSession(Host, s.Id);
        Assert.Equal(0, forgot.Sessions);

        Assert.Equal(0, Db.Scalar($"SELECT pruned FROM tx_forgotten WHERE host_session_id = '{s.Id}'"));
        Assert.Null(Db.Store.SessionCutoff(Host, s.Id));

        Backfill();

        Assert.Equal(0, _h.Sessions(Db));
        Assert.Equal(0, _h.Chunks(Db));
    }
}

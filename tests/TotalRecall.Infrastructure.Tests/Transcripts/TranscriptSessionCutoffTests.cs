using System;
using System.IO;
using System.Linq;
using System.Threading;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// A pruned session's record cutoff in ingestion (sub-spec section 2, "What the cutoff does to ingestion") and the
/// retention floor's file rule (section 3): the effective cutoff is the later of the global and the session's, and a
/// file last modified before the floor is not opened.
/// </summary>
public sealed class TranscriptSessionCutoffTests : IDisposable
{
    private const string Host = IngestHarness.Host;

    private readonly IngestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private TranscriptTestDb Db => _h.Db;
    private ClaudeFixtureHome Home => _h.Home;

    private static string Iso(DateTimeOffset t) => TranscriptTime.Iso(t);

    private static void Pruned(TranscriptTestDb db, string id, DateTimeOffset at) =>
        db.Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) " +
                $"VALUES ('session', '{Host}', '{id}', '{Iso(at)}', 1)");

    private string? Col(TranscriptTestDb db, string column, string id) =>
        db.Text($"SELECT CAST({column} AS TEXT) FROM tx_session WHERE host_session_id = '{id}'");

    private TranscriptIngester Ingester(ITranscriptStore store, ITranscriptAdapter adapter, DateTimeOffset? floor) =>
        new(store, adapter, new ProjectResolver(), _h.UserHome, floor);

    // ------------------------------------------------------------------
    // The session cutoff
    // ------------------------------------------------------------------

    [Fact]
    public void PrunedRow_FileUnchanged_StoresNothing()
    {
        var s = Home.Place("decision", _h.Cwd, "pruned-same");
        Home.SetMtime(s, Home.BaseTime.AddSeconds(30));
        Pruned(Db, s.Id, Home.BaseTime.AddHours(1));

        var adapter = _h.Adapter();
        var result = _h.Ingest(Db, s, adapter);

        Assert.Equal(SessionIngestStatus.Excluded, result.Status);
        Assert.Equal(0, adapter.ReadRecordsCalls);
        Assert.Equal(0, _h.Sessions(Db));
        Assert.Equal(0, _h.Chunks(Db));
    }

    [Fact]
    public void PrunedRow_FileTouchedNothingNewer_StoresNothing()
    {
        var s = Home.Place("decision", _h.Cwd, "pruned-touched");
        Home.SetMtime(s, Home.BaseTime.AddHours(2));
        Pruned(Db, s.Id, Home.BaseTime.AddHours(1));

        _h.Ingest(Db, s);

        Assert.Equal(0, _h.Sessions(Db));
        Assert.Equal(0, _h.Chunks(Db));
    }

    [Fact]
    public void PrunedRow_TailAppended_StoresOnlyTail_EqualToFreshIngestOfTail()
    {
        var s = Home.Place("decision", _h.Cwd, "pruned-tail");
        var before = File.ReadAllBytes(s.Path);
        Pruned(Db, s.Id, Home.BaseTime.AddHours(1));
        Home.AppendExchange(s, "A question after the prune. zqxtail1", "An answer after the prune. zqxtail2", 2 * 3600);
        Home.AppendExchange(s, "Another question after the prune. zqxtail3", "Another answer. zqxtail4", 3 * 3600);
        var after = File.ReadAllBytes(s.Path);

        var result = _h.Ingest(Db, s);

        Assert.Equal(SessionIngestStatus.New, result.Status);
        var contents = IngestHarness.Contents(Db);
        Assert.Contains(contents, c => c.Contains("zqxtail1"));
        Assert.Contains(contents, c => c.Contains("zqxtail4"));
        foreach (var gone in new[] { "Please look at the schema migration", "zqxqueued" })
            Assert.DoesNotContain(contents, c => c.Contains(gone));
        Assert.Equal(Iso(Home.BaseTime.AddHours(1)), Col(Db, "built_under_cutoff", s.Id));
        Assert.Equal(Iso(Home.BaseTime.AddHours(2)), Col(Db, "started_at", s.Id));

        // The same id and directory in another home whose file holds only the appended records.
        using var other = new ClaudeFixtureHome();
        var tailOnly = other.Place("decision", _h.Cwd, s.Id);
        other.Write(tailOnly, after[before.Length..]);
        var fresh = _h.NewDb();
        var freshResult = new TranscriptIngester(fresh.Store, new ClaudeCodeAdapter(other.ProjectsDir), new ProjectResolver(), _h.UserHome)
            .IngestSession(IngestHarness.Stat(tailOnly), CancellationToken.None);
        Assert.Equal(SessionIngestStatus.New, freshResult.Status);
        Assert.Equal(IngestHarness.Contents(fresh), contents);
    }

    [Fact]
    public void PrunedRow_RecordWithoutTimestamp_Dropped()
    {
        var s = Home.Place("decision", _h.Cwd, "pruned-nots");
        Pruned(Db, s.Id, Home.BaseTime.AddHours(1));
        Home.AppendExchange(s, "A question after the prune. zqxts1", "An answer after the prune. zqxts2", 2 * 3600);
        Home.AppendLine(s,
            "{\"parentUuid\":null,\"isSidechain\":false,\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":" +
            "\"A question with no time. zqxnots\"},\"origin\":{\"kind\":\"human\"},\"uuid\":\"" + Guid.NewGuid() + "\"," +
            "\"userType\":\"external\",\"entrypoint\":\"cli\",\"cwd\":" + System.Text.Json.JsonSerializer.Serialize(_h.Cwd) +
            ",\"sessionId\":\"" + s.Id + "\",\"version\":\"2.1.0\",\"gitBranch\":\"main\"}");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);

        var contents = IngestHarness.Contents(Db);
        Assert.Contains(contents, c => c.Contains("zqxts1"));
        Assert.DoesNotContain(contents, c => c.Contains("zqxnots"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GlobalAndSessionCutoff_LaterApplies(bool sessionLater)
    {
        var s = Home.Place("straddle", _h.Cwd, sessionLater ? "both-session" : "both-global");
        Home.SetMtime(s, Home.BaseTime.AddDays(1));
        var earlier = Home.BaseTime.AddSeconds(30);
        var later = Home.BaseTime.AddSeconds(70);
        var global = sessionLater ? earlier : later;
        var session = sessionLater ? later : earlier;
        Db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{Iso(global)}')");
        Pruned(Db, s.Id, session);

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);

        var contents = IngestHarness.Contents(Db);
        foreach (var gone in new[] { "zqxstraddle1", "zqxstraddle2", "zqxstraddle3", "zqxstraddle4" })
            Assert.DoesNotContain(contents, c => c.Contains(gone));
        Assert.Contains(contents, c => c.Contains("zqxstraddle5"));
        Assert.Contains(contents, c => c.Contains("zqxstraddle6"));
        Assert.Equal(Iso(later), Col(Db, "built_under_cutoff", s.Id));

        // A second pass over the same file is unchanged: the stored cutoff is the effective one.
        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.Unchanged, _h.Ingest(Db, s, adapter).Status);
        Assert.Equal(0, adapter.ReadRecordsCalls);
    }

    [Fact]
    public void Unforget_NextIngest_WholeFileBack()
    {
        var s = Home.Place("straddle", _h.Cwd, "unprune-1");
        Home.SetMtime(s, Home.BaseTime.AddDays(1));
        Pruned(Db, s.Id, Home.BaseTime.AddSeconds(50));
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(Db, s).Status);
        Assert.DoesNotContain(IngestHarness.Contents(Db), c => c.Contains("zqxstraddle1"));

        Assert.True(Db.Store.UnforgetSession(Host, s.Id));
        var result = _h.Ingest(Db, s);

        Assert.Equal(SessionIngestStatus.Updated, result.Status);
        var contents = IngestHarness.Contents(Db);
        for (var i = 1; i <= 6; i++)
            Assert.Contains(contents, c => c.Contains("zqxstraddle" + i));
        Assert.Null(Col(Db, "built_under_cutoff", s.Id));
        IngestHarness.AssertSame(_h.Once(s), ArchiveSnapshot.Read(Db.Path));
    }

    [Fact]
    public void PruneRacingIngest_NoChunkAtOrBeforeCutoff()
    {
        var s = Home.Place("straddle", _h.Cwd, "race-1");
        Home.SetMtime(s, Home.BaseTime.AddDays(1));
        var cutoff = Home.BaseTime.AddSeconds(70);   // between zqxstraddle4 (T+60) and zqxstraddle5 (T+90)

        var store = new DecoratingTranscriptStore(Db.Store);
        var calls = 0;
        store.BeforeApplyIngest = _ =>
        {
            if (++calls == 1)
                Pruned(Db, s.Id, cutoff);
        };
        var result = _h.Ingester(store, _h.Adapter()).IngestSession(IngestHarness.Stat(s), CancellationToken.None);

        Assert.Equal(2, calls);   // the first write found the prune and was stale; the second applied
        Assert.Equal(SessionIngestStatus.New, result.Status);
        var times = new System.Collections.Generic.List<string>();
        using (var conn = Db.Connect())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT ts FROM tx_chunk";
            using var r = cmd.ExecuteReader();
            while (r.Read()) times.Add(r.GetString(0));
        }
        Assert.NotEmpty(times);
        foreach (var ts in times)
        {
            Assert.True(TranscriptTime.TryParse(ts, out var t), "unreadable ts " + ts);
            Assert.True(t > cutoff, "a chunk at or before the cutoff was stored: " + ts);
        }
        Assert.Equal(Iso(cutoff), Col(Db, "built_under_cutoff", s.Id));
        Assert.DoesNotContain(IngestHarness.Contents(Db), c => c.Contains("zqxstraddle4"));
    }

    // ------------------------------------------------------------------
    // The retention floor
    // ------------------------------------------------------------------

    [Fact]
    public void RetentionFloor_OlderFile_ExcludedWithoutReadingTheHead()
    {
        var s = Home.Place("decision", _h.Cwd, "floor-old");
        Home.SetMtime(s, Home.BaseTime);

        var adapter = _h.Adapter();
        var result = Ingester(Db.Store, adapter, Home.BaseTime.AddDays(1))
            .IngestSession(IngestHarness.Stat(s), CancellationToken.None);

        Assert.Equal(SessionIngestStatus.Excluded, result.Status);
        Assert.Equal(0, adapter.ReadHeadCalls);
        Assert.Equal(0, adapter.ReadRecordsCalls);
        Assert.Equal(0, adapter.IsLineStartCalls);
        Assert.Equal(0, _h.Sessions(Db));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void RetentionFloor_RecentFile_Ingested(int msAfterFloor)
    {
        var s = Home.Place("decision", _h.Cwd, "floor-recent-" + msAfterFloor);
        var floor = Home.BaseTime.AddDays(1);
        Home.SetMtime(s, floor.AddMilliseconds(msAfterFloor));

        var result = Ingester(Db.Store, _h.Adapter(), floor).IngestSession(IngestHarness.Stat(s), CancellationToken.None);

        Assert.Equal(SessionIngestStatus.New, result.Status);
        Assert.Equal(1, _h.Sessions(Db));
    }

    [Fact]
    public void RetentionFloor_MinValue_NothingSkipped()
    {
        var s = Home.Place("decision", _h.Cwd, "floor-min");
        Home.SetMtime(s, Home.BaseTime);

        var result = Ingester(Db.Store, _h.Adapter(), DateTimeOffset.MinValue)
            .IngestSession(IngestHarness.Stat(s), CancellationToken.None);

        Assert.Equal(SessionIngestStatus.New, result.Status);
    }

    [Fact]
    public void RetentionFloor_Null_NothingSkipped()
    {
        var s = Home.Place("decision", _h.Cwd, "floor-null");
        Home.SetMtime(s, Home.BaseTime);

        var result = Ingester(Db.Store, _h.Adapter(), null).IngestSession(IngestHarness.Stat(s), CancellationToken.None);

        Assert.Equal(SessionIngestStatus.New, result.Status);
        Assert.Equal(1, _h.Sessions(Db));
    }

    [Fact]
    public void RetentionFloor_PassedToBackfill()
    {
        var old = Home.Place("decision", _h.Cwd, "bf-old");
        Home.SetMtime(old, Home.BaseTime);
        var recent = Home.Place("straddle", _h.Cwd, "bf-recent");
        Home.SetMtime(recent, Home.BaseTime.AddDays(3));

        var summary = new TranscriptBackfill(Db.Store, new ClaudeCodeAdapter(Home.ProjectsDir), new ProjectResolver(),
            _h.UserHome, Home.BaseTime.AddDays(1)).Run(CancellationToken.None);

        Assert.Equal(1, summary.New);
        Assert.Equal(1, summary.Excluded);
        Assert.Equal("1", Db.Text("SELECT CAST(count(*) AS TEXT) FROM tx_session WHERE host_session_id = 'bf-recent'"));
    }
}

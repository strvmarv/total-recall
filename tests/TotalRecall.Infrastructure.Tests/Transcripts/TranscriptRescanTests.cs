using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Eval;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// <see cref="ITranscriptStore.Rescan"/> (retention spec section 4, test 6): chunks below the current redaction version
/// get the current redaction applied to their spans, the text index and the vector follow a changed text, every
/// scanned chunk gets the current version, titles are redacted, and the run ends with the truncating checkpoint.
/// </summary>
public sealed class TranscriptRescanTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmbedGateResult Ready = new(EmbedState.Ready, "ready");
    private static readonly FakeSecrets Fakes = new(23);
    private static readonly string Token = Fakes.Get("github-token");
    private const string TokenMarker = "[redacted:token]";

    private readonly TranscriptTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static string Header(string key = "owner/repo") =>
        TranscriptChunker.Header("claude-code", "abcd1234", key, "2026-01-01", "interactive", "dialogue", 0, 0);

    private static string Chunk(string body) => Header() + "\n\n" + body;

    // The token's word as the text index splits it (the part after "ghp_").
    private static string TokenWord => Token[(Token.IndexOf('_') + 1)..];

    private void EmbedAll()
    {
        var embedder = new RecordingEmbedder("local", 384);
        var d = embedder.Descriptor;
        new TranscriptEmbedWorker(_db.Store, embedder, new ManualTimeProvider(Now), "host-a", 100, (_, _) => true)
            .Run(Ready, new ArchiveFingerprint(d.Provider, d.Model, d.Revision, d.Dimensions), new EmbedBudget(null, null),
                CancellationToken.None);
    }

    private long Version0(long chunk)
    {
        _db.Exec($"UPDATE tx_chunk SET redaction_version = 0 WHERE id = {chunk}");
        return chunk;
    }

    private long Fts(string word) =>
        _db.Scalar($"SELECT count(*) FROM tx_chunk_fts WHERE tx_chunk_fts MATCH '\"{word}\"'");

    // ------------------------------------------------------------------

    [Fact]
    public void PlantedToken_Version0_Redacted_FtsVectorEmbeddedVersion()
    {
        var s = _db.AddSession("claude-code", "s1");
        var body = "User: the token is " + Token + " for the build\n\nAssistant: noted, I will use it";
        var id = Version0(_db.AddChunk(s, Chunk(body)));
        var clean = _db.AddChunk(s, Chunk("User: hello\n\nAssistant: hi"), exchangeStart: 1);
        EmbedAll();
        Version0(id);
        Assert.Equal(1, Fts(TokenWord));
        Assert.Equal(2, _db.Scalar("SELECT count(*) FROM tx_chunk_vec"));

        var result = _db.Store.Rescan();

        Assert.Equal(1, result.Chunks);
        Assert.Equal(1, result.Changed);
        Assert.Equal(0, result.Unparsed);
        Assert.True(result.WalTruncated);
        Assert.Null(result.Warning);
        Assert.Equal(Chunk(body.Replace(Token, TokenMarker, StringComparison.Ordinal)),
            _db.Text($"SELECT content FROM tx_chunk WHERE id = {id}"));
        Assert.Equal(0, Fts(TokenWord));
        Assert.Equal(0, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE rowid = {id}"));
        Assert.Equal(1, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE rowid = {clean}"));
        Assert.Equal(0, _db.Scalar($"SELECT embedded FROM tx_chunk WHERE id = {id}"));
        Assert.Equal(SensitiveContentScanner.RedactionVersion,
            _db.Scalar($"SELECT redaction_version FROM tx_chunk WHERE id = {id}"));
    }

    [Fact]
    public void FixtureChunks_Version0_ByteIdentical_VectorsKept()
    {
        using var harness = new IngestHarness();
        var cwd = System.IO.Path.Combine(harness.Home.Root, "work", "tools");
        var s = harness.Home.Place("decision", cwd, "rescan-tools");
        harness.Home.AppendExchange(s, "Run the credential tools.", "Running them now.", 100);
        ToolUse(harness, s, "r1", "get_token", "{\"scope\":\"repo read\"}", 102);
        ToolUse(harness, s, "r2", "read_secret", "{\"path\":\"/etc/app/config\"}", 103);
        ToolUse(harness, s, "r3", "set_api_key", "{\"name\":\"staging\"}", 104);
        harness.Home.AppendExchange(s, "Thanks.", "Done.", 200);
        foreach (var fixture in new[] { "decision", "compaction", "error", "secrets", "straddle" })
            harness.Home.Place(fixture, System.IO.Path.Combine(harness.Home.Root, "work", fixture), "rescan-" + fixture);
        new TranscriptBackfill(harness.Db.Store, harness.Adapter(), resolver: null, userHome: harness.UserHome)
            .Run(CancellationToken.None);

        var embedder = new RecordingEmbedder("local", 384);
        var d = embedder.Descriptor;
        new TranscriptEmbedWorker(harness.Db.Store, embedder, new ManualTimeProvider(Now), "host-a", 100, (_, _) => true)
            .Run(Ready, new ArchiveFingerprint(d.Provider, d.Model, d.Revision, d.Dimensions), new EmbedBudget(null, null),
                CancellationToken.None);

        var chunks = harness.Db.Scalar("SELECT count(*) FROM tx_chunk");
        Assert.True(chunks > 5);
        Assert.Equal(chunks, harness.Db.Scalar("SELECT count(*) FROM tx_chunk_vec"));
        Assert.True(harness.Db.Scalar("SELECT count(*) FROM tx_chunk WHERE content LIKE '%[get_token:%'") > 0);
        var before = Contents(harness.Db);
        harness.Db.Exec("UPDATE tx_chunk SET redaction_version = 0");

        var result = harness.Db.Store.Rescan();

        Assert.Equal(chunks, result.Chunks);
        Assert.Equal(0, result.Changed);
        Assert.Equal(0, result.Unparsed);
        Assert.Equal(before, Contents(harness.Db));
        Assert.Equal(chunks, harness.Db.Scalar("SELECT count(*) FROM tx_chunk_vec"));
        Assert.Equal(chunks, harness.Db.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1"));
        Assert.Equal(0, harness.Db.Scalar($"SELECT count(*) FROM tx_chunk WHERE redaction_version < {SensitiveContentScanner.RedactionVersion}"));
    }

    private static void ToolUse(IngestHarness h, PlacedSession s, string id, string name, string inputJson, int seconds)
    {
        var stamp = h.Home.BaseTime.AddSeconds(seconds).UtcDateTime.ToString(FixtureTemplate.TimeFormat, CultureInfo.InvariantCulture);
        h.Home.AppendLine(s,
            "{\"parentUuid\":null,\"isSidechain\":false,\"type\":\"assistant\",\"message\":" +
            "{\"model\":\"fixture-model\",\"id\":\"msg_" + id + "\",\"type\":\"message\",\"role\":\"assistant\",\"content\":" +
            "[{\"type\":\"tool_use\",\"id\":\"toolu_" + id + "\",\"name\":" + FixtureTemplate.Json(name) + ",\"input\":" + inputJson +
            "}],\"stop_reason\":\"end_turn\"}," +
            "\"uuid\":\"" + Guid.NewGuid() + "\",\"timestamp\":\"" + stamp + "\",\"userType\":\"external\"," +
            "\"entrypoint\":\"cli\",\"cwd\":" + FixtureTemplate.Json(s.Cwd) + ",\"sessionId\":" + FixtureTemplate.Json(s.Id) +
            ",\"version\":\"2.1.0\",\"gitBranch\":\"main\"}");
    }

    private static List<string> Contents(TranscriptTestDb db)
    {
        using var conn = db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT content FROM tx_chunk ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    [Fact]
    public void CleanText_KeepsItsVector()
    {
        var s = _db.AddSession("claude-code", "s1");
        var id = _db.AddChunk(s, Chunk("User: nothing secret here\n\nAssistant: right"));
        EmbedAll();
        Version0(id);

        var result = _db.Store.Rescan();

        Assert.Equal(1, result.Chunks);
        Assert.Equal(0, result.Changed);
        Assert.Equal(1, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE rowid = {id}"));
        Assert.Equal(1, _db.Scalar($"SELECT embedded FROM tx_chunk WHERE id = {id}"));
        Assert.Equal(SensitiveContentScanner.RedactionVersion, _db.Scalar($"SELECT redaction_version FROM tx_chunk WHERE id = {id}"));
    }

    [Fact]
    public void PlantedToken_InTitle_Redacted()
    {
        var s = _db.AddSession("claude-code", "s1", title: "use " + Token + " please");
        _db.AddSession("claude-code", "s2", title: "a clean title");

        var result = _db.Store.Rescan();

        Assert.Equal(0, result.Chunks);
        Assert.Equal(1, result.TitlesChanged);
        Assert.Equal("use " + TokenMarker + " please", _db.Text($"SELECT title FROM tx_session WHERE id = {s}"));
        Assert.Equal("a clean title", _db.Text("SELECT title FROM tx_session WHERE host_session_id = 's2'"));
    }

    [Fact]
    public void CleanTitleAtTheCutLength_Unchanged()
    {
        var a = new string('a', 117) + " ...";
        var b = new string('a', 120) + "...";
        _db.AddSession("claude-code", "s1", title: a);
        _db.AddSession("claude-code", "s2", title: b);

        var result = _db.Store.Rescan();

        Assert.Equal(0, result.TitlesChanged);
        Assert.Equal(a, _db.Text("SELECT title FROM tx_session WHERE host_session_id = 's1'"));
        Assert.Equal(b, _db.Text("SELECT title FROM tx_session WHERE host_session_id = 's2'"));
    }

    [Fact]
    public void SecondRun_ChangesNothing_NoContentTouched()
    {
        var s = _db.AddSession("claude-code", "s1", title: "token " + Token);
        var id = Version0(_db.AddChunk(s, Chunk("User: token " + Token)));
        _db.AddChunk(s, Chunk("User: clean words"), exchangeStart: 1);
        EmbedAll();
        Version0(id);
        _db.Store.Rescan();
        EmbedAll();
        var contents = Contents(_db);
        var vectors = _db.Scalar("SELECT count(*) FROM tx_chunk_vec");
        var ftsRows = _db.Scalar("SELECT count(*) FROM tx_chunk_fts WHERE tx_chunk_fts MATCH 'clean'");

        var again = _db.Store.Rescan();

        Assert.Equal(0, again.Chunks);
        Assert.Equal(0, again.Changed);
        Assert.Equal(0, again.TitlesChanged);
        Assert.Equal(contents, Contents(_db));
        Assert.Equal(vectors, _db.Scalar("SELECT count(*) FROM tx_chunk_vec"));
        Assert.Equal(2, vectors);
        Assert.Equal(ftsRows, _db.Scalar("SELECT count(*) FROM tx_chunk_fts WHERE tx_chunk_fts MATCH 'clean'"));
        Assert.Equal(2, _db.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1"));
    }

    [Fact]
    public void NoHeaderChunk_LeftAndCounted()
    {
        var s = _db.AddSession("claude-code", "s1");
        var text = "no header here " + Token;
        var id = Version0(_db.AddChunk(s, text));

        var result = _db.Store.Rescan();

        Assert.Equal(1, result.Chunks);
        Assert.Equal(1, result.Unparsed);
        Assert.Equal(0, result.Changed);
        Assert.Equal(text, _db.Text($"SELECT content FROM tx_chunk WHERE id = {id}"));
        Assert.Equal(0, _db.Scalar($"SELECT redaction_version FROM tx_chunk WHERE id = {id}"));
    }

    [Fact]
    public void WalTruncated_TokenNotInDbOrWal()
    {
        var s = _db.AddSession("claude-code", "s1", title: "title " + Token);
        Version0(_db.AddChunk(s, Chunk("User: here " + Token + "\n\nAssistant: ok")));
        LeakScan.AssertStored(_db.Path, Token);

        var result = _db.Store.Rescan();

        Assert.True(result.WalTruncated);
        LeakScan.AssertNotStored(_db.Path, Token);
    }

    [Fact]
    public void BlockedCheckpoint_ReportsWarning()
    {
        var s = _db.AddSession("claude-code", "s1");
        Version0(_db.AddChunk(s, Chunk("User: here " + Token)));
        using var reader = _db.Connect();
        using var tx = reader.BeginTransaction(deferred: true);
        using (var cmd = reader.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM tx_chunk";
            cmd.ExecuteScalar(); // a read snapshot that blocks the truncating checkpoint
        }

        var result = _db.Store.Rescan();

        Assert.Equal(1, result.Changed);
        Assert.False(result.WalTruncated);
        Assert.Contains("write-ahead log", result.Warning);
        tx.Rollback();
    }
}

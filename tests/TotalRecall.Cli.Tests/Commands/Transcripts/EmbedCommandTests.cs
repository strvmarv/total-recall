using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using TotalRecall.Cli.Commands.Transcripts;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

[Collection("ConsoleCapture")]
public sealed class EmbedCommandTests : IDisposable
{
    private const string RemoteOff = "words only: the embedding provider is remote and allow_remote_embedding is off";

    private readonly TranscriptsHarness _h = new();

    public EmbedCommandTests() => _h.Interactive = false; // embed is not terminal-gated

    public void Dispose() => _h.Dispose();

    private int Embed(params string[] args) => _h.Run(h => h.Embed(), args);

    private int Embed(CancellationToken ct, params string[] args) => _h.Run(h => h.Embed(ct), args);

    private void EnableArchive(string extra = "")
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n" + extra);
        _h.CreateArchive();
    }

    private void Remote(bool allow, int dims = 384)
    {
        EnableArchive($"allow_remote_embedding = {(allow ? "true" : "false")}\n[embedding]\nprovider = \"openai\"\n");
        _h.Embedder.Descriptor = new EmbedderDescriptor("openai", "text-embedding-3-small", "", dims);
    }

    private long Embedded => _h.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1");

    private long Vectors => _h.Scalar("SELECT count(*) FROM tx_chunk_vec");

    private static int WithSilentStderr(Func<int> run)
    {
        var original = Console.Error;
        try
        {
            Console.SetError(new StringWriter());
            return run();
        }
        finally
        {
            Console.SetError(original);
        }
    }

    // ---- refusals before anything is read --------------------------------------------------------------------------

    [Fact]
    public void ArchiveOff_RefusesExit1_WithThePart2Text_NothingInspected()
    {
        _h.CreateArchive();
        _h.SeedChunks(2);

        Assert.Equal(1, Embed());
        Assert.Contains(
            "transcripts embed: the transcript archive is off; run 'total-recall transcripts enable' in a terminal to turn it on",
            _h.Err.ToString());
        Assert.Empty(_h.Inspections);
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void Postgres_RefusesExit1()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n[storage]\nmode = \"postgres\"\nconnection_string = \"Host=h\"\n");

        Assert.Equal(1, Embed());
        Assert.Contains("postgres", _h.Err.ToString());
        Assert.Empty(_h.Inspections);
    }

    [Fact]
    public void ArchiveAbsent_RefusesExit1_CreatesNothing()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n");

        Assert.Equal(1, Embed());
        Assert.Contains("the archive tables do not exist", _h.Err.ToString());
        Assert.False(File.Exists(_h.DbPath));
    }

    [Fact]
    public void UnknownArgument_Exit2_WithUsage()
    {
        EnableArchive();

        Assert.Equal(2, Embed("--all"));
        Assert.Contains("Usage: total-recall transcripts embed [--retry-failed] [--rebuild]", _h.Err.ToString());
        Assert.Equal(2, Embed("everything"));
        Assert.Empty(_h.Inspections);
    }

    // ---- running ---------------------------------------------------------------------------------------------------

    [Fact]
    public void NothingToEmbed_Exit0_SaysSo()
    {
        EnableArchive();

        Assert.Equal(0, Embed());
        Assert.Contains("nothing to embed", _h.Out.ToString());
        Assert.Empty(_h.Embedder.Texts);
    }

    [Fact]
    public void EmbedsAllWaitingChunks_PrintsProgressAndAClosingLine_Exit0()
    {
        EnableArchive();
        _h.SeedChunks(20);

        var code = Embed();

        Assert.Equal(0, code);
        Assert.Equal(20, Embedded);
        Assert.Equal(20, Vectors);
        var output = _h.Out.ToString();
        Assert.Contains("embedded 16 of 20 (4 remaining)", output);
        Assert.Contains("done: embedded 20 chunks", output);
        Assert.DoesNotContain("could not be embedded", output);
        Assert.Equal(1, _h.Embedder.Disposed);
    }

    [Fact]
    public void NotTerminalGated_NonInteractiveStdinWorks()
    {
        EnableArchive();
        _h.SeedChunks(1);
        _h.Interactive = false;

        Assert.Equal(0, Embed());
        Assert.Empty(_h.Prompts);
        Assert.Equal(1, Embedded);
    }

    [Fact]
    public void Progress_IsThrottledToOneLinePerFiveSeconds()
    {
        EnableArchive();
        _h.SeedChunks(48); // three batches; the clock never moves

        Assert.Equal(0, Embed());
        var lines = Regex.Matches(_h.Out.ToString(), @"embedded \d+ of 48 \(\d+ remaining\)");
        Assert.Single(lines);
        Assert.Equal("embedded 16 of 48 (32 remaining)", lines[0].Value);
    }

    [Fact]
    public void Progress_PrintsAfterEveryBatchOnceFiveSecondsPassed()
    {
        EnableArchive();
        _h.SeedChunks(48);
        _h.Embedder.OnEmbed = _ => _h.Time.Advance(TimeSpan.FromSeconds(1)); // 16 s per batch

        Assert.Equal(0, Embed());
        var lines = Regex.Matches(_h.Out.ToString(), @"embedded \d+ of 48 \(\d+ remaining\)").Select(m => m.Value).ToArray();
        Assert.Equal(
            ["embedded 16 of 48 (32 remaining)", "embedded 32 of 48 (16 remaining)", "embedded 48 of 48 (0 remaining)"],
            lines);
    }

    [Fact]
    public void Cancelled_StopsAfterTheCurrentBatch_Exit0()
    {
        EnableArchive();
        _h.SeedChunks(20);
        using var cts = new CancellationTokenSource();
        _h.Embedder.OnEmbed = text => { if (text == "chunk-0") cts.Cancel(); };

        var code = Embed(cts.Token);

        Assert.Equal(0, code);
        Assert.Equal(16, Embedded);
        Assert.Contains("interrupted: embedded 16 chunks, 4 remaining", _h.Out.ToString());
    }

    // ---- --progress json -------------------------------------------------------------------------------------------

    private static (string? State, string? Reason) Outcome(JsonElement end) =>
        (end.GetProperty("state").GetString(), end.GetProperty("reason").GetString());

    [Fact]
    public void Json_Success_OneEmbedLinePerBatch_ThenOneEnd()
    {
        EnableArchive();
        _h.SeedChunks(40);

        Assert.Equal(0, Embed("--progress", "json"));

        var lines = _h.JsonLines();
        Assert.Equal(
            [
                """{"type":"embed","embedded":16,"total":40,"remaining":24}""",
                """{"type":"embed","embedded":32,"total":40,"remaining":8}""",
                """{"type":"embed","embedded":40,"total":40,"remaining":0}""",
                """{"type":"end","state":"done","reason":null,"embedded":40,"remaining":0,"couldNotEmbed":0}""",
            ],
            lines.Select(l => l.GetRawText()));
        Assert.Equal(40, Embedded);
    }

    [Fact]
    public void Json_NothingToEmbed_Done_NoOtherText()
    {
        EnableArchive();

        Assert.Equal(0, Embed("--retry-failed", "--progress", "json"));

        Assert.Single(_h.JsonLines());
        Assert.Equal(("done", null), Outcome(_h.JsonEnd()));
    }

    [Fact]
    public void Json_NothingWaiting_SomeGivenUp_CountsThem()
    {
        EnableArchive();
        _h.SeedChunks(2);
        using (var conn = _h.Connect())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE tx_chunk SET embed_attempts = 3";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(0, Embed("--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal(("done", null), Outcome(end));
        Assert.Equal(2, end.GetProperty("couldNotEmbed").GetInt64());
    }

    [Fact]
    public void Json_LeaseHeld_Busy_Exit1()
    {
        EnableArchive();
        _h.SeedChunks(2);
        using (var store = _h.OpenArchive())
        {
            Assert.True(store.TryAcquireEmbedLease(
                new EmbedLeaseHolder("another-machine", 1, "run"), _h.Time.GetUtcNow(), (_, _) => true));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Assert.Equal(1, Embed("--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal("busy", end.GetProperty("state").GetString());
        Assert.Contains("another embed run is active", end.GetProperty("reason").GetString());
        Assert.Equal(2, end.GetProperty("remaining").GetInt64());
        Assert.Contains("another embed run is active; try again later", _h.Err.ToString());
    }

    [Fact]
    public void Json_ArchiveOff_Failed_Exit1()
    {
        _h.CreateArchive();

        Assert.Equal(1, Embed("--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal("failed", end.GetProperty("state").GetString());
        Assert.Contains("the transcript archive is off", end.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, end.GetProperty("remaining").ValueKind);
        Assert.False(end.TryGetProperty("failedFiles", out _));
    }

    [Fact]
    public void Json_GateRefusal_Failed_WithTheGateText()
    {
        Remote(allow: false);
        _h.SeedChunks(3);

        Assert.Equal(1, Embed("--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal(("failed", RemoteOff), Outcome(end));
        Assert.Equal(3, end.GetProperty("remaining").GetInt64());
    }

    [Fact]
    public void Json_UnresolvableArchive_Failed_WithTheReason()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\ndb_path = \"relative.db\"\n");

        Assert.Equal(1, Embed("--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal("failed", end.GetProperty("state").GetString());
        Assert.Contains("the archive is unavailable", end.GetProperty("reason").GetString());
    }

    [Fact]
    public void Json_Cancelled_Interrupted()
    {
        EnableArchive();
        _h.SeedChunks(20);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Equal(0, Embed(cts.Token, "--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal(("interrupted", null), Outcome(end));
        Assert.Equal(20, end.GetProperty("remaining").GetInt64());
    }

    [Theory]
    [InlineData("--progress", "xml")]
    [InlineData("--progress")]
    [InlineData("--progress", "json", "--progress", "json")]
    [InlineData("--progress", "json", "--all")]
    public void Json_BadProgressArguments_Exit2_StdoutEmpty(params string[] args)
    {
        EnableArchive();

        Assert.Equal(2, Embed(args));
        Assert.Equal("", _h.Out.ToString());
        Assert.Contains("[--progress json]", _h.Err.ToString());
    }

    [Fact]
    public void Json_WithRebuild_Exit2_NoPrompt_StdoutEmpty()
    {
        EnableArchive();

        Assert.Equal(2, Embed("--rebuild", "--progress", "json"));
        Assert.Equal("", _h.Out.ToString());
        Assert.Empty(_h.Prompts);
        Assert.Contains("--rebuild cannot be used with --progress json", _h.Err.ToString());
    }

    // ---- gate refusals ---------------------------------------------------------------------------------------------

    [Fact]
    public void RemoteWithoutOptIn_Exit1_PrintsTheState_NothingInspectedNoTextSent()
    {
        Remote(allow: false);
        _h.SeedChunks(3, prefix: "zqx-secret-");

        Assert.Equal(1, Embed());
        Assert.Contains(RemoteOff, _h.Err.ToString());
        Assert.Empty(_h.Inspections);
        Assert.Empty(_h.Embedder.Texts);
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void Dimension_Exit1_PrintsTheState_NoArchiveTextReachesTheRemote()
    {
        Remote(allow: true, dims: 768);
        _h.SeedChunks(3, prefix: "zqx-secret-");

        Assert.Equal(1, Embed());
        Assert.Contains("words only: the provider's vectors have 768 dimensions; the archive holds 384", _h.Err.ToString());
        Assert.DoesNotContain(_h.Embedder.Texts, t => t.Contains("zqx", StringComparison.Ordinal));
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void ProbeDimensionRefusal_Exit1_NoArchiveTextReachesTheRemote()
    {
        Remote(allow: true);
        _h.Embedder.Length = 1536; // the service ignored the requested dimensions
        _h.SeedChunks(3, prefix: "zqx-secret-");

        Assert.Equal(1, WithSilentStderr(() => Embed()));
        Assert.Contains("words only: the provider's vectors have 1536 dimensions; the archive holds 384", _h.Err.ToString());
        Assert.Equal([EmbedProbe.Text], _h.Embedder.Texts);
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void FingerprintMismatch_Exit1_PrintsTheState()
    {
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        _h.SeedChunks(1, hostSessionId: "later", prefix: "later-");
        _h.Embedder = new FakeEmbedder { Descriptor = new EmbedderDescriptor("local", "other-model", "r", 384) };

        Assert.Equal(1, Embed());
        Assert.Contains(
            "words only: vectors were made by local/bge-small-en-v1.5; the running embedder is local/other-model",
            _h.Err.ToString());
        Assert.Empty(_h.Embedder.Texts);
        Assert.Equal(2, Embedded);
    }

    [Fact]
    public void ModelNotReady_Exit1_PrintsTheState()
    {
        EnableArchive();
        _h.SeedChunks(2);
        _h.Readiness = new EmbedderReadiness(false, "model.onnx is missing");

        Assert.Equal(1, Embed());
        Assert.Contains("words only: embedding model not ready (model.onnx is missing)", _h.Err.ToString());
        Assert.Empty(_h.Embedder.Texts);
    }

    [Fact]
    public void ThrowingFactory_Exit1_PrintsTheNotReadyState()
    {
        Remote(allow: true); // no endpoint: the real factory throws
        _h.SeedChunks(2);
        _h.Inspector = cfg => EmbedderInspection.Inspect(cfg);

        var code = WithSilentStderr(() => Embed());

        Assert.Equal(1, code);
        Assert.Contains(
            "words only: embedding model not ready (embedding.endpoint required when provider = 'openai')",
            _h.Err.ToString());
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void LeaseHeld_Exit1_SaysTryAgainLater()
    {
        EnableArchive();
        _h.SeedChunks(2);
        using (var store = _h.OpenArchive())
        {
            Assert.True(store.TryAcquireEmbedLease(
                new EmbedLeaseHolder("another-machine", 1, "run"), _h.Time.GetUtcNow(), (_, _) => true));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Assert.Equal(1, Embed());
        Assert.Contains("another embed run is active; try again later", _h.Err.ToString());
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void EmbeddingFailed_Exit1_PrintsTheState()
    {
        EnableArchive();
        _h.SeedChunks(2);
        _h.Embedder.OnEmbed = _ => throw new IOException("the disk went away");

        var code = WithSilentStderr(() => Embed());

        Assert.Equal(1, code);
        Assert.Contains("embedding failed: the disk went away", _h.Err.ToString());
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void ChunksThatFailedAlone_AreCountedInTheClosingLine_ExitUnchanged()
    {
        EnableArchive();
        _h.SeedChunks(4);
        _h.Embedder.OnEmbed = text => { if (text == "chunk-1") throw new ArgumentException("this chunk is bad"); };

        var code = WithSilentStderr(() => Embed());

        Assert.Equal(0, code);
        Assert.Equal(3, Embedded);
        var output = _h.Out.ToString();
        Assert.Contains("done: embedded 3 chunks", output);
        Assert.Contains("1 could not be embedded", output);
    }

    [Fact]
    public void ChunkThatFailedAlone_InAnInterruptedRun_IsCountedExactly()
    {
        // A chunk that failed alone with tries left is counted in the closing line of a run that did not finish too:
        // the count is the run's own, not an estimate from the end state.
        EnableArchive();
        _h.SeedChunks(20); // two batches
        using var cts = new CancellationTokenSource();
        _h.Embedder.OnEmbed = text =>
        {
            if (text == "chunk-1")
            {
                cts.Cancel(); // seen between batches: the first batch finishes, the second is never read
                throw new ArgumentException("this chunk is bad");
            }
        };

        var code = WithSilentStderr(() => Embed(cts.Token));

        Assert.Equal(0, code);
        Assert.Equal(15, Embedded);
        var output = _h.Out.ToString();
        Assert.Contains("interrupted: embedded 15 chunks, 5 remaining; 1 could not be embedded", output);
    }

    [Fact]
    public void RetryFailed_ResetsTheCountsFirst_AndSaysHowMany()
    {
        EnableArchive();
        _h.SeedChunks(3);
        using (var conn = _h.Connect())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE tx_chunk SET embed_attempts = 3 WHERE content IN ('chunk-0', 'chunk-2')";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(0, Embed());
        Assert.Equal(1, Embedded); // the two given up on stay out without the flag

        Assert.Equal(0, Embed("--retry-failed"));
        Assert.Contains("reset the failed tries of 2 chunks", _h.Out.ToString());
        Assert.Equal(3, Embedded);
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_chunk WHERE embed_attempts > 0"));
    }

    // ---- the rebuild after a model change (sub-spec section 6, Rulings 3 and 4) ------------------------------------

    private const string Waiting =
        "waiting for the memories to finish re-embedding; start total-recall or run 'total-recall reindex-embeddings'";
    private const string RebuildPrompt = "This deletes the archive's vectors and embeds every chunk again. Continue?";

    private static readonly EmbedderDescriptor Bge = new("local", "bge-small-en-v1.5", "rev1", 384);
    private static readonly EmbedderDescriptor Other = new("local", "other-model", "r", 384);

    private static ArchiveFingerprint Fp(EmbedderDescriptor d) => new(d.Provider, d.Model, d.Revision, d.Dimensions);

    private long Markers => _h.Scalar("SELECT count(*) FROM tx_state WHERE key IN ('reembed.target', 'reembed.maxid')");

    private string? LastRun()
    {
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM tx_state WHERE key = 'embed.last_run'";
        return cmd.ExecuteScalar() as string;
    }

    private ArchiveFingerprint? StoredFingerprint()
    {
        using var store = _h.OpenArchive();
        var fp = store.ReadEmbedFingerprint();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return fp;
    }

    /// <summary>Stamps the main database's <c>_meta</c> as the memories' re-embed does.</summary>
    private void StampMemories(EmbedderDescriptor d)
    {
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE IF NOT EXISTS _meta (key TEXT PRIMARY KEY, value TEXT NOT NULL); " +
            "INSERT OR REPLACE INTO _meta (key, value) VALUES " +
            "('embed.provider', $p), ('embed.model', $m), ('embed.revision', $r), ('embed.dimensions', $d);";
        cmd.Parameters.AddWithValue("$p", d.Provider);
        cmd.Parameters.AddWithValue("$m", d.Model);
        cmd.Parameters.AddWithValue("$r", d.Revision);
        cmd.Parameters.AddWithValue("$d", d.Dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Two chunks embedded by bge, then the running embedder switched to <see cref="Other"/>.</summary>
    private void EmbeddedThenModelChanged(string extra = "", int later = 0)
    {
        EnableArchive(extra);
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        Assert.Equal(2, Vectors);
        Assert.Equal(Fp(Bge), StoredFingerprint());
        if (later > 0)
            _h.SeedChunks(later, hostSessionId: "later", prefix: "later-");
        _h.Embedder = new FakeEmbedder { Descriptor = Other };
    }

    private void AssertUntouched(long vectors = 2)
    {
        Assert.Equal(vectors, Vectors);
        Assert.Equal(vectors, Embedded);
        Assert.Equal(Fp(Bge), StoredFingerprint());
        Assert.Equal(0, Markers);
        Assert.Empty(_h.Embedder.Texts);
    }

    private void AssertRebuiltForOther(long chunks)
    {
        Assert.Equal(chunks, Embedded);
        Assert.Equal(chunks, Vectors);
        Assert.Equal(Fp(Other), StoredFingerprint());
        Assert.Equal(0, Markers);
    }

    [Fact]
    public void Mismatch_AutoMemoriesMigrated_Rebuilds()
    {
        EmbeddedThenModelChanged(later: 1);
        StampMemories(Other);

        Assert.Equal(0, Embed());
        var output = _h.Out.ToString();
        Assert.Contains("rebuilding the archive's vectors for local other-model", output);
        Assert.Contains("done: embedded 3 chunks", output);
        AssertRebuiltForOther(3);
        Assert.Contains("chunk-0", _h.Embedder.Texts);
        Assert.Contains("later-0", _h.Embedder.Texts);
    }

    [Fact]
    public void Mismatch_AutoMemoriesNotMigrated_Waits_NothingDeleted()
    {
        EmbeddedThenModelChanged(later: 1);

        Assert.Equal(1, Embed());
        var err = _h.Err.ToString();
        Assert.Contains("words only: vectors were made by local/bge-small-en-v1.5; the running embedder is local/other-model", err);
        Assert.Contains(Waiting, err);
        AssertUntouched();
    }

    [Fact]
    public void Mismatch_Warn_WordsOnly_SaysRebuild()
    {
        EmbeddedThenModelChanged("[embedding]\non_model_change = \"warn\"\n", later: 1);
        StampMemories(Other);

        Assert.Equal(1, Embed());
        Assert.Contains(
            "words only after a model change (on_model_change is warn); run 'total-recall transcripts embed --rebuild'",
            _h.Err.ToString());
        AssertUntouched();
    }

    [Fact]
    public void FullyEmbedded_Mismatch_NotNothingToEmbed()
    {
        EmbeddedThenModelChanged();
        StampMemories(Other);

        Assert.Equal(0, Embed());
        Assert.DoesNotContain("nothing to embed", _h.Out.ToString());
        Assert.Contains("rebuilding the archive's vectors for local other-model", _h.Out.ToString());
        AssertRebuiltForOther(2);
    }

    [Fact]
    public void FullyEmbedded_Mismatch_MemoriesNotMigrated_Waits()
    {
        EmbeddedThenModelChanged();

        Assert.Equal(1, Embed());
        Assert.DoesNotContain("nothing to embed", _h.Out.ToString());
        Assert.Contains(Waiting, _h.Err.ToString());
        AssertUntouched();
    }

    [Fact]
    public void FullyEmbedded_UnreadableRebuildTarget_StillRebuilds()
    {
        // An unreadable reembed.target reads as markers for an unknown target: the fingerprint is a mismatch even though
        // ReadEmbedFingerprint gives null, so the decision is reached and the reset replaces the markers.
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        using (var conn = _h.Connect())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO tx_state (key, value) VALUES ('reembed.target', 'not json'), ('reembed.maxid', '2')";
            cmd.ExecuteNonQuery();
        }
        StampMemories(Bge);
        var textsBefore = _h.Embedder.Texts.Count;

        Assert.Equal(0, Embed());
        Assert.DoesNotContain("nothing to embed", _h.Out.ToString());
        Assert.Equal(2, Embedded);
        Assert.Equal(2, Vectors);
        Assert.Equal(Fp(Bge), StoredFingerprint());
        Assert.Equal(0, Markers);
        Assert.True(_h.Embedder.Texts.Count > textsBefore);
    }

    [Fact]
    public void FullyEmbedded_Match_NothingToEmbed_Exit0_LastRunUnchanged()
    {
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        var lastRun = LastRun();
        Assert.NotNull(lastRun);
        var texts = _h.Embedder.Texts.Count;
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(0, Embed());
        Assert.Contains("nothing to embed", _h.Out.ToString());
        Assert.Equal(lastRun, LastRun());
        Assert.Equal(texts, _h.Embedder.Texts.Count);
    }

    [Fact]
    public void FullyEmbedded_ModelMissing_NothingToEmbed_Exit0()
    {
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        var lastRun = LastRun();
        _h.Readiness = new EmbedderReadiness(false, "model.onnx is missing");
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(0, Embed());
        Assert.Contains("nothing to embed", _h.Out.ToString());
        Assert.Equal("", _h.Err.ToString());
        Assert.Equal(lastRun, LastRun());
    }

    [Fact]
    public void Rebuild_NoVectors_NothingToRebuild_NoPrompt_Exit0()
    {
        EnableArchive();
        _h.SeedChunks(2);
        _h.Interactive = true;

        Assert.Equal(0, Embed("--rebuild"));
        Assert.Contains("nothing to rebuild: the archive holds no vectors of another embedder", _h.Out.ToString());
        Assert.Empty(_h.Prompts);
        Assert.Equal(0, Vectors);
        Assert.Empty(_h.Embedder.Texts);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("openai")] // no endpoint: the real factory throws
    public void FullyEmbedded_RealEmbedderFailingOrAbsent_NothingToEmbed_NoSideEffects(string provider)
    {
        var remote = provider == "openai";
        var config = remote ? "allow_remote_embedding = true\n[embedding]\nprovider = \"openai\"\n" : "";
        if (remote)
        {
            _h.Embedder.Descriptor = new EmbedderDescriptor("openai", "text-embedding-3-small", "", 384);
        }
        else
        {
            // The vectors are the real local embedder's, so its (side-effect-free) look finds no mismatch.
            try
            {
                var real = EmbedderFactory.CreateFromConfigWithoutSideEffects(_h.ReadEmbeddingConfig());
                _h.Embedder.Descriptor = real.Descriptor;
                (real as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // no bundled model here: the look fails the same way, quietly
            }
        }
        EnableArchive(config);
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        var lastRun = LastRun();
        _h.Inspector = cfg => EmbedderInspection.Inspect(cfg);
        _h.QuietInspector = EmbedderInspection.InspectWithoutSideEffects;
        var models = Path.Combine(Environment.GetEnvironmentVariable("HOME")!, ".total-recall", "models");
        Assert.False(Directory.Exists(models));

        var stderr = new StringWriter();
        var original = Console.Error;
        int code;
        try
        {
            Console.SetError(stderr);
            code = Embed();
        }
        finally
        {
            Console.SetError(original);
        }

        Assert.Equal(0, code);
        Assert.Contains("nothing to embed", _h.Out.ToString());
        Assert.Equal("", _h.Err.ToString());
        Assert.Equal("", stderr.ToString());
        Assert.False(Directory.Exists(models));
        Assert.Equal(lastRun, LastRun());
    }

    [Theory]
    [InlineData("")]
    [InlineData("[embedding]\non_model_change = \"AUTO\"\n")]
    [InlineData("[embedding]\non_model_change = \"bogus\"\n")]
    public void Mismatch_OnModelChangeUnsetOrUnknown_IsAuto(string extra)
    {
        EmbeddedThenModelChanged(extra, later: 1);
        StampMemories(Other);

        Assert.Equal(0, Embed());
        AssertRebuiltForOther(3);
    }

    [Fact]
    public void Rebuild_NoTerminal_Exit2()
    {
        EmbeddedThenModelChanged("[embedding]\non_model_change = \"warn\"\n");
        _h.Interactive = false;

        Assert.Equal(2, Embed("--rebuild"));
        Assert.Contains("must be run in a terminal", _h.Err.ToString());
        Assert.Empty(_h.Prompts);
        AssertUntouched();
    }

    [Fact]
    public void Rebuild_Declined_NothingDeleted()
    {
        EmbeddedThenModelChanged("[embedding]\non_model_change = \"warn\"\n");
        _h.Interactive = true;
        _h.Answer = false;

        Assert.Equal(0, Embed("--rebuild"));
        Assert.Equal([RebuildPrompt], _h.Prompts);
        Assert.Contains("aborted; nothing was changed", _h.Out.ToString());
        AssertUntouched();
    }

    [Theory]
    [InlineData("warn")]
    [InlineData("block")]
    public void Rebuild_Warn_RebuildsEveryChunk(string mode)
    {
        EmbeddedThenModelChanged($"[embedding]\non_model_change = \"{mode}\"\n", later: 1);
        _h.Interactive = true;

        Assert.Equal(0, Embed("--rebuild"));
        Assert.Equal([RebuildPrompt], _h.Prompts);
        Assert.Contains("done: embedded 3 chunks", _h.Out.ToString());
        AssertRebuiltForOther(3);
    }

    [Fact]
    public void Rebuild_FingerprintMatches_NothingToRebuild_Exit0()
    {
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, Embed());
        var texts = _h.Embedder.Texts.Count;
        _h.Interactive = true;

        Assert.Equal(0, Embed("--rebuild"));
        Assert.Contains("nothing to rebuild: the vectors were made by the running embedder", _h.Out.ToString());
        Assert.Empty(_h.Prompts);
        Assert.Equal(2, Vectors);
        Assert.Equal(Fp(Bge), StoredFingerprint());
        Assert.Equal(texts, _h.Embedder.Texts.Count);
    }

    [Fact]
    public void Rebuild_ModelNotReady_Exit1_NothingDeleted()
    {
        EmbeddedThenModelChanged("[embedding]\non_model_change = \"warn\"\n");
        _h.Interactive = true;
        _h.Readiness = new EmbedderReadiness(false, "model.onnx is missing");

        Assert.Equal(1, Embed("--rebuild"));
        Assert.Contains("words only: embedding model not ready (model.onnx is missing)", _h.Err.ToString());
        Assert.Empty(_h.Prompts);
        AssertUntouched();
    }

    [Fact]
    public void Rebuild_LeaseHeld_Exit1()
    {
        EmbeddedThenModelChanged("[embedding]\non_model_change = \"warn\"\n");
        _h.Interactive = true;
        using (var store = _h.OpenArchive())
        {
            Assert.True(store.TryAcquireEmbedLease(
                new EmbedLeaseHolder("another-machine", 1, "run"), _h.Time.GetUtcNow(), (_, _) => true));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Assert.Equal(1, Embed("--rebuild"));
        Assert.Contains("another embed run is active; try again later", _h.Err.ToString());
        AssertUntouched();
    }

    [Fact]
    public void TheCommand_IsInTheTranscriptsGroup_AndVisible()
    {
        var command = new EmbedCommand();
        Assert.Equal("embed", command.Name);
        Assert.Equal("transcripts", command.Group);
        Assert.False(command.Hidden);
    }
}

using System;
using System.Globalization;
using System.IO;
using TotalRecall.Cli.Commands.Transcripts;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

[Collection("ConsoleCapture")]
public sealed class StatusCommandTests : IDisposable
{
    private const string OldSearchLine = "search: not available in this version yet";

    private readonly TranscriptsHarness _h = new();

    public StatusCommandTests() => _h.Interactive = false; // status never needs a terminal

    public void Dispose() => _h.Dispose();

    private int Status(params string[] args) => _h.Run(h => h.Status(), args);

    private string Output => _h.Out.ToString() + _h.Err.ToString();

    [Fact]
    public void WithNoDatabase_SaysOffNothingStored_AndCreatesNoFile()
    {
        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains("enabled = false", _h.Out.ToString());
        Assert.Contains("off, nothing stored", _h.Out.ToString());
        Assert.DoesNotContain(OldSearchLine, _h.Out.ToString());
        Assert.DoesNotContain("search:", _h.Out.ToString());
        Assert.False(File.Exists(_h.DbPath));
        Assert.False(Directory.Exists(_h.DataDir));
        Assert.Empty(_h.Prompts);
    }

    [Fact]
    public void WithAMainDatabaseButNoArchiveTables_SaysNothingStored_AndAddsNoTables()
    {
        Directory.CreateDirectory(_h.DataDir);
        using (var conn = _h.Connect())
            TotalRecall.Infrastructure.Storage.MigrationRunner.RunMigrations(conn);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains("nothing stored", _h.Out.ToString());
        Assert.False(_h.ArchiveExists());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OlderArchive_SaysWhatUpdatesIt_AndLeavesItAlone(bool enabled)
    {
        _h.CreateArchive();
        using (var conn = _h.Connect())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE tx_skipped; DELETE FROM tx_schema_version WHERE version = 5";
            cmd.ExecuteNonQuery();
        }
        if (enabled)
            _h.WriteConfig("[transcripts]\nenabled = true\n");

        var code = Status();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        var updates = enabled
            ? "it is updated at the next session start, or by a command that changes the archive"
            : "it is updated by a command that changes the archive";
        Assert.Contains("the transcript archive is at schema version 4 and this total-recall needs 5; " + updates, output);
        Assert.Contains(enabled ? "on, not counted until it is updated" : "off, not counted until it is updated", output);
        Assert.Contains("automated sessions: skipped by default", output);
        Assert.Equal(4, _h.Scalar("SELECT max(version) FROM tx_schema_version"));
    }

    [Fact]
    public void WithData_PrintsTheCounts_TheForgottenRecords_AndTheCutoff()
    {
        _h.CreateArchive();
        using (var store = _h.OpenArchive())
        {
            store.ForgetSession("claude-code", "gone-session");
            store.ForgetProject("owner/old-project");
            store.ForgetAll(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var a = _h.AddSession("claude-code", "s1");
        var b = _h.AddSession("pi", "s2", kind: "automated");
        _h.AddSession("pi", "s3");
        _h.AddChunk(a, "one");
        _h.AddChunk(a, "two", exchangeStart: 1);
        _h.AddChunk(b, "three");
        _h.WriteConfig("[transcripts]\nenabled = true\n");
        _h.Sentinel.Write();

        var code = Status();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("enabled = true", output);
        Assert.Contains("sessions: 3 (interactive 2, automated 1)", output);
        Assert.Contains("chunks: 3", output);
        Assert.Contains("claude-code:gone-session", output);
        Assert.Contains("owner/old-project", output);
        Assert.Contains("cutoff: 2026-01-02T03:04:05", output);
        Assert.Contains("main database (" + _h.DbPath + ")", output);
        Assert.DoesNotContain(OldSearchLine, output);
        Assert.Contains("embedding: 0 of 3 chunks embedded (3 waiting)", output);
        Assert.Contains("search:    meaning and words", output);
        Assert.DoesNotContain("nothing stored", output);
        Assert.DoesNotContain("differ", output);
    }

    [Fact]
    public void Status_PrintsPrunedSessionsLine()
    {
        _h.CreateArchive();
        using (var store = _h.OpenArchive())
            store.ForgetSession("pi", "forgotten-one");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var conn = _h.Connect())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) " +
                              "VALUES ('session', 'pi', 'pruned-one', '2026-05-01T00:00:00.0000000Z', 1)";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var code = Status();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("forgotten sessions: 1", output);
        Assert.Contains("pi:forgotten-one", output);
        Assert.DoesNotContain("pruned-one", output);
        Assert.Contains("pruned sessions: 1", output);
    }

    [Fact]
    public void Status_PrintsProjectKindRows()
    {
        _h.CreateArchive();
        var a = _h.AddSession("claude-code", "s1", projectKey: "owner/repo");
        var b = _h.AddSession("claude-code", "s2", projectKey: "owner/repo", kind: "automated");
        var c = _h.AddSession("claude-code", "s3", projectKey: "other");
        var d = _h.AddSession("claude-code", "s4", projectKey: "other");
        _h.AddChunk(a, "one");
        _h.AddChunk(a, "two", exchangeStart: 1);
        _h.AddChunk(a, "three", exchangeStart: 2);
        _h.AddChunk(b, "four");
        _h.AddChunk(c, "five");
        _h.AddChunk(d, "six");

        var code = Status();

        Assert.Equal(0, code);
        var lines = _h.Out.ToString().Replace("\r", "").Split('\n');
        var at = Array.IndexOf(lines, "by project and kind:");
        Assert.True(at > Array.FindIndex(lines, l => l.StartsWith("chunks:", StringComparison.Ordinal)));
        Assert.Equal("  owner/repo interactive: 1 sessions, 3 chunks", lines[at + 1]);
        Assert.Equal("  other interactive: 2 sessions, 2 chunks", lines[at + 2]);
        Assert.Equal("  owner/repo automated: 1 sessions, 1 chunks", lines[at + 3]);
    }

    [Fact]
    public void Status_CountsSessionsAndChunksPerHost()
    {
        _h.CreateArchive();
        var a = _h.AddSession("claude-code", "s1");
        var b = _h.AddSession("pi", "s2", kind: "automated");
        _h.AddSession("pi", "s3");
        _h.AddChunk(a, "one");
        _h.AddChunk(a, "two", exchangeStart: 1);
        _h.AddChunk(b, "three");

        var code = Status();

        Assert.Equal(0, code);
        var lines = _h.Out.ToString().Replace("\r", "").Split('\n');
        var at = Array.IndexOf(lines, "by host:");
        Assert.True(at > Array.IndexOf(lines, "by project and kind:"));
        Assert.Equal("  claude-code: 1 sessions, 2 chunks", lines[at + 1]);
        Assert.Equal("  pi: 2 sessions, 1 chunks", lines[at + 2]);
    }

    [Fact]
    public void Status_NoRows_PrintsNoProjectSection()
    {
        _h.CreateArchive();

        Assert.Equal(0, Status());
        Assert.DoesNotContain("by project and kind:", _h.Out.ToString());
        Assert.DoesNotContain("by host:", _h.Out.ToString());
    }

    [Fact]
    public void Status_MoreThan30Rows_PrintsAndNMore()
    {
        _h.CreateArchive();
        for (var i = 0; i < 31; i++)
            _h.AddSession("claude-code", $"s{i:D2}", projectKey: $"p{i:D2}");

        var code = Status();

        Assert.Equal(0, code);
        var lines = _h.Out.ToString().Replace("\r", "").Split('\n');
        var rows = Array.FindAll(lines, l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^  p\d\d interactive: "));
        Assert.Equal(30, rows.Length);
        Assert.Contains("  and 1 more", lines);
    }

    [Fact]
    public void Status_NoLongerPrintsTheOldSearchLine()
    {
        _h.CreateArchive();
        _h.AddSession("claude-code", "s1");

        Assert.Equal(0, Status());
        Assert.DoesNotContain(OldSearchLine, _h.Out.ToString());
    }

    [Fact]
    public void ADisabledArchiveThatStillHoldsData_ShowsItsCounts()
    {
        _h.CreateArchive();
        _h.AddSession("pi", "s1");

        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains("enabled = false", _h.Out.ToString());
        Assert.Contains("sessions: 1", _h.Out.ToString());
    }

    [Fact]
    public void ASettingWithoutTheSentinel_IsReportedAsAMismatch()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n");

        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains("differ", _h.Out.ToString());
        Assert.Contains("next engine start", _h.Out.ToString());
    }

    [Fact]
    public void ASentinelWithoutTheSetting_IsReportedAsAMismatch()
    {
        _h.Sentinel.Write();

        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains("differ", _h.Out.ToString());
        Assert.Contains("next engine start", _h.Out.ToString());
    }

    [Fact]
    public void AnUnreadableDatabase_ExitsOne_AndDoesNotSayNothingStored()
    {
        Directory.CreateDirectory(_h.DataDir);
        File.WriteAllText(_h.DbPath, "this is not a database, it only has the name of one. ".PadRight(4096, 'x'));

        var code = Status();

        Assert.Equal(1, code);
        Assert.DoesNotContain("nothing stored", Output);
        Assert.Contains("could not read the archive at main database (" + _h.DbPath + "): ", _h.Err.ToString());
        Assert.DoesNotContain(OldSearchLine, Output);
        Assert.DoesNotContain("embedding:", Output);
    }

    [Fact]
    public void ALockedDatabase_WithAPendingLog_ExitsOne_AndDoesNotSayNothingStored()
    {
        _h.CreateArchive();
        File.WriteAllBytes(_h.DbPath + "-wal", new byte[64]);

        var code = Status();

        Assert.Equal(1, code);
        Assert.DoesNotContain("nothing stored", Output);
    }

    [Fact]
    public void AnInvalidDbPath_IsExplained_AndExitsOne()
    {
        _h.WriteConfig("[transcripts]\ndb_path = \"relative.db\"\n");

        var code = Status();

        Assert.Equal(1, code);
        Assert.Contains("transcripts.db_path", Output);
        Assert.DoesNotContain("nothing stored", Output);
        Assert.DoesNotContain(OldSearchLine, Output);
    }

    [Fact]
    public void AMalformedConfig_ExitsOne_PrintsTheError_NoSettingNoNothingStored_NoOldSearchLine()
    {
        var archive = _h.CreateSeparateArchive();
        _h.WriteMalformedConfig(archive);

        var code = Status();

        Assert.Equal(1, code);
        Assert.Contains("could not read the configuration", _h.Err.ToString());
        var all = Output;
        Assert.DoesNotContain("nothing stored", all);
        Assert.DoesNotContain("enabled =", all);
        Assert.DoesNotContain(OldSearchLine, all);
        Assert.Equal((1L, 1L), _h.ArchiveCounts(archive));
    }

    // ---- the embedding lines ------------------------------------------------------------------------------------------

    private const string RemoteOff = "words only: the embedding provider is remote and allow_remote_embedding is off";

    private void EnableArchive(string extra = "")
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n" + extra);
        _h.Sentinel.Write();
        _h.CreateArchive();
    }

    private void Remote(bool allow, int dims = 384)
    {
        EnableArchive($"allow_remote_embedding = {(allow ? "true" : "false")}\n[embedding]\nprovider = \"openai\"\n");
        _h.Embedder.Descriptor = new EmbedderDescriptor("openai", "text-embedding-3-small", "", dims);
    }

    private int RunEmbed() => WithSilentStderr(() => _h.Run(h => h.Embed()));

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

    private string[] Lines => _h.Out.ToString().Replace("\r", "").Split('\n');

    /// <summary>The five lines that follow <c>chunks: N</c>.</summary>
    private string[] EmbedBlock()
    {
        var lines = Lines;
        var at = Array.FindIndex(lines, l => l.StartsWith("chunks: ", StringComparison.Ordinal));
        Assert.True(at >= 0, _h.Out.ToString());
        return lines[(at + 1)..(at + 6)];
    }

    private string LastRunTime() =>
        _h.Time.GetUtcNow().ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    [Fact]
    public void ReadyWithVectors_PrintsTheFiveLinesAfterTheChunkCount()
    {
        EnableArchive();
        _h.SeedChunks(5);
        Assert.Equal(0, RunEmbed());

        Assert.Equal(0, Status());

        Assert.Equal(
            [
                "embedding: 5 of 5 chunks embedded (0 waiting)",
                "embedder:  local bge-small-en-v1.5 (ready)",
                "vectors:   made by local bge-small-en-v1.5",
                $"last embed run: {LastRunTime()}, embedded 5, 0 remaining, finished",
                "search:    meaning and words",
            ],
            EmbedBlock());
        Assert.Equal(2, _h.Embedder.Disposed); // the embed run's and the status's
    }

    [Fact]
    public void NothingEmbeddedYet()
    {
        EnableArchive();
        _h.SeedChunks(2);

        Assert.Equal(0, Status());

        Assert.Equal(
            [
                "embedding: 0 of 2 chunks embedded (2 waiting)",
                "embedder:  local bge-small-en-v1.5 (ready)",
                "vectors:   none yet",
                "last embed run: none",
                "search:    meaning and words",
            ],
            EmbedBlock());
    }

    [Fact]
    public void CouldNotBeEmbedded_IsCounted()
    {
        EnableArchive();
        _h.SeedChunks(4);
        using (var conn = _h.Connect())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE tx_chunk SET embed_attempts = 3 WHERE content = 'chunk-2'";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(0, Status());
        Assert.Equal("embedding: 0 of 4 chunks embedded (3 waiting, 1 could not be embedded)", EmbedBlock()[0]);
    }

    [Fact]
    public void RemoteWithoutOptIn_WordsOnly_NothingInspected()
    {
        Remote(allow: false);
        _h.SeedChunks(2);
        _h.Inspector = cfg => EmbedderInspection.Inspect(cfg); // would print a stack trace if it ran

        Assert.Equal(0, Status());

        var block = EmbedBlock();
        Assert.Equal("embedder:  " + RemoteOff, block[1]);
        Assert.Equal("vectors:   none yet", block[2]);
        Assert.Equal("search:    words only", block[4]);
        Assert.Empty(_h.Inspections);
    }

    [Fact]
    public void Dimension_WordsOnly()
    {
        Remote(allow: true, dims: 768);
        _h.SeedChunks(2);

        Assert.Equal(0, Status());

        var block = EmbedBlock();
        Assert.Equal("embedder:  words only: the provider's vectors have 768 dimensions; the archive holds 384", block[1]);
        Assert.Equal("search:    words only", block[4]);
    }

    [Fact]
    public void ModelNotReady_WordsOnly()
    {
        EnableArchive();
        _h.SeedChunks(2);
        _h.Readiness = new EmbedderReadiness(false, "model.onnx is missing");

        Assert.Equal(0, Status());

        var block = EmbedBlock();
        Assert.Equal("embedder:  words only: embedding model not ready (model.onnx is missing)", block[1]);
        Assert.Equal("search:    words only", block[4]);
    }

    [Fact]
    public void VectorsMadeByAnotherModel_NotUsed_WordsOnly()
    {
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, RunEmbed());
        _h.Embedder = new FakeEmbedder { Descriptor = new EmbedderDescriptor("local", "other-model", "r", 384) };

        Assert.Equal(0, Status());

        var block = EmbedBlock();
        Assert.Equal(
            "embedder:  words only: vectors were made by local/bge-small-en-v1.5; the running embedder is local/other-model",
            block[1]);
        Assert.Equal("vectors:   made by local bge-small-en-v1.5 (not used)", block[2]);
        Assert.Equal("search:    words only", block[4]);
    }

    [Fact]
    public void ThrowingFactory_PrintsTheNotReadyLine()
    {
        Remote(allow: true); // no endpoint: the real factory throws
        _h.SeedChunks(2);
        _h.Inspector = cfg => EmbedderInspection.Inspect(cfg);

        Assert.Equal(0, WithSilentStderr(() => Status()));

        var block = EmbedBlock();
        Assert.Equal(
            "embedder:  words only: embedding model not ready (embedding.endpoint required when provider = 'openai')",
            block[1]);
        Assert.Equal("search:    words only", block[4]);
    }

    [Fact]
    public void ThrowingFactory_WithoutOptIn_PrintsTheRemoteLine()
    {
        Remote(allow: false);
        _h.SeedChunks(2);
        _h.Inspector = cfg => EmbedderInspection.Inspect(cfg);

        Assert.Equal(0, Status());

        Assert.Equal("embedder:  " + RemoteOff, EmbedBlock()[1]);
        Assert.Empty(_h.Inspections);
    }

    [Fact]
    public void ArchiveOff_WithData_NotApplicable_NothingInspected()
    {
        _h.CreateArchive();
        _h.SeedChunks(2);

        Assert.Equal(0, Status());

        var block = EmbedBlock();
        Assert.Equal("embedder:  not applicable (the archive is off)", block[1]);
        Assert.Equal("search:    not available (the archive is off)", block[4]);
        Assert.Empty(_h.Inspections);
    }

    [Fact]
    public void LastRun_StoppedByAFailure_PrintsTheRecordedState()
    {
        EnableArchive();
        _h.SeedChunks(2);
        _h.Embedder.OnEmbed = _ => throw new IOException("the disk went away");
        Assert.Equal(1, RunEmbed());
        _h.Embedder.OnEmbed = null;

        Assert.Equal(0, Status());

        Assert.Equal(
            $"last embed run: {LastRunTime()}, embedded 0, 2 remaining, stopped: embedding failed: the disk went away",
            EmbedBlock()[3]);
    }

    [Fact]
    public void LastRun_StoppedByTheGate_PrintsTheRecordedState()
    {
        EnableArchive();
        _h.SeedChunks(2);
        _h.Embedder.OnEmbed = _ => throw new InvalidOperationException("model.onnx not found");
        Assert.Equal(1, RunEmbed());

        Assert.Equal(0, Status());

        Assert.Equal(
            $"last embed run: {LastRunTime()}, embedded 0, 2 remaining, " +
            "stopped: words only: embedding model not ready (model.onnx not found)",
            EmbedBlock()[3]);
    }

    [Fact]
    public void Status_ProbeDimensionRefusal_ShowsWordsOnly()
    {
        Remote(allow: true);
        _h.Embedder.Length = 1536; // the configured 384 is ignored by the service
        _h.SeedChunks(2);
        Assert.Equal(1, RunEmbed());

        Assert.Equal(0, Status());

        const string refused = "words only: the provider's vectors have 1536 dimensions; the archive holds 384";
        var block = EmbedBlock();
        Assert.Equal("embedder:  " + refused, block[1]);
        Assert.Equal($"last embed run: {LastRunTime()}, embedded 0, 2 remaining, stopped: {refused}", block[3]);
        Assert.Equal("search:    words only", block[4]);
    }

    [Fact]
    public void Status_DimensionRefusalOverride_ClearsWhenConfigChanges()
    {
        Remote(allow: true);
        _h.Embedder.Length = 1536;
        _h.SeedChunks(2);
        Assert.Equal(1, RunEmbed());

        // another model now: the recorded refusal was the old model's
        _h.Embedder = new FakeEmbedder { Descriptor = new EmbedderDescriptor("openai", "text-embedding-3-large", "", 384) };

        Assert.Equal(0, Status());

        var block = EmbedBlock();
        Assert.Equal("embedder:  openai text-embedding-3-large (ready)", block[1]);
        Assert.Equal("search:    meaning and words", block[4]);

        // and back to the refused model: the override applies again
        _h.Embedder = new FakeEmbedder { Descriptor = new EmbedderDescriptor("openai", "text-embedding-3-small", "", 384) };
        Assert.Equal(0, Status());
        Assert.Equal("search:    words only", EmbedBlock()[4]);
    }

    [Fact]
    public void ProductionInspection_LocalProvider_CreatesNoModelsDirectory_AndLogsNothing()
    {
        // No inspector seam: the command's own inspection of the local embedder runs, under the harness's temp HOME.
        EnableArchive();
        _h.SeedChunks(1);
        var userModels = Path.Combine(Environment.GetEnvironmentVariable("HOME")!, ".total-recall", "models");
        var stderr = new StringWriter();
        var original = Console.Error;
        int code;
        try
        {
            Console.SetError(stderr);
            code = _h.Run(h => new StatusCommand(h.ReadSettings, h.DbPath, h.ReadStorageMode, h.Sentinel, () => false,
                _ => false, h.Out, h.Err, h.ConfigPath, h.ReadEmbeddingConfig, inspector: null));
        }
        finally
        {
            Console.SetError(original);
        }

        Assert.Equal(0, code);
        Assert.StartsWith("embedder:  ", EmbedBlock()[1]);
        Assert.Contains("bge-small-en-v1.5", EmbedBlock()[1]);
        Assert.False(Directory.Exists(userModels), $"status created {userModels}");
        Assert.False(Directory.Exists(Path.GetDirectoryName(userModels)), "status created the user .total-recall directory");
        Assert.Equal("", stderr.ToString());
    }

    // ---- one configuration load (#320) -----------------------------------------------------------------------------

    [Fact]
    public void Status_ReadsEachPartOfTheConfigurationOnce()
    {
        EnableArchive();
        _h.SeedChunks(1);
        int settings = 0, modes = 0, embeddings = 0;
        var command = new StatusCommand(
            () => { settings++; return _h.ReadSettings(); }, _h.DbPath,
            () => { modes++; return _h.ReadStorageMode(); }, _h.Sentinel, () => false, _ => false, _h.Out, _h.Err,
            _h.ConfigPath, () => { embeddings++; return _h.ReadEmbeddingConfig(); }, _ => FakeInspection());

        var code = command.RunAsync([]).GetAwaiter().GetResult();

        Assert.Equal(0, code);
        Assert.Equal((1, 1, 1), (settings, modes, embeddings));
    }

    [Fact]
    public void Status_InProduction_LoadsTheConfigurationFileOnce()
    {
        EnableArchive();
        _h.SeedChunks(1);
        var loads = 0;
        var command = new StatusCommand
        {
            LoadTable = () => { loads++; return new ConfigLoader().LoadEffectiveTable(); },
        };
        var original = Console.Out;
        var output = new StringWriter();
        int code;
        try
        {
            Console.SetOut(output);
            code = command.RunAsync([]).GetAwaiter().GetResult();
        }
        finally
        {
            Console.SetOut(original);
        }

        Assert.Equal(0, code);
        Assert.Contains("enabled = true", output.ToString());
        Assert.Equal(1, loads);
    }

    private EmbedderInspectionResult FakeInspection()
    {
        var d = _h.Embedder.Descriptor;
        return new EmbedderInspectionResult(
            _h.Embedder, new ArchiveFingerprint(d.Provider, d.Model, d.Revision, d.Dimensions), _h.Readiness, null);
    }

    [Fact]
    public void UnreadableArchive_IsNamedByItsLocation()
    {
        EnableArchive();
        using (var conn = _h.Connect())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE tx_chunk";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var code = Status();

        Assert.Equal(1, code);
        Assert.Contains("could not read the archive at main database (" + _h.DbPath + "): ", _h.Err.ToString());
    }

    // ---- the other location (#320) ---------------------------------------------------------------------------------

    private const string OtherNote = "note: an archive also exists in the main database (";

    private string UseSeparateArchive(bool create)
    {
        var path = create ? _h.CreateSeparateArchive() : Path.Combine(_h.DataDir, "archive.db");
        _h.WriteConfig($"[transcripts]\nenabled = true\ndb_path = \"{path.Replace("\\", "\\\\")}\"\n");
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SeparateArchive_WithOneInTheMainDatabase_NamesIt_AndLeavesTheFileAlone(bool separateExists)
    {
        _h.CreateArchive();
        UseSeparateArchive(separateExists);
        var before = File.ReadAllBytes(_h.DbPath);

        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains(OtherNote + _h.DbPath + ")", _h.Out.ToString());
        Assert.Equal(before, File.ReadAllBytes(_h.DbPath));
    }

    [Fact]
    public void SeparateArchive_WithNoneInTheMainDatabase_SaysNothingAboutIt()
    {
        UseSeparateArchive(create: true);

        var code = Status();

        Assert.Equal(0, code);
        Assert.DoesNotContain(OtherNote, _h.Out.ToString());
        Assert.False(File.Exists(_h.DbPath));
    }

    [Fact]
    public void ArchiveInTheMainDatabase_SaysNothingAboutAnotherLocation()
    {
        _h.CreateArchive();
        EnableArchive();

        Status();

        Assert.DoesNotContain(OtherNote, _h.Out.ToString());
    }

    [Fact]
    public void SeparateArchive_WithAnUnreadableMainDatabase_SaysItCouldNotCheck()
    {
        UseSeparateArchive(create: true);
        File.WriteAllText(_h.DbPath, new string('x', 4096));

        var code = Status();

        Assert.Equal(0, code);
        Assert.Contains("note: could not check the main database (" + _h.DbPath + ") for an archive: ", _h.Out.ToString());
        Assert.DoesNotContain(OtherNote, _h.Out.ToString());
    }

    // ---- the archive's re-embed after a model change (sub-spec section 7) -------------------------------------------

    private static readonly EmbedderDescriptor OtherModel = new("local", "other-model", "r", 384);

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
        cmd.Parameters.AddWithValue("$d", d.Dimensions.ToString(CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Two chunks embedded by bge, then the running embedder switched to <see cref="OtherModel"/>.</summary>
    private void EmbeddedThenModelChanged(string extra = "")
    {
        EnableArchive(extra);
        _h.SeedChunks(2);
        Assert.Equal(0, RunEmbed());
        _h.Embedder = new FakeEmbedder { Descriptor = OtherModel };
    }

    /// <summary>The line after the five embedding lines, or null when the block ends there.</summary>
    private string? TaskLine()
    {
        var lines = Lines;
        var at = Array.FindIndex(lines, l => l.StartsWith("search:    ", StringComparison.Ordinal));
        Assert.True(at >= 0, _h.Out.ToString());
        var next = lines[at + 1];
        return next.StartsWith("re-embedding", StringComparison.Ordinal)
               || next.StartsWith("waiting", StringComparison.Ordinal)
               || next.StartsWith("words only after", StringComparison.Ordinal)
            ? next
            : null;
    }

    [Fact]
    public void Status_ReembeddingLine()
    {
        EmbeddedThenModelChanged();
        StampMemories(OtherModel);

        // decided, not yet reset: 0 of all
        Assert.Equal(0, Status());
        Assert.Equal("re-embedding after a model change: 0 of 2 chunks", TaskLine());

        // reset, one chunk done since
        using (var store = _h.OpenArchive())
        {
            var other = new ArchiveFingerprint(OtherModel.Provider, OtherModel.Model, OtherModel.Revision, OtherModel.Dimensions);
            Assert.Equal(RebuildResetKind.Reset, store.ResetVectorsForRebuild(other, "m", DateTimeOffset.UtcNow, (_, _) => false));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var conn = _h.Connect())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE tx_chunk SET embedded = 1 WHERE content = 'chunk-0'";
            cmd.ExecuteNonQuery();
        }
        _h.Out.GetStringBuilder().Clear();

        Assert.Equal(0, Status());
        Assert.Equal("re-embedding after a model change: 1 of 2 chunks", TaskLine());
    }

    [Fact]
    public void Status_WaitingLine()
    {
        EmbeddedThenModelChanged();

        Assert.Equal(0, Status());
        Assert.Equal("waiting for the memories to finish re-embedding", TaskLine());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Status_WithTheMarkerOff_ShowsNoWaitingOrReembeddingLine(bool memoriesMigrated)
    {
        EmbeddedThenModelChanged();
        if (memoriesMigrated)
            StampMemories(OtherModel);
        _h.Sentinel.Remove();

        Assert.Equal(0, Status());
        Assert.Null(TaskLine());
    }

    [Fact]
    public void Status_WarnMismatch_SaysWhyWordsOnly()
    {
        EmbeddedThenModelChanged("[embedding]\non_model_change = \"warn\"\n");
        StampMemories(OtherModel);

        Assert.Equal(0, Status());
        Assert.Equal(
            "words only after a model change: on_model_change is warn; run 'total-recall transcripts embed --rebuild'",
            TaskLine());
    }

    [Fact]
    public void Status_NoModelChange_NoTaskLine()
    {
        EnableArchive();
        _h.SeedChunks(2);
        Assert.Equal(0, RunEmbed());

        Assert.Equal(0, Status());
        Assert.Null(TaskLine());
    }

    // ---- the automated sessions line ------------------------------------------------------------------------------------

    private const string InvalidPrefix = "automated: \"";

    private void RecordSkipped(params string[] ids)
    {
        using (var store = _h.OpenArchive())
        {
            foreach (var id in ids)
                Assert.Equal(SkipWriteOutcome.Written,
                    store.RecordSkippedAutomated("claude-code", id, "owner/repo", null, 10, 20, null));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    /// <summary>The line after the embedding block (and its re-embed line, if any).</summary>
    private string AutomatedLine()
    {
        var line = Array.Find(Lines, l => l.StartsWith("automated sessions: ", StringComparison.Ordinal));
        Assert.True(line is not null, _h.Out.ToString());
        return line!;
    }

    [Fact]
    public void Skip_PrintsTheSkippedAndStoredCounts_AfterTheSearchLine()
    {
        EnableArchive();
        _h.AddSession("claude-code", "s1");
        RecordSkipped("a1", "a2");

        Assert.Equal(0, Status());

        Assert.Equal("automated sessions: skipped by default; 2 recorded as skipped, 0 stored (kept earlier)", AutomatedLine());
        var lines = Lines;
        Assert.True(Array.IndexOf(lines, AutomatedLine()) >
                    Array.FindIndex(lines, l => l.StartsWith("search:    ", StringComparison.Ordinal)));
        Assert.DoesNotContain(InvalidPrefix, _h.Out.ToString());
    }

    [Fact]
    public void Skip_ShowsAutomatedSessionsStoredEarlier()
    {
        EnableArchive();
        _h.AddSession("claude-code", "s1", kind: "automated");
        _h.AddSession("pi", "s2", kind: "automated");
        RecordSkipped("a1");

        Assert.Equal(0, Status());

        Assert.Equal("automated sessions: skipped by default; 1 recorded as skipped, 2 stored (kept earlier)", AutomatedLine());
    }

    [Fact]
    public void Keep_PrintsTheStoredCount()
    {
        EnableArchive("automated = \"keep\"\n");
        _h.AddSession("claude-code", "s1", kind: "automated");

        Assert.Equal(0, Status());

        Assert.Equal("automated sessions: kept; 1 stored", AutomatedLine());
        Assert.DoesNotContain(InvalidPrefix, _h.Out.ToString());
    }

    [Fact]
    public void AnInvalidValue_ArchiveOn_SaysSoAndUsesSkip()
    {
        EnableArchive("automated = \"words\"\n");

        Assert.Equal(0, Status());

        Assert.Equal("automated sessions: skipped by default; 0 recorded as skipped, 0 stored (kept earlier)", AutomatedLine());
        Assert.Contains("automated: \"words\" is not \"skip\" or \"keep\"; using skip", Lines);
    }

    [Fact]
    public void AnInvalidValue_ArchiveOffButPresent_StillPrintsTheCountsAndTheInvalidLine()
    {
        _h.WriteConfig("[transcripts]\nautomated = 3\n");
        _h.CreateArchive();
        RecordSkipped("a1");

        Assert.Equal(0, Status());

        Assert.Contains("enabled = false", _h.Out.ToString());
        Assert.Equal("automated sessions: skipped by default; 1 recorded as skipped, 0 stored (kept earlier)", AutomatedLine());
        Assert.Contains("automated: \"3\" is not \"skip\" or \"keep\"; using skip", Lines);
    }

    [Fact]
    public void AnInvalidValue_NoArchive_PrintsTheCountFreeLineAndTheInvalidLine()
    {
        _h.WriteConfig("[transcripts]\nautomated = true\n");

        Assert.Equal(0, Status());

        Assert.Contains("off, nothing stored", Lines);
        Assert.Equal("automated sessions: skipped by default", AutomatedLine());
        Assert.Contains("automated: \"true\" is not \"skip\" or \"keep\"; using skip", Lines);
        Assert.False(File.Exists(_h.DbPath));
    }

    [Fact]
    public void AnInvalidValue_LocationUnavailable_PrintsTheInvalidLine_AndExitsOne()
    {
        _h.WriteConfig("[transcripts]\ndb_path = \"relative.db\"\nautomated = \"words\"\n");

        Assert.Equal(1, Status());

        Assert.Contains("location: unavailable", Lines);
        Assert.Contains("automated: \"words\" is not \"skip\" or \"keep\"; using skip", Lines);
        Assert.Null(Array.Find(Lines, l => l.StartsWith("automated sessions: ", StringComparison.Ordinal)));
    }

    [Fact]
    public void NoArchive_PrintsTheCountFreeLine()
    {
        Assert.Equal(0, Status());
        Assert.Equal("automated sessions: skipped by default", AutomatedLine());
        Assert.DoesNotContain(InvalidPrefix, _h.Out.ToString());

        _h.Out.GetStringBuilder().Clear();
        _h.WriteConfig("[transcripts]\nautomated = \"keep\"\n");
        Assert.Equal(0, Status());
        Assert.Equal("automated sessions: kept", AutomatedLine());
    }

    [Fact]
    public void ExtraArguments_AreAUsageError()
    {
        Assert.Equal(2, Status("--json"));
    }

    [Fact]
    public void TheCommand_IsInTheTranscriptsGroup_AndVisible()
    {
        var command = new StatusCommand();
        Assert.Equal("status", command.Name);
        Assert.Equal("transcripts", command.Group);
        Assert.False(command.Hidden);
    }
}

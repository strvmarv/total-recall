using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using TotalRecall.Cli.Commands.Transcripts;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

[Collection("ConsoleCapture")]
public sealed class BackfillCommandTests : IDisposable
{
    private readonly TranscriptsHarness _h = new();
    private readonly ClaudeFixtureHome _home = new();
    private readonly PiFixtureHome _pi = new();
    private readonly List<string> _factoryCalls = [];

    public BackfillCommandTests() => _h.Interactive = false; // backfill needs no terminal

    public void Dispose()
    {
        _h.Dispose();
        _home.Dispose();
        _pi.Dispose();
    }

    private string Cwd => Path.Combine(_home.Root, "work", "proj"); // never created: key "proj"

    private string Output => _h.Out.ToString() + _h.Err.ToString();

    private void EnableArchive()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n");
        _h.CreateArchive();
    }

    /// <summary>A pi sessions directory that does not exist: pi is not detected unless a test asks for its fixtures.</summary>
    private string MissingPi => Path.Combine(_home.Root, "no-pi-sessions");

    /// <summary>
    /// A host-aware factory that records its calls: <c>claude-code</c> gets <paramref name="adapter"/> (default: the
    /// real adapter over the Claude fixture tree), <c>pi</c> gets <paramref name="pi"/> (default: a pi adapter over a
    /// directory that does not exist).
    /// </summary>
    private Func<string, ITranscriptAdapter> Factory(ITranscriptAdapter? adapter = null, ITranscriptAdapter? pi = null) => host =>
    {
        _factoryCalls.Add(host);
        return host == BackfillCommand.Pi
            ? pi ?? new PiAdapter(MissingPi, 2)
            : adapter ?? new ClaudeCodeAdapter(_home.ProjectsDir);
    };

    /// <summary>Both hosts get their real adapters over the fixture trees.</summary>
    private Func<string, ITranscriptAdapter> BothHosts() => Factory(pi: new PiAdapter(_pi.SessionsDir, 2));

    private Func<string, ITranscriptAdapter> ThrowingFactory() => Factory(new ThrowingAdapter(), new ThrowingAdapter());

    private string PiCwd(string name) => Path.Combine(_pi.Root, "work", name); // never created: key <name>

    private void PlacePi(params string[] fixtures)
    {
        foreach (var fixture in fixtures)
            _pi.Place(fixture, PiCwd(fixture), "pi-" + fixture);
    }

    private static int Occurrences(string text, string part)
    {
        var n = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    private int Backfill(Func<string, ITranscriptAdapter> factory, CancellationToken ct = default, params string[] args) =>
        _h.Run(h => h.Backfill(factory, ct), args);

    private int Backfill(params string[] args) => Backfill(Factory(), default, args);

    private int Status() => _h.Run(h => h.Status());

    private static int Number(string output, string label)
    {
        var m = Regex.Match(output, Regex.Escape(label) + @" (\d+)");
        Assert.True(m.Success, $"'{label} <n>' not found in: {output}");
        return int.Parse(m.Groups[1].Value);
    }

    // ---- the order of operations -----------------------------------------------------------------------------------

    [Fact]
    public void ArchiveOff_RefusesExit1_FactoryNeverCalled_NothingRead()
    {
        _h.CreateArchive();
        _home.Place("decision", Cwd);

        var code = Backfill(ThrowingFactory());

        Assert.Equal(1, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains(
            "transcripts backfill: the transcript archive is off; run 'total-recall transcripts enable' in a terminal to turn it on",
            _h.Err.ToString());
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void Postgres_RefusesExit1_FactoryNeverCalled()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n[storage]\nmode = \"postgres\"\nconnection_string = \"Host=h\"\n");

        var code = Backfill(ThrowingFactory());

        Assert.Equal(1, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains("postgres", _h.Err.ToString());
    }

    [Fact]
    public void TablesAbsent_SaysEnableCreatesThem_Exit1_FactoryNeverCalled()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n");

        var code = Backfill(ThrowingFactory());

        Assert.Equal(1, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains(
            $"transcripts backfill: the archive tables do not exist at main database ({_h.DbPath}); " +
            "'total-recall transcripts enable' creates them",
            _h.Err.ToString());
        Assert.False(File.Exists(_h.DbPath));
    }

    [Fact]
    public void MalformedConfig_Exit1_FactoryNeverCalled()
    {
        var archive = _h.CreateSeparateArchive();
        _h.WriteMalformedConfig(archive);

        var code = Backfill(ThrowingFactory());

        Assert.Equal(1, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains("could not read the configuration", _h.Err.ToString());
        Assert.Equal((1L, 1L), _h.ArchiveCounts(archive));
    }

    // ---- arguments -------------------------------------------------------------------------------------------------

    [Fact]
    public void Backfill_UnknownHost_UsageErrorNamesBothHosts()
    {
        EnableArchive();

        var code = Backfill(ThrowingFactory(), default, "--host", "cursor");

        Assert.Equal(2, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains("unknown host 'cursor'; the hosts are claude-code and pi", _h.Err.ToString());
        Assert.Contains("Usage: total-recall transcripts backfill [--host claude-code|pi] [--no-embed]", _h.Err.ToString());
    }

    [Fact]
    public void HostWithoutValue_Exit2()
    {
        EnableArchive();

        Assert.Equal(2, Backfill(ThrowingFactory(), default, "--host"));
        Assert.Empty(_factoryCalls);
    }

    [Fact]
    public void RepeatedHost_Exit2()
    {
        EnableArchive();

        var code = Backfill(ThrowingFactory(), default, "--host", "claude-code", "--host", "claude-code");

        Assert.Equal(2, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains("--host is given once", _h.Err.ToString());
    }

    [Fact]
    public void UnreadableArchive_SaysCouldNotRead_Exit1_FactoryNeverCalled()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n");
        Directory.CreateDirectory(_h.DataDir);
        File.WriteAllText(_h.DbPath, "this is not a database, it only has the name of one. ".PadRight(4096, 'x'));

        var code = Backfill(ThrowingFactory());

        Assert.Equal(1, code);
        Assert.Empty(_factoryCalls);
        Assert.Contains($"transcripts backfill: could not read the archive at main database ({_h.DbPath}): ", _h.Err.ToString());
    }

    [Fact]
    public void CancelKey_FirstPressStopsTheRun_SecondPressEndsTheProcess()
    {
        using var cts = new CancellationTokenSource();

        Assert.True(BackfillCommand.KeepProcessOnCancelKey(cts));    // e.Cancel = true: the process stays
        Assert.True(cts.IsCancellationRequested);
        Assert.False(BackfillCommand.KeepProcessOnCancelKey(cts));   // a second press: the process ends as usual

        var disposed = new CancellationTokenSource();
        disposed.Dispose();
        Assert.True(BackfillCommand.KeepProcessOnCancelKey(disposed));
    }

    [Fact]
    public void UnexpectedArgument_Exit2()
    {
        EnableArchive();

        Assert.Equal(2, Backfill(ThrowingFactory(), default, "everything"));
        Assert.Equal(2, Backfill(ThrowingFactory(), default, "--all"));
        Assert.Empty(_factoryCalls);
    }

    [Fact]
    public void NeedsNoTerminal()
    {
        EnableArchive();
        _h.Interactive = false;

        var code = Backfill("--host", "claude-code");

        Assert.Equal(0, code);
        Assert.Empty(_h.Prompts);
        Assert.Equal(["claude-code"], _factoryCalls);
    }

    // ---- running ---------------------------------------------------------------------------------------------------

    [Fact]
    public void NoProjectsDirectory_SaysSo_Exit0()
    {
        EnableArchive();
        var missing = Path.Combine(_home.Root, "no-such-dir");

        var code = Backfill(Factory(new ClaudeCodeAdapter(missing)));

        Assert.Equal(0, code);
        Assert.Contains($"no Claude Code sessions found at {missing}", _h.Out.ToString());
    }

    [Fact]
    public void Backfill_Corpus_DefaultSettings_SkipsAutomated_StoresAndPrintsSummary_Exit0()
    {
        EnableArchive();   // no [transcripts] automated: "skip"
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        _home.Place("error", Cwd);
        var sdk = _home.Place("automated-sdk", Cwd);
        _home.Place("no-kept", Cwd);

        var code = Backfill();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 5 sessions seen", output);
        Assert.Contains("  new 3, updated 0, unchanged 0, excluded 0, empty 1, skipped 0, changed 0, retry 0, failed 0", output);
        Assert.Equal(0, _h.Scalar($"SELECT count(*) FROM tx_session WHERE host_session_id = '{sdk.Id}'"));
        Assert.Equal(1, _h.Scalar($"SELECT count(*) FROM tx_skipped WHERE host_session_id = '{sdk.Id}'"));
        var chunks = _h.Scalar("SELECT count(*) FROM tx_chunk");
        Assert.True(chunks > 0);
        // The skipped line comes right after the host's three summary lines, which are unchanged.
        Assert.Contains(
            $"  chunks: new {chunks}, changed 0, unchanged 0, removed 0\n" +
            "  skipped 1 automated sessions (subagent and one-shot runs); set [transcripts] automated = \"keep\" to archive them.\n",
            output.Replace("\r", ""));

        Assert.Equal(0, Status());
        var status = _h.Out.ToString();
        Assert.Matches(@"(?m)^  proj interactive: 3 sessions, \d+ chunks$", status);
        Assert.DoesNotMatch(@"(?m)^  proj automated:", status);
    }

    [Fact]
    public void Backfill_Corpus_Keep_StoresAndPrintsSummary_Exit0()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\nautomated = \"keep\"\n");
        _h.CreateArchive();
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        _home.Place("error", Cwd);
        _home.Place("automated-sdk", Cwd);
        _home.Place("no-kept", Cwd);

        var code = Backfill();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 5 sessions seen", output);
        Assert.Contains("  new 4, updated 0, unchanged 0, excluded 0, empty 1, skipped 0, changed 0, retry 0, failed 0", output);
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_skipped"));
        var chunks = _h.Scalar("SELECT count(*) FROM tx_chunk");
        Assert.True(chunks > 0);
        Assert.Contains($"  chunks: new {chunks}, changed 0, unchanged 0, removed 0", output);
        Assert.DoesNotContain("unreadable lines", output);
        Assert.DoesNotContain("changed (kept as stored)", output);
        Assert.DoesNotContain("interrupted", output);
        Assert.DoesNotContain("automated sessions (subagent and one-shot runs)", output);

        Assert.Equal(0, Status());
        var status = _h.Out.ToString();
        Assert.Contains("by project and kind:", status);
        Assert.Matches(@"(?m)^  proj interactive: 3 sessions, \d+ chunks$", status);
        Assert.Matches(@"(?m)^  proj automated: 1 sessions, \d+ chunks$", status);
        Assert.Contains("search:    meaning and words", status);
        Assert.DoesNotContain("not available in this version", status);
    }

    [Fact]
    public void Backfill_RetentionDays_OldFileSkipped_CountedExcluded()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\nretention_days = 30\n");
        _h.CreateArchive();
        var old = _home.Place("decision", Cwd, "old-file");
        var recent = _home.Place("compaction", Cwd, "recent-file");
        var now = _h.Time.GetUtcNow();
        _home.SetMtime(old, now.AddDays(-31));
        _home.SetMtime(recent, now.AddDays(-1));

        var code = Backfill();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 2 sessions seen", output);
        Assert.Contains("  new 1, updated 0, unchanged 0, excluded 1, empty 0, skipped 0, changed 0, retry 0, failed 0", output);
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_session WHERE host_session_id = 'old-file'"));
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_session WHERE host_session_id = 'recent-file'"));
    }

    [Fact]
    public void SecondRun_AllUnchanged()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        Assert.Equal(0, Backfill());
        Assert.True(_h.Scalar("SELECT count(*) FROM tx_chunk") > 0);

        var code = Backfill();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 2 sessions seen", output);
        Assert.Contains("  new 0, updated 0, unchanged 2, excluded 0, empty 0, skipped 0, changed 0, retry 0, failed 0", output);
        Assert.Contains("  chunks: new 0, changed 0, unchanged 0, removed 0", output);
    }

    [Fact]
    public void Version1Archive_IsMigratedTo5()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        Assert.Equal(0, Backfill());
        Assert.Equal(5, _h.Scalar("SELECT MAX(version) FROM tx_schema_version"));

        // TranscriptMigrationRunner is internal to Infrastructure, so an old archive is rebuilt by undoing
        // migrations 5, 4, 3 and 2 by hand (newest first).
        using (var conn = _h.Connect())
        {
            foreach (var sql in new[]
                     {
                         "DROP TABLE tx_skipped",
                         "DELETE FROM tx_schema_version WHERE version = 5",
                         "ALTER TABLE tx_forgotten DROP COLUMN pruned",
                         "DELETE FROM tx_schema_version WHERE version = 4",
                         "DROP TRIGGER tx_chunk_vec_ad",
                         "DROP TRIGGER tx_chunk_vec_au",
                         "DROP TRIGGER tx_session_vec_ku",
                         "DROP TRIGGER tx_chunk_reset_au",
                         "DROP TRIGGER tx_chunk_fts_au",
                         "CREATE TRIGGER tx_chunk_fts_au AFTER UPDATE ON tx_chunk BEGIN " +
                         "INSERT INTO tx_chunk_fts(tx_chunk_fts, rowid, content) VALUES('delete', old.id, old.content); " +
                         "INSERT INTO tx_chunk_fts(rowid, content) VALUES (new.id, new.content); END",
                         "DROP INDEX idx_tx_chunk_unembedded",
                         "DROP TABLE tx_chunk_vec",
                         "ALTER TABLE tx_chunk DROP COLUMN embed_attempts",
                         "DELETE FROM tx_schema_version WHERE version = 3",
                         "DROP INDEX idx_tx_session_project_kind",
                         "ALTER TABLE tx_session DROP COLUMN settled_user_turns",
                         "ALTER TABLE tx_session DROP COLUMN built_under_cutoff",
                         "ALTER TABLE tx_session DROP COLUMN project_root",
                         "DELETE FROM tx_schema_version WHERE version = 2",
                     })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.Equal(1, _h.Scalar("SELECT MAX(version) FROM tx_schema_version"));

        var code = Backfill();

        Assert.Equal(0, code);
        Assert.Equal(5, _h.Scalar("SELECT MAX(version) FROM tx_schema_version"));
        Assert.Equal(0, Status());
        Assert.Contains("schema version: 5", _h.Out.ToString());
    }

    [Fact]
    public void OneFailingFile_CountedFailed_OthersStored_Exit1()
    {
        EnableArchive();
        var bad = _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        _home.Place("error", Cwd);
        var adapter = new HookAdapter(new ClaudeCodeAdapter(_home.ProjectsDir),
            s => { if (s.HostSessionId == bad.Id) throw new IOException("disk error"); }, everyTime: true);

        var original = Console.Error;
        int code;
        try
        {
            Console.SetError(new StringWriter());
            code = Backfill(Factory(adapter));
        }
        finally
        {
            Console.SetError(original);
        }

        Assert.Equal(1, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 3 sessions seen", output);
        Assert.Contains("new 2, updated 0, unchanged 0, excluded 0, empty 0, skipped 0, changed 0, retry 0, failed 1", output);
        Assert.Equal(2, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void ReplacedFile_ListedAsChanged_ChunksKept()
    {
        EnableArchive();
        var session = _home.Place("decision", Cwd);
        Assert.Equal(0, Backfill());
        var chunks = _h.Scalar("SELECT count(*) FROM tx_chunk");
        Assert.True(chunks > 0);

        _home.Replace(session, "error");
        var code = Backfill();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("changed 1,", output);
        Assert.Contains($"  changed (kept as stored): claude-code:{session.Id}", output);
        Assert.Equal(chunks, _h.Scalar("SELECT count(*) FROM tx_chunk"));
    }

    [Fact]
    public void Cancelled_PrintsSummarySoFar()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var code = Backfill(Factory(), cts.Token);

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 2 sessions seen", output);
        Assert.Contains("  interrupted: the remaining sessions were not processed", output);
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void Progress_Every50Sessions()
    {
        EnableArchive();
        for (var i = 0; i < 55; i++)
            _home.Place("no-kept", Cwd, $"progress-{i:D2}");

        var code = Backfill();

        Assert.Equal(0, code);
        var lines = _h.Out.ToString().Split('\n');
        var progress = Array.FindAll(lines, l => Regex.IsMatch(l, @"^\s+\d+/\d+ sessions\s*$"));
        Assert.Single(progress);
        Assert.Equal("  50/55 sessions", progress[0].TrimEnd());
        Assert.Contains("backfill claude-code: 55 sessions seen", _h.Out.ToString());
    }

    // ---- the embed step ----------------------------------------------------------------------------------------------

    private long Embedded => _h.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1");

    private long ChunkCount => _h.Scalar("SELECT count(*) FROM tx_chunk");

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

    [Fact]
    public void AfterIngest_ItEmbeds_AndSaysHowMany()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);

        var code = Backfill();

        Assert.Equal(0, code);
        var chunks = ChunkCount;
        Assert.True(chunks > 0);
        Assert.Equal(chunks, Embedded);
        Assert.Contains($"  embedded {chunks} chunks", _h.Out.ToString());
        Assert.Equal(1, _h.Embedder.Disposed);
    }

    [Fact]
    public void NoEmbed_PrintsOnlyTheWaitingCount()
    {
        EnableArchive();
        _home.Place("decision", Cwd);

        var code = Backfill(Factory(), default, "--no-embed");

        Assert.Equal(0, code);
        var chunks = ChunkCount;
        var output = _h.Out.ToString();
        Assert.Contains($"  {chunks} chunks wait for embedding", output);
        Assert.DoesNotContain("wait for embedding:", output);
        Assert.DoesNotContain("embedded ", output);
        Assert.Equal(0, Embedded);
        Assert.Empty(_h.Inspections);
        Assert.Empty(_h.Embedder.Texts);
    }

    [Fact]
    public void GateRefuses_IngestResultAndExitUnchanged_SummarySaysWhy()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n[embedding]\nprovider = \"openai\"\n");
        _h.CreateArchive();
        _home.Place("decision", Cwd);

        var code = Backfill();

        Assert.Equal(0, code);
        var chunks = ChunkCount;
        Assert.True(chunks > 0);
        Assert.Contains(
            $"  {chunks} chunks wait for embedding: words only: the embedding provider is remote and allow_remote_embedding is off",
            _h.Out.ToString());
        Assert.Contains("  new 1,", _h.Out.ToString());
        Assert.Equal(0, Embedded);
        Assert.Empty(_h.Inspections);
        Assert.Empty(_h.Embedder.Texts);
    }

    [Fact]
    public void ThrowingFactory_KeepsTheIngestExitCode_AndReportsTheState()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\nallow_remote_embedding = true\n[embedding]\nprovider = \"openai\"\n");
        _h.CreateArchive();
        _home.Place("decision", Cwd);
        _h.Inspector = cfg => EmbedderInspection.Inspect(cfg);

        var code = WithSilentStderr(() => Backfill());

        Assert.Equal(0, code);
        var chunks = ChunkCount;
        Assert.Contains(
            $"  {chunks} chunks wait for embedding: words only: embedding model not ready " +
            "(embedding.endpoint required when provider = 'openai')",
            _h.Out.ToString());
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void NoSessionsFound_StillEmbedsTheWaitingChunks()
    {
        EnableArchive();
        _h.SeedChunks(3);
        var missing = Path.Combine(_home.Root, "no-such-dir");

        var code = Backfill(Factory(new ClaudeCodeAdapter(missing)));

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains($"no Claude Code sessions found at {missing}", output);
        Assert.Contains("  embedded 3 chunks", output);
        Assert.Equal(3, Embedded);
    }

    [Fact]
    public void InterruptedIngest_SkipsTheEmbedStep()
    {
        EnableArchive();
        _h.SeedChunks(3);
        _home.Place("decision", Cwd);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var code = Backfill(Factory(), cts.Token);

        Assert.Equal(0, code);
        Assert.Contains("  interrupted: the remaining sessions were not processed", _h.Out.ToString());
        Assert.Equal(0, Embedded);
        Assert.Empty(_h.Inspections);
        Assert.Empty(_h.Embedder.Texts);
    }

    [Fact]
    public void FailingEmbedder_DoesNotChangeTheExitCode()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _h.Embedder.OnEmbed = _ => throw new IOException("the disk went away");

        var code = WithSilentStderr(() => Backfill());

        Assert.Equal(0, code);
        var chunks = ChunkCount;
        Assert.Contains($"  {chunks} chunks wait for embedding: embedding failed: the disk went away", _h.Out.ToString());
        Assert.Equal(0, Embedded);
    }

    [Fact]
    public void FailingEmbedder_AfterAFailedFile_KeepsExit1()
    {
        EnableArchive();
        var bad = _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        var adapter = new HookAdapter(new ClaudeCodeAdapter(_home.ProjectsDir),
            s => { if (s.HostSessionId == bad.Id) throw new IOException("disk error"); }, everyTime: true);
        _h.Embedder.OnEmbed = _ => throw new IOException("the disk went away");

        var code = WithSilentStderr(() => Backfill(Factory(adapter)));

        Assert.Equal(1, code);
        Assert.Contains("wait for embedding: embedding failed: the disk went away", _h.Out.ToString());
    }

    // ---- --progress json -------------------------------------------------------------------------------------------

    private int BackfillJson(CancellationToken ct = default, params string[] extra) =>
        Backfill(Factory(), ct, ["--progress", "json", .. extra]);

    private static string? State(JsonElement end) => end.GetProperty("state").GetString();

    private static string? Reason(JsonElement end) => end.GetProperty("reason").GetString();

    [Fact]
    public void Json_Success_SessionAndEmbedLines_ThenOneEnd()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);

        Assert.Equal(0, BackfillJson());

        var lines = _h.JsonLines();
        Assert.Equal(
            [
                """{"type":"sessions","host":"claude-code","done":1,"total":2}""",
                """{"type":"sessions","host":"claude-code","done":2,"total":2}""",
            ],
            lines.Take(2).Select(l => l.GetRawText()));
        var chunks = ChunkCount;
        Assert.Contains(lines, l => l.GetProperty("type").GetString() == "embed" && l.GetProperty("total").GetInt64() == chunks);
        Assert.Equal(
            $"{{\"type\":\"end\",\"state\":\"done\",\"reason\":null,\"failedFiles\":0,\"embedded\":{chunks},\"remaining\":0,\"couldNotEmbed\":0}}",
            _h.JsonEnd().GetRawText());
    }

    [Fact]
    public void Json_LeaseHeld_Busy_Exit0_SessionsImported()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        using (var store = _h.OpenArchive())
        {
            Assert.True(store.TryAcquireEmbedLease(
                new EmbedLeaseHolder("another-machine", 1, "run"), _h.Time.GetUtcNow(), (_, _) => true));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Assert.Equal(0, BackfillJson());

        var end = _h.JsonEnd();
        Assert.Equal("busy", State(end));
        Assert.NotNull(Reason(end));
        Assert.Equal(ChunkCount, end.GetProperty("remaining").GetInt64());
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void Json_ArchiveOff_Failed_Exit1()
    {
        _h.CreateArchive();

        Assert.Equal(1, BackfillJson());

        var end = _h.JsonEnd();
        Assert.Equal("failed", State(end));
        Assert.Contains("the transcript archive is off", Reason(end));
        Assert.Equal(0, end.GetProperty("failedFiles").GetInt32());
        Assert.Equal(JsonValueKind.Null, end.GetProperty("remaining").ValueKind);
    }

    [Fact]
    public void Json_EmbedderNotReady_Done_WithRemainingAndReason_Exit0()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _h.Readiness = new EmbedderReadiness(false, "model.onnx is missing");

        Assert.Equal(0, BackfillJson());

        var end = _h.JsonEnd();
        Assert.Equal("done", State(end));
        Assert.Equal("words only: embedding model not ready (model.onnx is missing)", Reason(end));
        Assert.True(ChunkCount > 0);
        Assert.Equal(ChunkCount, end.GetProperty("remaining").GetInt64());
    }

    [Fact]
    public void Json_FailedFile_AndFailingEmbedder_Done_Exit1()
    {
        EnableArchive();
        var bad = _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        var adapter = new HookAdapter(new ClaudeCodeAdapter(_home.ProjectsDir),
            s => { if (s.HostSessionId == bad.Id) throw new IOException("disk error"); }, everyTime: true);
        _h.Embedder.OnEmbed = _ => throw new IOException("the disk went away");

        var code = WithSilentStderr(() => Backfill(Factory(adapter), default, "--progress", "json"));

        Assert.Equal(1, code);
        var end = _h.JsonEnd();
        Assert.Equal("done", State(end));
        Assert.Equal(1, end.GetProperty("failedFiles").GetInt32());
        Assert.Equal("embedding failed: the disk went away", Reason(end));
    }

    [Fact]
    public void Json_NoEmbed_Done_WithRemaining()
    {
        EnableArchive();
        _home.Place("decision", Cwd);

        Assert.Equal(0, BackfillJson(default, "--no-embed"));

        var end = _h.JsonEnd();
        Assert.Equal("done", State(end));
        Assert.Null(Reason(end));
        Assert.Equal(ChunkCount, end.GetProperty("remaining").GetInt64());
    }

    [Fact]
    public void Json_Cancelled_Interrupted()
    {
        EnableArchive();
        _h.SeedChunks(3);
        _home.Place("decision", Cwd);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Equal(0, BackfillJson(cts.Token));

        var end = _h.JsonEnd();
        Assert.Equal("interrupted", State(end));
        Assert.Equal(3, end.GetProperty("remaining").GetInt64());
    }

    [Fact]
    public void Json_CancelledDuringTheEmbedStep_Interrupted()
    {
        EnableArchive();
        _h.SeedChunks(40);
        using var cts = new CancellationTokenSource();
        _h.Embedder.OnEmbed = _ => cts.Cancel();

        Assert.Equal(0, BackfillJson(cts.Token));

        var end = _h.JsonEnd();
        Assert.Equal("interrupted", State(end));
        Assert.True(end.GetProperty("remaining").GetInt64() > 0);
    }

    [Fact]
    public void Json_AThrowingAdapter_StillWritesOneEnd()
    {
        EnableArchive();

        Assert.Throws<InvalidOperationException>(() => Backfill(ThrowingFactory(), default, "--progress", "json"));

        var end = _h.JsonEnd();
        Assert.Equal("failed", State(end));
        Assert.Equal("the adapter must not be used", Reason(end));
    }

    [Theory]
    [InlineData("--progress", "xml")]
    [InlineData("--progress")]
    [InlineData("--progress", "json", "--progress", "json")]
    [InlineData("--progress", "json", "--all")]
    public void Json_BadProgressArguments_Exit2_StdoutEmpty(params string[] args)
    {
        EnableArchive();

        Assert.Equal(2, Backfill(ThrowingFactory(), default, args));
        Assert.Equal("", _h.Out.ToString());
        Assert.Contains("[--progress json]", _h.Err.ToString());
    }

    // ---- every host ------------------------------------------------------------------------------------------------

    [Fact]
    public void Backfill_NoHost_ArchivesEveryDetectedHost_OneReportEach()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        _home.Place("compaction", Cwd);
        PlacePi("compaction", "error", "fork-parent");

        var code = Backfill(BothHosts());

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 2 sessions seen", output);
        Assert.Contains("backfill pi: 3 sessions seen", output);
        Assert.True(output.IndexOf("backfill claude-code:", StringComparison.Ordinal) < output.IndexOf("backfill pi:", StringComparison.Ordinal));
        Assert.Equal(["claude-code", "pi"], _factoryCalls);
        Assert.Equal(2, _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'claude-code'"));
        Assert.Equal(3, _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi'"));
    }

    [Fact]
    public void Backfill_NoHost_EachFixtureUnderItsOwnReportOnly()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        PlacePi("compaction", "error", "fork-parent");

        var code = Backfill(BothHosts());

        Assert.Equal(0, code);
        var output = _h.Out.ToString().Replace("\r", "");
        Assert.Equal(1, Occurrences(output, "backfill claude-code:"));
        Assert.Equal(1, Occurrences(output, "backfill pi:"));
        Assert.Contains("backfill claude-code: 1 sessions seen\n  new 1, updated 0, unchanged 0,", output);
        Assert.Contains("backfill pi: 3 sessions seen\n  new 3, updated 0, unchanged 0,", output);
    }

    [Fact]
    public void Backfill_HostPi_OnlyPi()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        PlacePi("compaction", "error");

        var code = Backfill(BothHosts(), default, "--host", "pi");

        Assert.Equal(0, code);
        Assert.Equal(["pi"], _factoryCalls);
        var output = _h.Out.ToString();
        Assert.Contains("backfill pi: 2 sessions seen", output);
        Assert.DoesNotContain("claude-code", output);
        Assert.DoesNotContain("Claude Code", output);
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'claude-code'"));
        Assert.Equal(2, _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi'"));
    }

    [Fact]
    public void Backfill_HostClaudeCode_OnlyClaude()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        PlacePi("compaction", "error");

        var code = Backfill(BothHosts(), default, "--host", "claude-code");

        Assert.Equal(0, code);
        Assert.Equal(["claude-code"], _factoryCalls);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 1 sessions seen", output);
        Assert.DoesNotContain("backfill pi", output);
        Assert.DoesNotContain("no pi sessions", output);
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi'"));
    }

    [Fact]
    public void Backfill_HostWithNoSessions_SaysSoForThatHost()
    {
        EnableArchive();
        _home.Place("decision", Cwd);

        var code = Backfill();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("backfill claude-code: 1 sessions seen", output);
        Assert.Contains($"no pi sessions found at {MissingPi}", output);
        Assert.DoesNotContain("no Claude Code sessions found", output);
        Assert.DoesNotContain("backfill pi", output);
    }

    [Fact]
    public void Backfill_HostNotLocated_SaysSoWithoutALocation()
    {
        EnableArchive();

        var code = Backfill(Factory(pi: new PiAdapter("", 2)), default, "--host", "pi");

        Assert.Equal(0, code);
        Assert.Contains("no pi sessions found" + Environment.NewLine, _h.Out.ToString());
        Assert.DoesNotContain("found at", _h.Out.ToString());
    }

    [Fact]
    public void Backfill_EmbedStepRunsOnceAfterBothHosts()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        PlacePi("compaction");

        var code = Backfill(BothHosts());

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        var chunks = ChunkCount;
        Assert.True(_h.Scalar("SELECT count(*) FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id WHERE s.host = 'pi'") > 0);
        Assert.Equal(chunks, Embedded);
        var summary = $"  embedded {chunks} chunks";
        Assert.Equal(1, Occurrences(output, summary));
        Assert.Equal(1, Occurrences(output, " of " + chunks + " (")); // one progress line: one worker run
        Assert.True(output.IndexOf("  embedded ", StringComparison.Ordinal) > output.IndexOf("backfill pi:", StringComparison.Ordinal));
        Assert.Single(_h.Inspections);
        Assert.Equal(1, _h.Embedder.Disposed);
    }

    [Fact]
    public void Backfill_FailedFileInOneHost_OtherHostStillRuns_Exit1()
    {
        EnableArchive();
        var bad = _home.Place("decision", Cwd);
        PlacePi("compaction");
        var adapter = new HookAdapter(new ClaudeCodeAdapter(_home.ProjectsDir),
            s => { if (s.HostSessionId == bad.Id) throw new IOException("disk error"); }, everyTime: true);

        var code = WithSilentStderr(() => Backfill(Factory(adapter, new PiAdapter(_pi.SessionsDir, 2))));

        Assert.Equal(1, code);
        Assert.Contains("backfill pi: 1 sessions seen", _h.Out.ToString());
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi'"));
    }

    [Fact]
    public void Backfill_Cancelled_StopsBeforeTheNextHost()
    {
        EnableArchive();
        _home.Place("decision", Cwd);
        PlacePi("compaction");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var code = Backfill(BothHosts(), cts.Token);

        Assert.Equal(0, code);
        Assert.Equal(["claude-code"], _factoryCalls);
        Assert.Contains("  interrupted: the remaining sessions were not processed", _h.Out.ToString());
        Assert.DoesNotContain("backfill pi", _h.Out.ToString());
    }

    [Fact]
    public void TheCommand_IsInTheTranscriptsGroup_AndVisible()
    {
        var command = new BackfillCommand();
        Assert.Equal("backfill", command.Name);
        Assert.Equal("transcripts", command.Group);
        Assert.False(command.Hidden);
    }

    // ---- doubles ---------------------------------------------------------------------------------------------------

    /// <summary>Every member throws: proves the host directory is never touched.</summary>
    private sealed class ThrowingAdapter : ITranscriptAdapter
    {
        private static Exception Boom() => new InvalidOperationException("the adapter must not be used");

        public string Host => throw Boom();
        public string Root => throw Boom();
        public int SessionPathDepth => throw Boom();
        public bool UsesProjectFolderFallback => throw Boom();
        public bool IsValidSessionId(string id) => throw Boom();
        public bool IsSessionFileName(string fileName, string id) => throw Boom();
        public bool? IsChild(SessionHead head) => throw Boom();
        public bool Detect() => throw Boom();
        public SessionEnumeration EnumerateSessions() => throw Boom();
        public SessionHead ReadHead(SessionSource source) => throw Boom();
        public bool IsLineStart(SessionSource source, long offset) => throw Boom();
        public IEnumerable<TranscriptRecord> ReadRecords(SessionSource source, long startOffset, ReadStats stats, CancellationToken ct) =>
            throw Boom();
    }
}

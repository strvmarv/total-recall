// backgroundTasks.transcripts in session_start and status (sub-spec 2026-11-30, section 7, test 10): the JSON shape,
// the key left out when nothing re-embeds (backgroundTasks then unchanged from before), a throwing provider that never
// fails a call, and the composition handing its ArchivePassOptions.Inspect seam to the provider it builds.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteOpener = TotalRecall.Infrastructure.Storage.SqliteConnection;

[Collection("process-environment-console")]
public sealed class TranscriptTasksReportingTests : IDisposable
{
    private readonly Dictionary<string, string?> _saved = new();
    private readonly List<IDisposable> _disposables = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-tasks-report-" + Guid.NewGuid().ToString("N"));
    private readonly TextWriter _stderr = Console.Error;

    public TranscriptTasksReportingTests() => Console.SetError(new StringWriter());

    public void Dispose()
    {
        foreach (var d in Enumerable.Reverse(_disposables))
        {
            try { d.Dispose(); } catch { /* best effort */ }
        }
        Console.SetError(_stderr);
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeTasks : ITranscriptTasks
    {
        private readonly Func<TranscriptTaskState?> _read;
        public FakeTasks(Func<TranscriptTaskState?> read) => _read = read;
        public int Calls { get; private set; }
        public TranscriptTaskState? Read()
        {
            Calls++;
            return _read();
        }
    }

    private static SessionLifecycle Lifecycle(ITranscriptTasks? tasks, ReindexProgress? progress = null) =>
        new(Array.Empty<IImporter>().ToList(),
            new SessionLifecycleTests.FakeStore(),
            new FakeCompactionLog(),
            "sess-tasks",
            () => 1_000_000_000_000L,
            usageIndexer: null,
            storageMode: "sqlite",
            reindexProgress: progress,
            transcriptTasks: tasks);

    private static async Task<string> SessionStartJson(ITranscriptTasks? tasks, ReindexProgress? progress = null)
    {
        var result = await Lifecycle(tasks, progress).EnsureInitializedAsync();
        return JsonSerializer.Serialize(result, JsonContext.Default.SessionInitResult);
    }

    private static async Task<JsonElement> Status(ITranscriptTasks? tasks)
    {
        var handler = new StatusHandler(
            new FakeStore(), new FakeSessionLifecycle(),
            new StatusOptions(DbPath: "/tmp/total-recall-tasks-status-nonexistent.db", EmbeddingModel: "bge-small-en-v1.5", EmbeddingDimensions: 384),
            transcriptTasks: tasks);
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        Assert.False(result.IsError ?? false);
        return JsonDocument.Parse(result.Content[0].Text).RootElement.Clone();
    }

    // ---- session_start ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SessionStart_Transcripts_JsonShape()
    {
        var json = await SessionStartJson(new FakeTasks(() => new TranscriptTaskState("waiting", 0, 5)));

        Assert.Contains("\"transcripts\":{\"state\":\"waiting\",\"done\":0,\"total\":5}", json);
        var bg = JsonDocument.Parse(json).RootElement.GetProperty("backgroundTasks");
        Assert.Equal(JsonValueKind.Null, bg.GetProperty("reindex").ValueKind);
        Assert.Equal(JsonValueKind.Null, bg.GetProperty("setup").ValueKind);
    }

    [Fact]
    public async Task SessionStart_Idle_NoTranscriptsKey_BackgroundTasksAsBefore()
    {
        var idle = new FakeTasks(() => null);
        var json = await SessionStartJson(idle);
        Assert.Equal(1, idle.Calls);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(json).RootElement.GetProperty("backgroundTasks").ValueKind);
        Assert.DoesNotContain("\"transcripts\"", json);

        // with the memory re-embed running, backgroundTasks is exactly what it was before: no transcripts key
        var progress = new ReindexProgress();
        progress.BeginRunning(total: 100, model: "m", startedAtUnixMs: 1);
        var withReindex = await SessionStartJson(new FakeTasks(() => null), progress);
        var bg = JsonDocument.Parse(withReindex).RootElement.GetProperty("backgroundTasks");
        Assert.Equal("running", bg.GetProperty("reindex").GetProperty("state").GetString());
        Assert.False(bg.TryGetProperty("transcripts", out _));

        // no provider at all: the same
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(await SessionStartJson(null)).RootElement.GetProperty("backgroundTasks").ValueKind);
    }

    [Fact]
    public async Task SessionStart_ProviderThrows_NoTranscripts()
    {
        var json = await SessionStartJson(new FakeTasks(() => throw new InvalidOperationException("boom")));
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(json).RootElement.GetProperty("backgroundTasks").ValueKind);
    }

    // ---- status ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_Reembedding_Shape()
    {
        var root = await Status(new FakeTasks(() => new TranscriptTaskState("reembedding", 2, 7)));

        var t = root.GetProperty("backgroundTasks").GetProperty("transcripts");
        Assert.Equal("reembedding", t.GetProperty("state").GetString());
        Assert.Equal(2, t.GetProperty("done").GetInt64());
        Assert.Equal(7, t.GetProperty("total").GetInt64());
        Assert.True(t.GetProperty("done").GetInt64() <= t.GetProperty("total").GetInt64());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("backgroundTasks").GetProperty("reindex").ValueKind);
    }

    [Fact]
    public async Task Status_Idle_BackgroundTasksNull()
    {
        var root = await Status(new FakeTasks(() => null));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("backgroundTasks").ValueKind);
    }

    [Fact]
    public async Task Status_ProviderThrows_NoTranscripts()
    {
        var root = await Status(new FakeTasks(() => throw new InvalidOperationException("boom")));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("backgroundTasks").ValueKind);
    }

    // ---- the composition -------------------------------------------------------------------------------------------

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class ModelEmbedder : IEmbedder
    {
        public ModelEmbedder(string model) => Descriptor = new EmbedderDescriptor("local", model, "1", 384);
        public EmbedderDescriptor Descriptor { get; }
        public float[] Embed(string text) => throw new InvalidOperationException("never embeds");
        public float[] EmbedQuery(string text) => throw new InvalidOperationException("never embeds");
    }

    private sealed class Killer(Process p) : IDisposable
    {
        public void Dispose()
        {
            try { p.Kill(); } catch { /* gone */ }
            try { p.WaitForExit(5000); } catch { /* gone */ }
            p.Dispose();
        }
    }

    [Fact]
    public void Composition_ArchivePassInspect_ReachesTranscriptTasks()
    {
        var dataDir = Path.Combine(_dir, "data");
        var userHome = Path.Combine(_dir, "userhome");
        var db = Path.Combine(dataDir, "total-recall.db");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(userHome);
        Set("TOTAL_RECALL_HOME", dataDir);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("HOME", userHome);
        Set("USERPROFILE", userHome);
        Set("TOTAL_RECALL_HOST", null);
        File.WriteAllText(Path.Combine(dataDir, "config.toml"), "[transcripts]\nenabled = true\n");
        new TranscriptSentinel(dataDir).Write();

        // the archive in the main database, embedded by the recording embedder ("recording-model")
        var location = new TranscriptLocation(db, IsMainDatabase: true);
        var open = TranscriptStore.Open(location, create: true, userHome);
        Assert.Equal(TranscriptOpenStatus.Opened, open.Status);
        using (var store = open.Store!)
        {
            using (var conn = SqliteOpener.Open(db, pooling: false))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "INSERT INTO tx_session (host, host_session_id, project_key, project_key_source, kind) VALUES ('pi', 's', 'o/r', 'remote', 'interactive');" +
                    "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) VALUES (1, 0, 0, 0, 'dialogue', 1, 'one');" +
                    "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) VALUES (1, 1, 1, 0, 'dialogue', 1, 'two');";
                cmd.ExecuteNonQuery();
            }
            var recording = new RecordingEmbedder("local", 384);
            var run = new TranscriptEmbedWorker(store, recording).Run(
                new EmbedGateResult(EmbedState.Ready, "ready"),
                new ArchiveFingerprint("local", "recording-model", "1", 384), new EmbedBudget(null, null), CancellationToken.None);
            Assert.Equal(EmbedStopReason.Done, run.StoppedBy);
        }
        MsSqliteConnection.ClearAllPools();

        // the memories carry a third model's stamp; a live process holds the memory re-embed's lock, so no re-embed
        // runs (and nothing loads a model) while the test reads
        var psi = new ProcessStartInfo("node") { UseShellExecute = false };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("setTimeout(()=>{},300000)");
        var child = Process.Start(psi)!;
        _disposables.Add(new Killer(child));
        using (var conn = SqliteOpener.Open(db))
        {
            MigrationRunner.RunMigrations(conn);
            var main = new SqliteStore(conn);
            var third = new ModelEmbedder("third-model");
            main.InsertWithEmbedding(Tier.Warm, ContentType.Memory, new InsertEntryOpts("a memory"), new RecordingEmbedder("local", 384).Embed("a memory"));
            EmbedderFingerprint.Restamp(main, third);
            main.SetMeta("embed.reindex.lock",
                child.Id.ToString(CultureInfo.InvariantCulture) + ":" +
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        }
        MsSqliteConnection.ClearAllPools();

        var inspections = 0;
        var other = new ModelEmbedder("other-model");
        var handles = ServerComposition.OpenLocalForCatalog(db, new ArchivePassOptions(
            Inspect: (_, _) =>
            {
                Interlocked.Increment(ref inspections);
                return new EmbedderInspectionResult(other, new ArchiveFingerprint("local", "other-model", "1", 384),
                    new EmbedderReadiness(true, null), null);
            },
            Sync: HermeticSync.Options));
        _disposables.Add(handles);

        Assert.NotNull(handles.TranscriptTasks);
        var state = handles.TranscriptTasks!.Read();

        Assert.Equal(new TranscriptTaskState("waiting", 0, 2), state);
        Assert.True(inspections >= 1);
    }
}

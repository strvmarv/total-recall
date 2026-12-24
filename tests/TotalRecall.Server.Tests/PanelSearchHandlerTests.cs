// panel_search: the desktop panel's read-only search. It answers like a search and leaves no trace.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

[Collection("process-environment-console")]
public sealed class PanelSearchHandlerTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static SearchResult Result(string id, string content, Tier tier, ContentType type, string? project = null, string? source = null) =>
        new(
            new Entry(
                id, content,
                FSharpOption<string>.None,
                source is null ? FSharpOption<string>.None : FSharpOption<string>.Some(source),
                FSharpOption<SourceTool>.None,
                project is null ? FSharpOption<string>.None : FSharpOption<string>.Some(project),
                ListModule.Empty<string>(),
                0L, 0L, 0L, 0, 1.0,
                FSharpOption<string>.None, FSharpOption<string>.None,
                "", EntryType.Preference, "{}", 0),
            tier, type, 0.5, 1);

    private static async Task<JsonElement[]> Run(PanelSearchHandler handler, string json)
    {
        var result = await handler.ExecuteAsync(Args(json), CancellationToken.None);
        Assert.NotEqual(true, result.IsError);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        return doc.RootElement.GetProperty("results").EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    [Fact]
    public async Task Memory_search_returns_results_with_a_preview_of_at_most_500_characters()
    {
        var hybrid = new RecordingFakeHybridSearch
        {
            NextResult = new[]
            {
                Result("a", new string('x', 2000), Tier.Warm, ContentType.Memory, project: "o/r", source: "notes.md"),
                Result("b", "short", Tier.Hot, ContentType.Memory),
            },
        };
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), hybrid);

        var rows = await Run(handler, """{"query":"q","kind":"memory"}""");

        Assert.Equal("a", rows[0].GetProperty("id").GetString());
        Assert.Equal("memory", rows[0].GetProperty("content_type").GetString());
        Assert.Equal("warm", rows[0].GetProperty("tier").GetString());
        Assert.Equal("o/r", rows[0].GetProperty("project").GetString());
        Assert.Equal("notes.md", rows[0].GetProperty("source").GetString());
        Assert.Equal(0.5, rows[0].GetProperty("score").GetDouble());
        var preview = rows[0].GetProperty("preview").GetString()!;
        Assert.InRange(preview.Length, 400, 500);
        foreach (var name in new[] { "remote", "content", "cut" })
            Assert.False(rows[0].TryGetProperty(name, out _), name);
        Assert.Equal("short", rows[1].GetProperty("preview").GetString());
        Assert.False(rows[1].TryGetProperty("project", out _));
        Assert.False(rows[1].TryGetProperty("source", out _));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("knowledge")]
    public async Task Search_asks_hybrid_search_not_to_touch(string kind)
    {
        var hybrid = new RecordingFakeHybridSearch();
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), hybrid, scopeDefault: "user:me");

        await Run(handler, $$"""{"query":"q","kind":"{{kind}}"}""");

        var call = Assert.Single(hybrid.Calls);
        Assert.False(call.Opts.Touch);
        Assert.Equal(10, call.Opts.TopK);
        Assert.Equal(new[] { "user:me" }, call.Opts.Scopes);
        var type = kind == "memory" ? ContentType.Memory : ContentType.Knowledge;
        Assert.Equal(new[] { (Tier.Hot, type), (Tier.Warm, type), (Tier.Cold, type) }, call.Tiers);
    }

    [Theory]
    [InlineData("""{"kind":"memory"}""")]
    [InlineData("""{"query":"  ","kind":"memory"}""")]
    [InlineData("""{"query":"q"}""")]
    [InlineData("""{"query":"q","kind":"sessions"}""")]
    public async Task Blank_query_and_unknown_kind_are_refused(string json)
    {
        var hybrid = new RecordingFakeHybridSearch();
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), hybrid);

        await Assert.ThrowsAsync<ArgumentException>(() => handler.ExecuteAsync(Args(json), CancellationToken.None));
        Assert.Empty(hybrid.Calls);
    }

    [Fact]
    public async Task Cortex_knowledge_comes_from_the_remote_with_content_cut_at_20000()
    {
        var remote = new FakeRemote
        {
            Results = new[]
            {
                new SyncSearchResult("long", new string('x', 25000), 0.9, "doc.md", null),
                // The 20,000th character is the first half of a surrogate pair.
                new SyncSearchResult("pair", new string('y', 19999) + "\U0001F600tail", 0.8, null, null),
                new SyncSearchResult("short", "whole", 0.7, null, null),
            },
        };
        var hybrid = new RecordingFakeHybridSearch();
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), hybrid, remote, "user:me");

        var rows = await Run(handler, """{"query":"q","kind":"knowledge"}""");

        Assert.Empty(hybrid.Calls);
        Assert.Equal(new[] { "user:me" }, remote.Scopes);
        Assert.True(rows[0].GetProperty("remote").GetBoolean());
        Assert.True(rows[0].GetProperty("cut").GetBoolean());
        Assert.Equal(20000, rows[0].GetProperty("content").GetString()!.Length);
        Assert.InRange(rows[0].GetProperty("preview").GetString()!.Length, 1, 500);
        Assert.Equal("knowledge", rows[0].GetProperty("content_type").GetString());
        Assert.Equal("cold", rows[0].GetProperty("tier").GetString());
        Assert.Equal("doc.md", rows[0].GetProperty("source").GetString());
        Assert.Equal(new string('y', 19999), rows[1].GetProperty("content").GetString());
        Assert.True(rows[1].GetProperty("cut").GetBoolean());
        Assert.Equal("whole", rows[2].GetProperty("content").GetString());
        Assert.False(rows[2].TryGetProperty("cut", out _));
    }

    [Fact]
    public async Task Cortex_memory_search_stays_local()
    {
        var remote = new FakeRemote();
        var hybrid = new RecordingFakeHybridSearch { NextResult = new[] { Result("a", "c", Tier.Warm, ContentType.Memory) } };
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), hybrid, remote);

        var row = Assert.Single(await Run(handler, """{"query":"q","kind":"memory"}"""));

        Assert.Equal(0, remote.Calls);
        Assert.False(row.TryGetProperty("remote", out _));
    }

    [Fact]
    public async Task Unreachable_cortex_is_an_error_result()
    {
        var remote = new FakeRemote { Unreachable = true };
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), new RecordingFakeHybridSearch(), remote);

        var result = await handler.ExecuteAsync(Args("""{"query":"q","kind":"knowledge"}"""), CancellationToken.None);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task Remote_result_without_content_reads_as_empty()
    {
        var remote = new FakeRemote { Results = new[] { new SyncSearchResult("none", null!, 0.5, null, null) } };
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), new RecordingFakeHybridSearch(), remote);

        var row = Assert.Single(await Run(handler, """{"query":"q","kind":"knowledge"}"""));

        Assert.Equal("", row.GetProperty("content").GetString());
        Assert.Equal("", row.GetProperty("preview").GetString());
        Assert.False(row.TryGetProperty("cut", out _));
    }

    [Fact]
    public async Task Remote_results_are_limited_to_10()
    {
        var remote = new FakeRemote
        {
            Results = Enumerable.Range(0, 15).Select(i => new SyncSearchResult("r" + i, "c", 0.5, null, null)).ToArray(),
        };
        var handler = new PanelSearchHandler(new RecordingFakeEmbedder(), new RecordingFakeHybridSearch(), remote);

        var rows = await Run(handler, """{"query":"q","kind":"knowledge"}""");

        Assert.Equal(10, rows.Length);
        Assert.Equal("r9", rows[9].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Search_leaves_access_count_and_last_access_time_unchanged()
    {
        await WithComposedRegistry(async (handles, _) =>
        {
            var id = await Store(handles, "the deploy script lives in tools/deploy.sh");
            var before = handles.Store.Get(Tier.Warm, ContentType.Memory, id)!;

            await Task.Delay(5);
            var found = await Call(handles, "panel_search", """{"query":"deploy script","kind":"memory"}""");

            Assert.Contains(id, found);
            var after = handles.Store.Get(Tier.Warm, ContentType.Memory, id)!;
            Assert.Equal(before.AccessCount, after.AccessCount);
            Assert.Equal(before.LastAccessedAt, after.LastAccessedAt);
        });
    }

    [Fact]
    public async Task Search_adds_no_retrieval_event_and_no_sync_queue_row()
    {
        await WithComposedRegistry(async (handles, db) =>
        {
            await Store(handles, "the deploy script lives in tools/deploy.sh");
            var before = (Count(db, "retrieval_events"), Count(db, "sync_queue"));

            await Call(handles, "panel_search", """{"query":"deploy script","kind":"memory"}""");

            Assert.Equal(before, (Count(db, "retrieval_events"), Count(db, "sync_queue")));

            // The counts do see a search that records: memory_search adds to both.
            await Call(handles, "memory_search", """{"query":"deploy script"}""");
            Assert.True(Count(db, "retrieval_events") > before.Item1);
            Assert.True(Count(db, "sync_queue") > before.Item2);
        });
    }

    // ---------- composed cortex registry: it wires both the retrieval log and the sync queue ----------

    private static async Task WithComposedRegistry(Func<ServerCompositionHandles, string, Task> test)
    {
        var home = Path.Combine(Path.GetTempPath(), "tr-panel-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var prev = Environment.GetEnvironmentVariable("TOTAL_RECALL_HOME");
        try
        {
            Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", home);
            var db = Path.Combine(home, "cortex.db");
            using var handles = ServerComposition.OpenCortexForTest(
                db, "https://cortex.test", "tr_test123", new ArchivePassOptions(Sync: HermeticSync.Options));
            await test(handles, db);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", prev);
            MsSqliteConnection.ClearAllPools();
            try { Directory.Delete(home, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<string> Call(ServerCompositionHandles handles, string tool, string json)
    {
        Assert.True(handles.Registry.TryGet(tool, out var handler), tool);
        var result = await handler!.ExecuteAsync(Args(json), CancellationToken.None);
        Assert.NotEqual(true, result.IsError);
        return result.Content[0].Text;
    }

    private static async Task<string> Store(ServerCompositionHandles handles, string content)
    {
        using var doc = JsonDocument.Parse(await Call(handles, "memory_store", JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = content })));
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private static long Count(string db, string table)
    {
        using var conn = new MsSqliteConnection($"Data Source={db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }

    private sealed class FakeRemote : IRemoteBackend
    {
        public SyncSearchResult[] Results { get; init; } = Array.Empty<SyncSearchResult>();
        public bool Unreachable { get; init; }
        public int Calls { get; private set; }
        public IReadOnlyList<string>? Scopes { get; private set; }

        public Task<SyncSearchResult[]> SearchKnowledgeAsync(string query, int topK, IReadOnlyList<string>? scopes, CancellationToken ct)
        {
            Calls++;
            Scopes = scopes;
            return Unreachable
                ? throw new CortexUnreachableException("down")
                : Task.FromResult(Results);
        }

        public Task<SyncSearchResult[]> SearchMemoriesAsync(string query, string scope, int topK, CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncStatusResult> GetStatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task UpsertMemoriesAsync(SyncEntry[] entries, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteMemoryAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncPullResult> GetUserMemoriesModifiedSinceAsync(DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task PushUsageEventsAsync(SyncUsageEvent[] events, CancellationToken ct) => throw new NotSupportedException();
        public Task PushRetrievalEventsAsync(SyncRetrievalEvent[] events, CancellationToken ct) => throw new NotSupportedException();
        public Task PushCompactionEntriesAsync(SyncCompactionEntry[] entries, CancellationToken ct) => throw new NotSupportedException();
        public Task PushSkillUsageAsync(PluginSyncSkillUsageEvent[] events, CancellationToken ct) => throw new NotSupportedException();
        public Task<PluginSyncSkillDto[]> GetSkillsModifiedSinceAsync(DateTime? since, CancellationToken ct) => throw new NotSupportedException();
    }
}

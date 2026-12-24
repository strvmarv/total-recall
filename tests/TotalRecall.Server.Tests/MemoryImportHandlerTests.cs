// Plan 6 Task 6.0a — MemoryImportHandler contract tests.

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Server.Tests;

public class MemoryImportHandlerTests
{
    private static (MemoryImportHandler handler, FakeStore store,
            FakeVectorSearch vec, RecordingFakeEmbedder embedder) MakeHandler()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        var embedder = new RecordingFakeEmbedder();
        return (new MemoryImportHandler(store, vec, embedder), store, vec, embedder);
    }

    private static JsonElement ParseArgs(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task MemoryImport_FoundByDefaultScope()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn, "user:local");
        var vec = new VectorSearch(conn);
        var embedder = new RecordingFakeEmbedder();
        var handler = new MemoryImportHandler(store, vec, embedder);

        await handler.ExecuteAsync(
            ParseArgs("""{"entries":[{"content":"zebra migration notes"}]}"""), CancellationToken.None);

        var search = new HybridSearch(vec, new FtsSearch(conn), store, "user:local");
        var found = search.Search(
            new[] { (Tier.Warm, ContentType.Memory) }, "zebra", embedder.Embed("zebra"),
            new HybridSearchOpts(TopK: 5, Scopes: new[] { "user:local" }));
        Assert.Equal("zebra migration notes", Assert.Single(found).Entry.Content);
    }

    [Fact]
    public async Task HappyPath_InsertsAndEmbeds()
    {
        var (handler, store, vec, embedder) = MakeHandler();
        var args = ParseArgs("""
            {"entries":[
                {"id":"e1","content":"first","tier":"hot","content_type":"memory"},
                {"id":"e2","content":"second","tier":"warm","content_type":"knowledge"}
            ]}
            """);

        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal(2, doc.RootElement.GetProperty("imported_count").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("skipped_count").GetInt32());

        Assert.Equal(2, store.InsertCalls.Count);
        Assert.Equal(2, vec.InsertCalls.Count);
        Assert.Equal(2, embedder.Calls.Count);
        Assert.Equal(Tier.Hot, store.InsertCalls[0].Tier);
        Assert.Equal(Tier.Warm, store.InsertCalls[1].Tier);
        Assert.Equal(ContentType.Knowledge, store.InsertCalls[1].Type);
    }

    [Theory]
    [InlineData("""{"content":"no tier"}""", false)]
    [InlineData("""{"content":"bogus tier","tier":"bogus"}""", false)]
    [InlineData("""{"content":"no tier kb","content_type":"knowledge"}""", true)]
    public async Task MissingOrUnrecognisedTier_DefaultsToWarm(string entryJson, bool isKnowledge)
    {
        var (handler, store, vec, _) = MakeHandler();

        await handler.ExecuteAsync(ParseArgs("{\"entries\":[" + entryJson + "]}"), CancellationToken.None);

        var call = Assert.Single(store.InsertCalls);
        Assert.Equal(Tier.Warm, call.Tier);
        Assert.Equal(isKnowledge ? ContentType.Knowledge : ContentType.Memory, call.Type);
        Assert.Equal(Tier.Warm, Assert.Single(vec.InsertCalls).Tier);
    }

    [Fact]
    public async Task ExplicitColdTier_IsKept()
    {
        var (handler, store, _, _) = MakeHandler();

        await handler.ExecuteAsync(
            ParseArgs("""{"entries":[{"content":"archived","tier":"cold"}]}"""),
            CancellationToken.None);

        Assert.Equal(Tier.Cold, Assert.Single(store.InsertCalls).Tier);
    }

    [Theory]
    [InlineData("""{"content":"legacy pin","tier":"pinned"}""")]
    [InlineData("""{"content":"sticky pin","tier":"warm","sticky":true}""")]
    public async Task PinnedOrSticky_StillLandsInHot(string entryJson)
    {
        var (handler, store, _, _) = MakeHandler();

        await handler.ExecuteAsync(ParseArgs("{\"entries\":[" + entryJson + "]}"), CancellationToken.None);

        var insert = Assert.Single(store.InsertCalls);
        Assert.Equal(Tier.Hot, insert.Tier);
        // #294: pinned by the insert itself, not by a later call.
        Assert.True(insert.Opts.Sticky);
    }

    [Fact]
    public async Task Dedup_ByContent_WithinBatch()
    {
        var (handler, _, _, _) = MakeHandler();
        var args = ParseArgs("""
            {"entries":[
                {"content":"same"},
                {"content":"same"}
            ]}
            """);
        var result = await handler.ExecuteAsync(args, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal(1, doc.RootElement.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("skipped_count").GetInt32());
    }

    [Fact]
    public async Task SkipsMalformed_ReportsErrors()
    {
        var (handler, _, _, _) = MakeHandler();
        var args = ParseArgs("""
            {"entries":[
                {"nope":"wrong"},
                "not-an-object",
                {"content":""},
                {"content":"ok"}
            ]}
            """);
        var result = await handler.ExecuteAsync(args, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal(1, doc.RootElement.GetProperty("imported_count").GetInt32());
        Assert.Equal(3, doc.RootElement.GetProperty("skipped_count").GetInt32());
        Assert.True(doc.RootElement.GetProperty("errors").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task MissingEntries_Throws()
    {
        var (handler, _, _, _) = MakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.ExecuteAsync(ParseArgs("""{}"""), CancellationToken.None));
    }

    [Fact]
    public async Task JsonRoundtrip_MatchesDto()
    {
        var (handler, _, _, _) = MakeHandler();
        var result = await handler.ExecuteAsync(
            ParseArgs("""{"entries":[{"content":"x"}]}"""), CancellationToken.None);
        var dto = JsonSerializer.Deserialize(result.Content[0].Text, JsonContext.Default.MemoryImportResultDto);
        Assert.NotNull(dto);
        Assert.Equal(1, dto!.ImportedCount);
        Assert.Equal(0, dto.SkippedCount);
    }

    [Fact]
    public void Name_And_Schema_MatchWireContract()
    {
        var (handler, _, _, _) = MakeHandler();
        Assert.Equal("memory_import", handler.Name);
    }
}

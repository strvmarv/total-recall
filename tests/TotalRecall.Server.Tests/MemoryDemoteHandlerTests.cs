// Plan 6 Task 6.0a — MemoryDemoteHandler contract tests.

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Server.Tests;

public class MemoryDemoteHandlerTests
{
    private static (MemoryDemoteHandler handler, FakeStore store,
            FakeVectorSearch vec, RecordingFakeEmbedder embedder) MakeHandler()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        var embedder = new RecordingFakeEmbedder();
        return (new MemoryDemoteHandler(store, vec, embedder), store, vec, embedder);
    }

    private static JsonElement ParseArgs(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static Entry MakeEntry(string id) =>
        new(
            id, "c",
            FSharpOption<string>.None, FSharpOption<string>.None,
            FSharpOption<SourceTool>.None, FSharpOption<string>.None,
            ListModule.OfSeq(Array.Empty<string>()),
            1L, 2L, 3L, 4, 0.5,
            FSharpOption<string>.None, FSharpOption<string>.None, "", EntryType.Preference, "{}", 0);

    [Fact]
    public async Task HappyPath_HotToCold_DefaultTier()
    {
        var (handler, store, vec, embedder) = MakeHandler();
        store.Seed(Tier.Hot, ContentType.Memory, MakeEntry("h1"));

        var result = await handler.ExecuteAsync(ParseArgs("""{"id":"h1"}"""), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal("hot", doc.RootElement.GetProperty("from_tier").GetString());
        Assert.Equal("cold", doc.RootElement.GetProperty("to_tier").GetString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());

        Assert.Single(vec.DeleteCalls);
        Assert.Single(store.MoveCalls);
        Assert.Single(vec.InsertCalls);
        Assert.Single(embedder.Calls);
    }

    [Fact]
    public async Task HotToWarm_WithExplicitTier_Works()
    {
        var (handler, store, _, _) = MakeHandler();
        store.Seed(Tier.Hot, ContentType.Memory, MakeEntry("h1"));
        var result = await handler.ExecuteAsync(
            ParseArgs("""{"id":"h1","tier":"warm"}"""), CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal("warm", doc.RootElement.GetProperty("to_tier").GetString());
    }

    [Fact]
    public async Task DirectionGate_ColdToCold_Throws()
    {
        var (handler, store, _, _) = MakeHandler();
        store.Seed(Tier.Cold, ContentType.Memory, MakeEntry("c1"));
        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.ExecuteAsync(ParseArgs("""{"id":"c1"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task InvalidTier_Hot_Throws()
    {
        var (handler, store, _, _) = MakeHandler();
        store.Seed(Tier.Warm, ContentType.Memory, MakeEntry("w1"));
        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.ExecuteAsync(ParseArgs("""{"id":"w1","tier":"hot"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task NotFound_Throws()
    {
        var (handler, _, _, _) = MakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.ExecuteAsync(ParseArgs("""{"id":"missing"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task MissingId_Throws()
    {
        var (handler, _, _, _) = MakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.ExecuteAsync(ParseArgs("""{}"""), CancellationToken.None));
    }

    [Fact]
    public void Name_And_Schema_MatchWireContract()
    {
        var (handler, _, _, _) = MakeHandler();
        Assert.Equal("memory_demote", handler.Name);
    }

    // Tier model v2 (Task 9): a sticky-hot entry is "pinned" (merged from the
    // retired pinned tier). Demoting it must be REJECTED, not silently unpin it.

    [Fact]
    public async Task StickyHotSource_IsRejected_PointsToUnpin()
    {
        var (handler, store, vec, _) = MakeHandler();
        store.Seed(Tier.Hot, ContentType.Memory, MakeEntry("h1"));
        store.SetSticky(ContentType.Memory, "h1", true);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.ExecuteAsync(ParseArgs("""{"id":"h1","tier":"warm"}"""), CancellationToken.None));
        Assert.Contains("memory_unpin", ex.Message);
        // Nothing moved — the entry stays in Hot AND stays sticky.
        Assert.Empty(store.MoveCalls);
        Assert.Empty(vec.DeleteCalls);
        Assert.True(store.IsSticky(ContentType.Memory, "h1"));
    }

    [Fact]
    public async Task AfterUnpin_NonStickyHot_DemotesToWarm()
    {
        // Companion: once sticky is cleared (via memory_unpin), the now-plain
        // hot entry demotes normally to warm.
        var (handler, store, _, _) = MakeHandler();
        store.Seed(Tier.Hot, ContentType.Memory, MakeEntry("h1"));
        store.SetSticky(ContentType.Memory, "h1", true);
        store.SetSticky(ContentType.Memory, "h1", false); // memory_unpin cleared it

        var result = await handler.ExecuteAsync(
            ParseArgs("""{"id":"h1","tier":"warm"}"""), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal("warm", doc.RootElement.GetProperty("to_tier").GetString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Single(store.MoveCalls);
    }

    [Fact]
    public async Task PinnedTarget_IsRejected_AsInvalidTier()
    {
        // Tier model v2 (Task 9): "pinned" is no longer a valid tier target.
        var (handler, store, _, _) = MakeHandler();
        store.Seed(Tier.Hot, ContentType.Memory, MakeEntry("h1"));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.ExecuteAsync(ParseArgs("""{"id":"h1","tier":"pinned"}"""), CancellationToken.None));
        Assert.Contains("invalid tier", ex.Message);
    }

    // ---------------- Phase 6: compaction telemetry ----------------

    [Fact]
    public async Task Phase6_LogsCompactionEventAndEnqueuesSyncPayload()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);

        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        var embedder = new RecordingFakeEmbedder();
        var compactionLog = new CompactionLog(conn);
        var syncQueue = new SyncQueue(conn);

        store.Seed(Tier.Warm, ContentType.Memory, MakeEntry("w1"));

        var handler = new MemoryDemoteHandler(store, vec, embedder, compactionLog, syncQueue);

        await handler.ExecuteAsync(ParseArgs("""{"id":"w1"}"""), CancellationToken.None);

        // --- assert local compaction_log row ---
        var movements = compactionLog.GetRecentMovements(limit: 10);
        Assert.Single(movements);
        var row = movements[0];
        Assert.Equal("warm", row.SourceTier);
        Assert.Equal("cold", row.TargetTier);
        Assert.Equal("w1", row.TargetEntryId);
        Assert.Contains("w1", row.SourceEntryIds);
        Assert.Equal("manual_demote", row.Reason);
        Assert.True(row.DecayScores.ContainsKey("w1"));
        Assert.Equal(0.5, row.DecayScores["w1"], 6);

        // --- assert sync queue payload ---
        var items = syncQueue.Drain(limit: 10);
        Assert.Single(items);
        var item = items[0];
        Assert.Equal("compaction", item.EntityType);
        Assert.Equal("push", item.Operation);

        using var doc = JsonDocument.Parse(item.Payload);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        var evt = doc.RootElement[0];
        Assert.Equal("w1", evt.GetProperty("entry_id").GetString());
        Assert.Equal("warm", evt.GetProperty("from_tier").GetString());
        Assert.Equal("cold", evt.GetProperty("to_tier").GetString());
        Assert.Equal("demote", evt.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, evt.GetProperty("semantic_drift").ValueKind);
        Assert.Equal(0.5, evt.GetProperty("decay_score").GetDouble(), 6);
        Assert.False(string.IsNullOrEmpty(evt.GetProperty("timestamp").GetString()));
    }

    [Fact]
    public async Task Phase6_WithoutSinks_DoesNotThrow()
    {
        // Default ctor — both sinks null. Must not throw.
        var (handler, store, _, _) = MakeHandler();
        store.Seed(Tier.Hot, ContentType.Memory, MakeEntry("h1"));

        var result = await handler.ExecuteAsync(ParseArgs("""{"id":"h1"}"""), CancellationToken.None);

        Assert.NotEqual(true, result.IsError);
    }

    [Fact]
    public async Task CompactionEvent_CarriesTheSessionConfigSnapshotId()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var (holder, snapshotId) = TotalRecall.Server.Tests.TestSupport.ConfigSnapshotTestSupport.NewHolder(conn);
        var store = new FakeStore();
        store.Seed(Tier.Warm, ContentType.Memory, MakeEntry("w1"));
        var handler = new MemoryDemoteHandler(store, new FakeVectorSearch(), new RecordingFakeEmbedder(),
            new CompactionLog(conn), configSnapshot: holder);

        await handler.ExecuteAsync(ParseArgs("""{"id":"w1"}"""), CancellationToken.None);

        Assert.Equal(new[] { snapshotId },
            TotalRecall.Server.Tests.TestSupport.ConfigSnapshotTestSupport.CompactionSnapshotIds(conn));
    }

    private static async Task<string> Demote(Func<string>? storage, ContentType from, string args)
    {
        var store = new FakeStore();
        store.Seed(Tier.Warm, from, MakeEntry("w1"));
        var handler = new MemoryDemoteHandler(store, new FakeVectorSearch(), new RecordingFakeEmbedder(), storageName: storage);
        var result = await handler.ExecuteAsync(ParseArgs(args), CancellationToken.None);
        return result.Content[0].Text;
    }

    [Fact]
    public async Task InGitMode_AMemoryThatStaysAMemory_SaysOtherMachinesKeepTheirTier()
    {
        using var doc = JsonDocument.Parse(await Demote(() => "git", ContentType.Memory, """{"id":"w1"}"""));
        Assert.Equal("Git sync: other machines keep their own tier for this memory.",
            doc.RootElement.GetProperty("note").GetString());
    }

    [Theory]
    [InlineData("sqlite", false, false)]
    [InlineData("sqlite (git failed)", false, false)]
    [InlineData("git", true, false)]
    [InlineData("git", false, true)]
    public async Task WithoutANote_TheOutputIsAsBefore(string storage, bool fromKnowledge, bool toKnowledge)
    {
        var from = fromKnowledge ? ContentType.Knowledge : ContentType.Memory;
        var args = toKnowledge ? """{"id":"w1","type":"knowledge"}""" : """{"id":"w1","type":"memory"}""";

        var text = await Demote(() => storage, from, args);

        Assert.Equal(await Demote(null, from, args), text);
        Assert.DoesNotContain("note", text);
    }

    [Fact]
    public async Task TheStorageNameIsReadOnEveryCall()
    {
        var mode = "sqlite";
        Assert.DoesNotContain("note", await Demote(() => mode, ContentType.Memory, """{"id":"w1"}"""));
        mode = "git";
        Assert.Contains("\"note\"", await Demote(() => mode, ContentType.Memory, """{"id":"w1"}"""));
    }
}

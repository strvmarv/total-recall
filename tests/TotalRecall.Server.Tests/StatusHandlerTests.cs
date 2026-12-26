// tests/TotalRecall.Server.Tests/StatusHandlerTests.cs
//
// Plan 4 Task 4.11 — unit tests for StatusHandler. Uses FakeStore's
// Counts and ListByMetadataSlots seeding (added alongside Task 4.11) to
// drop pre-built tier sizes and collection rows. Exercises the JSON wire
// shape of the original TS status tool, scoped to the Plan 4
// subset (tierSizes, knowledgeBase, db, embedding, activity stub,
// lastCompaction stub).

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;
using TotalRecall.Infrastructure.Memory;

public sealed class StatusHandlerTests
{
    private const string DefaultDbPath = "/tmp/total-recall-status-tests-nonexistent.db";
    private const string DefaultModel = "bge-small-en-v1.5";
    private const int DefaultDims = 384;

    private static readonly Dictionary<string, string> CollectionFilter =
        new(StringComparer.Ordinal) { ["type"] = "collection" };

    private static StatusOptions Options(
        string? dbPath = null,
        string? model = null,
        int? dims = null,
        string? storageMode = null) => storageMode is null
            ? new(
                DbPath: dbPath ?? DefaultDbPath,
                EmbeddingModel: model ?? DefaultModel,
                EmbeddingDimensions: dims ?? DefaultDims)
            : new(
                DbPath: dbPath ?? DefaultDbPath,
                EmbeddingModel: model ?? DefaultModel,
                EmbeddingDimensions: dims ?? DefaultDims,
                StorageMode: storageMode);

    private static Entry MakeCollectionEntry(string id, string name)
    {
        var metadata =
            "{\"type\":\"collection\",\"name\":\"" + name + "\",\"source_path\":\"/x\"}";
        return new Entry(
            id,
            "Collection: " + name,
            FSharpOption<string>.None,
            FSharpOption<string>.None,
            FSharpOption<SourceTool>.None,
            FSharpOption<string>.None,
            ListModule.OfSeq(Array.Empty<string>()),
            0, 0, 0, 0, 0.0,
            FSharpOption<string>.None,
            FSharpOption<string>.None,
            "",
            EntryType.Preference,
            metadata, 0);
    }

    // Tier model v2 (Task 5): the "pinned" status fields now report the
    // sticky-hot subset. Seed N sticky hot rows so the StickyOnly listing the
    // handler performs returns that count.
    private static void SeedStickyHot(FakeStore store, ContentType type, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var id = $"sticky-{TierNames.ContentTypeName(type)}-{i}";
            var e = new Entry(
                id, "sticky " + i,
                FSharpOption<string>.None, FSharpOption<string>.None,
                FSharpOption<SourceTool>.None, FSharpOption<string>.None,
                ListModule.OfSeq(Array.Empty<string>()),
                0, 0, 0, 0, 1.0,
                FSharpOption<string>.None, FSharpOption<string>.None,
                "", EntryType.Preference, "{}", 0);
            store.SeedList(Tier.Hot, type, e);
            store.SetSticky(type, id, true);
        }
    }

    private static async Task<JsonElement> RunAsync(
        FakeStore store,
        FakeSessionLifecycle lifecycle,
        StatusOptions options,
        TotalRecall.Infrastructure.Embedding.ReindexProgress? reindexProgress = null)
    {
        var handler = new StatusHandler(store, lifecycle, options, syncBacklog: null, reindexProgress: reindexProgress);
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        Assert.False(result.IsError ?? false);
        return JsonDocument.Parse(result.Content[0].Text).RootElement.Clone();
    }

    private static async Task<(JsonElement Root, string Text)> RunAsync(
        StatusOptions options,
        Func<SyncReport.Block>? gitSyncStatus)
    {
        var handler = new StatusHandler(
            new FakeStore(), new FakeSessionLifecycle(), options,
            storage: gitSyncStatus is null ? null : () => (options.StorageMode, gitSyncStatus));
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        Assert.False(result.IsError ?? false);
        var text = result.Content[0].Text;
        return (JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    [Fact]
    public async Task HappyPath_ReturnsStatusShape()
    {
        var store = new FakeStore();
        var lifecycle = new FakeSessionLifecycle();

        var root = await RunAsync(store, lifecycle, Options());

        Assert.Equal(JsonValueKind.Object, root.GetProperty("tierSizes").ValueKind);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("knowledgeBase").ValueKind);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("db").ValueKind);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("embedding").ValueKind);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("activity").ValueKind);
        // lastCompaction is stubbed to null; under Task 4.12's
        // DefaultIgnoreCondition=Never the property is emitted as a literal
        // JSON null (matching TS JSON.stringify on a null field).
        Assert.Equal(JsonValueKind.Null, root.GetProperty("lastCompaction").ValueKind);
    }

    [Fact]
    public async Task TierSizes_CountsFromStore()
    {
        // Exhaustive tier inventory: all 8 (tier, type) pairs seeded with
        // distinct non-zero counts so each field is provably populated.
        var store = new FakeStore();
        store.SeedCount(Tier.Hot, ContentType.Memory, 11);
        store.SeedCount(Tier.Hot, ContentType.Knowledge, 22);
        store.SeedCount(Tier.Warm, ContentType.Memory, 33);
        store.SeedCount(Tier.Warm, ContentType.Knowledge, 44);
        store.SeedCount(Tier.Cold, ContentType.Memory, 55);
        store.SeedCount(Tier.Cold, ContentType.Knowledge, 66);
        // pinned_* fields now report the sticky-hot subset (tier model v2).
        SeedStickyHot(store, ContentType.Memory, 77);
        SeedStickyHot(store, ContentType.Knowledge, 88);

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        var ts = root.GetProperty("tierSizes");
        Assert.Equal(11, ts.GetProperty("hot_memories").GetInt32());
        Assert.Equal(22, ts.GetProperty("hot_knowledge").GetInt32());
        Assert.Equal(33, ts.GetProperty("warm_memories").GetInt32());
        Assert.Equal(44, ts.GetProperty("warm_knowledge").GetInt32());
        Assert.Equal(55, ts.GetProperty("cold_memories").GetInt32());
        Assert.Equal(66, ts.GetProperty("cold_knowledge").GetInt32());
        Assert.Equal(77, ts.GetProperty("pinned_memories").GetInt32());
        Assert.Equal(88, ts.GetProperty("pinned_knowledge").GetInt32());
    }

    [Fact]
    public async Task KnowledgeBase_TotalChunks_ExcludesCollections()
    {
        var store = new FakeStore();
        // 10 total cold_knowledge rows, of which 2 are collections. The
        // remaining 8 are treated as chunks (documents + leaf chunks).
        store.SeedCount(Tier.Cold, ContentType.Knowledge, 10);
        store.SeedListByMetadata(
            Tier.Cold,
            ContentType.Knowledge,
            CollectionFilter,
            MakeCollectionEntry("col-1", "First"),
            MakeCollectionEntry("col-2", "Second"));

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        var kb = root.GetProperty("knowledgeBase");
        var cols = kb.GetProperty("collections");
        Assert.Equal(2, cols.GetArrayLength());
        Assert.Equal("col-1", cols[0].GetProperty("id").GetString());
        Assert.Equal("First", cols[0].GetProperty("name").GetString());
        Assert.Equal("col-2", cols[1].GetProperty("id").GetString());
        Assert.Equal("Second", cols[1].GetProperty("name").GetString());
        Assert.Equal(8, kb.GetProperty("totalChunks").GetInt32());
    }

    [Fact]
    public async Task KnowledgeBase_EmptyCollections_StillReturnsTotalChunks()
    {
        var store = new FakeStore();
        store.SeedCount(Tier.Cold, ContentType.Knowledge, 5);
        // No ListByMetadata seeding -> empty collection list.

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        var kb = root.GetProperty("knowledgeBase");
        Assert.Equal(0, kb.GetProperty("collections").GetArrayLength());
        Assert.Equal(5, kb.GetProperty("totalChunks").GetInt32());
    }

    [Fact]
    public async Task Db_SizeBytes_Null_WhenFileNotFound()
    {
        var missing = Path.Combine(
            Path.GetTempPath(),
            "total-recall-status-does-not-exist-" + Guid.NewGuid() + ".db");
        var store = new FakeStore();

        var root = await RunAsync(
            store,
            new FakeSessionLifecycle(),
            Options(dbPath: missing));

        var db = root.GetProperty("db");
        Assert.Equal(missing, db.GetProperty("path").GetString());
        // sizeBytes is null -> emitted as literal JSON null (Task 4.12).
        Assert.Equal(JsonValueKind.Null, db.GetProperty("sizeBytes").ValueKind);
    }

    [Fact]
    public async Task Db_SizeBytes_MatchesFileLength()
    {
        var tmp = Path.Combine(
            Path.GetTempPath(),
            "total-recall-status-" + Guid.NewGuid() + ".db");
        try
        {
            var bytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
            File.WriteAllBytes(tmp, bytes);
            var store = new FakeStore();

            var root = await RunAsync(
                store,
                new FakeSessionLifecycle(),
                Options(dbPath: tmp));

            var db = root.GetProperty("db");
            Assert.Equal(tmp, db.GetProperty("path").GetString());
            Assert.Equal(bytes.Length, db.GetProperty("sizeBytes").GetInt64());
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Db_SessionId_FromLifecycle()
    {
        var store = new FakeStore();
        var lifecycle = new FakeSessionLifecycle { SessionIdValue = "sess-status-xyz" };

        var root = await RunAsync(store, lifecycle, Options());

        Assert.Equal(
            "sess-status-xyz",
            root.GetProperty("db").GetProperty("sessionId").GetString());
        // status must NOT force init just to read the session id.
        Assert.Equal(0, lifecycle.EnsureInitializedCallCount);
    }

    [Fact]
    public async Task Embedding_ModelAndDimensions_FromOptions()
    {
        var store = new FakeStore();
        var lifecycle = new FakeSessionLifecycle();

        var root = await RunAsync(
            store,
            lifecycle,
            Options(model: "custom-model", dims: 768));

        var emb = root.GetProperty("embedding");
        Assert.Equal("custom-model", emb.GetProperty("model").GetString());
        Assert.Equal(768, emb.GetProperty("dimensions").GetInt32());
    }

    [Fact]
    public async Task Activity_Stubbed_ReturnsZeros()
    {
        var store = new FakeStore();

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        var a = root.GetProperty("activity");
        Assert.Equal(0, a.GetProperty("retrievals7d").GetInt32());
        // avgTopScore7d is null -> emitted as literal JSON null (Task 4.12).
        Assert.Equal(JsonValueKind.Null, a.GetProperty("avgTopScore7d").ValueKind);
        Assert.Equal(0, a.GetProperty("positiveOutcomes7d").GetInt32());
        Assert.Equal(0, a.GetProperty("negativeOutcomes7d").GetInt32());
    }

    [Fact]
    public async Task LastCompaction_Stubbed_ReturnsNull()
    {
        var store = new FakeStore();

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        // Stubbed to null -> emitted as literal JSON null (Task 4.12).
        Assert.Equal(JsonValueKind.Null, root.GetProperty("lastCompaction").ValueKind);
    }

    [Fact]
    public async Task NullArguments_DoesNotThrow()
    {
        var store = new FakeStore();
        var handler = new StatusHandler(store, new FakeSessionLifecycle(), Options());

        var result = await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(result.IsError ?? false);
    }

    [Fact]
    public async Task EmptyObjectArguments_DoesNotThrow()
    {
        var store = new FakeStore();
        var handler = new StatusHandler(store, new FakeSessionLifecycle(), Options());

        using var doc = JsonDocument.Parse("{}");
        var result = await handler.ExecuteAsync(doc.RootElement, CancellationToken.None);

        Assert.NotNull(result);
    }

    [Fact]
    public async Task JsonShape_MatchesExpected()
    {
        var store = new FakeStore();
        store.SeedCount(Tier.Hot, ContentType.Memory, 1);
        store.SeedCount(Tier.Hot, ContentType.Knowledge, 2);
        store.SeedCount(Tier.Warm, ContentType.Memory, 3);
        store.SeedCount(Tier.Warm, ContentType.Knowledge, 4);
        store.SeedCount(Tier.Cold, ContentType.Memory, 5);
        store.SeedCount(Tier.Cold, ContentType.Knowledge, 6);
        SeedStickyHot(store, ContentType.Memory, 7);
        SeedStickyHot(store, ContentType.Knowledge, 8);
        store.SeedListByMetadata(
            Tier.Cold,
            ContentType.Knowledge,
            CollectionFilter,
            MakeCollectionEntry("col-a", "Alpha"));
        var lifecycle = new FakeSessionLifecycle { SessionIdValue = "sess-shape" };

        var root = await RunAsync(store, lifecycle, Options());

        // Top-level keys present.
        Assert.True(root.TryGetProperty("tierSizes", out _));
        Assert.True(root.TryGetProperty("knowledgeBase", out _));
        Assert.True(root.TryGetProperty("db", out _));
        Assert.True(root.TryGetProperty("embedding", out _));
        Assert.True(root.TryGetProperty("activity", out _));
        // lastCompaction emitted as literal null (Task 4.12 Never default).
        Assert.Equal(JsonValueKind.Null, root.GetProperty("lastCompaction").ValueKind);

        // Spot-check nested shape.
        Assert.Equal(6, root.GetProperty("tierSizes").GetProperty("cold_knowledge").GetInt32());
        Assert.Equal(7, root.GetProperty("tierSizes").GetProperty("pinned_memories").GetInt32());
        Assert.Equal(8, root.GetProperty("tierSizes").GetProperty("pinned_knowledge").GetInt32());
        var kb = root.GetProperty("knowledgeBase");
        Assert.Equal(1, kb.GetProperty("collections").GetArrayLength());
        Assert.Equal("Alpha", kb.GetProperty("collections")[0].GetProperty("name").GetString());
        Assert.Equal(5, kb.GetProperty("totalChunks").GetInt32());
        Assert.Equal("sess-shape", root.GetProperty("db").GetProperty("sessionId").GetString());
    }

    [Fact]
    public void Metadata_NameAndDescription()
    {
        var handler = new StatusHandler(
            new FakeStore(),
            new FakeSessionLifecycle(),
            Options());

        Assert.Equal("status", handler.Name);
        Assert.Contains("status", handler.Description);
        Assert.Equal(JsonValueKind.Object, handler.InputSchema.ValueKind);
        Assert.Equal(JsonValueKind.Object, handler.InputSchema.GetProperty("properties").ValueKind);
    }

    [Fact]
    public async Task TierSizes_IncludesPinnedCounts()
    {
        var store = new FakeStore();
        // Seed sticky-hot rows so the pinned_* fields (sticky-hot subset) are
        // non-zero, proving population rather than mere key presence.
        SeedStickyHot(store, ContentType.Memory, 3);
        SeedStickyHot(store, ContentType.Knowledge, 7);

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        var ts = root.GetProperty("tierSizes");
        Assert.Equal(3, ts.GetProperty("pinned_memories").GetInt32());
        Assert.Equal(7, ts.GetProperty("pinned_knowledge").GetInt32());
    }

    // ---------- v3.0.4: background-task surfacing ----------

    [Fact]
    public async Task BackgroundTasks_Null_WhenNoReindexProgress()
    {
        var store = new FakeStore();

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options());

        // No progress wired -> emitted as literal JSON null (Never default).
        Assert.Equal(JsonValueKind.Null, root.GetProperty("backgroundTasks").ValueKind);
    }

    [Fact]
    public async Task BackgroundTasks_Null_WhenReindexIdle()
    {
        var store = new FakeStore();
        var progress = new TotalRecall.Infrastructure.Embedding.ReindexProgress();

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options(), reindexProgress: progress);

        Assert.Equal(JsonValueKind.Null, root.GetProperty("backgroundTasks").ValueKind);
    }

    [Fact]
    public async Task BackgroundTasks_Running_SurfacesReindex()
    {
        var store = new FakeStore();
        var progress = new TotalRecall.Infrastructure.Embedding.ReindexProgress();
        progress.BeginRunning(total: 200, model: "bge", startedAtUnixMs: 1);
        progress.Advance(40);

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options(), reindexProgress: progress);

        var bg = root.GetProperty("backgroundTasks");
        var reindex = bg.GetProperty("reindex");
        Assert.Equal("running", reindex.GetProperty("state").GetString());
        Assert.Equal(40, reindex.GetProperty("done").GetInt64());
        Assert.Equal(200, reindex.GetProperty("total").GetInt64());
        Assert.Equal("bge", reindex.GetProperty("model").GetString());
        // setup is consumed by session_start, never surfaced through status.
        Assert.Equal(JsonValueKind.Null, bg.GetProperty("setup").ValueKind);
    }

    [Fact]
    public async Task BackgroundTasks_Completed_SurfacesTerminalState()
    {
        var store = new FakeStore();
        var progress = new TotalRecall.Infrastructure.Embedding.ReindexProgress();
        progress.BeginRunning(total: 10, model: "m", startedAtUnixMs: 1);
        progress.Advance(10);
        progress.Complete();

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options(), reindexProgress: progress);

        var reindex = root.GetProperty("backgroundTasks").GetProperty("reindex");
        Assert.Equal("completed", reindex.GetProperty("state").GetString());
    }

    [Fact]
    public async Task BackgroundTasks_Failed_SurfacesTerminalState()
    {
        var store = new FakeStore();
        var progress = new TotalRecall.Infrastructure.Embedding.ReindexProgress();
        progress.BeginRunning(total: 10, model: "m", startedAtUnixMs: 1);
        progress.Fail("boom");

        var root = await RunAsync(store, new FakeSessionLifecycle(), Options(), reindexProgress: progress);

        var reindex = root.GetProperty("backgroundTasks").GetProperty("reindex");
        Assert.Equal("failed", reindex.GetProperty("state").GetString());
    }

    // ---------- git sync part 6, D7: storage and the git sync block ----------

    private static readonly string[] SyncPropertyNames =
    {
        "remote", "branch", "lastSuccess", "lastError", "formatTooNew", "blocked", "rejected", "ineligible",
        "applyFailed", "applyFailedMaxAttempts", "pinsAwaitingReview", "conflicts", "heldDeletions",
        "heldDeletionsAccepted", "clockWarnings", "sidelinedClones", "error",
    };

    private const string SidelinePath = "/home/me/.total-recall/sync/3f/9a/repo.broken-20261128094501";

    private static SyncReport.Block FullBlock() => new(
        FSharpOption<string>.Some("git@github.com:me/memories.git"),
        FSharpOption<string>.Some("trunk"),
        FSharpOption<DateTimeOffset>.Some(new DateTimeOffset(2026, 11, 28, 10, 15, 2, 123, TimeSpan.Zero)),
        FSharpOption<string>.Some("push refused"),
        true,
        1,
        2,
        3,
        4,
        5,
        6,
        7,
        8,
        9,
        ListModule.OfSeq(new[] { "clock-reset", "far-future" }),
        10,
        FSharpOption<string>.Some(SidelinePath),
        FSharpOption<string>.None);

    [Fact]
    public async Task Storage_EchoesTheOption()
    {
        var (plain, _) = await RunAsync(Options(), null);
        Assert.Equal("sqlite", plain.GetProperty("storage").GetString());

        var (fallback, _) = await RunAsync(Options(storageMode: "sqlite (git failed)"), null);
        Assert.Equal("sqlite (git failed)", fallback.GetProperty("storage").GetString());
    }

    [Fact]
    public async Task Sync_IsLiteralNull_WithoutAReader()
    {
        var (root, _) = await RunAsync(Options(), null);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("sync").ValueKind);
    }

    [Fact]
    public async Task Sync_CarriesEveryField_WithAReader()
    {
        var (root, text) = await RunAsync(Options(storageMode: "git"), FullBlock);

        Assert.Equal("git", root.GetProperty("storage").GetString());
        var sync = root.GetProperty("sync");
        Assert.Equal(JsonValueKind.Object, sync.ValueKind);
        var names = new List<string>();
        foreach (var p in sync.EnumerateObject()) names.Add(p.Name);
        Assert.Equal(SyncPropertyNames, names);

        Assert.Equal("git@github.com:me/memories.git", sync.GetProperty("remote").GetString());
        Assert.Equal("trunk", sync.GetProperty("branch").GetString());
        Assert.Equal("2026-11-28T10:15:02.123Z", sync.GetProperty("lastSuccess").GetString());
        Assert.Equal("push refused", sync.GetProperty("lastError").GetString());
        Assert.True(sync.GetProperty("formatTooNew").GetBoolean());
        Assert.Equal(1, sync.GetProperty("blocked").GetInt32());
        Assert.Equal(2, sync.GetProperty("rejected").GetInt32());
        Assert.Equal(3, sync.GetProperty("ineligible").GetInt32());
        Assert.Equal(4, sync.GetProperty("applyFailed").GetInt32());
        Assert.Equal(5, sync.GetProperty("applyFailedMaxAttempts").GetInt32());
        Assert.Equal(6, sync.GetProperty("pinsAwaitingReview").GetInt32());
        Assert.Equal(7, sync.GetProperty("conflicts").GetInt32());
        Assert.Equal(8, sync.GetProperty("heldDeletions").GetInt32());
        Assert.Equal(9, sync.GetProperty("heldDeletionsAccepted").GetInt32());
        var clock = new List<string?>();
        foreach (var k in sync.GetProperty("clockWarnings").EnumerateArray()) clock.Add(k.GetString());
        Assert.Equal(new[] { "clock-reset", "far-future" }, clock);
        Assert.Equal(10, sync.GetProperty("sidelinedClones").GetInt32());
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("error").ValueKind);

        Assert.DoesNotContain("repo.broken", text);
        Assert.DoesNotContain(JsonSerializer.Serialize(SidelinePath), text);
    }

    [Fact]
    public async Task AnUnreadableBlock_SetsError()
    {
        var block = SyncReport.unreadable(
            FSharpOption<string>.Some("https://host/o/r"), FSharpOption<string>.Some("main"), "no such table");

        var (root, _) = await RunAsync(Options(storageMode: "git"), () => block);

        var sync = root.GetProperty("sync");
        Assert.Equal("no such table", sync.GetProperty("error").GetString());
        Assert.Equal("https://host/o/r", sync.GetProperty("remote").GetString());
        foreach (var name in new[] { "blocked", "rejected", "ineligible", "applyFailed", "applyFailedMaxAttempts",
                     "pinsAwaitingReview", "conflicts", "heldDeletions", "heldDeletionsAccepted", "sidelinedClones" })
            Assert.Equal(0, sync.GetProperty(name).GetInt32());
        Assert.Equal(0, sync.GetProperty("clockWarnings").GetArrayLength());
    }

    [Fact]
    public async Task AThrowingReader_SetsError_AndTheToolSucceeds()
    {
        var (root, _) = await RunAsync(
            Options(storageMode: "git"),
            () => throw new InvalidOperationException("boom\u202E\nsecond\u2028 line"));

        var sync = root.GetProperty("sync");
        Assert.Equal("boom second line", sync.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("remote").ValueKind);
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("branch").ValueKind);
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("lastSuccess").ValueKind);
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("lastError").ValueKind);
        Assert.False(sync.GetProperty("formatTooNew").GetBoolean());
        foreach (var name in new[] { "blocked", "rejected", "ineligible", "applyFailed", "applyFailedMaxAttempts",
                     "pinsAwaitingReview", "conflicts", "heldDeletions", "heldDeletionsAccepted", "sidelinedClones" })
            Assert.Equal(0, sync.GetProperty(name).GetInt32());
        Assert.Equal(0, sync.GetProperty("clockWarnings").GetArrayLength());
    }

    [Fact]
    public async Task TheSyncBlock_NeverCarriesACredentialOfTheRemote()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TotalRecall.Infrastructure.Storage.MigrationRunner.RunMigrations(conn);
        var source = new TotalRecall.Infrastructure.GitSync.SyncStatusSource(
            "https://user:tokenSECRET@host/o/r", "main", null);

        var (root, text) = await RunAsync(
            Options(storageMode: "git"),
            () => TotalRecall.Infrastructure.GitSync.GitSyncStatusReader.Read(conn, source));

        Assert.DoesNotContain("tokenSECRET", text);
        var sync = root.GetProperty("sync");
        Assert.Equal("https://***@host/o/r", sync.GetProperty("remote").GetString());
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("error").ValueKind);
    }
}

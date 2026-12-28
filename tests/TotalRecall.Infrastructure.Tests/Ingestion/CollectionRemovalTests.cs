using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

/// <summary>The last step of a removal leaves no row of the collection behind.</summary>
public sealed class CollectionRemovalTests : IDisposable
{
    private const string Collection = "coll";

    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly VectorSearch _vec;
    private readonly SyncQueue _queue;
    private readonly RoutingStore _routing;

    public CollectionRemovalTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
        _vec = new VectorSearch(_conn);
        _queue = new SyncQueue(_conn);
        // Removing never asks the remote.
        _routing = new RoutingStore(_store, new UnusedRemote(), _queue);

        _store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("collection", Id: Collection));
        File("doc", "chunk");
        _store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("other", Id: "other"));
    }

    public void Dispose() => _conn.Dispose();

    private static ImportRow Row(string id, string? parent) =>
        new(Tier.Cold, ContentType.Knowledge,
            new InsertEntryOpts(id, Id: id, ParentId: parent, CollectionId: Collection), new float[384]);

    // One imported file: a document and its chunk, stored as the docs import stores them.
    private void File(string document, string chunk) =>
        new SqliteImportWriter(_store).Write(new ImportBatch(
            new[] { Row(document, Collection), Row(chunk, document) }, RequiredCollectionId: Collection));

    private string[] Ids() =>
        _store.List(Tier.Cold, ContentType.Knowledge, null).Select(e => e.Id).Order().ToArray();

    private long Scalar(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private long Vectors() => Scalar("SELECT COUNT(*) FROM cold_knowledge_vec");

    [Fact]
    public void AFileStoredAfterTheMembersWereListed_IsRemovedToo()
    {
        var listed = Ids().Where(id => id is "doc" or "chunk").ToArray();
        File("late-doc", "late-chunk");
        foreach (var id in listed) _store.Delete(Tier.Cold, ContentType.Knowledge, id);

        var left = CollectionRemoval.Finish(_store, _vec, Collection, withMembers: true);

        Assert.Equal(2, left);
        Assert.Equal(new[] { "other" }, Ids());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM cold_knowledge WHERE collection_id = 'coll'"));
        // The two the command deleted itself kept their vectors here: it deletes those in its own loop.
        Assert.Equal(2, Vectors());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM sync_queue"));
    }

    [Fact]
    public void AFileStoredAfterTheRemoval_IsRefused()
    {
        CollectionRemoval.Finish(_store, _vec, Collection, withMembers: true);

        var ex = Assert.Throws<ImportStoppedException>(() => File("late-doc", "late-chunk"));

        Assert.Equal(ImportStopReason.CollectionGone, ex.Reason);
        Assert.Equal(new[] { "other" }, Ids());
    }

    [Fact]
    public void InCortexMode_EachDeletedRowIsQueued_InTheSameTransaction()
    {
        var before = Ids();

        // The fault comes at the last queue row: every row and three queue rows are written by then.
        var queued = 0;
        Assert.Throws<IOException>(() => CollectionRemoval.Finish(
            _routing, _vec, Collection, withMembers: true,
            step => { if (step == "enqueue" && ++queued == 3) throw new IOException("killed"); }));
        Assert.Equal(before, Ids());
        Assert.Equal(2, Vectors());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM sync_queue"));

        Assert.Equal(2, CollectionRemoval.Finish(_routing, _vec, Collection, withMembers: true));

        Assert.Equal(new[] { "other" }, Ids());
        Assert.Equal(0, Vectors());
        var items = _queue.Drain(10);
        Assert.Equal(new[] { "chunk", "coll", "doc" }, items.Select(i => i.EntityId!).Order().ToArray());
        Assert.All(items, i =>
        {
            Assert.Equal(("memory", "delete"), (i.EntityType, i.Operation));
            Assert.Equal(SyncPayload.Delete(i.EntityId!), i.Payload);
        });
    }

    [Fact]
    public void WithoutMembers_OnlyTheRowGoes()
    {
        var left = CollectionRemoval.Finish(_routing, _vec, Collection, withMembers: false);

        Assert.Equal(0, left);
        Assert.Equal(new[] { "chunk", "doc", "other" }, Ids());
        Assert.Equal(Collection, Assert.Single(_queue.Drain(10)).EntityId);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public void AStoreThatIsNeither_IsDeletedRowByRow(bool withMembers, int expected)
    {
        var store = new InMemoryTestStore();
        store.Seed(Tier.Cold, ContentType.Knowledge, Entry(Collection, null, Collection));
        store.Seed(Tier.Cold, ContentType.Knowledge, Entry("doc", Collection, null));
        store.Seed(Tier.Cold, ContentType.Knowledge, Entry("chunk", "doc", Collection));
        store.Seed(Tier.Cold, ContentType.Knowledge, Entry("other", null, "other"));

        var left = CollectionRemoval.Finish(store, _vec, Collection, withMembers);

        Assert.Equal(expected, left);
        Assert.Equal(
            withMembers ? new[] { "other" } : new[] { "doc", "chunk", "other" },
            store.List(Tier.Cold, ContentType.Knowledge).Select(e => e.Id).ToArray());
    }

    [Theory]
    [InlineData("a", "coll", null, true)]
    [InlineData("a", null, "coll", true)]
    [InlineData("a", "doc", "other", false)]
    [InlineData("a", null, null, false)]
    [InlineData("coll", "coll", "coll", false)] // the row itself
    public void IsMember_IsByParentOrCollection(string id, string? parent, string? collection, bool expected) =>
        Assert.Equal(expected, CollectionRemoval.IsMember(Entry(id, parent, collection), Collection));

    private static Entry Entry(string id, string? parent, string? collection) =>
        new(
            id, id, FSharpOption<string>.None, FSharpOption<string>.None,
            FSharpOption<SourceTool>.None, FSharpOption<string>.None,
            ListModule.OfSeq(Array.Empty<string>()), 1L, 1L, 1L, 0, 1.0,
            parent is null ? FSharpOption<string>.None : FSharpOption<string>.Some(parent),
            collection is null ? FSharpOption<string>.None : FSharpOption<string>.Some(collection),
            "", EntryType.Preference, "{}", 0);

    private sealed class UnusedRemote : IRemoteBackend
    {
        public Task<SyncSearchResult[]> SearchKnowledgeAsync(string query, int topK, IReadOnlyList<string>? scopes, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SyncSearchResult[]> SearchMemoriesAsync(string query, string scope, int topK, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SyncStatusResult> GetStatusAsync(CancellationToken ct) =>
            throw new NotSupportedException();
        public Task UpsertMemoriesAsync(SyncEntry[] entries, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteMemoryAsync(string id, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SyncPullResult> GetUserMemoriesModifiedSinceAsync(DateTimeOffset since, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task PushUsageEventsAsync(SyncUsageEvent[] events, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task PushRetrievalEventsAsync(SyncRetrievalEvent[] events, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task PushCompactionEntriesAsync(SyncCompactionEntry[] entries, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task PushSkillUsageAsync(PluginSyncSkillUsageEvent[] events, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PluginSyncSkillDto[]> GetSkillsModifiedSinceAsync(DateTime? since, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}

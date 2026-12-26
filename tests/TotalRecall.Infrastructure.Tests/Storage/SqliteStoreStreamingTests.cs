// Row-at-a-time reads and a read snapshot (memory export of large databases, #258).
// Real SQLite on a temp database file: the snapshot needs WAL and a second connection.

using System;
using System.IO;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Storage;

/// <summary>SQLite's memory counters are process-wide, so a test that reads them runs alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqliteMemoryCollection
{
    public const string Name = "sqlite-memory";
}

[Collection(SqliteMemoryCollection.Name)]
public sealed class SqliteStoreStreamingTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;

    public SqliteStoreStreamingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "tr-streaming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "total-recall.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Seed(SqliteStore store, params string[] contents)
    {
        foreach (var content in contents)
            store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content));
    }

    [Fact]
    public void Enumerate_YieldsSameRowsInSameOrderAsList()
    {
        using var store = new SqliteStore(_dbPath);
        // Distinct created_at values, inserted out of order, so the order is decided by the column.
        foreach (var (content, createdAt) in new[] { ("two", 2000L), ("three", 3000L), ("one", 1000L) })
            store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content) { CreatedAt = createdAt });

        var listed = store.List(Tier.Hot, ContentType.Memory);
        var enumerated = store.Enumerate(Tier.Hot, ContentType.Memory).ToList();

        Assert.Equal(3, enumerated.Count);
        Assert.Equal(listed.Select(e => e.Id), enumerated.Select(e => e.Id));
        Assert.Equal(listed.Select(e => e.Content), enumerated.Select(e => e.Content));
    }

    [Fact]
    public void IsSticky_WorksDuringEnumerationInsideASnapshot()
    {
        using var store = new SqliteStore(_dbPath);
        Seed(store, "a", "b", "c");

        using var snapshot = store.BeginReadSnapshot();
        Assert.NotNull(snapshot);
        using var rows = store.Enumerate(Tier.Hot, ContentType.Memory).GetEnumerator();
        Assert.True(rows.MoveNext());

        Assert.False(store.IsSticky(ContentType.Memory, rows.Current.Id));

        var remaining = 0;
        while (rows.MoveNext()) remaining++;
        Assert.Equal(2, remaining);
    }

    [Fact]
    public void ReadSnapshot_HidesAWriteFromAnotherConnection_AndDoesNotBlockIt()
    {
        using var store = new SqliteStore(_dbPath);
        var id = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("moves"));
        using var otherConnection = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(_dbPath, pooling: false);
        var other = new SqliteStore(otherConnection);

        using (var snapshot = store.BeginReadSnapshot())
        {
            Assert.NotNull(snapshot);
            Assert.Equal(id, Assert.Single(store.Enumerate(Tier.Hot, ContentType.Memory)).Id);

            other.Move(Tier.Hot, ContentType.Memory, Tier.Warm, ContentType.Memory, id);

            Assert.Equal(id, Assert.Single(store.Enumerate(Tier.Hot, ContentType.Memory)).Id);
            Assert.Empty(store.Enumerate(Tier.Warm, ContentType.Memory));
        }

        Assert.Empty(store.Enumerate(Tier.Hot, ContentType.Memory));
        Assert.Equal(id, Assert.Single(store.Enumerate(Tier.Warm, ContentType.Memory)).Id);
    }

    [Fact]
    public void Enumerate_RowsWithEqualCreatedAt_AreInListOrder()
    {
        using var store = new SqliteStore(_dbPath);
        // Ids sort differently from the insert order, so an order by id or by rowid would show.
        foreach (var (id, createdAt) in new[]
                 {
                     ("m", 2000L), ("c", 2000L), ("x", 1000L), ("a", 2000L), ("z", 3000L), ("b", 1000L), ("k", 2000L),
                 })
            store.Insert(Tier.Cold, ContentType.Knowledge,
                new InsertEntryOpts("content " + id) { Id = id, CreatedAt = createdAt });

        var listed = store.List(Tier.Cold, ContentType.Knowledge).Select(e => e.Id).ToList();

        Assert.Equal(7, listed.Count);
        Assert.Equal(listed, store.Enumerate(Tier.Cold, ContentType.Knowledge).Select(e => e.Id));
    }

    [Fact]
    public void Enumerate_WithoutASnapshot_SkipsARowDeletedMeanwhile()
    {
        using var store = new SqliteStore(_dbPath);
        foreach (var (id, createdAt) in new[] { ("first", 3000L), ("gone", 2000L), ("last", 1000L) })
            store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(id) { Id = id, CreatedAt = createdAt });

        using var rows = store.Enumerate(Tier.Hot, ContentType.Memory).GetEnumerator();
        Assert.True(rows.MoveNext());
        Assert.Equal("first", rows.Current.Id);

        store.Delete(Tier.Hot, ContentType.Memory, "gone");

        Assert.True(rows.MoveNext());
        Assert.Equal("last", rows.Current.Id);
        Assert.False(rows.MoveNext());
    }

    [Fact]
    public void Enumerate_DoesNotHoldTheContentOfEveryRowInSqliteMemory()
    {
        // Each row is larger than the sorter's run size (the 2 MB page cache), so a sort of whole rows makes
        // one run per row and then holds a record of every run at once while it merges them.
        const int rowCount = 20;
        const int contentLength = 3_000_000; // 60 MB of content in all
        using var store = new SqliteStore(_dbPath);
        var content = new string('x', contentLength);
        for (var i = 0; i < rowCount; i++)
            store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts(content) { CreatedAt = i });

        using var snapshot = store.BeginReadSnapshot();
        var before = SQLitePCL.raw.sqlite3_memory_used();
        SQLitePCL.raw.sqlite3_memory_highwater(1);

        var seen = store.Enumerate(Tier.Cold, ContentType.Knowledge).Count();

        var grown = SQLitePCL.raw.sqlite3_memory_highwater(0) - before;
        Assert.Equal(rowCount, seen);
        // Sorting whole rows takes about as much as all the content (60 MB); one row at a time takes a few
        // rows' worth at most, plus the page cache.
        Assert.InRange(grown, 1, 25_000_000);
    }
}

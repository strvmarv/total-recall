// Row-at-a-time reads and a read snapshot (memory export of large databases, #258).
// Real SQLite on a temp database file: the snapshot needs WAL and a second connection.

using System;
using System.IO;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Storage;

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
}

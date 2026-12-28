using System;
using System.IO;
using Microsoft.Data.Sqlite;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Importers;

/// <summary>
/// An imported file is stored completely or not at all. No Integration trait:
/// CI runs these.
/// </summary>
public sealed class SqliteImportWriterTests : IDisposable
{
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly SyncQueue _queue;
    private readonly SqliteImportWriter _writer;

    public SqliteImportWriterTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
        _queue = new SyncQueue(_conn);
        _writer = new SqliteImportWriter(_store, _queue);
    }

    public void Dispose() => _conn.Dispose();

    private static float[] Vector() => new float[384];

    private static ImportRow Row(string id, string content, Tier? tier = null, bool complete = false) =>
        new(tier ?? Tier.Warm, ContentType.Memory,
            new InsertEntryOpts(content, Id: id), Vector(), complete);

    private static ImportLogRow Log(string target = "a", Tier? tier = null) =>
        new("claude-code", "/src/file.md", "hash", target, tier ?? Tier.Warm, ContentType.Memory);

    private static ImportBatch ThreeRowBatch() =>
        new(new[] { Row("a", "one"), Row("b", "two"), Row("c", "three") }, Log());

    private static long Scalar(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static (long, long, long, long) Counts(MsSqliteConnection conn) => (
        Scalar(conn, "SELECT (SELECT COUNT(*) FROM hot_memories) + (SELECT COUNT(*) FROM warm_memories)"),
        Scalar(conn, "SELECT (SELECT COUNT(*) FROM hot_memories_vec) + (SELECT COUNT(*) FROM warm_memories_vec)"),
        Scalar(conn, "SELECT COUNT(*) FROM sync_queue"),
        Scalar(conn, "SELECT COUNT(*) FROM import_log"));

    private (long, long, long, long) Counts() => Counts(_conn);

    private string LogTier()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT target_tier FROM import_log";
        return (string)cmd.ExecuteScalar()!;
    }

    // The fault is thrown before the named step, the nth time it comes, so
    // that with nth = 3 two rows are already written in the transaction.
    [Theory]
    [InlineData("insert-row", 1)]
    [InlineData("insert-row", 3)]
    [InlineData("insert-vec", 1)]
    [InlineData("insert-vec", 3)]
    [InlineData("enqueue", 1)]
    [InlineData("enqueue", 3)]
    [InlineData("log-import", 1)]
    public void AFaultBeforeAnyWrite_StoresNothing_AndTheNextRunStoresItOnce(string step, int nth)
    {
        var seen = 0;
        _writer.BeforeStep = s => { if (s == step && ++seen == nth) throw new IOException("killed"); };
        Assert.Throws<IOException>(() => _writer.Write(ThreeRowBatch()));
        Assert.Equal((0, 0, 0, 0), Counts()); // rows, vectors, queue rows, import_log rows
        _writer.BeforeStep = null;
        Assert.Equal(ImportWriteResult.Stored, _writer.Write(ThreeRowBatch()));
        Assert.Equal((3, 3, 3, 1), Counts());
    }

    [Fact]
    public void TheQueuedRow_IsTheUpsertOfTheStoredEntry()
    {
        _writer.Write(new ImportBatch(new[] { Row("a", "one") }));

        var item = Assert.Single(_queue.Drain(10));
        Assert.Equal(("memory", "upsert", "a"), (item.EntityType, item.Operation, item.EntityId));
        var entry = _store.Get(Tier.Warm, ContentType.Memory, "a")!;
        Assert.Equal(SyncPayload.Upsert(entry, ContentType.Memory, Tier.Warm), item.Payload);
    }

    [Fact]
    public void WithoutAQueue_NothingIsQueued()
    {
        new SqliteImportWriter(_store).Write(ThreeRowBatch());
        Assert.Equal((3, 3, 0, 1), Counts());
    }

    [Fact]
    public void AlreadyLogged_StoresNothing()
    {
        _writer.Write(new ImportBatch(new[] { Row("a", "one") }, Log()));

        var result = _writer.Write(new ImportBatch(new[] { Row("b", "two") }, Log("b")));

        Assert.Equal(ImportWriteResult.AlreadyImported, result);
        Assert.Equal((1, 1, 1, 1), Counts());
    }

    [Fact]
    public void LockLost_StoresNothing()
    {
        _writer.HoldsLock = _ => false;

        var ex = Assert.Throws<ImportStoppedException>(() => _writer.Write(ThreeRowBatch()));

        Assert.Equal(ImportStopReason.LockLost, ex.Reason);
        Assert.Equal((0, 0, 0, 0), Counts());
    }

    [Fact]
    public void MissingCollection_StoresNothing()
    {
        var batch = ThreeRowBatch() with { RequiredCollectionId = "gone" };

        var ex = Assert.Throws<ImportStoppedException>(() => _writer.Write(batch));

        Assert.Equal(ImportStopReason.CollectionGone, ex.Reason);
        Assert.Equal((0, 0, 0, 0), Counts());
    }

    [Fact]
    public void APresentCollection_LetsTheBatchIn()
    {
        _store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("collection", Id: "col"));

        var result = _writer.Write(ThreeRowBatch() with { RequiredCollectionId = "col" });

        Assert.Equal(ImportWriteResult.Stored, result);
    }

    [Fact]
    public void ARowWithoutAnId_IsRefused()
    {
        var row = new ImportRow(Tier.Warm, ContentType.Memory, new InsertEntryOpts("x"), Vector());

        Assert.Throws<ArgumentException>(
            () => _writer.Write(new ImportBatch(new[] { Row("a", "one"), row })));
        Assert.Equal((0, 0, 0, 0), Counts());
    }

    [Fact]
    public void DefaultScope_IsApplied()
    {
        var writer = new SqliteImportWriter(new SqliteStore(_conn, "team-x"));

        writer.Write(new ImportBatch(new[] { Row("a", "one") }));

        Assert.Equal("team-x", _store.Get(Tier.Warm, ContentType.Memory, "a")!.Scope);
    }

    [Fact]
    public void CompleteExisting_AddsTheMissingVectorAndLogsTheTierItIsIn()
    {
        _store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("one", Id: "a"));

        var result = _writer.Write(new ImportBatch(new[] { Row("a", "one", complete: true) }, Log()));

        Assert.Equal(ImportWriteResult.Stored, result);
        // No new row, so nothing is queued.
        Assert.Equal((1, 1, 0, 1), Counts());
        Assert.Equal(1, Scalar(_conn, "SELECT COUNT(*) FROM hot_memories_vec"));
        Assert.Equal("hot", LogTier());
    }

    [Fact]
    public void CompleteExisting_LeavesAnEditedEntryWithoutAVector()
    {
        _store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("edited", Id: "a"));

        _writer.Write(new ImportBatch(new[] { Row("a", "one", complete: true) }, Log()));

        Assert.Equal((1, 0, 0, 1), Counts());
        Assert.Equal("hot", LogTier());
    }

    [Fact]
    public void CompleteExisting_KeepsTheVectorTheEntryHas()
    {
        var old = Vector();
        old[0] = 1f;
        _store.InsertWithEmbedding(Tier.Warm, ContentType.Memory, new InsertEntryOpts("one", Id: "a"), old);
        var replaced = false;
        _writer.BeforeStep = s => replaced |= s == "replace-vec";

        _writer.Write(new ImportBatch(new[] { Row("a", "one", complete: true) }, Log()));

        Assert.False(replaced);
        Assert.Equal((1, 1, 0, 1), Counts());
    }

    [Fact]
    public void ALockedDatabase_FailsTheWriteAndStoresNothing()
    {
        var path = Path.Combine(Path.GetTempPath(), "tr-writer-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var conn = SqliteConnection.Open(path, pooling: false, busyTimeoutMs: 1);
            MigrationRunner.RunMigrations(conn);
            using var other = SqliteConnection.Open(path, pooling: false);
            var writer = new SqliteImportWriter(new SqliteStore(conn), new SyncQueue(conn));

            using (other.BeginTransaction(deferred: false))
                Assert.Throws<SqliteException>(() => writer.Write(ThreeRowBatch()));

            Assert.Equal((0, 0, 0, 0), Counts(conn));
            Assert.Equal(ImportWriteResult.Stored, writer.Write(ThreeRowBatch()));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Delete(path + suffix);
        }
    }
}

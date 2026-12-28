using System;
using System.IO;
using NSubstitute;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Importers;

/// <summary>The writer of the stores that have no shared transaction. No Integration trait: CI runs these.</summary>
public sealed class PlainImportWriterTests : IDisposable
{
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly VectorSearch _vec;
    private readonly ImportLog _log;

    public PlainImportWriterTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
        _vec = new VectorSearch(_conn);
        _log = new ImportLog(_conn);
    }

    public void Dispose() => _conn.Dispose();

    private static ImportRow Row(string id, bool complete = false) =>
        new(Tier.Warm, ContentType.Memory, new InsertEntryOpts("one", Id: id), new float[384], complete);

    private static ImportLogRow Log() =>
        new("claude-code", "/src/file.md", "hash", "a", Tier.Warm, ContentType.Memory);

    private long Scalar(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void Plain_WritesThroughTheStoreAndQueuesInCortex()
    {
        var routing = new RoutingStore(_store, Substitute.For<IRemoteBackend>(), new SyncQueue(_conn));
        var writer = new PlainImportWriter(routing, _vec, _log);

        var result = writer.Write(new ImportBatch(new[] { Row("a") }, Log()));

        Assert.Equal(ImportWriteResult.Stored, result);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM warm_memories"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM warm_memories_vec"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM sync_queue"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM import_log"));
    }

    [Fact]
    public void CompleteExisting_CompletesTheEntryInTheTierItIsIn()
    {
        _store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("one", Id: "a"));
        var writer = new PlainImportWriter(_store, _vec, _log);

        writer.Write(new ImportBatch(new[] { Row("a", complete: true) }, Log()));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM warm_memories"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM hot_memories_vec"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM import_log WHERE target_tier = 'hot'"));
    }

    [Fact]
    public void CompleteExisting_CarriesOnWhenAnotherImporterInsertedFirst()
    {
        var store = Substitute.For<IStore>();
        Entry? raced = null;
        store.Get(Arg.Any<Tier>(), Arg.Any<ContentType>(), "a")
            .Returns(c => c.ArgAt<Tier>(0).Equals(Tier.Warm) ? raced : null);
        store.Insert(Tier.Warm, ContentType.Memory, Arg.Any<InsertEntryOpts>())
            .Returns<string>(_ =>
            {
                _store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("one", Id: "a"));
                raced = _store.Get(Tier.Warm, ContentType.Memory, "a");
                throw new IOException("unique");
            });
        var writer = new PlainImportWriter(store, _vec, _log);

        writer.Write(new ImportBatch(new[] { Row("a", complete: true) }, Log()));

        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM warm_memories_vec"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM import_log"));
    }

    // The vector was made from the imported text, not from what the entry says now.
    [Fact]
    public void CompleteExisting_LeavesTheVectorOfARacedEntryWithOtherContent()
    {
        var store = Substitute.For<IStore>();
        Entry? raced = null;
        store.Get(Arg.Any<Tier>(), Arg.Any<ContentType>(), "a")
            .Returns(c => c.ArgAt<Tier>(0).Equals(Tier.Warm) ? raced : null);
        var kept = new float[384];
        kept[0] = 1f;
        store.Insert(Tier.Warm, ContentType.Memory, Arg.Any<InsertEntryOpts>())
            .Returns<string>(_ =>
            {
                _store.InsertWithEmbedding(
                    Tier.Warm, ContentType.Memory, new InsertEntryOpts("edited", Id: "a"), kept);
                raced = _store.Get(Tier.Warm, ContentType.Memory, "a");
                throw new IOException("unique");
            });
        var vectors = Substitute.For<IVectorSearch>();
        var writer = new PlainImportWriter(store, vectors, _log);

        writer.Write(new ImportBatch(new[] { Row("a", complete: true) }, Log()));

        vectors.DidNotReceiveWithAnyArgs().InsertEmbedding(default!, default!, default!, default);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM import_log"));
    }

    [Fact]
    public void AFailedInsert_IsRethrownWhenNoOneElseStoredTheEntry()
    {
        var store = Substitute.For<IStore>();
        store.Insert(Tier.Warm, ContentType.Memory, Arg.Any<InsertEntryOpts>())
            .Returns<string>(_ => throw new IOException("disk"));
        var writer = new PlainImportWriter(store, _vec, _log);

        Assert.Throws<IOException>(
            () => writer.Write(new ImportBatch(new[] { Row("a", complete: true) }, Log())));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM import_log"));
    }

    [Fact]
    public void ALogRowWithoutAnImportLog_IsRefusedBeforeAnythingIsStored()
    {
        var writer = new PlainImportWriter(_store, _vec);

        Assert.Throws<InvalidOperationException>(
            () => writer.Write(new ImportBatch(new[] { Row("a") }, Log())));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM warm_memories"));
    }
}

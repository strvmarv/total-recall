using System;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>The sweep's own writes are not edits: <c>updated_at</c> stays as it was (#257).</summary>
public sealed class TierMaintenanceTests : IDisposable
{
    private readonly FakeEmbedder _embedder = new();
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly string _id;

    public TierMaintenanceTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn, "user:local");
        _id = _store.InsertWithEmbedding(Tier.Warm, ContentType.Memory,
            new InsertEntryOpts(Content: "narwhal"), _embedder.Embed("narwhal"));
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE warm_memories SET updated_at = 1000, last_accessed_at = 1000";
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SetDecayScore_ChangesOnlyTheScore()
    {
        _store.SetDecayScore(Tier.Warm, ContentType.Memory, _id, 0.25);

        var e = _store.Get(Tier.Warm, ContentType.Memory, _id)!;
        Assert.Equal(0.25, e.DecayScore);
        Assert.Equal(1000, e.UpdatedAt);
        Assert.Equal(1000, e.LastAccessedAt);
    }

    [Fact]
    public void MoveForMaintenance_KeepsUpdatedAt_AndTheVector()
    {
        Assert.True(_store.MoveForMaintenance(Tier.Warm, Tier.Cold, ContentType.Memory, _id, 0, 1000));

        var e = _store.Get(Tier.Cold, ContentType.Memory, _id)!;
        Assert.Equal(1000, e.UpdatedAt);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM cold_memories_vec";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
    }
}

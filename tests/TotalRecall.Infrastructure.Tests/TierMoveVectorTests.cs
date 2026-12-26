using System;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>A tier move keeps the entry findable by its vector (#257).</summary>
public sealed class TierMoveVectorTests : IDisposable
{
    private const string Text = "walrus tusk measurements";

    private readonly FakeEmbedder _embedder = new();
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly VectorSearch _vec;

    public TierMoveVectorTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn, "user:local");
        _vec = new VectorSearch(_conn);
    }

    public void Dispose() => _conn.Dispose();

    private string Store(Tier tier, string text = Text) =>
        _store.InsertWithEmbedding(tier, ContentType.Memory, new InsertEntryOpts(Content: text), _embedder.Embed(text));

    private string[] VectorHits(Tier tier) =>
        _vec.SearchByVector(tier, ContentType.Memory, _embedder.Embed(Text), new VectorSearchOpts(TopK: 5))
            .Select(r => r.Id).ToArray();

    private long VectorRows(Tier tier)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {MigrationRunner.TableName(tier, ContentType.Memory)}_vec";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public void Move_CarriesTheVector()
    {
        var id = Store(Tier.Hot);

        _store.Move(Tier.Hot, ContentType.Memory, Tier.Warm, ContentType.Memory, id);

        Assert.Equal(new[] { id }, VectorHits(Tier.Warm));
        Assert.Equal(0, VectorRows(Tier.Hot));
    }

    [Fact]
    public void MoveAndReEmbed_LeavesExactlyOneVector()
    {
        var id = Store(Tier.Hot);

        MoveHelpers.MoveAndReEmbed(_store, _vec, _embedder, _store.Get(Tier.Hot, ContentType.Memory, id)!,
            Tier.Hot, ContentType.Memory, Tier.Warm, ContentType.Memory);

        Assert.Equal(new[] { id }, VectorHits(Tier.Warm));
        Assert.Equal(1, VectorRows(Tier.Warm));
        Assert.Equal(0, VectorRows(Tier.Hot));
    }
}

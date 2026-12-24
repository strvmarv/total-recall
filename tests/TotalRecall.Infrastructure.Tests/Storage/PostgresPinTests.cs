// Pins and the hot-tier limit in Postgres mode (#294).
// Tests marked [PgFact] are skipped without TOTAL_RECALL_TEST_PG_CONN.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.EndToEnd;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Server.Handlers;
using Xunit;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Storage;

[Trait("Category", "EndToEnd")]
public sealed class PostgresPinTests : IDisposable
{
    [PgFact]
    public void HotEviction_NeitherCountsNorEvictsPinnedEntries()
    {
        var store = Store(hotMaxEntries: 2);
        var pin = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("pin"));
        store.SetSticky(ContentType.Memory, pin, true);
        // The pin is the lowest score, so it would be the first to go.
        store.Update(Tier.Hot, ContentType.Memory, pin, new UpdateEntryOpts { DecayScore = 0.1 });

        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("one"));
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("two"));

        // Two unpinned entries fit a limit of two: nothing moves.
        Assert.Equal(3, store.Count(Tier.Hot, ContentType.Memory));

        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("three"));

        Assert.NotNull(store.Get(Tier.Hot, ContentType.Memory, pin));
        Assert.Equal(3, store.Count(Tier.Hot, ContentType.Memory));
        Assert.Equal(1, store.Count(Tier.Warm, ContentType.Memory));
    }

    [PgFact]
    public async Task PinnedStore_IntoAFullHotTier_StaysPinned()
    {
        var store = Store(hotMaxEntries: 1);
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("already here"));
        var handler = new MemoryStoreHandler(store, new FakeEmbedder(), new PgvectorSearch(DataSource(), "pin-test"));

        foreach (var content in new[] { "pin one", "pin two", "pin three" })
            await handler.ExecuteAsync(
                JsonDocument.Parse($$"""{"content":"{{content}}","pinned":true}""").RootElement,
                CancellationToken.None);

        var pinned = store.List(Tier.Hot, ContentType.Memory, new ListEntriesOpts { StickyOnly = true });
        Assert.Equal(3, pinned.Count);
        Assert.Equal(0, store.Count(Tier.Warm, ContentType.Memory));
    }

    [PgFact]
    public async Task Migration_AppliesTheConfiguredHotLimit_AndARerunSkipsEverything()
    {
        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        using var sqlite = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(sqlite);
        var source = new SqliteStore(sqlite);
        for (var i = 0; i < 55; i++)
            source.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts($"memory {i}"));
        var pin = source.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("pin", Sticky: true));

        var configPath = Path.Combine(Path.GetTempPath(), $"{_schema}.toml");
        File.WriteAllText(configPath, "[tiers.hot]\nmax_entries = 60\n");
        PostgresStore target;
        try
        {
            target = MigrateToRemoteHandler.CreateTargetStore(
                DataSource(), new ConfigLoader().LoadEffectiveConfig(configPath), "pin-test");
        }
        finally
        {
            File.Delete(configPath);
        }
        var handler = new MigrateToRemoteHandler(source, target, new FakeEmbedder(), new PgvectorSearch(DataSource(), "pin-test"));

        var first = await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.Contains("\"migrated\":56", first.Content[0].Text);
        Assert.Equal(56, target.Count(Tier.Hot, ContentType.Memory));
        Assert.True(target.IsSticky(ContentType.Memory, pin));

        var moved = target.List(Tier.Hot, ContentType.Memory, new ListEntriesOpts { ExcludeSticky = true, Limit = 1 })[0];
        target.Move(Tier.Hot, ContentType.Memory, Tier.Warm, ContentType.Memory, moved.Id);

        var second = await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.Contains("\"skipped\":56", second.Content[0].Text);
        Assert.Contains("\"errors\":0", second.Content[0].Text);
    }

    // The path memory_import takes: Insert, with no embedding.
    [PgFact]
    public async Task PinnedImport_IntoAFullHotTier_StaysPinned()
    {
        var store = Store(hotMaxEntries: 1);
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("already here"));
        var handler = new MemoryImportHandler(store, new PgvectorSearch(DataSource(), "pin-test"), new FakeEmbedder());

        await handler.ExecuteAsync(
            JsonDocument.Parse("""{"entries":[{"content":"pin one","sticky":true},{"content":"pin two","sticky":true}]}""").RootElement,
            CancellationToken.None);

        Assert.Equal(2, store.List(Tier.Hot, ContentType.Memory, new ListEntriesOpts { StickyOnly = true }).Count);
        Assert.Equal(0, store.Count(Tier.Warm, ContentType.Memory));
    }

    private readonly string _schema = $"tr_pin_{Guid.NewGuid():N}";
    private NpgsqlDataSource? _dataSource;

    /// <summary>A migrated store on this test's own schema.</summary>
    private PostgresStore Store(int hotMaxEntries = 50)
    {
        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        return new PostgresStore(DataSource(), "pin-test", hotMaxEntries);
    }

    private NpgsqlDataSource DataSource()
    {
        if (_dataSource is not null) return _dataSource;

        var connStr = ConnectionString();
        using (var admin = NpgsqlDataSource.Create(connStr))
        {
            Sql(admin, "CREATE EXTENSION IF NOT EXISTS vector SCHEMA public");
            Sql(admin, $"CREATE SCHEMA \"{_schema}\"");
        }

        var builder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(connStr) { SearchPath = $"{_schema},public" }.ConnectionString);
        builder.UseVector();
        return _dataSource = builder.Build();
    }

    private static string ConnectionString() =>
        Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!;

    public void Dispose()
    {
        if (_dataSource is null) return;
        Sql(_dataSource, $"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
        _dataSource.Dispose();
    }

    private static void Sql(NpgsqlDataSource dataSource, string sql)
    {
        using var cmd = dataSource.CreateCommand(sql);
        cmd.ExecuteNonQuery();
    }
}

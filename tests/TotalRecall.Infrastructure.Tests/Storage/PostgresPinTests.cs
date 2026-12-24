// Pins and the hot-tier limit in Postgres mode (#294).
// Tests marked [PgFact] are skipped without TOTAL_RECALL_TEST_PG_CONN.

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.EndToEnd;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Server.Handlers;
using Xunit;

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

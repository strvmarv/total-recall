// The scope column of the Postgres schema (#262). Skipped without TOTAL_RECALL_TEST_PG_CONN.

using System;
using System.Linq;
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
public sealed class PostgresScopeTests : IDisposable
{
    private readonly string _schema = $"tr_scope_{Guid.NewGuid():N}";
    private NpgsqlDataSource? _dataSource;

    /// <summary>A data source on this test's own schema, with the vector type in public.</summary>
    private NpgsqlDataSource DataSource()
    {
        if (_dataSource is not null) return _dataSource;

        var connStr = Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!;
        using (var admin = NpgsqlDataSource.Create(connStr))
        {
            Sql(admin, "CREATE EXTENSION IF NOT EXISTS vector SCHEMA public");
            Sql(admin, $"CREATE SCHEMA \"{_schema}\"");
        }

        var builder = new NpgsqlDataSourceBuilder(ConnectionString());
        builder.UseVector();
        return _dataSource = builder.Build();
    }

    private string ConnectionString() => new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!) { SearchPath = $"{_schema},public" }.ConnectionString;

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

    private static string[] Listed(PostgresStore store, ContentType type, string scope) =>
        store.List(Tier.Warm, type, new ListEntriesOpts { Scopes = new[] { scope } })
            .Select(e => e.Content).ToArray();

    [PgFact]
    public void NewDatabase_InsertsAndListsByScope()
    {
        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        var store = new PostgresStore(DataSource(), "scope-test");

        foreach (var type in new[] { ContentType.Memory, ContentType.Knowledge })
        {
            store.Insert(Tier.Warm, type, new InsertEntryOpts("mine", Scope: "user:a"));
            store.Insert(Tier.Warm, type, new InsertEntryOpts("theirs", Scope: "team:b"));

            Assert.Equal(new[] { "mine" }, Listed(store, type, "user:a"));
            Assert.Equal(new[] { "theirs" }, Listed(store, type, "team:b"));
        }
    }

    [PgFact]
    public void ExistingDatabase_ListsKeptRowsUnderTheDefaultScopeOnly()
    {
        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        // Back to the schema of an earlier release, holding rows written without the column.
        foreach (var table in new[] { "memories", "knowledge" })
        {
            Sql(DataSource(), $"ALTER TABLE {table} DROP COLUMN IF EXISTS scope");
            Sql(DataSource(), $"INSERT INTO {table} (id, tier, content, created_at, updated_at, last_accessed_at, owner_id) " +
                "VALUES ('old', 'warm', 'kept', 1, 1, 1, 'scope-test')");
        }
        Sql(DataSource(), "DELETE FROM _schema_version WHERE version >= 7");

        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        var store = new PostgresStore(DataSource(), "scope-test", defaultScope: "user:a");

        foreach (var type in new[] { ContentType.Memory, ContentType.Knowledge })
        {
            Assert.Equal(new[] { "kept" }, Listed(store, type, "user:a"));
            Assert.Empty(Listed(store, type, "team:b"));
        }

        var id = store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("new"));
        Assert.Equal("user:a", store.Get(Tier.Warm, ContentType.Memory, id)!.Scope);
    }

    [PgFact]
    public async Task MigrateToRemote_KeepsEachEntrysScope()
    {
        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        using var sqlite = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(sqlite);
        var source = new SqliteStore(sqlite);
        var id = source.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("local", Scope: "team:b"));

        using var targetSource = MigrateToRemoteHandler.CreateTargetDataSource(ConnectionString());
        var target = new PostgresStore(targetSource, "scope-test", defaultScope: "user:a");
        var handler = new MigrateToRemoteHandler(source, target, new FakeEmbedder(), new PgvectorSearch(targetSource, "scope-test"));

        var result = await handler.ExecuteAsync(null, CancellationToken.None);

        Assert.Contains("\"migrated\":1", result.Content[0].Text);
        Assert.Equal("team:b", target.Get(Tier.Warm, ContentType.Memory, id)!.Scope);
    }
}

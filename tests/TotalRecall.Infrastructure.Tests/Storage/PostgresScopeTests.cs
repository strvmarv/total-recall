// The scope column of the Postgres schema (#262). Skipped without TOTAL_RECALL_TEST_PG_CONN.

using System;
using System.Linq;
using Npgsql;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.EndToEnd;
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

        var builder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(connStr) { SearchPath = $"{_schema},public" }.ConnectionString);
        builder.UseVector();
        return _dataSource = builder.Build();
    }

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
}

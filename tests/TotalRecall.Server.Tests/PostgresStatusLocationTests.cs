// What status reports as the location of a Postgres store, through the server's own composition (#270).
// Skipped without TOTAL_RECALL_TEST_PG_CONN.

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TotalRecall.Infrastructure.Config;
using Xunit;

namespace TotalRecall.Server.Tests;

[Trait("Category", "EndToEnd")]
public sealed class PostgresStatusLocationTests
{
    private sealed class PgFactAttribute : FactAttribute
    {
        public PgFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")))
                Skip = "Set TOTAL_RECALL_TEST_PG_CONN to run Postgres integration tests.";
        }
    }

    [PgFact]
    public async Task Status_NamesServerAndDatabaseOnly()
    {
        var connStr = Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!;
        var database = $"tr_status_{Guid.NewGuid():N}";
        var root = Directory.CreateTempSubdirectory("tr-pg-status-");
        using var admin = NpgsqlDataSource.Create(connStr);
        Execute(admin, $"CREATE DATABASE \"{database}\" TEMPLATE template0");
        try
        {
            var target = new NpgsqlConnectionStringBuilder(connStr) { Database = database, Pooling = false };
            // A server that trusts local connections ignores the password; one is added so there is one to leak.
            if (string.IsNullOrEmpty(target.Password)) target.Password = "tr-marker-password";

            var configPath = Path.Combine(root.FullName, "config.toml");
            File.WriteAllText(configPath,
                $"[storage]\nmode = \"postgres\"\nconnection_string = '{target.ConnectionString}'\n");
            using var handles = ServerComposition.OpenConfigured(
                new ConfigLoader().LoadEffectiveConfig(configPath),
                Path.Combine(root.FullName, "fallback.db"), "assistant", pathVariable: null);
            Assert.Equal("postgres", handles.StorageMode);

            Assert.True(handles.Registry.TryGet("status", out var status));
            var answer = await status!.ExecuteAsync(null, CancellationToken.None);
            var text = string.Concat(Array.ConvertAll(answer.Content, c => c.Text));

            Assert.False(answer.IsError);
            // The exact value, not a search for the secrets: a password such as "postgres" is in the answer anyway.
            using var json = JsonDocument.Parse(text);
            Assert.Equal($"{target.Host}:{target.Port}/{database}",
                json.RootElement.GetProperty("db").GetProperty("path").GetString());
        }
        finally
        {
            Execute(admin, $"DROP DATABASE \"{database}\" WITH (FORCE)");
            root.Delete(recursive: true);
        }
    }

    private static void Execute(NpgsqlDataSource dataSource, string sql)
    {
        using var cmd = dataSource.CreateCommand(sql);
        cmd.ExecuteNonQuery();
    }
}

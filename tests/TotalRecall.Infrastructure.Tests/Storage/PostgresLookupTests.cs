// Metadata lookups, the vector type on a new database, and what status says about the server (#270).
// Tests marked [PgFact] are skipped without TOTAL_RECALL_TEST_PG_CONN.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.EndToEnd;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Server;
using TotalRecall.Server.Handlers;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Storage;

[Trait("Category", "EndToEnd")]
public sealed class PostgresLookupTests : IDisposable
{
    [Theory]
    [InlineData("Host=db.example;Port=6543;Database=recall;Username=alice;Password=s3cret", "db.example:6543/recall")]
    [InlineData("Host=db.example;Username=alice;Password=s3cret", "db.example:5432/(default)")]
    public void Location_NamesServerAndDatabaseOnly(string connectionString, string expected)
    {
        Assert.Equal(expected, ServerComposition.PostgresLocation(connectionString));
    }

    [PgFact]
    public void ListByMetadata_ReturnsTheMatchingEntries()
    {
        var store = Store();
        foreach (var type in new[] { ContentType.Memory, ContentType.Knowledge })
        {
            store.Insert(Tier.Warm, type, new InsertEntryOpts("both", MetadataJson: """{"type":"collection","name":"docs"}"""));
            store.Insert(Tier.Warm, type, new InsertEntryOpts("one", MetadataJson: """{"type":"collection","name":"other"}"""));
            store.Insert(Tier.Warm, type, new InsertEntryOpts("neither", MetadataJson: """{"type":"chunk"}"""));

            var byType = store.ListByMetadata(Tier.Warm, type, new Dictionary<string, string> { ["type"] = "collection" });
            var byBoth = store.ListByMetadata(Tier.Warm, type,
                new Dictionary<string, string> { ["type"] = "collection", ["name"] = "docs" });

            Assert.Equal(new[] { "both", "one" }, byType.Select(e => e.Content).Order().ToArray());
            Assert.Equal(new[] { "both" }, byBoth.Select(e => e.Content).ToArray());
        }
    }

    [PgFact]
    public void DeleteMeta_WithAValue_RemovesOnlyThatValue()
    {
        var store = Store();
        store.SetMeta("k", "new");

        Assert.False(store.DeleteMeta("k", "old"));
        Assert.Equal("new", store.GetMeta("k"));
        Assert.True(store.DeleteMeta("k", "new"));
        Assert.Null(store.GetMeta("k"));
    }

    [PgFact]
    public async Task SessionStartAndStatus_SucceedWithStoredMemories()
    {
        var store = Store();
        var embedder = new FakeEmbedder();
        var vectors = new PgvectorSearch(DataSource(), "lookup-test");
        store.InsertWithEmbedding(Tier.Warm, ContentType.Memory,
            new InsertEntryOpts("use tabs", MetadataJson: """{"entry_type":"correction"}"""), embedder.Embed("use tabs"));

        // Project docs are the only import, from a folder of this test, so no file of the host is read.
        var project = Directory.CreateTempSubdirectory("tr-pg-lookup-");
        try
        {
            File.WriteAllText(Path.Combine(project.FullName, "README.md"), "# Title\n\nSome project notes.\n");
            var importLog = new PostgresImportLog(DataSource());
            var index = new HierarchicalIndex(
                store, embedder, vectors, new PlainImportWriter(store, vectors, importLog));
            var importer = new ProjectDocsImporter(
                new FileIngester(index, new IngestValidator(embedder, vectors, store)),
                index, importLog, project.FullName);
            using var loader = new BackgroundLoader(_ => new LoaderWork { Importers = [importer] });
            loader.Start();
            await loader.Completion;
            var lifecycle = new SessionLifecycle(loader, store,
                new PostgresCompactionLog(DataSource()), storageMode: "postgres", embedder: embedder, vec: vectors);

            var started = await lifecycle.EnsureInitializedAsync();
            var status = new StatusHandler(store, lifecycle,
                new StatusOptions("server:5432/recall", "fake", 384, "postgres"));
            var answer = await status.ExecuteAsync(null, CancellationToken.None);

            Assert.NotNull(started);
            Assert.NotEmpty(index.ListCollections());
            Assert.False(answer.IsError);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [PgFact]
    public void NewDatabase_TakesAVectorThroughTheDataSourceThatMigratedIt()
    {
        var connStr = Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!;
        var database = $"tr_fresh_{Guid.NewGuid():N}";
        using var admin = NpgsqlDataSource.Create(connStr);
        // template0 holds no extension, so the migration has to create vector itself.
        Sql(admin, $"CREATE DATABASE \"{database}\" TEMPLATE template0");
        try
        {
            var builder = new NpgsqlDataSourceBuilder(
                new NpgsqlConnectionStringBuilder(connStr) { Database = database }.ConnectionString);
            builder.UseVector();
            using var dataSource = builder.Build();

            PostgresMigrationRunner.RunMigrations(dataSource, 384);
            var id = new PostgresStore(dataSource, "lookup-test").InsertWithEmbedding(
                Tier.Warm, ContentType.Memory, new InsertEntryOpts("first memory"), new FakeEmbedder().Embed("first memory"));

            Assert.NotEmpty(id);
        }
        finally
        {
            Sql(admin, $"DROP DATABASE \"{database}\" WITH (FORCE)");
        }
    }

    private readonly string _schema = $"tr_lookup_{Guid.NewGuid():N}";
    private NpgsqlDataSource? _dataSource;

    /// <summary>A migrated store on this test's own schema.</summary>
    private PostgresStore Store()
    {
        PostgresMigrationRunner.RunMigrations(DataSource(), 384);
        return new PostgresStore(DataSource(), "lookup-test");
    }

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
}

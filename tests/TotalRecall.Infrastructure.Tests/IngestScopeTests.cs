using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>Knowledge ingest stores its scope on every row (#259).</summary>
public sealed class IngestScopeTests : IDisposable
{
    private const string Text = "zebra migration notes";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tr-ingest-scope-{Guid.NewGuid():N}");
    private readonly MsSqliteConnection _conn;
    private readonly FakeEmbedder _embedder = new();
    private readonly SqliteStore _store;
    private readonly HierarchicalIndex _index;
    private readonly FileIngester _ingester;

    public IngestScopeTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "note.md"), "# Title\n\n" + Text + "\n");
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn, "user:local");
        var vec = new VectorSearch(_conn);
        _index = new HierarchicalIndex(_store, _embedder, vec);
        _ingester = new FileIngester(_index, new IngestValidator(_embedder, vec, _store));
    }

    public void Dispose()
    {
        _store.Dispose();
        _conn.Dispose();
        try { Directory.Delete(_dir, recursive: true); }
        catch { /* best effort */ }
    }

    private List<string?> StoredScopes()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT scope FROM cold_knowledge";
        using var reader = cmd.ExecuteReader();
        var scopes = new List<string?>();
        while (reader.Read())
            scopes.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        return scopes;
    }

    private int SearchCount(string scope) =>
        new HybridSearch(new VectorSearch(_conn), new FtsSearch(_conn), _store, "user:local").Search(
            new[] { (Tier.Cold, ContentType.Knowledge) }, Text, _embedder.Embed(Text),
            new HybridSearchOpts(TopK: 5, Scopes: new[] { scope })).Count;

    [Fact]
    public void IngestDirectory_Scope_OnEveryRow()
    {
        var result = _ingester.IngestDirectory(_dir, scope: "project:x");

        Assert.Empty(result.Errors);
        var scopes = StoredScopes();
        Assert.True(scopes.Count >= 3);
        Assert.All(scopes, s => Assert.Equal("project:x", s));
    }

    [Fact]
    public void IngestFile_NewCollection_Scope_OnEveryRow()
    {
        _ingester.IngestFile(Path.Combine(_dir, "note.md"), scope: "project:x");

        var scopes = StoredScopes();
        Assert.True(scopes.Count >= 3);
        Assert.All(scopes, s => Assert.Equal("project:x", s));
    }

    [Fact]
    public void IngestScope_SearchFindsOnlyWithThatScope()
    {
        _ingester.IngestDirectory(_dir, scope: "project:x");

        Assert.True(SearchCount("project:x") > 0);
        Assert.Equal(0, SearchCount("user:local"));
    }

    [Fact]
    public void IngestWithoutScope_FoundByDefault()
    {
        _ingester.IngestDirectory(_dir);

        Assert.True(SearchCount("user:local") > 0);
        Assert.All(StoredScopes(), s => Assert.Equal("user:local", s));
    }

    [Theory]
    [InlineData("project:x", "project:x")]
    [InlineData("", "user:local")]
    public void IngestFile_IntoScopedCollection_InheritsScope(string collectionScope, string expected)
    {
        var collectionId = _index.CreateCollection(new CreateCollectionOpts("C", _dir));
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE cold_knowledge SET scope = $scope WHERE id = $id";
            cmd.Parameters.AddWithValue("$scope", collectionScope);
            cmd.Parameters.AddWithValue("$id", collectionId);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        var result = _ingester.IngestFile(Path.Combine(_dir, "note.md"), collectionId, scope: null);

        Assert.Equal(expected, _store.Get(Tier.Cold, ContentType.Knowledge, result.DocumentId)!.Scope);
        Assert.All(
            _index.GetDocumentChunks(result.DocumentId),
            c => Assert.Equal(expected, c.Scope));
    }
}

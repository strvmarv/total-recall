using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>A stored empty scope counts as the default scope when reading (#259).</summary>
public sealed class EmptyScopeReadTests
{
    private const string Text = "zebra migration notes";

    private sealed class Db : IDisposable
    {
        private readonly FakeEmbedder _embedder = new();

        public Db(string? defaultScope = "user:local")
        {
            Conn = SqliteConnection.Open(":memory:");
            MigrationRunner.RunMigrations(Conn);
            Store = new SqliteStore(Conn, defaultScope);
            Search = new HybridSearch(new VectorSearch(Conn), new FtsSearch(Conn), Store, defaultScope);
        }

        public MsSqliteConnection Conn { get; }
        public SqliteStore Store { get; }
        public HybridSearch Search { get; }

        /// <summary>The only write path that stores an empty scope.</summary>
        public string SeedEmptyScope(ContentType type)
        {
            using var tx = Store.BeginTransaction();
            var id = tx.Insert(Tier.Warm, type, new InsertEntryOpts(Content: Text, Scope: ""), _embedder.Embed(Text));
            tx.Commit();
            Assert.Equal("", Store.Get(Tier.Warm, type, id)!.Scope);
            return id;
        }

        public IEnumerable<string> ListIds(ContentType type, params string[] scopes) =>
            Store.List(Tier.Warm, type, new ListEntriesOpts { Scopes = scopes }).Select(e => e.Id);

        public IEnumerable<string> SearchIds(ContentType type, params string[] scopes) =>
            Search.Search(
                new[] { (Tier.Warm, type) }, Text, _embedder.Embed(Text),
                new HybridSearchOpts(TopK: 5, Scopes: scopes)).Select(r => r.Entry.Id);

        public void Dispose() => Conn.Dispose();
    }

    private static ContentType TypeOf(bool knowledge) => knowledge ? ContentType.Knowledge : ContentType.Memory;

    [Fact]
    public void List_DefaultScope_ReturnsEmptyScopeRows()
    {
        using var db = new Db();
        var id = db.SeedEmptyScope(ContentType.Memory);

        Assert.Equal(id, Assert.Single(db.ListIds(ContentType.Memory, "user:local")));
    }

    [Fact]
    public void List_OtherScopeOnly_ExcludesThem()
    {
        using var db = new Db();
        db.SeedEmptyScope(ContentType.Memory);

        Assert.Empty(db.ListIds(ContentType.Memory, "team:x"));
    }

    [Fact]
    public void List_OtherPlusDefault_IncludesThem()
    {
        using var db = new Db();
        var id = db.SeedEmptyScope(ContentType.Memory);

        Assert.Equal(id, Assert.Single(db.ListIds(ContentType.Memory, "team:x", "user:local")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Search_DefaultScope_ReturnsEmptyScopeRows(bool knowledge)
    {
        using var db = new Db();
        var id = db.SeedEmptyScope(TypeOf(knowledge));

        Assert.Equal(id, Assert.Single(db.SearchIds(TypeOf(knowledge), "user:local")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Search_OtherScopeOnly_ExcludesThem(bool knowledge)
    {
        using var db = new Db();
        db.SeedEmptyScope(TypeOf(knowledge));

        Assert.Empty(db.SearchIds(TypeOf(knowledge), "team:x"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Search_OtherPlusDefault_IncludesThem(bool knowledge)
    {
        using var db = new Db();
        var id = db.SeedEmptyScope(TypeOf(knowledge));

        Assert.Equal(id, Assert.Single(db.SearchIds(TypeOf(knowledge), "team:x", "user:local")));
    }

    [Fact]
    public void ConfiguredDefault_OwnsEmptyRows()
    {
        using var db = new Db("team:x");
        var id = db.SeedEmptyScope(ContentType.Memory);

        Assert.Equal(id, Assert.Single(db.ListIds(ContentType.Memory, "team:x")));
        Assert.Equal(id, Assert.Single(db.SearchIds(ContentType.Memory, "team:x")));
        Assert.Empty(db.ListIds(ContentType.Memory, "user:local"));
        Assert.Empty(db.SearchIds(ContentType.Memory, "user:local"));
    }

    [Fact]
    public void BlankConfiguredDefault_FindsEmptyRows()
    {
        using var db = new Db(ScopeDefault.Resolve(""));
        var id = db.SeedEmptyScope(ContentType.Memory);

        Assert.Equal(id, Assert.Single(db.ListIds(ContentType.Memory, "user:local")));
        Assert.Equal(id, Assert.Single(db.SearchIds(ContentType.Memory, "user:local")));
    }

    [Fact]
    public void ImportedMemory_FoundByDefaultScope()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"tr-scope-{Guid.NewGuid():N}");
        var memoryDir = Path.Combine(basePath, "projects", "-home-user-myproj", "memory");
        Directory.CreateDirectory(memoryDir);
        try
        {
            File.WriteAllText(
                Path.Combine(memoryDir, "note.md"),
                "---\nname: note\ndescription: note\ntype: user\n---\n" + Text);
            using var db = new Db();
            var importer = new ClaudeCodeImporter(
                db.Store, new FakeEmbedder(), new VectorSearch(db.Conn), new ImportLog(db.Conn), basePath);

            Assert.Equal(1, importer.ImportMemories().Imported);

            var found = db.Search.Search(
                TierNames.AllTablePairs.Select(p => (p.Tier, p.Type)).ToList(), Text, new FakeEmbedder().Embed(Text),
                new HybridSearchOpts(TopK: 5, Scopes: new[] { "user:local" }));
            Assert.Contains(Text, Assert.Single(found).Entry.Content);
        }
        finally
        {
            Directory.Delete(basePath, recursive: true);
        }
    }
}

using System;
using System.IO;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests;

public sealed class ScopeDefaultTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;

    public ScopeDefaultTests()
    {
        _conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
    }

    public void Dispose() => _conn.Dispose();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Resolve_NullOrBlank_IsUserLocal(string? configured)
    {
        Assert.Equal("user:local", ScopeDefault.Resolve(configured));
        Assert.Equal("team:x", ScopeDefault.Resolve("team:x"));
    }

    [Fact]
    public void Matching_IncludesEmptyOnlyWithDefault()
    {
        Assert.Contains("", ScopeDefault.Matching(["user:local"], "user:local"));
        Assert.DoesNotContain("", ScopeDefault.Matching(["project:x"], "user:local"));
        var both = ScopeDefault.Matching(["project:x", "user:local"], "user:local");
        Assert.Equal(["project:x", "user:local", ""], both);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Insert_BlankScope_StoresDefault(string? scope)
    {
        AssertStored(new SqliteStore(_conn), scope, "user:local");
        AssertStored(new SqliteStore(_conn, "team:x"), scope, "team:x");
        AssertStored(new SqliteStore(_conn, "team:x"), "project:x", "project:x");
    }

    [Fact]
    public void Update_BlankScope_StoresDefault_NullLeaves()
    {
        var store = new SqliteStore(_conn, "team:x");
        var id = store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("c", Scope: "project:x"));

        store.Update(Tier.Warm, ContentType.Memory, id, new UpdateEntryOpts { Content = "d" });
        Assert.Equal("project:x", ScopeOf(store, id));

        store.Update(Tier.Warm, ContentType.Memory, id, new UpdateEntryOpts { Scope = " " });
        Assert.Equal("team:x", ScopeOf(store, id));
    }

    [Fact]
    public void FromConfig_ReadsScopeDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tr-scope-{Guid.NewGuid():N}.toml");
        File.WriteAllText(path, "[scope]\ndefault = \"team:x\"\n");
        try
        {
            var loader = new ConfigLoader();
            Assert.Equal("team:x", ScopeDefault.FromConfig(loader.LoadEffectiveConfig(path)));
            Assert.Equal("user:local", ScopeDefault.FromConfig(loader.LoadDefaults()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TransactionInsert_EmptyScope_StaysEmpty()
    {
        var store = new SqliteStore(_conn, "team:x");
        string id;
        using (var tx = store.BeginTransaction())
        {
            id = tx.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("c"));
            tx.Commit();
        }

        Assert.Equal("", ScopeOf(store, id));
    }

    private static void AssertStored(SqliteStore store, string? scope, string expected)
    {
        var opts = new InsertEntryOpts("c", Scope: scope);
        var plain = store.Insert(Tier.Warm, ContentType.Memory, opts);
        var embedded = store.InsertWithEmbedding(Tier.Warm, ContentType.Memory, opts, new float[384]);

        Assert.Equal(expected, ScopeOf(store, plain));
        Assert.Equal(expected, ScopeOf(store, embedded));
    }

    private static string ScopeOf(SqliteStore store, string id) =>
        store.List(Tier.Warm, ContentType.Memory).Single(e => e.Id == id).Scope;
}

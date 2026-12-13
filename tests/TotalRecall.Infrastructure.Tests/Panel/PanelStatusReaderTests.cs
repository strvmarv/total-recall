using Microsoft.Data.Sqlite;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Panel;

public sealed class PanelStatusReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panel-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly string _plainDir;

    public PanelStatusReaderTests()
    {
        _db = Path.Combine(_root, "data", "total-recall.db");
        _plainDir = Path.Combine(_root, "plain");
        Directory.CreateDirectory(_plainDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private Func<Core.Config.TotalRecallConfig> Config(string toml = "")
    {
        var path = Path.Combine(_root, "config-" + Guid.NewGuid().ToString("N") + ".toml");
        File.WriteAllText(path, toml);
        return () => new ConfigLoader().LoadEffectiveConfig(path);
    }

    private PanelStatus Read(string toml = "", string? projectDir = null) =>
        PanelStatusReader.Read(Config(toml), () => _db, projectDir ?? _plainDir);

    /// <summary>A migrated database, filled by <paramref name="seed"/> and closed cleanly.</summary>
    private void Seed(Action<SqliteStore> seed)
    {
        using var conn = SyncDb.OpenMigrated(_db);
        seed(new SqliteStore(conn));
    }

    private static void Add(SqliteStore store, ContentType type, string content, bool sticky, string? project = null)
    {
        var id = store.Insert(Tier.Hot, type, new InsertEntryOpts(content, Project: project));
        if (sticky)
            store.SetSticky(type, id, true);
    }

    private void SeedOnePin() => Seed(s => Add(s, ContentType.Memory, "never delete prod", sticky: true));

    private static void Put(
        SqliteStore store, Tier tier, ContentType type, string content, string? metadata = null, string? project = null) =>
        store.Insert(tier, type, new InsertEntryOpts(content, Project: project, MetadataJson: metadata));

    /// <summary>One pin, one warm memory and one knowledge collection with one chunk, so every value has something to read.</summary>
    private void SeedOneOfEach() => Seed(s =>
    {
        Add(s, ContentType.Memory, "never delete prod", sticky: true);
        Put(s, Tier.Warm, ContentType.Memory, "a warm memory");
        Put(s, Tier.Cold, ContentType.Knowledge, "docs", """{"type":"collection","name":"docs"}""");
        Put(s, Tier.Cold, ContentType.Knowledge, "a chunk");
    });

    private string MakeRepo(string remoteUrl)
    {
        var repo = Path.Combine(_root, "repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "config"), $"[remote \"origin\"]\n\turl = {remoteUrl}\n");
        return repo;
    }

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    [Fact]
    public void Pins_AreCountedAndEstimatedAtFourCharactersPerToken()
    {
        Seed(s =>
        {
            Add(s, ContentType.Memory, "never delete prod", sticky: true);
            Add(s, ContentType.Knowledge, "the deploy runbook is in docs/", sticky: true);
            Add(s, ContentType.Memory, "not pinned", sticky: false);
        });
        string expectedBlock;
        using (var conn = SyncDb.OpenMigrated(_db))
        {
            var store = new SqliteStore(conn);
            var opts = new ListEntriesOpts { StickyOnly = true };
            expectedBlock = PinnedBlockRenderer.Render(
                store.List(Tier.Hot, ContentType.Memory, opts),
                store.List(Tier.Hot, ContentType.Knowledge, opts)).Block;
        }

        var status = Read();

        Assert.Equal("sqlite", status.Storage);
        Assert.Equal(new PanelPins(2, (expectedBlock.Length + 3) / 4), status.Pins);
    }

    [Fact]
    public void Pins_OfAnotherProject_AreNotCounted()
    {
        var repo = MakeRepo("https://github.com/acme/widgets.git");
        Seed(s =>
        {
            Add(s, ContentType.Memory, "global rule", sticky: true);
            Add(s, ContentType.Memory, "other rule", sticky: true, project: "acme/other");
        });

        Assert.Equal(1, Read(projectDir: repo).Pins!.Count);

        Seed(s => Add(s, ContentType.Knowledge, "widgets rule", sticky: true, project: "acme/widgets"));
        Assert.Equal(2, Read(projectDir: repo).Pins!.Count);
    }

    [Fact]
    public void ProjectScopingOff_CountsEveryPin()
    {
        Seed(s =>
        {
            Add(s, ContentType.Memory, "global rule", sticky: true);
            Add(s, ContentType.Memory, "other rule", sticky: true, project: "acme/other");
        });

        Assert.Equal(2, Read("[tiers.pinned]\nproject_scoping = false\n").Pins!.Count);
    }

    [Fact]
    public void NoPins_IsZeroNotNull()
    {
        Seed(s => Add(s, ContentType.Memory, "not pinned", sticky: false));

        Assert.Equal(new PanelPins(0, 0), Read().Pins);
    }

    [Fact]
    public void Memory_HotLeavesOutPinned_AndSpansProjects()
    {
        var repo = MakeRepo("https://github.com/acme/widgets.git");
        Seed(s =>
        {
            Add(s, ContentType.Memory, "widgets rule", sticky: true, project: "acme/widgets");
            Add(s, ContentType.Memory, "other rule", sticky: true, project: "acme/other");
            Add(s, ContentType.Memory, "ordinary", sticky: false, project: "acme/other");
            Put(s, Tier.Warm, ContentType.Memory, "warm global");
            Put(s, Tier.Warm, ContentType.Memory, "warm widgets", project: "acme/widgets");
            Put(s, Tier.Warm, ContentType.Memory, "warm other", project: "acme/other");
            Put(s, Tier.Cold, ContentType.Memory, "cold");
            Add(s, ContentType.Knowledge, "hot knowledge", sticky: false);
            Add(s, ContentType.Knowledge, "pinned knowledge", sticky: true);
        });

        Assert.Equal(new PanelMemory(1, 3, 1), Read(projectDir: repo).Memory);
        Assert.Equal(new PanelMemory(1, 3, 1), Read().Memory);
    }

    [Fact]
    public void Knowledge_CountsCollectionsAndOtherColdRows()
    {
        Seed(s =>
        {
            for (var i = 0; i < 2; i++)
                Put(s, Tier.Cold, ContentType.Knowledge, $"collection {i}", """{"type":"collection","name":"c"}""");
            for (var i = 0; i < 3; i++)
                Put(s, Tier.Cold, ContentType.Knowledge, $"chunk {i}");
            Put(s, Tier.Cold, ContentType.Knowledge, "a document", """{"type":"document"}""");
            Put(s, Tier.Cold, ContentType.Knowledge, "another chunk", """{"type":"chunk"}""");
            Put(s, Tier.Cold, ContentType.Memory, "a cold memory", """{"type":"collection"}""");
            Put(s, Tier.Warm, ContentType.Knowledge, "warm knowledge");
        });

        Assert.Equal(new PanelKnowledge(2, 5), Read().Knowledge);
    }

    [Fact]
    public void EmptyDatabase_IsZeroNotNull()
    {
        Seed(_ => { });

        Assert.Equal(
            new PanelStatus("sqlite", new PanelPins(0, 0), new PanelMemory(0, 0, 0), new PanelKnowledge(0, 0)),
            Read());
    }

    [Fact]
    public void NoDatabase_AllNull()
    {
        var status = Read();

        Assert.Equal(new PanelStatus("sqlite", null, null, null), status);
        Assert.False(Directory.Exists(Path.GetDirectoryName(_db)));
    }

    [Fact]
    public void PendingWal_PinsNull()
    {
        SeedOnePin();
        File.WriteAllText(_db + "-wal", "pending");

        var status = Read();

        Assert.Equal(new PanelStatus("sqlite", null, null, null), status);
        Assert.False(File.Exists(_db + "-shm"));
    }

    [Fact]
    public void DatabaseWithoutOurTables_AllNull_StorageKept()
    {
        SyncDb.CreatePlain(_db, "CREATE TABLE something_else (x INTEGER)");

        var status = Read();

        Assert.Equal(new PanelStatus("sqlite", null, null, null), status);
    }

    [Fact]
    public void OldSchema_EachValueFailsAlone()
    {
        SeedOneOfEach();
        using (var conn = SyncDb.OpenMigrated(_db))
        {
            foreach (var table in new[] { "hot_memories", "hot_knowledge" })
            {
                SyncDb.Exec(conn, $"DROP INDEX idx_{table}_sticky");
                SyncDb.Exec(conn, $"ALTER TABLE {table} DROP COLUMN sticky");
            }
        }

        var status = Read();

        // both the pins and the hot count need the column; knowledge does not
        Assert.Equal(new PanelStatus("sqlite", null, null, new PanelKnowledge(1, 1)), status);
    }

    [Theory]
    [InlineData("warm_memories", true, false, true)]
    [InlineData("cold_knowledge", true, true, false)]
    [InlineData("hot_knowledge", false, true, true)]
    public void AFailedRead_DropsOnlyItsOwnValue(string dropped, bool pins, bool memory, bool knowledge)
    {
        SeedOneOfEach();
        using (var conn = SyncDb.OpenMigrated(_db))
            SyncDb.Exec(conn, $"DROP TABLE {dropped}");

        var status = Read();

        Assert.Equal(pins ? 1 : null, status.Pins?.Count);
        Assert.Equal(memory ? new PanelMemory(0, 1, 0) : null, status.Memory);
        Assert.Equal(knowledge ? new PanelKnowledge(1, 1) : null, status.Knowledge);
    }

    [Fact]
    public void LiveWriter_IsReadAndDatabaseAndWalStayByteIdentical()
    {
        SeedOnePin();
        using var writer = SyncDb.OpenMigrated(_db);
        Add(new SqliteStore(writer), ContentType.Memory, "written while open", sticky: true);
        Assert.True(new FileInfo(_db + "-wal").Length > 0, "the second pin must still be in the write-ahead log");
        var db = Hash(_db);
        var wal = Hash(_db + "-wal");

        var status = Read();

        Assert.Equal(2, status.Pins!.Count);
        Assert.Equal(new PanelMemory(0, 0, 0), status.Memory);
        Assert.Equal(new PanelKnowledge(0, 0), status.Knowledge);
        Assert.Equal(db, Hash(_db));
        Assert.Equal(wal, Hash(_db + "-wal"));
    }

    [Theory]
    [InlineData("postgres", false, false)]
    [InlineData("cortex", true, false)]
    [InlineData("git", true, true)]
    public void Modes(string mode, bool local, bool knowledge)
    {
        SeedOneOfEach();

        var status = Read($"[storage]\nmode = \"{mode}\"\n");

        Assert.Equal(mode, status.Storage);
        Assert.Equal(local ? 1 : null, status.Pins?.Count);
        Assert.Equal(local ? new PanelMemory(0, 1, 0) : null, status.Memory);
        Assert.Equal(knowledge ? new PanelKnowledge(1, 1) : null, status.Knowledge);
    }

    [Fact]
    public void BadDatabasePath_AllNull_StorageKept()
    {
        var status = PanelStatusReader.Read(
            Config(), () => throw new SqliteDbPathException("TOTAL_RECALL_DB_PATH is bad"), _plainDir);

        Assert.Equal(new PanelStatus("sqlite", null, null, null), status);
    }

    [Fact]
    public void Reading_LeavesTheDatabaseByteIdentical()
    {
        SeedOneOfEach();
        var before = SyncDb.Snapshot(_plainDir);
        var directory = Path.GetDirectoryName(_db)!;
        var data = SyncDb.Snapshot(directory);
        // a read-write open creates -wal and -shm and removes them on close: only the directory's time shows that
        var past = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(directory, past);

        var status = Read();

        Assert.Equal(1, status.Pins!.Count);
        Assert.Equal(new PanelMemory(0, 1, 0), status.Memory);
        Assert.Equal(new PanelKnowledge(1, 1), status.Knowledge);

        Assert.Equal(past, Directory.GetLastWriteTimeUtc(directory));
        Assert.Equal(data, SyncDb.Snapshot(directory));
        Assert.Equal(before, SyncDb.Snapshot(_plainDir));
        Assert.False(File.Exists(_db + "-wal"));
        Assert.False(File.Exists(_db + "-shm"));
    }

    [Theory]
    [InlineData("[storage]\nmode = \"postgres\"\n")]
    [InlineData("[storage]\nconnection_string = \"Host=x\"\n")]
    public void Postgres_NamedOrImplied_DoesNotOpenTheDatabase(string toml)
    {
        SeedOnePin();
        var asked = false;

        var status = PanelStatusReader.Read(Config(toml), () => { asked = true; return _db; }, _plainDir);

        Assert.Equal(new PanelStatus("postgres", null, null, null), status);
        Assert.False(asked);
    }

    [Fact]
    public void UnreadableConfig_AllNull()
    {
        SeedOnePin();

        var status = PanelStatusReader.Read(() => throw new InvalidDataException("bad toml"), () => _db, _plainDir);

        Assert.Equal(new PanelStatus(null, null, null, null), status);
    }

    [Fact]
    public void ToJson_WritesNullsAndKeyOrder()
    {
        Assert.Equal(
            "{\"storage\":null,\"pins\":null,\"memory\":null,\"knowledge\":null}",
            PanelStatusReader.ToJson(new PanelStatus(null, null, null, null)));
        Assert.Equal(
            "{\"storage\":\"sqlite\",\"pins\":{\"count\":3,\"tokens\":157},"
            + "\"memory\":{\"hot\":1,\"warm\":2,\"cold\":3},\"knowledge\":{\"collections\":4,\"chunks\":5}}",
            PanelStatusReader.ToJson(new PanelStatus(
                "sqlite", new PanelPins(3, 157), new PanelMemory(1, 2, 3), new PanelKnowledge(4, 5))));
    }
}

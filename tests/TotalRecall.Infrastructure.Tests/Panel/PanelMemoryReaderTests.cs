using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Panel;

public sealed class PanelMemoryReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panelmem-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;

    public PanelMemoryReaderTests()
    {
        _db = Path.Combine(_root, "data", "total-recall.db");
        Directory.CreateDirectory(_root);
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

    private void Seed(Action<SqliteStore> seed)
    {
        using var conn = SyncDb.OpenMigrated(_db);
        seed(new SqliteStore(conn));
    }

    private static string Put(SqliteStore store, Tier tier, ContentType type, string content, string? project = null) =>
        store.Insert(tier, type, new InsertEntryOpts(content, Project: project));

    private static string Pin(SqliteStore store, ContentType type, string content, string? project = null)
    {
        var id = Put(store, Tier.Hot, type, content, project);
        store.SetSticky(type, id, true);
        return id;
    }

    private PanelPinList? Pins() => PanelMemoryReader.Pins(Config(), () => _db);
    private PanelEntry Show(string id) => PanelMemoryReader.Show(Config(), () => _db, id);

    [Fact]
    public void Pins_ListsEveryProjectsPins_MemoriesFirst()
    {
        string knowledge = "", widgets = "";
        Seed(s =>
        {
            knowledge = Pin(s, ContentType.Knowledge, "pinned knowledge");
            Pin(s, ContentType.Memory, "global rule");
            widgets = Pin(s, ContentType.Memory, "widgets rule", "acme/widgets");
            Put(s, Tier.Hot, ContentType.Memory, "not pinned");
        });

        var pins = Pins()!;

        Assert.Equal(3, pins.Total);
        Assert.Equal(["memory", "memory", "knowledge"], pins.Pins.Select(p => p.ContentType));
        Assert.Contains(new PanelPinRow(widgets, "memory", "widgets rule", "acme/widgets"), pins.Pins);
        Assert.Equal(new PanelPinRow(knowledge, "knowledge", "pinned knowledge", null), pins.Pins[2]);
    }

    [Fact]
    public void Pins_CutsAt1000UnitsWithoutHalfAPair()
    {
        Seed(s => Pin(s, ContentType.Memory, new string('a', 999) + "😀 tail"));

        Assert.Equal(new string('a', 999), Pins()!.Pins[0].Content);
    }

    [Fact]
    public void Pins_StopAt200_TotalSaysHowMany()
    {
        Seed(s =>
        {
            for (var i = 0; i < 201; i++)
                Pin(s, ContentType.Memory, $"rule {i}");
        });

        var pins = Pins()!;

        Assert.Equal(200, pins.Pins.Count);
        Assert.Equal(201, pins.Total);
    }

    [Fact]
    public void Show_FindsAnEntryInAnyTier()
    {
        string warm = "", cold = "";
        var text = new string('x', 5000) + "\nend";
        Seed(s =>
        {
            warm = Put(s, Tier.Warm, ContentType.Memory, text, "acme/widgets");
            cold = Put(s, Tier.Cold, ContentType.Knowledge, "a chunk");
        });

        Assert.Equal(new PanelEntry("shown", "memory", "acme/widgets", text), Show(warm));
        Assert.Equal(new PanelEntry("shown", "knowledge", null, "a chunk"), Show(cold));
    }

    [Fact]
    public void Show_UnknownId_IsGone()
    {
        Seed(_ => { });

        Assert.Equal(new PanelEntry("gone", null, null, null), Show("nothing"));
    }

    [Fact]
    public void NoDatabase_PinsAreEmpty_ShowIsGone_NothingCreated()
    {
        var pins = Pins()!;

        Assert.Empty(pins.Pins);
        Assert.Equal(0, pins.Total);
        Assert.Equal("gone", Show("x").State);
        Assert.False(Directory.Exists(Path.GetDirectoryName(_db)));
    }

    [Fact]
    public void Postgres_IsUnread()
    {
        var config = Config("[storage]\nmode = \"postgres\"\nconnection_string = \"Host=nowhere\"\n");
        static string Never() => throw new InvalidOperationException("the database path was asked for");

        Assert.Null(PanelMemoryReader.Pins(config, Never));
        Assert.Equal("unreadable", PanelMemoryReader.Show(config, Never, "x").State);
    }

    [Fact]
    public void UnreadableConfig_IsUnread()
    {
        static Core.Config.TotalRecallConfig Broken() => throw new InvalidOperationException("bad config");

        Assert.Null(PanelMemoryReader.Pins(Broken, () => _db));
        Assert.Equal("unreadable", PanelMemoryReader.Show(Broken, () => _db, "x").State);
    }

    [Fact]
    public void OldSchema_IsUnread_FileIsUnchanged()
    {
        Seed(s => Pin(s, ContentType.Memory, "rule"));
        using (var conn = SyncDb.OpenMigrated(_db))
        {
            SyncDb.Exec(conn, "DROP INDEX idx_hot_memories_sticky");
            SyncDb.Exec(conn, "ALTER TABLE hot_memories DROP COLUMN sticky");
        }
        var before = File.ReadAllBytes(_db);

        Assert.Null(Pins());
        Show("x");

        Assert.Equal(before, File.ReadAllBytes(_db));
        Assert.False(File.Exists(_db + "-wal"));
        Assert.False(File.Exists(_db + "-shm"));
    }

    [Fact]
    public void Json_HasTheShapesThePluginReads()
    {
        Assert.Equal(
            """{"pins":[{"id":"a","content_type":"memory","content":"x\ny","project":null}],"total":5}""",
            PanelMemoryReader.ToJson(new PanelPinList([new PanelPinRow("a", "memory", "x\ny", null)], 5)));
        Assert.Equal("""{"pins":null,"total":null}""", PanelMemoryReader.ToJson((PanelPinList?)null));
        Assert.Equal(
            """{"state":"shown","content_type":"memory","project":"p","text":"t"}""",
            PanelMemoryReader.ToJson(new PanelEntry("shown", "memory", "p", "t")));
        Assert.Equal("""{"state":"gone"}""", PanelMemoryReader.ToJson(new PanelEntry("gone", null, null, null)));
    }
}

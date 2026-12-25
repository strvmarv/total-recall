using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Panel;

public sealed class PanelStatsReaderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-stats-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly string _db;

    public PanelStatsReaderTests()
    {
        _data = Path.Combine(_root, "data");
        _db = Path.Combine(_data, "total-recall.db");
        Directory.CreateDirectory(_data);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private PanelStats Read(string toml = "", string? db = null, TimeZoneInfo? zone = null)
    {
        var path = Path.Combine(_root, "config-" + Guid.NewGuid().ToString("N") + ".toml");
        File.WriteAllText(path, toml);
        return PanelStatsReader.Read(
            () => new ConfigLoader().LoadEffectiveConfig(path), () => db ?? _db, () => _data,
            () => Now, zone ?? TimeZoneInfo.Utc);
    }

    private static void Memory(
        MsSqliteConnection conn, Tier tier, string created, int accessCount = 0)
    {
        var store = new SqliteStore(conn);
        var id = store.Insert(tier, ContentType.Memory, new InsertEntryOpts("memory " + Guid.NewGuid()));
        var table = tier.IsHot ? "hot_memories" : tier.IsWarm ? "warm_memories" : "cold_memories";
        SyncDb.Exec(conn, $"UPDATE {table} SET created_at = $at, access_count = $n WHERE id = $id",
            ("$at", Millis(created)), ("$n", accessCount), ("$id", id));
    }

    private static void Search(MsSqliteConnection conn, string at, string source) =>
        SyncDb.Exec(conn,
            "INSERT INTO retrieval_events (id, timestamp, session_id, query_text, query_source, config_snapshot_id) "
            + "VALUES ($id, $at, 's', 'q', $source, 'c')",
            ("$id", Guid.NewGuid().ToString()), ("$at", Millis(at)), ("$source", source));

    private static long Millis(string at) =>
        DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    private void File_(string relative, int length)
    {
        var path = Path.Combine(_data, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }

    private long FolderLength() =>
        Directory.EnumerateFiles(_data, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    [Fact]
    public void Sizes_are_file_lengths()
    {
        using var writer = SyncDb.OpenMigrated(_db);
        Memory(writer, Tier.Warm, "2026-12-24T01:00:00Z");
        File_("a", 100);
        File_("sub/b", 50);

        var stats = Read();

        Assert.True(new FileInfo(_db + "-wal").Length > 0);
        Assert.Equal(new FileInfo(_db).Length + new FileInfo(_db + "-wal").Length, stats.DatabaseBytes);
        Assert.Equal(FolderLength(), stats.FolderBytes);
    }

    [Fact]
    public void Links_are_not_followed()
    {
        if (OperatingSystem.IsWindows())
            return; // making a link needs a privilege there
        File_("a", 100);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "big"), new byte[1_000_000]);
        File.CreateSymbolicLink(Path.Combine(_data, "file-link"), Path.Combine(outside, "big"));
        Directory.CreateSymbolicLink(Path.Combine(_data, "dir-link"), outside);

        Assert.Equal(100, Read().FolderBytes);
    }

    [Fact]
    public void Database_outside_the_folder_is_sized_and_not_counted_in_it()
    {
        var elsewhere = Path.Combine(_root, "elsewhere", "total-recall.db");
        SyncDb.CreateMigrated(elsewhere);
        File_("a", 100);

        var stats = Read(db: elsewhere);

        Assert.Equal(new FileInfo(elsewhere).Length, stats.DatabaseBytes);
        Assert.Equal(100, stats.FolderBytes);
    }

    [Fact]
    public void Warm_counts_those_no_search_returned()
    {
        using (var conn = SyncDb.OpenMigrated(_db))
        {
            Memory(conn, Tier.Warm, "2026-12-24T01:00:00Z");
            Memory(conn, Tier.Warm, "2026-12-24T01:00:00Z");
            Memory(conn, Tier.Warm, "2026-12-24T01:00:00Z", accessCount: 2);
            Memory(conn, Tier.Cold, "2026-12-24T01:00:00Z");
        }

        Assert.Equal(new PanelWarm(3, 2), Read().Warm);
    }

    [Fact]
    public void Days_are_14_oldest_first()
    {
        using (var conn = SyncDb.OpenMigrated(_db))
        {
            Memory(conn, Tier.Hot, "2026-12-24T00:00:00Z");
            Memory(conn, Tier.Warm, "2026-12-24T01:00:00Z");
            Memory(conn, Tier.Cold, "2026-12-24T23:59:00Z");
            Memory(conn, Tier.Warm, "2026-12-04T01:00:00Z"); // older than the window
            Memory(conn, Tier.Warm, "2026-12-25T01:00:00Z"); // dated ahead
            Search(conn, "2026-12-23T08:00:00Z", "assistant");
            Search(conn, "2026-12-23T23:59:59Z", "assistant");
            Search(conn, "2026-12-23T09:00:00Z", "web-ui");
        }

        var days = Read().Days!;

        Assert.Equal(14, days.Count);
        Assert.Equal("2026-12-11", days[0].Date);
        Assert.Equal(new PanelDay("2026-12-24", 3, 0), days[13]);
        Assert.Equal(new PanelDay("2026-12-23", 0, 2), days[12]);
        Assert.All(days.Take(12), d => Assert.Equal((0, 0), (d.Stored, d.Searched)));
    }

    [Fact]
    public void Days_begin_at_local_midnight()
    {
        using (var conn = SyncDb.OpenMigrated(_db))
            Memory(conn, Tier.Warm, "2026-12-24T03:00:00Z");
        var zone = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(-5), "t", "t");

        var days = Read(zone: zone).Days!;

        Assert.Equal(new PanelDay("2026-12-23", 1, 0), days[12]);
        Assert.Equal(0, days[13].Stored);
    }

    [Fact]
    public void One_sidecar_keeps_the_sizes()
    {
        SyncDb.CreateMigrated(_db);
        File.WriteAllBytes(_db + "-wal", new byte[10]);

        var stats = Read();

        Assert.Equal(new FileInfo(_db).Length + 10, stats.DatabaseBytes);
        Assert.NotNull(stats.FolderBytes);
        Assert.Null(stats.Warm);
        Assert.Null(stats.Days);
    }

    [Fact]
    public void No_database()
    {
        var stats = Read();

        Assert.Equal(new PanelStats(null, 0, null, null), stats);
        Assert.False(File.Exists(_db));
    }

    [Fact]
    public void Postgres_reads_nothing()
    {
        SyncDb.CreateMigrated(_db);

        var stats = Read("[storage]\nmode = \"postgres\"\nconnection_string = \"Host=x\"\n");

        Assert.Equal(new PanelStats(null, null, null, null), stats);
    }

    [Fact]
    public void Writes_nothing()
    {
        SyncDb.CreateMigrated(_db);
        var before = SyncDb.Snapshot(_data);

        Read();

        SyncDb.AssertUnchanged(before, _data);
    }

    [Fact]
    public void Json_has_every_key()
    {
        Assert.Equal(
            "{\"databaseBytes\":null,\"folderBytes\":0,\"warm\":null,\"days\":null}",
            PanelStatsReader.ToJson(new PanelStats(null, 0, null, null)));
        Assert.Equal(
            "{\"databaseBytes\":5,\"folderBytes\":null,\"warm\":{\"total\":3,\"neverRecalled\":2},"
            + "\"days\":[{\"date\":\"2026-12-24\",\"stored\":1,\"searched\":4}]}",
            PanelStatsReader.ToJson(new PanelStats(5, null, new PanelWarm(3, 2), [new PanelDay("2026-12-24", 1, 4)])));
    }
}

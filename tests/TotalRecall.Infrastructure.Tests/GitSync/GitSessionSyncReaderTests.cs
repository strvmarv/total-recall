using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// #184: what the session coordinator reads and clears on the request connection: the block, the waiting pins and
/// conflicts, the arrivals (cleared only while unchanged) and the last-error line.
/// </summary>
public sealed class GitSessionSyncReaderTests : IDisposable
{
    private const string Held = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string NewPin = "3f9c2a7e-0000-4000-8000-0000000000b2";
    private const string PinEdit = "3f9c2a7e-0000-4000-8000-0000000000c3";
    private const string Conflicting = "3f9c2a7e-0000-4000-8000-0000000000d4";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private static readonly SyncStatusSource Source = new("git@github.com:o/r.git", null, null);

    private readonly ApplyRig _rig = new();
    private readonly StringWriter _errors = new();

    public void Dispose()
    {
        _rig.Dispose();
        MsSqliteConnection.ClearAllPools();
    }

    private SessionSyncReader Reader(MsSqliteConnection? conn = null, ReviewService? reviews = null) =>
        new(conn ?? _rig.Scan.Connection, Source, reviews ?? ReviewServices.For(_rig.Scan.DbPath, () => _rig.Now), _errors);

    private void StoreArrivals(int warm) =>
        GitSyncArrivals.Add(
            _rig.Scan.Connection,
            SyncArrivals.inserted(Tier.Warm, null, new SyncArrivals.Preview("a" + warm, "warm", "", "text " + warm), SyncArrivals.empty));

    private string? Stored() => _rig.Scan.Meta(SyncIdentity.MetaKeys.Arrivals);

    [Fact]
    public void Read_ListsPinsAndConflicts_NotHeldDeletions_WithTheCountsAndArrivals()
    {
        _rig.RemoteHold(Held);
        _rig.Scan.AddMemory(Tier.Warm, NewPin, "Pin me.");
        GitSyncReviews.UpsertPinItem(_rig.Scan.Connection, new PinItem(NewPin, "new-pin", "open", Sha, null, 1));
        _rig.Scan.AddMemory(Tier.Warm, PinEdit, "Pinned here.");
        GitSyncReviews.UpsertPinItem(_rig.Scan.Connection, new PinItem(PinEdit, "pin-edit", "unseen", Sha, null, 2));
        _rig.Scan.AddMemory(Tier.Warm, Conflicting, "Applied.");
        GitSyncReviews.UpsertConflictItem(
            _rig.Scan.Connection, new ConflictItem(Conflicting, "open", Sha, "", 3, ""), keepArrivedAt: false);
        StoreArrivals(1);

        var report = Reader().Read();

        Assert.Equal(["new-pin", "pin-edit", "conflict"], report.Waiting.Select(i => i.Kind));
        Assert.Equal(1, report.Block.HeldDeletions);
        Assert.Equal(Stored(), report.ArrivalsRaw);
        Assert.Equal(1, report.Arrivals.Warm);
        Assert.Equal("", _errors.ToString());
    }

    [Fact]
    public void ReadBlock_GivesTheCounts_WithoutTheReviewListOrArrivals()
    {
        _rig.RemoteHold(Held);
        // a review service that cannot load would write a line if the list were built
        var reviews = ReviewServices.For(_rig.Scan.DbPath, () => _rig.Now, loadError: "no settings");

        var block = Reader(reviews: reviews).ReadBlock();

        Assert.Equal(1, block.HeldDeletions);
        Assert.Equal("", _errors.ToString());
    }

    [Fact]
    public void Read_WithNothingStored_HasNothingToClear()
    {
        var report = Reader().Read();

        Assert.Empty(report.Waiting);
        Assert.Null(report.ArrivalsRaw);
        Assert.True(SyncArrivals.isEmpty(report.Arrivals));
    }

    [Fact]
    public void Read_WhenTheListFails_GivesNoWaiting_AndNothingToClear()
    {
        StoreArrivals(1);
        var reviews = ReviewServices.For(_rig.Scan.DbPath, () => _rig.Now, loadError: "no settings");

        var report = Reader(reviews: reviews).Read();

        Assert.Empty(report.Waiting);
        Assert.Null(report.ArrivalsRaw);
        Assert.Equal(1, report.Arrivals.Warm); // still reported, so reported again next time
        Assert.Contains("no settings", _errors.ToString());
    }

    [Fact]
    public void Read_OfALockedDatabase_GivesEmptyWaiting_NoRaw_AndDoesNotThrow()
    {
        var path = Path.Combine(_rig.Scan.Dir, "locked.db");
        using (var made = SyncDb.OpenMigrated(path))
            GitSyncArrivals.Add(made, SyncArrivals.removed(SyncArrivals.empty));
        MsSqliteConnection.ClearAllPools();

        // opened before the lock and not yet read from, so it holds nothing
        using var request = new MsSqliteConnection($"Data Source={path};Pooling=False;Default Timeout=1");
        request.Open();
        using var locker = new MsSqliteConnection($"Data Source={path};Pooling=False");
        locker.Open();
        ScanRig.Exec(locker, "PRAGMA locking_mode=EXCLUSIVE; BEGIN IMMEDIATE; UPDATE _meta SET value = value; COMMIT;");

        var reviews = ReviewServices.For(path, () => _rig.Now);
        var report = Reader(request, reviews).Read();

        Assert.Empty(report.Waiting);
        Assert.Null(report.ArrivalsRaw);
        Assert.True(SyncArrivals.isEmpty(report.Arrivals));
        Assert.NotEqual("", _errors.ToString());
    }

    [Fact]
    public void ClearArrivals_RemovesAnUnchangedValue_AndKeepsOneThatGrew()
    {
        var reader = Reader();
        StoreArrivals(1);
        var read = reader.Read().ArrivalsRaw!;
        StoreArrivals(2);
        var grown = Stored();

        reader.ClearArrivals(read);
        Assert.Equal(grown, Stored());

        reader.ClearArrivals(grown!);
        Assert.Null(Stored());
        Assert.Equal("", _errors.ToString());
    }

    [Fact]
    public void ClearArrivals_ThatFails_IsLogged_AndDoesNotThrow()
    {
        var closed = new MsSqliteConnection("Data Source=:memory:");

        Reader(closed).ClearArrivals("anything");

        Assert.Contains("arrivals", _errors.ToString());
    }

    [Fact]
    public void LastErrorLine_IsTheStoredLine()
    {
        var reader = Reader();
        Assert.Null(reader.LastErrorLine());
        _rig.Scan.SetMeta(SyncIdentity.MetaKeys.LastError, "2026-12-26T11:55:00.000Z fetch Network: no route\tto host");

        Assert.Equal("2026-12-26T11:55:00.000Z fetch Network: no route\tto host", reader.LastErrorLine());
    }

    [Fact]
    public void TheFactory_BuildsACoordinator_OverTheReader()
    {
        var env = SyncEnvironmentFactory.CreateReview(
            null, "no settings", _rig.Scan.DbPath, Path.Combine(_rig.Scan.Dir, "config.toml"), "9.9.9", _ => { }, null, null, out var envProbe);
        using var _ = envProbe;
        using var runner = new GitSyncRunner(env, new GitSyncRunnerOptions(
            GitSyncRunnerLifetime.LongLived, TimeSpan.FromSeconds(1), "[total-recall] git sync"));
        StoreArrivals(1);

        var session = GitSessionSyncFactory.Create(
            runner, Core.Config.GitSyncSettings.defaults, _rig.Scan.Connection, Source,
            ReviewServices.For(_rig.Scan.DbPath, () => _rig.Now));
        var report = session.ReadReport();
        session.ClearArrivals(report.ArrivalsRaw);

        Assert.Equal(1, report.Arrivals.Warm);
        Assert.Null(Stored());
        Assert.IsAssignableFrom<IDisposable>(session).Dispose();
    }
}

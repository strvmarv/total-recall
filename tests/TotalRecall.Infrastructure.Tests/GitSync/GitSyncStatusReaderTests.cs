using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

public sealed class GitSyncStatusReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-status-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        MsSqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string DbPath => Path.Combine(_root, "db", "total-recall.db");

    private static readonly SyncStatusSource NoClone = new("https://host/o/r", "main", null);

    private MsSqliteConnection Open() => SyncDb.OpenMigrated(DbPath);

    private static void Entry(MsSqliteConnection c, string id, string state, string? reason) =>
        SyncDb.Exec(c, "INSERT INTO git_sync_entry (entry_id, state, blocked_reason) VALUES ($id, $s, $r)",
            ("$id", id), ("$s", state), ("$r", (object?)reason ?? DBNull.Value));

    private static void Issue(MsSqliteConnection c, string id, string kind, int attempts = 0) =>
        SyncDb.Exec(c, "INSERT INTO git_sync_issue (entry_id, kind, attempts) VALUES ($id, $k, $a)",
            ("$id", id), ("$k", kind), ("$a", attempts));

    private static void Review(MsSqliteConnection c, string id, string kind, string state) =>
        SyncDb.Exec(c, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ($id, $k, $s, 1)",
            ("$id", id), ("$k", kind), ("$s", state));

    private static void Meta(MsSqliteConnection c, string key, string value) =>
        SyncDb.Exec(c, "INSERT OR REPLACE INTO _meta (key, value) VALUES ($k, $v)", ("$k", key), ("$v", value));

    private static void SeedFull(MsSqliteConnection c)
    {
        Entry(c, "b1", "active", "token");
        Entry(c, "b2", "active", "private key");
        Issue(c, "i1", "rejected-record");
        Issue(c, "i2", "ineligible-id");
        Issue(c, "i3", "apply-failed", 1);
        Issue(c, "i4", "apply-failed", 3);
        Review(c, "r1", "new-pin", "open");
        Review(c, "r2", "pin-edit", "unseen");
        Review(c, "r3", "conflict", "open");
        Review(c, "r4", "conflict", "unseen");
        Review(c, "r5", "held-delete", "open");
        Review(c, "r6", "held-delete", "open");
        Review(c, "r7", "held-delete", "open");
        Review(c, "r8", "held-delete", "approved");
    }

    private static void AssertFullCounts(SyncReport.Block b)
    {
        Assert.Null(b.Unreadable);
        Assert.Equal(2, b.Blocked);
        Assert.Equal(1, b.Rejected);
        Assert.Equal(1, b.Ineligible);
        Assert.Equal(2, b.ApplyFailed);
        Assert.Equal(3, b.ApplyFailedMaxAttempts);
        Assert.Equal(2, b.PinsAwaitingReview);
        Assert.Equal(2, b.Conflicts);
        Assert.Equal(3, b.HeldDeletions);
        Assert.Equal(1, b.HeldDeletionsAccepted);
    }

    private static void AssertAllZero(SyncReport.Block b)
    {
        Assert.Equal(0, b.Blocked);
        Assert.Equal(0, b.Rejected);
        Assert.Equal(0, b.Ineligible);
        Assert.Equal(0, b.ApplyFailed);
        Assert.Equal(0, b.ApplyFailedMaxAttempts);
        Assert.Equal(0, b.PinsAwaitingReview);
        Assert.Equal(0, b.Conflicts);
        Assert.Equal(0, b.HeldDeletions);
        Assert.Equal(0, b.HeldDeletionsAccepted);
        Assert.Equal(0, b.SidelinedClones);
    }

    [Fact]
    public void EachCount_IsReadFromSeededRows()
    {
        using var c = Open();
        SeedFull(c);
        var b = GitSyncStatusReader.Read(c, NoClone);
        AssertFullCounts(b);
        Assert.Equal("main", b.Branch.Value);
    }

    [Fact]
    public void StatesThatDoNotCount_AreLeftOut()
    {
        using var c = Open();
        Review(c, "a", "conflict", "resolved");
        Review(c, "b", "new-pin", "declined");
        Review(c, "c", "new-pin", "approved");
        Review(c, "d", "pin-edit", "approved");
        Entry(c, "e", "forgotten", "token");
        Entry(c, "f", "active", null);
        var b = GitSyncStatusReader.Read(c, NoClone);
        Assert.Null(b.Unreadable);
        AssertAllZero(b);
    }

    [Fact]
    public void TheLastOk_IsParsed_AndAnUnparsableOneIsNone()
    {
        using var c = Open();
        var at = new DateTimeOffset(2026, 11, 28, 9, 45, 1, 123, TimeSpan.Zero);
        Meta(c, "git_sync_last_ok", SyncCycle.okValue(at));
        Assert.Equal(at, GitSyncStatusReader.Read(c, NoClone).LastSuccess.Value);
        Meta(c, "git_sync_last_ok", "yesterday");
        Assert.Null(GitSyncStatusReader.Read(c, NoClone).LastSuccess);
    }

    [Fact]
    public void TheLastError_IsSanitisedToOneLine_AndCapped()
    {
        using var c = Open();
        Meta(c, "git_sync_last_error", "a\u0007b\nc\td\u2028e\u202Ef\u2066g " + new string('x', 700));
        var line = GitSyncStatusReader.Read(c, NoClone).LastError.Value;
        Assert.Equal(500, line.Length);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\t', line);
        Assert.DoesNotContain('\u0007', line);
        Assert.DoesNotContain('\u2028', line);
        Assert.DoesNotContain('\u202E', line);
        Assert.DoesNotContain('\u2066', line);
        Assert.StartsWith("ab c de", line);

        Meta(c, "git_sync_last_error", new string('a', 499) + "\uD83D\uDE00" + new string('z', 50));
        var cut = GitSyncStatusReader.Read(c, NoClone).LastError.Value;
        Assert.Equal(499, cut.Length);
        Assert.Equal(new string('a', 499), cut);
    }

    [Fact]
    public void TheNewerFormatStop_SetsFormatTooNew()
    {
        using var c = Open();
        var t = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
        Meta(c, "git_sync_last_error", SyncCycle.errorLine(t, "fetch", "Refused", SyncCycle.newerFormatReason(4)));
        Assert.True(GitSyncStatusReader.Read(c, NoClone).FormatTooNew);
        Meta(c, "git_sync_last_error", SyncCycle.errorLine(t, "fetch", "Failed", "network down"));
        var b = GitSyncStatusReader.Read(c, NoClone);
        Assert.False(b.FormatTooNew);
        Assert.NotNull(b.LastError);
    }

    [Fact]
    public void TheClockWarning_GivesItsKinds()
    {
        using var c = Open();
        Assert.Empty(GitSyncStatusReader.Read(c, NoClone).ClockWarnings);
        Meta(c, "git_sync_clock_warning", "clock: clock-reset,far-future");
        Assert.Equal(new[] { "clock-reset", "far-future" }, GitSyncStatusReader.Read(c, NoClone).ClockWarnings);
        Meta(c, "git_sync_clock_warning", "odd text");
        Assert.Equal(new[] { "unknown" }, GitSyncStatusReader.Read(c, NoClone).ClockWarnings);
    }

    [Fact]
    public void TheSidelinedClones_AreCountedByLabel_AndTheNewestIsNumeric()
    {
        using var c = Open();
        var parent = Path.Combine(_root, "sync", "x", "y");
        var clone = Path.Combine(parent, "repo");
        Directory.CreateDirectory(clone);
        Directory.CreateDirectory(Path.Combine(parent, "repo.broken-20261128094501-9"));
        Directory.CreateDirectory(Path.Combine(parent, "repo.broken-20261128094501-10"));
        Directory.CreateDirectory(Path.Combine(parent, "repo.partial-20261128100000"));
        Directory.CreateDirectory(Path.Combine(parent, "repo.left-20261128100000"));
        File.WriteAllText(Path.Combine(parent, "repo.broken-20261128110000"), "a file");

        var b = GitSyncStatusReader.Read(c, new SyncStatusSource("https://host/o/r", "main", clone));
        Assert.Equal(2, b.SidelinedClones);
        Assert.Equal(Path.Combine(parent, "repo.broken-20261128094501-10"), b.NewestSidelinedClone.Value);

        var none = GitSyncStatusReader.Read(c, NoClone);
        Assert.Equal(0, none.SidelinedClones);
        Assert.Null(none.NewestSidelinedClone);
    }

    [Fact]
    public void ACloneDirectoryWithAMissingOrInvalidParent_GivesNoDamagedClones_AndTheCountsStayReadable()
    {
        using var c = Open();
        SeedFull(c);
        var missing = Path.Combine(_root, "no-such-dir", "x", "repo");
        var invalid = Path.Combine(_root, "bad\0dir", "repo");
        foreach (var clone in new[] { missing, invalid })
        {
            var b = GitSyncStatusReader.Read(c, new SyncStatusSource("https://host/o/r", "main", clone));
            Assert.Null(b.Unreadable);
            AssertFullCounts(b);
            Assert.Equal(0, b.SidelinedClones);
            Assert.Null(b.NewestSidelinedClone);
        }
    }

    [Fact]
    public void ADatabaseWithoutTheSyncTables_IsUnreadable_AndDoesNotThrow()
    {
        var path = Path.Combine(_root, "plain", "total-recall.db");
        SyncDb.CreatePlain(path, "CREATE TABLE _meta (key TEXT PRIMARY KEY, value TEXT)");
        var open = ReadOnlyDatabase.Open(path);
        using var c = open.Connection!;
        var b = GitSyncStatusReader.Read(c, NoClone);
        Assert.Equal(SyncSetupService.NoSyncStateText, b.Unreadable.Value);
        AssertAllZero(b);
        Assert.Equal("https://host/o/r", b.Remote.Value);
        Assert.Equal("main", b.Branch.Value);
    }

    [Fact]
    public void AReadError_IsUnreadable()
    {
        var c = Open();
        c.Dispose();
        var b = GitSyncStatusReader.Read(c, NoClone);
        Assert.NotNull(b.Unreadable);
        Assert.False(string.IsNullOrEmpty(b.Unreadable.Value));
        AssertAllZero(b);
    }

    [Fact]
    public void OnAReadOnlyConnection_ReadsTheSame_AndWritesNothing()
    {
        using (var seed = Open())
            SeedFull(seed);
        MsSqliteConnection.ClearAllPools();
        var dir = Path.GetDirectoryName(DbPath)!;
        var before = SyncDb.Snapshot(dir);

        var open = ReadOnlyDatabase.Open(DbPath);
        Assert.Null(open.Unknown);
        using (var c = open.Connection!)
            AssertFullCounts(GitSyncStatusReader.Read(c, NoClone));
        MsSqliteConnection.ClearAllPools();

        Assert.Equal(before, SyncDb.Snapshot(dir));
    }

    [Fact]
    public void ARemoteWithCredentials_IsShownMasked()
    {
        using var c = Open();
        var b = GitSyncStatusReader.Read(c, new SyncStatusSource("https://user:tokenSECRET@host/o/r", "main", null));
        Assert.Equal(FSharpOption<string>.Some("https://***@host/o/r"), b.Remote);
    }
}

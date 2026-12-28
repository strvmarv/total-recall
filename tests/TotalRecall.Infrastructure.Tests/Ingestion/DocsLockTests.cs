using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

/// <summary>
/// One holder at a time. Every lock opens its own connection to a database
/// file, so two locks here meet as those of two processes do. A holder whose
/// clock the test does not move is a process that hangs or sleeps.
/// </summary>
public sealed class DocsLockTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tr-docs-lock-{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;

    public DocsLockTests()
    {
        Directory.CreateDirectory(_root);
        _db = Path.Combine(_root, "total-recall.db");
        _conn = SqliteConnection.Open(_db, pooling: false);
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
    }

    public void Dispose()
    {
        _conn.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private DocsLock? Take(
        TimeProvider? clock = null, string machine = "here", int pid = 1, bool alive = true) =>
        DocsLock.TryAcquire(_db, new DocsLockOptions(
            machine, pid, (_, _) => alive, clock ?? new ManualTimeProvider(Start)));

    private string? Row
    {
        get => _store.GetMeta(DocsLock.MetaKey);
        set => _store.SetMeta(DocsLock.MetaKey, value!);
    }

    private bool IsHeld(DocsLock held)
    {
        using var tx = _store.BeginImmediateTransaction();
        return held.IsHeldIn(tx);
    }

    private void Execute(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void SecondHolder_IsRefused_AlsoInTheSameProcess()
    {
        // The real machine, process and liveness check.
        using var first = DocsLock.TryAcquire(_db);
        Assert.NotNull(first);
        var row = Row;

        Assert.Null(DocsLock.TryAcquire(_db));
        Assert.Equal(row, Row);
        Assert.True(IsHeld(first));
    }

    [Fact]
    public async Task TwoAtOnce_OneWins()
    {
        for (var round = 0; round < 20; round++)
        {
            using var barrier = new Barrier(2);
            var tries = Enumerable.Range(1, 2).Select(pid => Task.Factory.StartNew(
                () =>
                {
                    barrier.SignalAndWait();
                    return Take(pid: pid);
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

            var locks = await Task.WhenAll(tries);

            var winner = Assert.Single(locks, l => l is not null);
            Assert.True(IsHeld(winner!));
            winner!.Dispose();
        }
    }

    [Fact]
    public void ADeadHolderOnThisMachine_IsReplaced()
    {
        using var dead = Take(pid: 1);

        using var next = Take(pid: 2, alive: false);

        Assert.NotNull(next);
        Assert.True(IsHeld(next));
        Assert.False(IsHeld(dead!));
    }

    [Fact]
    public void ADeadPidOnAnotherMachine_IsNotReplaced()
    {
        using var other = Take(machine: "there");

        Assert.Null(Take(machine: "here", alive: false));
        Assert.True(IsHeld(other!));
    }

    [Fact]
    public void RenewedForAnHour_IsKept_ThenStaleAfterTenMinutes()
    {
        var holderClock = new ManualTimeProvider(Start);
        var otherClock = new ManualTimeProvider(Start);
        using var held = Take(holderClock);
        for (var minute = 0; minute < 60; minute++)
        {
            holderClock.Advance(TimeSpan.FromMinutes(1));
            otherClock.Advance(TimeSpan.FromMinutes(1));
            Assert.Null(Take(otherClock, pid: 2));
        }

        // From here the holder's clock stands still, and with it the renewals.
        otherClock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(Take(otherClock, pid: 2));
        otherClock.Advance(TimeSpan.FromMilliseconds(1));
        using var next = Take(otherClock, pid: 2);
        Assert.NotNull(next);
    }

    [Fact]
    public void AfterATakeover_IsHeldInIsFalse_RenewIsFalse_AndDisposeLeavesTheNewRow()
    {
        var sleeperClock = new ManualTimeProvider(Start);
        var sleeper = Take(sleeperClock)!;
        using var next = Take(new ManualTimeProvider(Start.AddMinutes(11)), pid: 2)!;
        var row = Row;

        Assert.False(IsHeld(sleeper));
        Assert.True(IsHeld(next));
        Assert.False(sleeper.Renew());
        sleeperClock.Advance(TimeSpan.FromMinutes(12)); // it wakes, and its timer runs
        Assert.Equal(row, Row);

        sleeper.Dispose();
        Assert.Equal(row, Row);
        Assert.True(next.Renew());
    }

    [Fact]
    public void ALostLock_DoesNotComeBack_WhenTheNewHolderIsDone()
    {
        var sleeperClock = new ManualTimeProvider(Start);
        using var sleeper = Take(sleeperClock)!;
        Take(new ManualTimeProvider(Start.AddMinutes(11)), pid: 2)!.Dispose();

        Assert.False(sleeper.Renew());
        sleeperClock.Advance(TimeSpan.FromMinutes(12));

        Assert.Null(Row);
        Assert.False(IsHeld(sleeper));
    }

    [Fact]
    public void AStaleRowNobodyTook_IsStillOurs_AndIsRenewed()
    {
        var clock = new ManualTimeProvider(Start);
        using var held = Take(clock)!;
        Execute("UPDATE _meta SET value = replace(value, '" + Start.ToUnixTimeMilliseconds() + "', '1') WHERE key = 'docs_import_lock'");
        Assert.True(IsHeld(held));

        clock.Advance(DocsLock.RenewEvery);

        Assert.Null(Take(clock, pid: 2));
    }

    [Fact]
    public void AFailedRenewal_IsNotALoss_AndIsTriedAgainAtTheNextTick()
    {
        var clock = new ManualTimeProvider(Start);
        using var held = Take(clock)!;
        var row = Row;

        Execute("ALTER TABLE _meta RENAME TO _meta_away");
        Assert.True(held.Renew());
        clock.Advance(DocsLock.RenewEvery);
        Execute("ALTER TABLE _meta_away RENAME TO _meta");
        Assert.Equal(row, Row);

        clock.Advance(DocsLock.RenewEvery);
        Assert.NotEqual(row, Row);
        Assert.True(IsHeld(held));
    }

    [Fact]
    public void AFailedRelease_DoesNotThrow_AndTheRowIsLeftToExpire()
    {
        var clock = new ManualTimeProvider(Start);
        var held = Take(clock)!;
        var row = Row;

        Execute("ALTER TABLE _meta RENAME TO _meta_away");
        held.Dispose();
        Execute("ALTER TABLE _meta_away RENAME TO _meta");
        clock.Advance(DocsLock.RenewEvery);

        Assert.Equal(row, Row);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a lock")]
    [InlineData("here:one:token:1")]
    public void AnUnreadableRow_IsReplaced(string value)
    {
        Row = value;

        using var held = Take();

        Assert.NotNull(held);
        Assert.True(IsHeld(held));
    }

    [Fact]
    public void ARowFromTheFuture_IsReplaced()
    {
        using var ahead = Take(new ManualTimeProvider(Start.AddSeconds(61)));

        using var held = Take(pid: 2);

        Assert.NotNull(held);
        Assert.True(IsHeld(held));
    }

    [Fact]
    public void Dispose_RemovesTheRow()
    {
        var clock = new ManualTimeProvider(Start);
        var held = Take(clock)!;
        Assert.NotNull(Row);

        held.Dispose();
        Assert.Null(Row);
        held.Dispose();

        // No renewal brings it back, neither the timer's nor one that waited for Dispose.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(held.Renew());
        Assert.Null(Row);
        using var next = Take(pid: 2);
        Assert.NotNull(next);
    }
}

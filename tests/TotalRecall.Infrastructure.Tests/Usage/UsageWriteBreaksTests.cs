using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Usage;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Usage;

/// <summary>
/// A usage pass over a long history leaves other connections their turn at the write lock. In every pause a second
/// connection writes, which fails when a transaction is open.
/// </summary>
public sealed class UsageWriteBreaksTests : IDisposable
{
    private const long DayMs = 86_400_000;

    private readonly string _dir = Directory.CreateTempSubdirectory("tr-write-breaks-").FullName;
    private readonly MsSqliteConnection _conn;
    private readonly MsSqliteConnection _other;
    private readonly SteppingClock _clock = new();
    private readonly WriteBreaks _breaks;
    private readonly List<TimeSpan> _pauses = new();
    private Action _duringPause = () => { };

    public UsageWriteBreaksTests()
    {
        var path = Path.Combine(_dir, "t.db");
        _conn = SqliteConnection.Open(path, pooling: false);
        MigrationRunner.RunMigrations(_conn);
        _other = SqliteConnection.Open(path, pooling: false, busyTimeoutMs: 1);
        Run(_other, "CREATE TABLE other_writes (x)");
        _breaks = new WriteBreaks(_clock, (length, _) =>
        {
            _pauses.Add(length);
            Run(_other, "INSERT INTO other_writes VALUES (1)");
            _duringPause();
        });
    }

    public void Dispose()
    {
        _conn.Dispose();
        _other.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>Every look at it takes 40 ms, so a transaction and the gap after it take 40 ms each.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => (Now += TimeSpan.FromMilliseconds(40)).Ticks;
    }

    private sealed class EventImporter(IEnumerable<UsageEvent> events) : IUsageImporter
    {
        public string HostName => "copilot-cli";
        public bool Detect() => true;

        public async IAsyncEnumerable<UsageEvent> ScanAsync(
            long sinceMs, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var e in events) yield return e;
            await Task.CompletedTask;
        }
    }

    private sealed class MessageImporter(IReadOnlyList<UsageMessage> messages) : IMessageUsageImporter
    {
        public string HostName => "claude-code";
        public bool Detect() => true;

        public Task<UsageScan> ScanMessagesAsync(long sinceMs, CancellationToken ct) =>
            Task.FromResult(new UsageScan(messages, 1000, []));

        public IAsyncEnumerable<UsageEvent> ScanAsync(long sinceMs, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static UsageEvent Event(string id, long ts = 1000, string host = "claude-code") =>
        new(Host: host, HostEventId: id, SessionId: "s", TimestampMs: ts,
            TurnIndex: 0, Model: "m", ProjectPath: "/p", ProjectRepo: null,
            ProjectBranch: null, ProjectCommit: null, InteractionId: null,
            InputTokens: 10, CacheCreation5m: null, CacheCreation1h: null,
            CacheRead: null, OutputTokens: 5, ServiceTier: null,
            ServerToolUseJson: null, HostRequestId: null);

    private static List<UsageMessage> Messages(int count) =>
        Enumerable.Range(0, count).Select(i => new UsageMessage(Event($"m{i}"), [])).ToList();

    private static void Run(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Count(string from)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + from;
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public void ApplyMessages_LongHistory_LetsAnotherConnectionWriteBetweenBatches()
    {
        var result = new UsageEventLog(_conn, _breaks).ApplyMessages(Messages(2000));

        Assert.InRange(_pauses.Count, 3, 9); // ten batches
        // A connection that waits for long tries only every 100 ms.
        Assert.All(_pauses, p => Assert.True(p > TimeSpan.FromMilliseconds(100)));
        Assert.Equal(_pauses.Count, Count("other_writes"));
        Assert.Equal(new UsageApplyResult(Kept: 0, Removed: 0, Added: 2000), result);
        Assert.Equal(2000, Count("usage_events"));
    }

    [Fact]
    public void ApplyMessages_ShortSeries_DoesNotPause()
    {
        new UsageEventLog(_conn, _breaks).ApplyMessages(Messages(400));

        Assert.Empty(_pauses);
    }

    [Fact]
    public void ApplyMessages_CancelledInAPause_KeepsWhatWasWrittenAndARerunFinishes()
    {
        using var cts = new CancellationTokenSource();
        _duringPause = cts.Cancel;
        var log = new UsageEventLog(_conn, _breaks);

        Assert.Throws<OperationCanceledException>(() => log.ApplyMessages(Messages(2000), ct: cts.Token));

        Assert.Single(_pauses);
        var stored = Count("usage_events");
        Assert.InRange(stored, 200, 1800);
        Assert.Equal(0, stored % 200);

        _duringPause = () => { };
        var rerun = log.ApplyMessages(Messages(2000));
        Assert.Equal(new UsageApplyResult((int)stored, 0, 2000 - (int)stored), rerun);
    }

    [Fact]
    public void Rollup_ManyDays_LetsAnotherConnectionWriteBetweenDays()
    {
        var log = new UsageEventLog(_conn);
        for (var day = 0; day < 20; day++)
            for (var i = 0; i < 3; i++)
                log.InsertOrIgnore(Event($"e{day}-{i}", day * 2 * DayMs + i));
        log.InsertOrIgnore(Event("kept", 40 * DayMs));

        var result = new UsageDailyRollup(_conn, _breaks).RollupOlderThan(40 * DayMs);

        Assert.NotEmpty(_pauses);
        Assert.Equal(_pauses.Count, Count("other_writes"));
        Assert.Equal(new UsageRollupResult(60, 20), result);
        Assert.Equal(20, Count("usage_daily WHERE turn_count = 3 AND input_tokens = 30 AND output_tokens = 15"));
        Assert.Equal(1, Count("usage_events"));
    }

    [Fact]
    public async Task Indexer_HostReadEventByEvent_LetsAnotherConnectionWrite()
    {
        var events = Enumerable.Range(0, 50).Select(i => Event($"e{i}", 1000 + i, "copilot-cli"));
        var indexer = new UsageIndexer(
            [new EventImporter(events)], new UsageEventLog(_conn), new UsageWatermarkStore(_conn),
            new StringWriter(), breaks: _breaks);

        await indexer.RunAsync(CancellationToken.None);

        Assert.NotEmpty(_pauses);
        Assert.Equal(50, Count("usage_events"));
    }

    [Fact]
    public async Task Indexer_CancelledInTheMessages_RecordsNoFinishedPassAndNoFailure()
    {
        using var cts = new CancellationTokenSource();
        _duringPause = cts.Cancel;
        var watermarks = new UsageWatermarkStore(_conn);
        var errors = new StringWriter();
        var indexer = new UsageIndexer(
            [new MessageImporter(Messages(2000))], new UsageEventLog(_conn, _breaks), watermarks, errors);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => indexer.RunAsync(cts.Token));

        Assert.Null(watermarks.GetLastIndexedTsOrNull("__repair__:claude-code"));
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public async Task Indexer_CancelledInTheRollup_RecordsNoRollupAndNoFailure()
    {
        using var cts = new CancellationTokenSource();
        _duringPause = cts.Cancel;
        var log = new UsageEventLog(_conn);
        for (var day = 0; day < 20; day++) log.InsertOrIgnore(Event($"e{day}", day * DayMs));
        var watermarks = new UsageWatermarkStore(_conn);
        var errors = new StringWriter();
        var indexer = new UsageIndexer(
            [], log, watermarks, errors, rollup: new UsageDailyRollup(_conn, _breaks));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => indexer.RunAsync(cts.Token));

        Assert.Equal(0, watermarks.GetLastRollupAt("__rollup__"));
        Assert.Equal("", errors.ToString());
        Assert.InRange(Count("usage_daily"), 1, 19);
    }

    [Fact]
    public void WaitForTurn_TimeAwayFromTheDatabase_CountsAsABreak()
    {
        for (var i = 0; i < 20; i++)
        {
            _breaks.WaitForTurn(CancellationToken.None);
            _breaks.Wrote();
            _clock.Now += WriteBreaks.Break;
        }

        Assert.Empty(_pauses);
    }
}

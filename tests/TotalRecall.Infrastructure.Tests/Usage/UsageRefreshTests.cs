// The usage refresh of a running server (#198): the timer (UsageRefreshScheduler) over an injected delay, and the
// pass (UsageRefreshPass) over a temporary transcripts directory and a temporary database. Nothing here waits on
// elapsed time or reads the real home directory.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Usage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Usage;

public sealed class UsageRefreshTests : IDisposable
{
    private readonly string _root;
    private readonly string _projectsDir;
    private readonly string _dbPath;
    private readonly StringWriter _errors = new();
    private int _rewrites;

    public UsageRefreshTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tr-usage-refresh-" + Guid.NewGuid().ToString("N"));
        _projectsDir = Path.Combine(_root, "projects");
        Directory.CreateDirectory(Path.Combine(_projectsDir, "proj"));
        _dbPath = Path.Combine(_root, "total-recall.db");
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(_dbPath);
        MigrationRunner.RunMigrations(conn);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --- the timer -------------------------------------------------------

    // Only so that a broken scheduler fails a test instead of hanging the run.
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    /// <summary>A delay the test completes by hand. The shutdown wait is counted apart from the ticks.</summary>
    private sealed class FakeDelay
    {
        private readonly Channel<TaskCompletionSource> _ticks = Channel.CreateUnbounded<TaskCompletionSource>();
        private readonly List<TimeSpan> _requested = new();
        private readonly TaskCompletionSource _shutdownRequested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the shutdown wait is asked for.</summary>
        public Task ShutdownRequested => _shutdownRequested.Task.WaitAsync(Hang);

        /// <summary>The shutdown wait; it elapses only when the test completes it.</summary>
        public TaskCompletionSource ShutdownElapses { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<TimeSpan> Requested
        {
            get { lock (_requested) return _requested.ToArray(); }
        }

        public Task Delay(TimeSpan span, CancellationToken ct)
        {
            lock (_requested) _requested.Add(span);
            if (span == ShutdownWait)
            {
                _shutdownRequested.TrySetResult();
                return ShutdownElapses.Task;
            }

            var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => tick.TrySetCanceled(ct));
            _ticks.Writer.TryWrite(tick);
            return tick.Task;
        }

        /// <summary>The next tick the loop asks for.</summary>
        public Task<TaskCompletionSource> NextTickAsync() => _ticks.Reader.ReadAsync().AsTask().WaitAsync(Hang);
    }

    private static Task DisposeBounded(UsageRefreshScheduler scheduler) => Task.Run(scheduler.Dispose).WaitAsync(Hang);

    [Fact]
    public void Interval_IsFiveMinutes() => Assert.Equal(TimeSpan.FromMinutes(5), UsageRefreshScheduler.Interval);

    [Fact]
    public async Task Start_WaitsOneInterval_BeforeTheFirstPass()
    {
        var delay = new FakeDelay();
        var passes = 0;
        var scheduler = new UsageRefreshScheduler(
            () => "claude-code", _ => { passes++; return Task.CompletedTask; }, delay.Delay, new StringWriter());
        Assert.Same(Task.CompletedTask, scheduler.Completion);

        scheduler.Start();
        await delay.NextTickAsync();

        Assert.Equal(new[] { UsageRefreshScheduler.Interval }, delay.Requested);
        Assert.Equal(0, passes);
        await DisposeBounded(scheduler);
    }

    [Fact]
    public async Task Tick_RunsThePass_OnlyForClaudeCode()
    {
        var delay = new FakeDelay();
        string? host = null;
        var passes = 0;
        var scheduler = new UsageRefreshScheduler(
            () => host, _ => { passes++; return Task.CompletedTask; }, delay.Delay, new StringWriter());
        scheduler.Start();
        var tick = await delay.NextTickAsync();

        tick.SetResult();
        tick = await delay.NextTickAsync();
        Assert.Equal(0, passes);

        host = "pi";
        tick.SetResult();
        tick = await delay.NextTickAsync();
        Assert.Equal(0, passes);

        host = "claude-code";
        tick.SetResult();
        await delay.NextTickAsync();
        Assert.Equal(1, passes);
        await DisposeBounded(scheduler);
    }

    [Fact]
    public async Task Tick_DoesNotAskForTheNextDelay_WhileAPassRuns()
    {
        var delay = new FakeDelay();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new UsageRefreshScheduler(
            () => "claude-code",
            _ => { entered.TrySetResult(); return release.Task; },
            delay.Delay,
            new StringWriter());
        scheduler.Start();
        (await delay.NextTickAsync()).SetResult();
        await entered.Task.WaitAsync(Hang);

        Assert.Single(delay.Requested);

        release.SetResult();
        await delay.NextTickAsync();
        Assert.Equal(2, delay.Requested.Count);
        await DisposeBounded(scheduler);
    }

    [Fact]
    public async Task FailedPass_IsLogged_AndTheNextOneRuns()
    {
        var delay = new FakeDelay();
        var errors = new StringWriter();
        var passes = 0;
        var scheduler = new UsageRefreshScheduler(
            () => "claude-code",
            _ => ++passes == 1 ? throw new InvalidOperationException("boom-refresh") : Task.CompletedTask,
            delay.Delay,
            errors);
        scheduler.Start();

        (await delay.NextTickAsync()).SetResult();
        var tick = await delay.NextTickAsync();
        Assert.Contains("boom-refresh", errors.ToString());

        tick.SetResult();
        await delay.NextTickAsync();
        Assert.Equal(2, passes);
        await DisposeBounded(scheduler);
    }

    [Fact]
    public async Task Start_Twice_RunsOneLoop()
    {
        var delay = new FakeDelay();
        var scheduler = new UsageRefreshScheduler(() => null, _ => Task.CompletedTask, delay.Delay, new StringWriter());

        scheduler.Start();
        var loop = scheduler.Completion;
        scheduler.Start();

        Assert.Same(loop, scheduler.Completion);
        (await delay.NextTickAsync()).SetResult();
        await delay.NextTickAsync();
        Assert.Equal(2, delay.Requested.Count);
        await DisposeBounded(scheduler);
    }

    [Fact]
    public async Task Dispose_EndsTheLoop()
    {
        var delay = new FakeDelay();
        var errors = new StringWriter();
        var scheduler = new UsageRefreshScheduler(() => null, _ => Task.CompletedTask, delay.Delay, errors);
        scheduler.Start();
        await delay.NextTickAsync();

        // the shutdown wait never elapses here, so returning proves the loop ended
        await DisposeBounded(scheduler);

        await scheduler.Completion.WaitAsync(Hang);
        Assert.True(scheduler.Completion.IsCompletedSuccessfully);
        Assert.Equal(string.Empty, errors.ToString());
    }

    [Fact]
    public async Task Start_AfterDispose_DoesNothing()
    {
        var delay = new FakeDelay();
        var scheduler = new UsageRefreshScheduler(() => null, _ => Task.CompletedTask, delay.Delay, new StringWriter());

        await DisposeBounded(scheduler);
        scheduler.Start();

        Assert.Same(Task.CompletedTask, scheduler.Completion);
        Assert.Empty(delay.Requested);
    }

    [Fact]
    public async Task Dispose_WithAPassRunning_ReturnsAfterTheBoundedWait()
    {
        var delay = new FakeDelay();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new UsageRefreshScheduler(
            () => "claude-code",
            _ => { entered.TrySetResult(); return new TaskCompletionSource().Task; },
            delay.Delay,
            new StringWriter());
        scheduler.Start();
        (await delay.NextTickAsync()).SetResult();
        await entered.Task.WaitAsync(Hang);

        var dispose = Task.Run(scheduler.Dispose);
        await delay.ShutdownRequested;
        Assert.False(dispose.IsCompleted);

        delay.ShutdownElapses.SetResult();
        await dispose.WaitAsync(Hang);

        Assert.False(scheduler.Completion.IsCompleted);
        Assert.Equal(new[] { UsageRefreshScheduler.Interval, ShutdownWait }, delay.Requested);
    }

    [Fact]
    public async Task Dispose_Twice_WaitsOnce()
    {
        var delay = new FakeDelay();
        var scheduler = new UsageRefreshScheduler(() => null, _ => Task.CompletedTask, delay.Delay, new StringWriter());
        scheduler.Start();
        await delay.NextTickAsync();

        await DisposeBounded(scheduler);
        await DisposeBounded(scheduler);

        Assert.Equal(new[] { UsageRefreshScheduler.Interval, ShutdownWait }, delay.Requested);
    }

    // --- the pass --------------------------------------------------------

    private static string Line(string messageId, int output = 5, DateTimeOffset? at = null) =>
        "{\"uuid\":\"u-" + messageId + "\",\"timestamp\":\""
        + (at ?? new DateTimeOffset(2026, 4, 9, 10, 0, 5, TimeSpan.Zero)).ToString("o", CultureInfo.InvariantCulture)
        + "\",\"type\":\"assistant\",\"message\":{\"id\":\"" + messageId
        + "\",\"model\":\"claude-opus-4.1\",\"usage\":{\"input_tokens\":10,\"output_tokens\":"
        + output.ToString(CultureInfo.InvariantCulture) + "}}}";

    // The importer skips files older than the last scan and file times can be coarse, so each
    // rewrite gets a modification time later than any scan and than the rewrite before it.
    private void WriteTranscript(string text)
    {
        var path = Path.Combine(_projectsDir, "proj", "S1.jsonl");
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(++_rewrites));
    }

    private Task Pass(bool queueForCortex = false, IUsageImporter? importer = null) =>
        UsageRefreshPass.RunAsync(
            _dbPath,
            importer ?? new ClaudeCodeUsageImporter(_projectsDir),
            queueForCortex,
            _errors,
            CancellationToken.None);

    private long Scalar(string sql)
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(_dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private long Rows() => Scalar("SELECT COUNT(*) FROM usage_events");

    [Fact]
    public async Task Pass_StoresTheMessage_AndPrintsNothing()
    {
        WriteTranscript(Line("msg_1") + "\n");

        await Pass();

        Assert.Equal(1, Rows());
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM usage_watermarks WHERE host = 'claude-code'"));
        Assert.Equal(string.Empty, _errors.ToString());
    }

    [Fact]
    public async Task Pass_Again_AddsNothing_AndALargerLineRaisesTheStoredCounts()
    {
        WriteTranscript(Line("msg_1", output: 2) + "\n");
        await Pass();
        WriteTranscript(Line("msg_1", output: 2) + "\n");
        await Pass();
        Assert.Equal(1, Rows());
        Assert.Equal(2, Scalar("SELECT output_tokens FROM usage_events"));

        WriteTranscript(Line("msg_1", output: 2) + "\n" + Line("msg_1", output: 40) + "\n");
        await Pass();

        Assert.Equal(1, Rows());
        Assert.Equal(40, Scalar("SELECT output_tokens FROM usage_events"));
        Assert.Equal(string.Empty, _errors.ToString());
    }

    [Fact]
    public async Task Pass_SkipsAHalfWrittenLine_AndTakesItNextTime()
    {
        var second = Line("msg_2");
        WriteTranscript(Line("msg_1") + "\n" + second[..(second.Length / 2)]);
        await Pass();
        Assert.Equal(1, Rows());

        WriteTranscript(Line("msg_1") + "\n" + second + "\n");
        await Pass();

        Assert.Equal(2, Rows());
        Assert.Equal(string.Empty, _errors.ToString());
    }

    [Fact]
    public async Task Pass_ForCortex_QueuesEachNewEventOnce()
    {
        WriteTranscript(Line("msg_1") + "\n");
        await Pass(queueForCortex: true);
        WriteTranscript(Line("msg_1") + "\n");
        await Pass(queueForCortex: true);

        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM sync_queue"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM sync_queue WHERE entity_type = 'usage'"));
    }

    [Fact]
    public async Task Pass_NotForCortex_QueuesNothing()
    {
        WriteTranscript(Line("msg_1") + "\n");

        await Pass(queueForCortex: false);

        Assert.Equal(1, Rows());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM sync_queue"));
    }

    [Fact]
    public async Task Pass_DoesNotRollUp()
    {
        WriteTranscript(Line("msg_old", at: DateTimeOffset.UtcNow.AddDays(-40)) + "\n");

        await Pass();

        Assert.Equal(1, Rows());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM usage_daily"));
    }

    private sealed class BrokenImporter(bool scanFails) : IMessageUsageImporter
    {
        public string HostName => "claude-code";

        public bool Detect() => true;

        public Task<UsageScan> ScanMessagesAsync(long sinceMs, CancellationToken ct) =>
            scanFails
                ? throw new InvalidOperationException("boom-scan")
                : Task.FromResult(new UsageScan([], sinceMs, ["/nowhere/locked.jsonl"]));

        public async IAsyncEnumerable<UsageEvent> ScanAsync(long sinceMs, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    [Fact]
    public async Task Pass_StillReportsWhatCouldNotBeRead()
    {
        await Pass(importer: new BrokenImporter(scanFails: false));

        Assert.Equal(
            "total-recall: usage indexer: could not read /nowhere/locked.jsonl" + Environment.NewLine,
            _errors.ToString());
    }

    [Fact]
    public async Task Pass_StillReportsAFailedScan()
    {
        await Pass(importer: new BrokenImporter(scanFails: true));

        Assert.Contains("claude-code scan failed", _errors.ToString());
        Assert.Contains("boom-scan", _errors.ToString());
    }
}

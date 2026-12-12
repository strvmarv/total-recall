using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Usage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Usage;

public sealed class UsageIndexerTests
{
    private sealed class FakeImporter : IUsageImporter
    {
        public bool DetectResult { get; set; } = true;
        public List<UsageEvent> Events { get; } = new();
        public bool ThrowOnScan { get; set; }
        public bool ThrowAfterEvents { get; set; }
        public long LastSinceMs { get; private set; }

        public string HostName { get; }
        public FakeImporter(string host) { HostName = host; }

        public bool Detect() => DetectResult;

        public async IAsyncEnumerable<UsageEvent> ScanAsync(
            long sinceMs,
            [EnumeratorCancellation] CancellationToken ct)
        {
            LastSinceMs = sinceMs;
            if (ThrowOnScan) throw new InvalidOperationException("simulated scan failure");
            foreach (var e in Events)
            {
                if (e.TimestampMs > sinceMs)
                    yield return e;
            }
            if (ThrowAfterEvents) throw new InvalidOperationException("simulated scan failure");
            await Task.CompletedTask;
        }
    }

    private static Microsoft.Data.Sqlite.SqliteConnection OpenMigrated()
    {
        var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        return conn;
    }

    private static UsageEvent E(string host, string eid, long ts) =>
        new UsageEvent(
            Host: host, HostEventId: eid, SessionId: "s", TimestampMs: ts,
            TurnIndex: 0, Model: null, ProjectPath: null, ProjectRepo: null,
            ProjectBranch: null, ProjectCommit: null, InteractionId: null,
            InputTokens: 10, CacheCreation5m: null, CacheCreation1h: null,
            CacheRead: null, OutputTokens: 5, ServiceTier: null,
            ServerToolUseJson: null, HostRequestId: null);

    [Fact]
    public async Task RunAsync_SingleHost_WritesEventsAndAdvancesWatermark()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var fake = new FakeImporter("claude-code");
        fake.Events.Add(E("claude-code", "a", 100));
        fake.Events.Add(E("claude-code", "b", 200));

        var stderr = new StringWriter();
        var indexer = new UsageIndexer(new[] { fake }, eventLog, watermarks, stderr);

        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(2, eventLog.CountForHost("claude-code"));
        Assert.Equal(200L, watermarks.GetLastIndexedTs("claude-code"));
    }

    [Fact]
    public async Task RunAsync_UndetectedHost_IsSkipped()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var fake = new FakeImporter("claude-code") { DetectResult = false };
        fake.Events.Add(E("claude-code", "a", 100));

        var indexer = new UsageIndexer(new[] { fake }, eventLog, watermarks, new StringWriter());

        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(0, eventLog.CountForHost("claude-code"));
    }

    [Fact]
    public async Task RunAsync_PerHostFailure_DoesNotBlockOtherHosts()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);

        var failing = new FakeImporter("claude-code") { ThrowOnScan = true };
        var working = new FakeImporter("copilot-cli");
        working.Events.Add(E("copilot-cli", "w1", 100));

        var stderr = new StringWriter();
        var indexer = new UsageIndexer(new[] { (IUsageImporter)failing, working }, eventLog, watermarks, stderr);

        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(0, eventLog.CountForHost("claude-code"));
        Assert.Equal(1, eventLog.CountForHost("copilot-cli"));
        Assert.Equal(0L, watermarks.GetLastIndexedTs("claude-code")); // failed host NOT advanced
        Assert.Equal(100L, watermarks.GetLastIndexedTs("copilot-cli"));
        Assert.Contains("claude-code scan failed", stderr.ToString());
    }

    [Fact]
    public async Task RunAsync_ScanFailedPartway_TheRetriedEventIsRolledUpOnce()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        // Older than the retention, and yielded again because the failed
        // scan did not move the watermark.
        var fake = new FakeImporter("copilot-cli") { ThrowAfterEvents = true };
        fake.Events.Add(E("copilot-cli", "old", 1000));
        var stderr = new StringWriter();
        var indexer = new UsageIndexer(
            [fake], eventLog, watermarks, stderr, rollup: new UsageDailyRollup(conn));

        await indexer.RunAsync(CancellationToken.None);
        Assert.Contains("copilot-cli scan failed", stderr.ToString());

        fake.ThrowAfterEvents = false;
        // A day later: the rollup is due, whatever the first run recorded.
        watermarks.SetLastRollupAt("__rollup__", 0);
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(["1|10|5"], Query(conn, "SELECT turn_count, input_tokens, output_tokens FROM usage_daily"));
        Assert.Equal(0, eventLog.CountForHost("copilot-cli"));
    }

    [Fact]
    public async Task RunAsync_SecondRun_RespectsWatermark()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var fake = new FakeImporter("claude-code");
        fake.Events.Add(E("claude-code", "a", 100));

        var indexer = new UsageIndexer(new[] { fake }, eventLog, watermarks, new StringWriter());

        await indexer.RunAsync(CancellationToken.None);
        // Second run: fake should be called with sinceMs = 100 (prior max)
        fake.Events.Add(E("claude-code", "b", 200));
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(100L, fake.LastSinceMs); // last ScanAsync saw the prior watermark
        Assert.Equal(2, eventLog.CountForHost("claude-code"));
        Assert.Equal(200L, watermarks.GetLastIndexedTs("claude-code"));
    }

    [Fact]
    public async Task RunAsync_WithSyncQueue_EnqueuesUsageEventForNewRow()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var syncQueue = new SyncQueue(conn);

        var evt = new UsageEvent(
            Host: "claude-code",
            HostEventId: "e1",
            SessionId: "session-42",
            TimestampMs: 1_700_000_000_000L,
            TurnIndex: 0,
            Model: "claude-sonnet-4-5",
            ProjectPath: "/tmp/proj",
            ProjectRepo: null,
            ProjectBranch: null,
            ProjectCommit: null,
            InteractionId: null,
            InputTokens: 123,
            CacheCreation5m: 10,
            CacheCreation1h: 7,
            CacheRead: 40,
            OutputTokens: 55,
            ServiceTier: null,
            ServerToolUseJson: null,
            HostRequestId: null);

        var fake = new FakeImporter("claude-code");
        fake.Events.Add(evt);

        var indexer = new UsageIndexer(
            new[] { (IUsageImporter)fake }, eventLog, watermarks,
            stderr: new StringWriter(),
            syncQueue: syncQueue);

        await indexer.RunAsync(CancellationToken.None);

        var items = syncQueue.Drain(10);
        Assert.Single(items);
        var item = items[0];
        Assert.Equal("usage", item.EntityType);
        Assert.Equal("push", item.Operation);
        Assert.Null(item.EntityId);

        using var doc = JsonDocument.Parse(item.Payload);
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Array, root.ValueKind);
        Assert.Equal(1, root.GetArrayLength());
        var obj = root[0];
        Assert.Equal("session-42", obj.GetProperty("session_id").GetString());
        Assert.Equal("claude-code", obj.GetProperty("host").GetString());
        Assert.Equal("claude-sonnet-4-5", obj.GetProperty("model").GetString());
        Assert.Equal("/tmp/proj", obj.GetProperty("project").GetString());
        Assert.Equal(123, obj.GetProperty("input_tokens").GetInt32());
        Assert.Equal(55, obj.GetProperty("output_tokens").GetInt32());
        // 5m + 1h sum, cortex lacks the distinction
        Assert.Equal(17, obj.GetProperty("cache_creation_tokens").GetInt32());
        Assert.Equal(40, obj.GetProperty("cache_read_tokens").GetInt32());
        // timestamp must be ISO-8601 round-trip parseable
        var ts = obj.GetProperty("timestamp").GetDateTime();
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000L).UtcDateTime, ts);
    }

    [Fact]
    public async Task RunAsync_WithSyncQueue_DoesNotEnqueueDedupHits()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var syncQueue = new SyncQueue(conn);

        // Seed the same host_event_id via InsertOrIgnore so the next run's
        // scan sees a dedup hit (InsertOrIgnore returns 0).
        var evt = E("claude-code", "dup-id", 100);
        Assert.Equal(1, eventLog.InsertOrIgnore(evt));

        var fake = new FakeImporter("claude-code");
        fake.Events.Add(evt);   // same host_event_id → dedup on second run

        var indexer = new UsageIndexer(
            new[] { (IUsageImporter)fake }, eventLog, watermarks,
            stderr: new StringWriter(),
            syncQueue: syncQueue);

        await indexer.RunAsync(CancellationToken.None);

        // Dedup hits must not produce a queue item — cortex never sees duplicates.
        Assert.Empty(syncQueue.Drain(10));
    }

    [Fact]
    public async Task RunAsync_WithSyncQueue_NullCacheCreationSerializesAsNull()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var syncQueue = new SyncQueue(conn);

        var fake = new FakeImporter("copilot-cli");
        fake.Events.Add(E("copilot-cli", "c1", 100)); // both CacheCreation5m/1h null

        var indexer = new UsageIndexer(
            new[] { (IUsageImporter)fake }, eventLog, watermarks,
            stderr: new StringWriter(),
            syncQueue: syncQueue);

        await indexer.RunAsync(CancellationToken.None);

        var items = syncQueue.Drain(10);
        Assert.Single(items);
        using var doc = JsonDocument.Parse(items[0].Payload);
        var obj = doc.RootElement[0];
        Assert.Equal(JsonValueKind.Null, obj.GetProperty("cache_creation_tokens").ValueKind);
        Assert.Equal(JsonValueKind.Null, obj.GetProperty("cache_read_tokens").ValueKind);
    }

    [Fact]
    public async Task RunAsync_WithoutSyncQueue_DoesNotThrow()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        var fake = new FakeImporter("claude-code");
        fake.Events.Add(E("claude-code", "a", 100));

        // syncQueue omitted — sqlite-only path.
        var indexer = new UsageIndexer(new[] { (IUsageImporter)fake }, eventLog, watermarks, new StringWriter());
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(1, eventLog.CountForHost("claude-code"));
    }

    [Fact]
    public async Task RunAsync_NoEvents_WatermarkStays()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        watermarks.SetLastIndexedTs("claude-code", 500);
        var fake = new FakeImporter("claude-code");

        var stderr = new StringWriter();
        var indexer = new UsageIndexer(new[] { fake }, eventLog, watermarks, stderr);
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(500L, watermarks.GetLastIndexedTs("claude-code"));
        Assert.Equal(string.Empty, stderr.ToString());  // silent when no new events
    }

    // ----- whole-message hosts -------------------------------------------

    private const string RepairKey = "__repair__:claude-code";
    private const string RepairLine = "usage repair:";

    private sealed class FakeMessageImporter : IMessageUsageImporter
    {
        public bool DetectResult { get; set; } = true;
        public bool ThrowOnScan { get; set; }
        public List<UsageMessage> Messages { get; } = new();
        public List<string> Unreadable { get; } = new();
        public long NextWatermarkMs { get; set; } = 1000;
        public List<long> ScannedSince { get; } = new();

        public string HostName => "claude-code";
        public bool Detect() => DetectResult;

        public IAsyncEnumerable<UsageEvent> ScanAsync(long sinceMs, CancellationToken ct) =>
            throw new NotSupportedException("a message importer is read as messages");

        public Task<UsageScan> ScanMessagesAsync(long sinceMs, CancellationToken ct)
        {
            ScannedSince.Add(sinceMs);
            if (ThrowOnScan) throw new InvalidOperationException("simulated scan failure");
            return Task.FromResult(new UsageScan(Messages.ToList(), NextWatermarkMs, Unreadable.ToList()));
        }
    }

    private static int LinesContaining(StringWriter writer, string text) =>
        writer.ToString().Split('\n').Count(line => line.Contains(text));

    private static List<string> Query(Microsoft.Data.Sqlite.SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read())
        {
            rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount)
                .Select(i => r.IsDBNull(i) ? "-" : r.GetValue(i).ToString())));
        }
        return rows;
    }

    private static List<string> EventRows(Microsoft.Data.Sqlite.SqliteConnection conn) =>
        Query(conn, @"
SELECT id, host, host_event_id, session_id, ts, input_tokens, output_tokens
FROM usage_events ORDER BY host_event_id");

    [Fact]
    public async Task Run_FirstMessagePass_ReadsEverythingAndRecordsIt()
    {
        using var conn = OpenMigrated();
        var watermarks = new UsageWatermarkStore(conn);
        watermarks.SetLastIndexedTs("claude-code", 500);
        var fake = new FakeMessageImporter { NextWatermarkMs = 1000 };
        fake.Messages.Add(new UsageMessage(E("claude-code", "m1", 100), []));
        var stderr = new StringWriter();
        var indexer = new UsageIndexer([fake], new UsageEventLog(conn), watermarks, stderr);

        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(1000L, watermarks.GetLastIndexedTsOrNull(RepairKey));
        Assert.Equal(1000L, watermarks.GetLastIndexedTs("claude-code"));
        Assert.Contains("usage repair: kept 0, removed 0, added 1 rows", stderr.ToString());

        watermarks.SetLastIndexedTs("claude-code", 999999); // as an older version would
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal([0L, 1000L], fake.ScannedSince);
        Assert.Equal(999999L, watermarks.GetLastIndexedTs("claude-code"));
        Assert.Equal(1, LinesContaining(stderr, RepairLine));
    }

    [Fact]
    public async Task Run_RepairRecordOfZero_IsStillARecord()
    {
        using var conn = OpenMigrated();
        var watermarks = new UsageWatermarkStore(conn);
        watermarks.SetLastIndexedTs("claude-code", 500);
        var fake = new FakeMessageImporter { NextWatermarkMs = 0 };
        fake.Unreadable.Add("/projects/locked");
        var stderr = new StringWriter();
        var indexer = new UsageIndexer([fake], new UsageEventLog(conn), watermarks, stderr);

        await indexer.RunAsync(CancellationToken.None);
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(0L, watermarks.GetLastIndexedTsOrNull(RepairKey));
        Assert.Equal(500L, watermarks.GetLastIndexedTs("claude-code"));
        Assert.Equal(1, LinesContaining(stderr, RepairLine));
        Assert.Equal(2, LinesContaining(stderr, "could not read /projects/locked"));
    }

    [Fact]
    public async Task Run_FailedPass_IsNotRecordedAndNothingIsRolledUp()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        eventLog.InsertOrIgnore(E("claude-code", "old", 1000));
        var fake = new FakeMessageImporter { ThrowOnScan = true };
        var stderr = new StringWriter();
        var indexer = new UsageIndexer(
            [fake], eventLog, watermarks, stderr, rollup: new UsageDailyRollup(conn));

        await indexer.RunAsync(CancellationToken.None);

        Assert.Null(watermarks.GetLastIndexedTsOrNull(RepairKey));
        Assert.Equal(1, eventLog.CountForHost("claude-code"));
        Assert.Empty(Query(conn, "SELECT * FROM usage_daily"));
        Assert.Equal(0L, watermarks.GetLastRollupAt("__rollup__"));
        Assert.Contains("claude-code scan failed", stderr.ToString());

        fake.ThrowOnScan = false;
        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal([0L, 0L], fake.ScannedSince);
        Assert.Equal(0, eventLog.CountForHost("claude-code"));
        Assert.Single(Query(conn, "SELECT * FROM usage_daily"));
        Assert.NotEqual(0L, watermarks.GetLastRollupAt("__rollup__"));
    }

    [Fact]
    public async Task Run_UndetectedMessageImporter_DoesNotBlockTheRollup()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var watermarks = new UsageWatermarkStore(conn);
        eventLog.InsertOrIgnore(E("claude-code", "old", 1000));
        var fake = new FakeMessageImporter { DetectResult = false };
        var indexer = new UsageIndexer(
            [fake], eventLog, watermarks, new StringWriter(), rollup: new UsageDailyRollup(conn));

        await indexer.RunAsync(CancellationToken.None);

        Assert.Empty(fake.ScannedSince);
        Assert.Equal(0, eventLog.CountForHost("claude-code"));
        Assert.Single(Query(conn, "SELECT * FROM usage_daily"));
    }

    [Fact]
    public async Task Run_FirstPass_CollapsesCopiesBeforeTheyAreRolledUp()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        eventLog.InsertOrIgnore(E("claude-code", "u1", 1000));
        eventLog.InsertOrIgnore(E("claude-code", "u2", 1001));
        var fake = new FakeMessageImporter();
        fake.Messages.Add(new UsageMessage(E("claude-code", "m1", 1000), ["u1", "u2"]));
        var indexer = new UsageIndexer(
            [fake], eventLog, new UsageWatermarkStore(conn), new StringWriter(),
            rollup: new UsageDailyRollup(conn));

        await indexer.RunAsync(CancellationToken.None);

        Assert.Equal(["1|10|5"], Query(conn, "SELECT turn_count, input_tokens, output_tokens FROM usage_daily"));
    }

    [Fact]
    public async Task Run_WithSyncQueue_QueuesOnlyAddedMessages()
    {
        using var conn = OpenMigrated();
        var eventLog = new UsageEventLog(conn);
        var syncQueue = new SyncQueue(conn);
        eventLog.InsertOrIgnore(E("claude-code", "u1", 100));
        var fake = new FakeMessageImporter();
        fake.Messages.Add(new UsageMessage(E("claude-code", "m1", 100), ["u1"]));
        fake.Messages.Add(new UsageMessage(
            E("claude-code", "m2", 200) with { SessionId = "new-session" }, ["u2"]));
        var indexer = new UsageIndexer(
            [fake], eventLog, new UsageWatermarkStore(conn), new StringWriter(), syncQueue: syncQueue);

        await indexer.RunAsync(CancellationToken.None);

        var item = Assert.Single(syncQueue.Drain(10));
        Assert.Equal("usage", item.EntityType);
        Assert.Equal("push", item.Operation);
        using var doc = JsonDocument.Parse(item.Payload);
        Assert.Equal("new-session", doc.RootElement[0].GetProperty("session_id").GetString());
        Assert.Equal(2, eventLog.CountForHost("claude-code"));
    }

    [Fact]
    public async Task Run_RealTranscripts_SecondRunChangesNothing()
    {
        var projectsDir = Path.Combine(Path.GetTempPath(), "tr-usage-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(projectsDir, "-p")).FullName;
            var subagents = Directory.CreateDirectory(Path.Combine(project, "s1", "subagents")).FullName;
            File.WriteAllLines(Path.Combine(project, "s1.jsonl"),
            [
                Line("u1", "msg_1", "10:00:00", output: 2),
                Line("u2", "msg_1", "10:00:01", output: 40),
                Line("u3", "msg_2", "10:00:02", output: 7),
            ]);
            File.WriteAllLines(Path.Combine(subagents, "agent-a.jsonl"),
            [
                Line("a1", "msg_3", "10:00:03", output: 5),
                Line("a2", "msg_3", "10:00:04", output: 9),
            ]);

            using var conn = OpenMigrated();
            var eventLog = new UsageEventLog(conn);
            var syncQueue = new SyncQueue(conn);
            // One row per line, as stored before, and one no transcript names.
            eventLog.InsertOrIgnore(E("claude-code", "u1", 100) with { OutputTokens = 2 });
            eventLog.InsertOrIgnore(E("claude-code", "u2", 101) with { OutputTokens = 40 });
            eventLog.InsertOrIgnore(E("claude-code", "u3", 102) with { OutputTokens = 7 });
            eventLog.InsertOrIgnore(E("claude-code", "gone", 103));
            var indexer = new UsageIndexer(
                [new ClaudeCodeUsageImporter(projectsDir)], eventLog, new UsageWatermarkStore(conn),
                new StringWriter(), syncQueue: syncQueue);

            await indexer.RunAsync(CancellationToken.None);

            var rows = EventRows(conn);
            Assert.Equal(
                ["gone|5", "msg_1|40", "msg_2|7", "msg_3|9"],
                Query(conn, "SELECT host_event_id, output_tokens FROM usage_events ORDER BY host_event_id"));
            Assert.Equal(1, syncQueue.PendingCount()); // msg_3 alone was never counted

            using (var forget = conn.CreateCommand())
            {
                forget.CommandText = "DELETE FROM usage_watermarks WHERE host = '" + RepairKey + "'";
                Assert.Equal(1, forget.ExecuteNonQuery());
            }
            await indexer.RunAsync(CancellationToken.None);

            Assert.Equal(rows, EventRows(conn));
            Assert.Equal(1, syncQueue.PendingCount());
        }
        finally
        {
            if (Directory.Exists(projectsDir)) Directory.Delete(projectsDir, recursive: true);
        }

        static string Line(string uuid, string messageId, string time, int output) =>
            $$$$"""{"type":"assistant","uuid":"{{{{uuid}}}}","timestamp":"2026-12-01T{{{{time}}}}Z","cwd":"/p","message":{"id":"{{{{messageId}}}}","model":"claude-x","usage":{"input_tokens":10,"output_tokens":{{{{output}}}}}}}""";
    }
}

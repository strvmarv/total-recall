using System;
using System.Collections.Generic;
using System.Linq;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Usage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Usage;

public sealed class UsageEventLogTests
{
    private static Microsoft.Data.Sqlite.SqliteConnection OpenMigrated()
    {
        var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        return conn;
    }

    private static UsageEvent MakeEvent(
        string host = "claude-code",
        string hostEventId = "evt-1",
        string sessionId = "sess-1",
        long ts = 1000,
        int? input = 100,
        int? output = 50) =>
        new UsageEvent(
            Host: host, HostEventId: hostEventId, SessionId: sessionId,
            TimestampMs: ts, TurnIndex: 0, Model: "claude-opus-4.1",
            ProjectPath: "/p", ProjectRepo: null, ProjectBranch: null, ProjectCommit: null,
            InteractionId: null,
            InputTokens: input, CacheCreation5m: null, CacheCreation1h: null,
            CacheRead: null, OutputTokens: output,
            ServiceTier: null, ServerToolUseJson: null, HostRequestId: null);

    [Fact]
    public void InsertOrIgnore_NewEvent_WritesRow()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        var evt = MakeEvent();

        var inserted = log.InsertOrIgnore(evt);

        Assert.Equal(1, inserted);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM usage_events";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void InsertOrIgnore_DuplicateHostEventId_IsSkipped()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        var evt1 = MakeEvent(hostEventId: "dup");
        var evt2 = MakeEvent(hostEventId: "dup", ts: 9999);

        log.InsertOrIgnore(evt1);
        var inserted = log.InsertOrIgnore(evt2);

        Assert.Equal(0, inserted);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM usage_events";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void InsertOrIgnore_NullableTokenColumns_PersistAsNull()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        var evt = MakeEvent(input: null, output: null);

        log.InsertOrIgnore(evt);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT input_tokens, output_tokens FROM usage_events LIMIT 1";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.True(r.IsDBNull(0));
        Assert.True(r.IsDBNull(1));
    }

    [Fact]
    public void CountForHost_ReturnsOnlyMatchingHost()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        log.InsertOrIgnore(MakeEvent(host: "claude-code", hostEventId: "a"));
        log.InsertOrIgnore(MakeEvent(host: "claude-code", hostEventId: "b"));
        log.InsertOrIgnore(MakeEvent(host: "copilot-cli", hostEventId: "c"));

        Assert.Equal(2, log.CountForHost("claude-code"));
        Assert.Equal(1, log.CountForHost("copilot-cli"));
        Assert.Equal(0, log.CountForHost("unknown"));
    }

    // ----- ApplyMessages -------------------------------------------------

    private const long DayMs = 86_400_000;

    private static UsageMessage Message(
        string key, string[] lineIds, long ts = 10, int? input = 100, int? output = 50) =>
        new(MakeEvent(hostEventId: key, ts: ts, input: input, output: output), lineIds);

    private sealed record Row(string Host, string Id, long Ts, long? Input, long? CacheRead, long? Output);

    private static List<Row> Rows(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT host, host_event_id, ts, input_tokens, cache_read, output_tokens
FROM usage_events ORDER BY host, host_event_id";
        using var r = cmd.ExecuteReader();
        var rows = new List<Row>();
        while (r.Read())
        {
            rows.Add(new Row(
                r.GetString(0), r.GetString(1), r.GetInt64(2),
                r.IsDBNull(3) ? null : r.GetInt64(3),
                r.IsDBNull(4) ? null : r.GetInt64(4),
                r.IsDBNull(5) ? null : r.GetInt64(5)));
        }
        return rows;
    }

    private static void AddDailyTotal(
        Microsoft.Data.Sqlite.SqliteConnection conn, string host, long dayUtc)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO usage_daily (day_utc, host, session_count, turn_count) VALUES ($d, $h, 1, 1)";
        cmd.Parameters.AddWithValue("$d", dayUtc);
        cmd.Parameters.AddWithValue("$h", host);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Apply_StoredLineRows_CollapseToOneKeyedByMessage()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        log.InsertOrIgnore(MakeEvent(hostEventId: "u1", ts: 10, output: 2));
        log.InsertOrIgnore(MakeEvent(hostEventId: "u2", ts: 11, output: 40));
        var added = 0;

        var result = log.ApplyMessages(
            [Message("m1", ["u1", "u2"], ts: 10, output: 40)], _ => added++);

        var row = Assert.Single(Rows(conn));
        Assert.Equal("m1", row.Id);
        Assert.Equal(10, row.Ts);
        Assert.Equal(40, row.Output);
        Assert.Equal(new UsageApplyResult(Kept: 1, Removed: 1, Added: 0), result);
        Assert.Equal(0, added);
    }

    [Fact]
    public void Apply_KeyedRowLaterThanALineRow_LeavesTheEarliestUnderTheKey()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        log.InsertOrIgnore(MakeEvent(hostEventId: "u1", ts: 10, output: 2));
        log.InsertOrIgnore(MakeEvent(hostEventId: "m1", ts: 12, output: 40));

        // The scan saw less than the row about to be deleted holds.
        var result = log.ApplyMessages([Message("m1", ["u1"], ts: 10, output: 2)]);

        var row = Assert.Single(Rows(conn));
        Assert.Equal("m1", row.Id);
        Assert.Equal(10, row.Ts);
        Assert.Equal(40, row.Output);
        Assert.Equal(new UsageApplyResult(Kept: 1, Removed: 1, Added: 0), result);
    }

    [Fact]
    public void Apply_RowsUnderALaterFilesLineIds_AreNotAddedAgain()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        log.InsertOrIgnore(MakeEvent(hostEventId: "s9"));

        var result = log.ApplyMessages([Message("m1", ["p1", "s9"])]);

        Assert.Equal("m1", Assert.Single(Rows(conn)).Id);
        Assert.Equal(new UsageApplyResult(Kept: 1, Removed: 0, Added: 0), result);
    }

    [Fact]
    public void Apply_StoredRow_RaisesAndNeverLowers()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        log.InsertOrIgnore(MakeEvent(hostEventId: "m1", input: null, output: 40));

        log.ApplyMessages([Message("m1", [], input: null, output: 10)]);
        var row = Assert.Single(Rows(conn));
        Assert.Equal(40, row.Output);
        Assert.Null(row.Input);
        Assert.Null(row.CacheRead);

        log.ApplyMessages([Message("m1", [], input: 7, output: 50)]);
        row = Assert.Single(Rows(conn));
        Assert.Equal(50, row.Output);
        Assert.Equal(7, row.Input);

        log.ApplyMessages([Message("m1", [], input: null, output: null)]);
        row = Assert.Single(Rows(conn));
        Assert.Equal(50, row.Output);
        Assert.Equal(7, row.Input);
    }

    [Fact]
    public void Apply_RolledUpDay_AddsNothing()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        AddDailyTotal(conn, "claude-code", 3 * 86_400);
        var added = 0;

        var result = log.ApplyMessages(
            [Message("m1", ["u1"], ts: 4 * DayMs - 1)], _ => added++);

        Assert.Empty(Rows(conn));
        Assert.Equal(new UsageApplyResult(Kept: 0, Removed: 0, Added: 0), result);
        Assert.Equal(0, added);
    }

    [Fact]
    public void Apply_AnotherDayOrHostRolledUp_StillAdds()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        AddDailyTotal(conn, "claude-code", 3 * 86_400);
        AddDailyTotal(conn, "copilot-cli", 4 * 86_400);

        var result = log.ApplyMessages([Message("m1", ["u1"], ts: 4 * DayMs)]);

        Assert.Equal(1, result.Added);
        Assert.Single(Rows(conn));
    }

    [Fact]
    public void Apply_NewMessage_IsAddedOnce()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        var added = new List<UsageEvent>();
        var message = Message("m1", ["u1", "u2"]);

        var first = log.ApplyMessages([message], added.Add);
        var second = log.ApplyMessages([message], added.Add);

        Assert.Equal(new UsageApplyResult(Kept: 0, Removed: 0, Added: 1), first);
        Assert.Equal(new UsageApplyResult(Kept: 1, Removed: 0, Added: 0), second);
        Assert.Same(message.Event, Assert.Single(added));
        Assert.Equal("m1", Assert.Single(Rows(conn)).Id);
    }

    [Fact]
    public void Apply_OtherRows_AreUntouched()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        log.InsertOrIgnore(MakeEvent(hostEventId: "gone", ts: 1, output: 3));
        log.InsertOrIgnore(MakeEvent(host: "copilot-cli", hostEventId: "u1", ts: 2, output: 4));
        var before = Rows(conn);

        log.ApplyMessages([Message("m1", ["u1"])]);

        Assert.Equal(before, Rows(conn).Where(r => r.Id != "m1").ToList());
        Assert.Equal(3, Rows(conn).Count);
    }

    [Fact]
    public void Apply_QueueFailure_LeavesNoHalfWrittenMessage()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);

        Assert.Throws<InvalidOperationException>(() => log.ApplyMessages(
            [Message("m1", ["u1"])], _ => throw new InvalidOperationException("queue down")));

        Assert.Empty(Rows(conn));
        // The transaction is closed: the connection takes a new one.
        using var tx = conn.BeginTransaction();
    }

    [Fact]
    public void Apply_DiesInALaterBatch_RerunEndsTheSameAndQueuesOnce()
    {
        using var conn = OpenMigrated();
        var log = new UsageEventLog(conn);
        var queue = new SyncQueue(conn);
        var messages = Enumerable.Range(1, 250)
            .Select(i => Message($"m{i}", [$"u{i}"]))
            .ToList();
        var calls = 0;

        Assert.Throws<InvalidOperationException>(() => log.ApplyMessages(messages, e =>
        {
            if (++calls == 230) throw new InvalidOperationException("queue down");
            queue.Enqueue("usage", "push", null, e.HostEventId);
        }));

        Assert.Equal(200, Rows(conn).Count);
        Assert.Equal(200, queue.PendingCount());

        var result = log.ApplyMessages(
            messages, e => queue.Enqueue("usage", "push", null, e.HostEventId));

        Assert.Equal(new UsageApplyResult(Kept: 200, Removed: 0, Added: 50), result);
        Assert.Equal(250, Rows(conn).Count);
        Assert.Equal(250, queue.PendingCount());
    }

    // Every message runs this statement during session_start: a plan that
    // walks all of a host's rows instead of looking the ids up takes minutes
    // over a large history.
    [Theory]
    [InlineData(2)]
    [InlineData(30)]
    [InlineData(1000)]
    public void FindCopies_LooksTheIdsUpInTheUniqueIndex(int lineCount)
    {
        using var conn = OpenMigrated();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + UsageEventLog.FindCopiesSql(lineCount);
        cmd.Parameters.AddWithValue("$host", "claude-code");
        cmd.Parameters.AddWithValue("$key", "m1");
        for (var i = 0; i < lineCount; i++)
            cmd.Parameters.AddWithValue($"$line{i}", $"u{i}");

        var plan = new List<string>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read()) plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, step => step.Contains(
            "USING INDEX sqlite_autoindex_usage_events_1 (host=? AND host_event_id=?)"));
    }
}

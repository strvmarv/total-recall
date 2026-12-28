// src/TotalRecall.Infrastructure/Telemetry/UsageDailyRollup.cs
//
// Rolling aggregation — takes events older than the cutoff (default 30
// days), rounded down to the start of its UTC day so that a day is rolled
// up whole, groups them by (day_utc, host, model, project), adds each group
// to the day's total in usage_daily (or inserts the total when there is
// none), then deletes the source rows. A total is only ever added to, never
// replaced. Each day is one transaction, so that a partial failure doesn't
// leave a split state (some events rolled up but not deleted, or vice versa),
// a second run finds only the days left to add, and other connections can
// write between two days of a long history.
//
// model and project can be NULL, and NULLs are distinct in the composite
// PK, so rows are matched with IS and one key can hold several rows; a
// group is added to the lowest rowid of its key only.

using System;
using System.Threading;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Telemetry;

public sealed record UsageRollupResult(int EventsAggregated, int DailyRowsWritten);

public sealed class UsageDailyRollup
{
    private const long DayMs = 86_400_000;

    // The expiring events as one row per total. day_utc is stored as unix
    // seconds (start-of-day UTC) to match the schema comment; use integer
    // arithmetic on milliseconds to floor to the day.
    private const string ExpiringTotalsSql = @"
SELECT
  (ts / 86400000) * 86400 AS day_utc,
  host,
  model,
  COALESCE(project_repo, project_path) AS project,
  COUNT(DISTINCT session_id) AS session_count,
  COUNT(*) AS turn_count,
  SUM(input_tokens) AS input_tokens,
  SUM(
    CASE
      WHEN cache_creation_5m IS NULL AND cache_creation_1h IS NULL THEN NULL
      ELSE COALESCE(cache_creation_5m, 0) + COALESCE(cache_creation_1h, 0)
    END
  ) AS cache_creation_tokens,
  SUM(cache_read) AS cache_read_tokens,
  SUM(output_tokens) AS output_tokens
FROM usage_events
WHERE ts < $cutoff
GROUP BY day_utc, host, model, project";

    // COALESCE(a + b, a, b): the sum, else whichever side is known; NULL
    // only when both are ("we don't know" is not zero).
    private const string UpdateTotalsSql = @"
UPDATE usage_daily SET
  session_count = usage_daily.session_count + n.session_count,
  turn_count = usage_daily.turn_count + n.turn_count,
  input_tokens = COALESCE(
    usage_daily.input_tokens + n.input_tokens,
    usage_daily.input_tokens, n.input_tokens),
  cache_creation_tokens = COALESCE(
    usage_daily.cache_creation_tokens + n.cache_creation_tokens,
    usage_daily.cache_creation_tokens, n.cache_creation_tokens),
  cache_read_tokens = COALESCE(
    usage_daily.cache_read_tokens + n.cache_read_tokens,
    usage_daily.cache_read_tokens, n.cache_read_tokens),
  output_tokens = COALESCE(
    usage_daily.output_tokens + n.output_tokens,
    usage_daily.output_tokens, n.output_tokens)
FROM (" + ExpiringTotalsSql + @") AS n
WHERE usage_daily.rowid = (
  SELECT MIN(d.rowid) FROM usage_daily AS d
  WHERE d.day_utc = n.day_utc AND d.host = n.host
    AND d.model IS n.model AND d.project IS n.project)";

    private const string InsertTotalsSql = @"
INSERT INTO usage_daily
  (day_utc, host, model, project,
   session_count, turn_count,
   input_tokens, cache_creation_tokens, cache_read_tokens, output_tokens)
SELECT
  n.day_utc, n.host, n.model, n.project,
  n.session_count, n.turn_count,
  n.input_tokens, n.cache_creation_tokens, n.cache_read_tokens, n.output_tokens
FROM (" + ExpiringTotalsSql + @") AS n
WHERE NOT EXISTS (
  SELECT 1 FROM usage_daily AS d
  WHERE d.day_utc = n.day_utc AND d.host = n.host
    AND d.model IS n.model AND d.project IS n.project)";

    private readonly MsSqliteConnection _conn;
    private readonly WriteBreaks _breaks;

    public UsageDailyRollup(MsSqliteConnection conn, WriteBreaks? breaks = null)
    {
        ArgumentNullException.ThrowIfNull(conn);
        _conn = conn;
        _breaks = breaks ?? new WriteBreaks();
    }

    /// <summary>
    /// Roll up all events older than the start of cutoffMs's UTC day into
    /// usage_daily, then delete them from usage_events. Returns (events
    /// aggregated, daily rows updated or inserted). Cancelling takes effect
    /// between two days and keeps the days done.
    /// </summary>
    public UsageRollupResult RollupOlderThan(long cutoffMs, CancellationToken ct = default)
    {
        cutoffMs -= cutoffMs % DayMs;

        int events = 0, dailyRows = 0;
        while (OldestEventMs() is { } oldest && oldest < cutoffMs)
        {
            _breaks.WaitForTurn(ct);
            var day = RollupBefore(oldest - oldest % DayMs + DayMs);
            _breaks.Wrote();
            events += day.EventsAggregated;
            dailyRows += day.DailyRowsWritten;
        }
        return new UsageRollupResult(events, dailyRows);
    }

    private long? OldestEventMs()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT MIN(ts) FROM usage_events";
        return cmd.ExecuteScalar() as long?;
    }

    /// <summary>One transaction over the events before the start of a UTC day.</summary>
    private UsageRollupResult RollupBefore(long cutoffMs)
    {
        // IMMEDIATE tx so the reserved lock is taken before the count SELECT.
        // DEFERRED would allow a concurrent writer to slip an event between the
        // count and the writes, which the trailing DELETE would then wipe.
        using var tx = _conn.BeginTransaction(System.Data.IsolationLevel.Serializable);

        int eventCount;
        using (var countCmd = _conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*) FROM usage_events WHERE ts < $cutoff";
            countCmd.Parameters.AddWithValue("$cutoff", cutoffMs);
            eventCount = (int)(long)countCmd.ExecuteScalar()!;
        }

        if (eventCount == 0)
        {
            tx.Commit();
            return new UsageRollupResult(0, 0);
        }

        // Add to the totals that exist first, then insert the missing ones:
        // the other way round would add each new total to itself.
        int dailyRows;
        using (var updCmd = _conn.CreateCommand())
        {
            updCmd.Transaction = tx;
            updCmd.CommandText = UpdateTotalsSql;
            updCmd.Parameters.AddWithValue("$cutoff", cutoffMs);
            dailyRows = updCmd.ExecuteNonQuery();
        }
        using (var insCmd = _conn.CreateCommand())
        {
            insCmd.Transaction = tx;
            insCmd.CommandText = InsertTotalsSql;
            insCmd.Parameters.AddWithValue("$cutoff", cutoffMs);
            dailyRows += insCmd.ExecuteNonQuery();
        }

        // Delete the source events
        using (var delCmd = _conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM usage_events WHERE ts < $cutoff";
            delCmd.Parameters.AddWithValue("$cutoff", cutoffMs);
            delCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return new UsageRollupResult(eventCount, dailyRows);
    }
}

// src/TotalRecall.Infrastructure/Telemetry/UsageEventLog.cs
//
// Writer/reader for the usage_events table. Mirrors the existing
// RetrievalEventLog pattern: thin wrapper around a borrowed (non-owning)
// SqliteConnection. Write path uses INSERT OR IGNORE against the
// UNIQUE (host, host_event_id) constraint so repeated indexer passes
// on overlapping transcript files are safe. Hosts that are read as whole
// messages write through ApplyMessages instead, which also matches rows
// stored earlier under a single transcript line's id.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Usage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using MsSqliteException = Microsoft.Data.Sqlite.SqliteException;

namespace TotalRecall.Infrastructure.Telemetry;

/// <summary>
/// What <see cref="UsageEventLog.ApplyMessages"/> did: messages that already
/// had a row (one is kept), the extra rows deleted, and rows added.
/// </summary>
public sealed record UsageApplyResult(int Kept, int Removed, int Added);

public sealed class UsageEventLog
{
    private const int ApplyBatchSize = 200;

    // The token columns, in the order TokensOf lists an event's values.
    private const string TokenColumns =
        "input_tokens, cache_creation_5m, cache_creation_1h, cache_read, output_tokens";

    private readonly MsSqliteConnection _conn;
    private readonly WriteBreaks _breaks;

    public UsageEventLog(MsSqliteConnection conn, WriteBreaks? breaks = null)
    {
        ArgumentNullException.ThrowIfNull(conn);
        _conn = conn;
        _breaks = breaks ?? new WriteBreaks();
    }

    /// <summary>
    /// INSERT OR IGNORE a new usage_events row. Returns 1 on success,
    /// 0 if the (host, host_event_id) pair already existed.
    /// </summary>
    public int InsertOrIgnore(UsageEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
INSERT OR IGNORE INTO usage_events
  (host, host_event_id, session_id, interaction_id, turn_index, ts,
   project_path, project_repo, project_branch, project_commit,
   model,
   input_tokens, cache_creation_5m, cache_creation_1h, cache_read, output_tokens,
   service_tier, server_tool_use_json, host_request_id)
VALUES
  ($host, $heid, $sid, $iid, $ti, $ts,
   $pp, $pr, $pb, $pc,
   $model,
   $it, $cc5, $cc1, $cr, $ot,
   $st, $stu, $hrid)";

        cmd.Parameters.AddWithValue("$host", evt.Host);
        cmd.Parameters.AddWithValue("$heid", evt.HostEventId);
        cmd.Parameters.AddWithValue("$sid", evt.SessionId);
        cmd.Parameters.AddWithValue("$iid", (object?)evt.InteractionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ti", (object?)evt.TurnIndex ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", evt.TimestampMs);
        cmd.Parameters.AddWithValue("$pp", (object?)evt.ProjectPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pr", (object?)evt.ProjectRepo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pb", (object?)evt.ProjectBranch ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pc", (object?)evt.ProjectCommit ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)evt.Model ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$it", (object?)evt.InputTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cc5", (object?)evt.CacheCreation5m ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cc1", (object?)evt.CacheCreation1h ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cr", (object?)evt.CacheRead ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ot", (object?)evt.OutputTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$st", (object?)evt.ServiceTier ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$stu", (object?)evt.ServerToolUseJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hrid", (object?)evt.HostRequestId ?? DBNull.Value);

        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Write messages so that each has one row. The rows stored under a
    /// message's key or under any of its line ids are copies of it: the
    /// earliest stays, keyed by the message, with each token field the largest
    /// that any copy or the message has, and the others are deleted. A message
    /// with no row is added, unless its host's day is already rolled up, and
    /// <paramref name="onAdded"/> is called for it. Messages are written in
    /// batches, each in one write transaction with what onAdded writes on this
    /// connection; a failure undoes the batch and keeps the earlier ones, and
    /// so does cancelling, which takes effect between two batches. A long
    /// series of batches pauses for other writers.
    /// </summary>
    public UsageApplyResult ApplyMessages(
        IReadOnlyList<UsageMessage> messages, Action<UsageEvent>? onAdded = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        int kept = 0, removed = 0, added = 0;
        for (var start = 0; start < messages.Count; start += ApplyBatchSize)
        {
            var end = Math.Min(start + ApplyBatchSize, messages.Count);
            _breaks.WaitForTurn(ct);

            // SQL commands, not BeginTransaction(): onAdded writes on this
            // connection with commands that carry no Transaction, which a
            // SqliteTransaction would make Microsoft.Data.Sqlite reject.
            Execute("BEGIN IMMEDIATE");
            try
            {
                for (var i = start; i < end; i++)
                {
                    var message = messages[i];
                    var rows = FindCopies(message);
                    if (rows.Count > 0)
                    {
                        removed += Collapse(message.Event, rows);
                        kept++;
                    }
                    else if (!IsRolledUp(message.Event) && InsertOrIgnore(message.Event) == 1)
                    {
                        onAdded?.Invoke(message.Event);
                        added++;
                    }
                }
                Execute("COMMIT");
            }
            catch
            {
                // SQLite ends the transaction itself on some errors; the
                // first error is the one to report.
                try { Execute("ROLLBACK"); }
                catch (MsSqliteException) { }
                throw;
            }
            _breaks.Wrote();
        }

        return new UsageApplyResult(kept, removed, added);
    }

    private readonly record struct StoredRow(long Id, long?[] Tokens);

    /// <summary>The rows stored for a message, earliest first.</summary>
    private List<StoredRow> FindCopies(UsageMessage message)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = FindCopiesSql(message.LineIds.Count);
        cmd.Parameters.AddWithValue("$host", message.Event.Host);
        cmd.Parameters.AddWithValue("$key", message.Event.HostEventId);
        for (var i = 0; i < message.LineIds.Count; i++)
            cmd.Parameters.AddWithValue(LineParameter(i), message.LineIds[i]);

        using var reader = cmd.ExecuteReader();
        var rows = new List<StoredRow>();
        while (reader.Read())
        {
            var tokens = new long?[5];
            for (var i = 0; i < tokens.Length; i++)
                tokens[i] = reader.IsDBNull(i + 1) ? null : reader.GetInt64(i + 1);
            rows.Add(new StoredRow(reader.GetInt64(0), tokens));
        }
        return rows;
    }

    private static string LineParameter(int i) =>
        "$line" + i.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The statement behind FindCopies, for $host, $key and $line0 upwards.
    /// The + keeps SQLite from using the (host, ts) index for the order: it
    /// would then read all of the host's rows for every message.
    /// </summary>
    internal static string FindCopiesSql(int lineCount)
    {
        var ids = new StringBuilder("$key");
        for (var i = 0; i < lineCount; i++)
            ids.Append(',').Append(LineParameter(i));
        return $"SELECT id, {TokenColumns} FROM usage_events " +
            $"WHERE host = $host AND host_event_id IN ({ids}) ORDER BY +ts, id";
    }

    /// <summary>Keep the first row for the message and delete the rest.</summary>
    private int Collapse(UsageEvent evt, List<StoredRow> rows)
    {
        var tokens = TokensOf(evt);
        foreach (var row in rows)
        {
            for (var i = 0; i < tokens.Length; i++)
                tokens[i] = Larger(tokens[i], row.Tokens[i]);
        }

        // Delete before re-keying: one of the copies may already hold the key.
        for (var i = 1; i < rows.Count; i++)
        {
            using var delete = _conn.CreateCommand();
            delete.CommandText = "DELETE FROM usage_events WHERE id = $id";
            delete.Parameters.AddWithValue("$id", rows[i].Id);
            delete.ExecuteNonQuery();
        }

        using var update = _conn.CreateCommand();
        update.CommandText = @"
UPDATE usage_events SET
  host_event_id = $heid,
  input_tokens = $it, cache_creation_5m = $cc5, cache_creation_1h = $cc1,
  cache_read = $cr, output_tokens = $ot
WHERE id = $id";
        update.Parameters.AddWithValue("$heid", evt.HostEventId);
        update.Parameters.AddWithValue("$it", (object?)tokens[0] ?? DBNull.Value);
        update.Parameters.AddWithValue("$cc5", (object?)tokens[1] ?? DBNull.Value);
        update.Parameters.AddWithValue("$cc1", (object?)tokens[2] ?? DBNull.Value);
        update.Parameters.AddWithValue("$cr", (object?)tokens[3] ?? DBNull.Value);
        update.Parameters.AddWithValue("$ot", (object?)tokens[4] ?? DBNull.Value);
        update.Parameters.AddWithValue("$id", rows[0].Id);
        update.ExecuteNonQuery();

        return rows.Count - 1;
    }

    private static long?[] TokensOf(UsageEvent evt) =>
        [evt.InputTokens, evt.CacheCreation5m, evt.CacheCreation1h, evt.CacheRead, evt.OutputTokens];

    /// <summary>The larger value; null only when both are.</summary>
    private static long? Larger(long? a, long? b) =>
        a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    /// <summary>True when the event's host has a total for its UTC day.</summary>
    private bool IsRolledUp(UsageEvent evt)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM usage_daily WHERE host = $host AND day_utc = $day LIMIT 1";
        cmd.Parameters.AddWithValue("$host", evt.Host);
        cmd.Parameters.AddWithValue("$day", evt.TimestampMs / 86_400_000 * 86_400);
        return cmd.ExecuteScalar() is not null;
    }

    private void Execute(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Count of rows for the given host (debug/verbose CLI output).</summary>
    public int CountForHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM usage_events WHERE host = $h";
        cmd.Parameters.AddWithValue("$h", host);
        return (int)(long)cmd.ExecuteScalar()!;
    }
}

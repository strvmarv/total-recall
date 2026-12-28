using System;
using System.Threading;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Ingestion;

/// <summary>Who takes the lock and by which clock; the defaults are this process and the real clock.</summary>
public sealed record DocsLockOptions(
    string? Machine = null, int? Pid = null, Func<string, int, bool>? IsAlive = null, TimeProvider? Time = null);

/// <summary>
/// The right to import knowledge into one database, held by one importer at a time. <c>import_log</c> cannot keep two
/// apart: it is asked before the slow embedding, when both still find the file missing.
///
/// The lock is a <c>_meta</c> row that is renewed while held. A taker on the holder's machine replaces it as soon as
/// the holder's process is gone. A taker on another machine cannot tell, and no taker can tell that a holder hangs or
/// sleeps: there the row is replaced after ten minutes without renewal. Such a holder can wake up after another took
/// over, so holding this object proves nothing: whoever stores must ask <see cref="IsHeldIn"/> inside the transaction
/// that stores.
/// </summary>
public sealed class DocsLock : IDisposable
{
    public const string MetaKey = "docs_import_lock";
    public static readonly TimeSpan RenewEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Bounds a renewal's wait for the write lock, and with it that of a <see cref="Dispose"/> behind it. The default
    /// timeout is not used because the driver would go on retrying for 30 seconds.
    /// </summary>
    private const int BusyTimeoutMs = 4000;

    private readonly object _gate = new();
    private readonly MsSqliteConnection _conn; // used under _gate only
    private readonly string _machine;
    private readonly int _pid;
    private readonly string _token;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private bool _disposed;

    private DocsLock(MsSqliteConnection conn, string machine, int pid, string token, TimeProvider time)
    {
        _conn = conn;
        _machine = machine;
        _pid = pid;
        _token = token;
        _time = time;
        lock (_gate)
            _timer = time.CreateTimer(static self => ((DocsLock)self!).Renew(), this, RenewEvery, RenewEvery);
    }

    /// <summary>
    /// Takes the lock, or returns null when another live holder has it, one in this process included. Throws when the
    /// database cannot be opened or stays busy.
    /// </summary>
    public static DocsLock? TryAcquire(string dbPath, DocsLockOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dbPath);
        var machine = options?.Machine ?? Environment.MachineName;
        var pid = options?.Pid ?? Environment.ProcessId;
        var isAlive = options?.IsAlive ?? TranscriptEmbedWorker.ProcessIsAlive;
        var time = options?.Time ?? TimeProvider.System;
        var token = Guid.NewGuid().ToString("N");

        var conn = SqliteConnection.Open(dbPath, pooling: false, busyTimeoutMs: BusyTimeoutMs);
        DocsLock? taken = null;
        try
        {
            if (TryTake(conn, machine, pid, token, isAlive, time))
                taken = new DocsLock(conn, machine, pid, token, time);
            return taken;
        }
        finally
        {
            if (taken is null) conn.Dispose();
        }
    }

    /// <summary>Reads, decides and writes under one write lock: two servers that start together both ask at once.</summary>
    private static bool TryTake(
        MsSqliteConnection conn, string machine, int pid, string token, Func<string, int, bool> isAlive, TimeProvider time)
    {
        using var tx = conn.BeginTransaction(deferred: false);
        var now = time.GetUtcNow();
        if (Read(conn, tx) is { } value
            && LeaseValue.TryParse(value, out var holder)
            && !holder.IsStale(now)
            && (!string.Equals(holder.Machine, machine, StringComparison.Ordinal)
                || isAlive(holder.Machine, holder.Pid)))
        {
            return false;
        }
        Write(conn, tx, new LeaseValue(machine, pid, token, now.ToUnixTimeMilliseconds()));
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Whether the lock is still this one's. Asked in a transaction that has the write lock, the answer holds until
    /// that transaction ends. A row that went stale but that nobody took is still ours.
    /// </summary>
    public bool IsHeldIn(SqliteStoreTransaction tx)
    {
        ArgumentNullException.ThrowIfNull(tx);
        return IsOurs(tx.Connection, tx.Transaction);
    }

    /// <summary>
    /// Dates the row anew. False means the lock is lost for good (or was disposed), and the renewals stop. A renewal
    /// that fails, for example on a busy database, is not a loss: it is logged, answers true, and the next tick tries
    /// again. Never throws, because it runs on a timer, where an exception would end the process.
    /// </summary>
    internal bool Renew()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                using var tx = _conn.BeginTransaction(deferred: false);
                if (!IsOurs(_conn, tx))
                {
                    _timer.Dispose();
                    return false;
                }
                // The clock is read after the wait for the write lock.
                Write(_conn, tx, new LeaseValue(_machine, _pid, _token, _time.GetUtcNow().ToUnixTimeMilliseconds()));
                tx.Commit();
            }
            catch (Exception ex)
            {
                ExceptionLogger.LogChain("[total-recall] could not renew the docs lock; trying again in a minute", ex);
            }
            return true;
        }
    }

    /// <summary>
    /// Stops renewing and gives the lock back. When the row cannot be removed that is logged, and the row expires by
    /// itself: for a taker on this machine as soon as this process ends, else after ten minutes.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            try
            {
                using var tx = _conn.BeginTransaction(deferred: false);
                if (IsOurs(_conn, tx))
                {
                    using var cmd = Command(_conn, tx, "DELETE FROM _meta WHERE key = $k");
                    // Not retried when it fails: the row then blocks importers for at most ten minutes, which is
                    // accepted.
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (Exception ex)
            {
                ExceptionLogger.LogChain("[total-recall] could not release the docs lock", ex);
            }
            finally
            {
                _conn.Dispose();
            }
        }
    }

    private bool IsOurs(MsSqliteConnection conn, SqliteTransaction tx) =>
        Read(conn, tx) is { } value
        && LeaseValue.TryParse(value, out var holder)
        && string.Equals(holder.Token, _token, StringComparison.Ordinal);

    private static string? Read(MsSqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = Command(conn, tx, "SELECT value FROM _meta WHERE key = $k");
        return cmd.ExecuteScalar() as string;
    }

    private static void Write(MsSqliteConnection conn, SqliteTransaction tx, LeaseValue lease)
    {
        using var cmd = Command(conn, tx,
            "INSERT INTO _meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value");
        cmd.Parameters.AddWithValue("$v", lease.Format());
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Command(MsSqliteConnection conn, SqliteTransaction tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$k", MetaKey);
        return cmd;
    }
}

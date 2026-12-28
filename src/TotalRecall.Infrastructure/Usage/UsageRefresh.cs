// src/TotalRecall.Infrastructure/Usage/UsageRefresh.cs
//
// Token usage is imported behind session_start; a running server imports Claude
// Code's again every Interval (#198). UsageRefreshPass is one such import and
// UsageRefreshScheduler the timer around it: the first pass one interval after
// Start, the host read at every tick, one pass at a time. A successful pass
// prints nothing, and neither Start, the loop nor Dispose throws.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;

namespace TotalRecall.Infrastructure.Usage;

/// <summary>One import of one host's usage, on a database connection of its own.</summary>
public static class UsageRefreshPass
{
    /// <summary>
    /// Imports <paramref name="importer"/>'s new usage into the database at <paramref name="dbPath"/>,
    /// which must already be migrated. No rollup. With <paramref name="queueForCortex"/> each newly
    /// stored event is queued on the same connection, inside the import's write transaction.
    /// </summary>
    public static async Task RunAsync(
        string dbPath, IUsageImporter importer, bool queueForCortex, TextWriter errors, CancellationToken ct)
    {
        using var conn = Storage.SqliteConnection.Open(dbPath);
        var indexer = new UsageIndexer(
            [importer],
            new UsageEventLog(conn),
            new UsageWatermarkStore(conn),
            errors,
            syncQueue: queueForCortex ? new SyncQueue(conn) : null,
            quiet: true);
        await indexer.RunAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Runs the pass on a timer while the session's host is Claude Code.</summary>
public sealed class UsageRefreshScheduler : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    private const string ClaudeCodeHost = "claude-code";

    private readonly Func<string?> _host;
    private readonly Func<CancellationToken, Task> _pass;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TextWriter? _errors;

    // never disposed, so a loop that outlives Dispose's wait can still use its token
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task? _loop;
    private bool _disposed;

    public UsageRefreshScheduler(
        Func<string?> host,
        Func<CancellationToken, Task> pass,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TextWriter? errors = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(pass);
        _host = host;
        _pass = pass;
        _delay = delay ?? ((t, c) => Task.Delay(t, c));
        _errors = errors;
    }

    /// <summary>The loop; complete until <see cref="Start"/>.</summary>
    public Task Completion
    {
        get { lock (_gate) return _loop ?? Task.CompletedTask; }
    }

    /// <summary>Starts the loop and returns at once. Does nothing when already started or disposed.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _loop is not null) return;
            var token = _cts.Token;
            _loop = Task.Run(() => LoopAsync(token));
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (true)
        {
            // outside the tick's try: a delay that fails otherwise faults the loop instead of spinning it
            try
            {
                await _delay(Interval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (token.IsCancellationRequested) return;

            try
            {
                if (_host() == ClaudeCodeHost)
                    await _pass(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    ExceptionLogger.LogChain(_errors ?? Console.Error, "total-recall: usage refresh failed", ex);
                }
                catch
                {
                    // nowhere left to report it
                }
            }
        }
    }

    /// <summary>Cancels the loop, then waits for it at most five seconds. Never throws; a second call returns at once.</summary>
    public void Dispose()
    {
        Task? loop;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            loop = _loop;
        }

        try
        {
            _cts.Cancel();
            if (loop is not null)
                Task.WhenAny(loop, _delay(ShutdownWait, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch
        {
            // shutdown is best effort
        }
    }
}

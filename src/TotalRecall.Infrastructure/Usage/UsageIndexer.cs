// src/TotalRecall.Infrastructure/Usage/UsageIndexer.cs
//
// Orchestrator: iterates registered IUsageImporter adapters, streams
// their events into UsageEventLog, and advances per-host watermarks
// on success. Runs in the loader session_start starts, and again from UsageRefreshPass while
// a session is open.
//
// A host read as whole messages (IMessageUsageImporter) is written with
// UsageEventLog.ApplyMessages. Its first pass reads every transcript,
// which corrects the rows stored once per line before, and the daily
// rollup waits until that pass has finished.
//
// Failure isolation: per-host exceptions are caught, logged via the
// existing ExceptionLogger pattern, and DO NOT advance the watermark
// for that host — the next run retries cleanly. Other hosts
// continue scanning. This matches SessionLifecycle's existing "don't
// block session init on a single importer failure" policy.
// A run with a failed scan rolls nothing up: the retry reads the same
// events again, and only their stored rows stop them counting twice.
//
// quiet (the timer refresh, UsageRefreshPass) drops the progress lines;
// files that could not be read and failures are still written.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;

namespace TotalRecall.Infrastructure.Usage;

public sealed class UsageIndexer
{
    private readonly IReadOnlyList<IUsageImporter> _importers;
    private readonly UsageEventLog _eventLog;
    private readonly UsageWatermarkStore _watermarks;
    private readonly TextWriter _stderr;
    private readonly UsageDailyRollup? _rollup;
    private readonly int _retentionDays;
    private readonly SyncQueue? _syncQueue;
    private readonly bool _quiet;
    private readonly WriteBreaks _breaks;

    // Sentinel host used to store the global rollup watermark in the
    // usage_watermarks table — avoids adding a separate singleton table.
    private const string RollupHostKey = "__rollup__";

    // Sentinel host, one per message importer: its watermark, and by
    // existing the record that the one-time repair ran. Older versions know
    // only the plain host row, so they cannot move this one.
    private const string RepairKeyPrefix = "__repair__:";

    public UsageIndexer(
        IReadOnlyList<IUsageImporter> importers,
        UsageEventLog eventLog,
        UsageWatermarkStore watermarks,
        TextWriter? stderr = null,
        UsageDailyRollup? rollup = null,
        int retentionDays = 30,
        SyncQueue? syncQueue = null,
        bool quiet = false,
        WriteBreaks? breaks = null)
    {
        ArgumentNullException.ThrowIfNull(importers);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(watermarks);
        _importers = importers;
        _eventLog = eventLog;
        _watermarks = watermarks;
        _stderr = stderr ?? Console.Error;
        _rollup = rollup;
        _retentionDays = retentionDays;
        _syncQueue = syncQueue;
        _quiet = quiet;
        _breaks = breaks ?? new WriteBreaks();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var scanFailed = false;
        foreach (var importer in _importers)
        {
            if (!importer.Detect()) continue;

            try
            {
                if (importer is IMessageUsageImporter messageImporter)
                    await IndexMessagesAsync(messageImporter, ct).ConfigureAwait(false);
                else
                    await IndexEventsAsync(importer, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Propagate cooperative cancellation cleanly — do NOT log as "scan
                // failed" and do NOT continue to the next importer. Callers that
                // cancel expect RunAsync to unwind promptly (e.g., on shutdown).
                throw;
            }
            catch (Exception ex)
            {
                scanFailed = true;
                ExceptionLogger.LogChain(
                    _stderr,
                    $"total-recall: usage indexer: {importer.HostName} scan failed",
                    ex);
                // other hosts still run; watermark for this host stays put
            }
        }

        // Daily rollup — at most once per 24h. Watermark stored against
        // the sentinel "__rollup__" host key in usage_watermarks.
        // Skipped without recording it, so the next run tries again.
        if (_rollup is not null && !scanFailed)
        {
            var lastRollup = _watermarks.GetLastRollupAt(RollupHostKey);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var cadenceMs = 24L * 60 * 60 * 1000;
            if (lastRollup == 0 || nowMs - lastRollup >= cadenceMs)
            {
                try
                {
                    // Copies must not be rolled into a total for good.
                    if (!RepairPending())
                    {
                        var cutoff = DateTimeOffset.UtcNow
                            .AddDays(-_retentionDays).ToUnixTimeMilliseconds();
                        var result = _rollup.RollupOlderThan(cutoff, ct);
                        _watermarks.SetLastRollupAt(RollupHostKey, nowMs);
                        if (result.EventsAggregated > 0)
                        {
                            Progress(
                                $"total-recall: usage rollup: {result.EventsAggregated} raw events " +
                                $"aged past cutoff, consolidated into {result.DailyRowsWritten} daily rows");
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ExceptionLogger.LogChain(
                        _stderr, "total-recall: usage rollup failed", ex);
                }
            }
        }
    }

    private bool RepairPending() =>
        _importers.Any(i => i is IMessageUsageImporter
            && i.Detect()
            && _watermarks.GetLastIndexedTsOrNull(RepairKeyPrefix + i.HostName) is null);

    private async Task IndexMessagesAsync(IMessageUsageImporter importer, CancellationToken ct)
    {
        var repairKey = RepairKeyPrefix + importer.HostName;
        var recorded = _watermarks.GetLastIndexedTsOrNull(repairKey);

        var scan = await importer.ScanMessagesAsync(recorded ?? 0, ct).ConfigureAwait(false);
        foreach (var path in scan.UnreadableFiles)
            _stderr.WriteLine($"total-recall: usage indexer: could not read {path}");

        var result = _eventLog.ApplyMessages(
            scan.Messages, _syncQueue is null ? null : Enqueue, ct);

        // Only older versions read the plain row. It moves forward only, so
        // that they do not read old lines again.
        _watermarks.SetLastIndexedTs(
            importer.HostName,
            Math.Max(_watermarks.GetLastIndexedTs(importer.HostName), scan.NextWatermarkMs));
        // Last: writing it records that the pass finished.
        _watermarks.SetLastIndexedTs(repairKey, scan.NextWatermarkMs);

        if (recorded is null)
        {
            Progress(
                $"total-recall: usage repair: kept {result.Kept}, removed {result.Removed}, " +
                $"added {result.Added} rows");
        }
        else if (result.Added > 0)
        {
            Progress(
                $"total-recall: usage indexer: scanned {result.Added} new events from {importer.HostName}");
        }
    }

    private async Task IndexEventsAsync(IUsageImporter importer, CancellationToken ct)
    {
        var since = _watermarks.GetLastIndexedTs(importer.HostName);
        var newMax = since;
        var inserted = 0;

        await foreach (var evt in importer.ScanAsync(since, ct).ConfigureAwait(false))
        {
            // Only newly-inserted rows (not dedup hits) are enqueued so
            // cortex never sees duplicates from a replayed scan.
            _breaks.WaitForTurn(ct);
            if (_eventLog.InsertOrIgnore(evt) == 1 && _syncQueue is not null)
                Enqueue(evt);
            _breaks.Wrote();
            if (evt.TimestampMs > newMax) newMax = evt.TimestampMs;
            inserted++;
        }

        if (newMax > since)
        {
            _watermarks.SetLastIndexedTs(importer.HostName, newMax);
        }

        if (inserted > 0)
        {
            Progress(
                $"total-recall: usage indexer: scanned {inserted} new events from {importer.HostName}");
        }
    }

    private void Progress(string line)
    {
        if (!_quiet) _stderr.WriteLine(line);
    }

    /// <summary>Side-channel: push a newly added event upstream to cortex.</summary>
    private void Enqueue(UsageEvent evt) =>
        _syncQueue!.Enqueue(
            entityType: "usage",
            operation: "push",
            entityId: null,
            payload: UsageSyncPayload.Event(evt));
}

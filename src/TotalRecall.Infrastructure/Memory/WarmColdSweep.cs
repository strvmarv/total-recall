using System;
using System.Collections.Generic;
using System.Globalization;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;

namespace TotalRecall.Infrastructure.Memory;

/// <summary>
/// Moves idle, never-searched warm memories to cold and saves every warm memory's current decay score
/// (#257). Runs at most once per <c>warm_sweep_interval_days</c>; the last completed run is kept in
/// <c>_meta</c>.
/// </summary>
public sealed class WarmColdSweep
{
    /// <summary>The <c>_meta</c> key holding when the last pass completed (Unix ms).</summary>
    public const string LastRunKey = "warm_cold_sweep_last_run";

    private readonly IStore _store;
    private readonly ITierMaintenance _maintenance;
    private readonly IMetaStore _meta;
    private readonly Func<CompactionLogEntry, string>? _log;
    private readonly Core.Config.CompactionConfig _config;
    private readonly int _coldDecayDays;
    private readonly Func<long> _nowMs;
    private readonly VectorRepair? _repair;
    private readonly Func<bool>? _reembedUnfinished;

    public WarmColdSweep(
        IStore store,
        ITierMaintenance maintenance,
        IMetaStore meta,
        Func<CompactionLogEntry, string>? log,
        Core.Config.CompactionConfig config,
        int coldDecayDays,
        Func<long>? nowMs = null,
        VectorRepair? repair = null,
        Func<bool>? reembedUnfinished = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(maintenance);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(config);
        _store = store;
        _maintenance = maintenance;
        _meta = meta;
        _log = log;
        _config = config;
        _coldDecayDays = coldDecayDays;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _repair = repair;
        _reembedUnfinished = reembedUnfinished;
    }

    /// <summary>Restore missing vectors (every call), then move what has gone cold (when due).</summary>
    /// <returns>How many memories moved to cold; 0 when the sweep is not due.</returns>
    public int Run(string sessionId, string configSnapshotId)
    {
        // A row moved while a re-embed runs could be left behind its cursor with an old vector.
        if (_reembedUnfinished?.Invoke() == true) return 0;
        // The repair failing must not keep the sweep from running.
        try { _repair?.Run(); }
        catch (Exception ex) { Console.Error.WriteLine($"total-recall: vector repair failed: {ex.Message}"); }

        var now = _nowMs();
        if (!IsDue(now)) return 0;

        var moved = 0;
        var failed = false;
        foreach (var entry in _store.List(Tier.Warm, ContentType.Memory))
        {
            // Each entry on its own: a busy database or a concurrent delete must not stop the others.
            try
            {
                var score = Decay.calculateDecayScore(
                    entry.LastAccessedAt, entry.AccessCount, entry.EntryType, now,
                    Decay.decayConstantHours(entry.EntryType, _config));
                _maintenance.SetDecayScore(Tier.Warm, ContentType.Memory, entry.Id, score);

                if (!Decay.shouldGoCold(
                        entry.LastAccessedAt, entry.AccessCount, score,
                        _coldDecayDays, _config.WarmThreshold, now))
                    continue;

                // A search since the list was read keeps the entry warm.
                if (!_maintenance.MoveForMaintenance(
                        Tier.Warm, Tier.Cold, ContentType.Memory, entry.Id,
                        entry.AccessCount, entry.LastAccessedAt))
                    continue;
                moved++;
                Log(new CompactionLogEntry(
                    SessionId: sessionId,
                    SourceTier: "warm",
                    TargetTier: "cold",
                    SourceEntryIds: [entry.Id],
                    TargetEntryId: entry.Id,
                    DecayScores: new Dictionary<string, double> { [entry.Id] = score },
                    Reason: "warm_sweep_decay",
                    ConfigSnapshotId: configSnapshotId));
            }
            catch (Exception ex)
            {
                failed = true;
                Console.Error.WriteLine($"total-recall: warm-to-cold sweep skipped {entry.Id}: {ex.Message}");
            }
        }

        // An incomplete pass is not recorded, so the next session start tries again.
        if (!failed) _meta.SetMeta(LastRunKey, now.ToString(CultureInfo.InvariantCulture));
        return moved;
    }

    // The move is already committed and the next pass will not list the entry, so the row is tried twice.
    private void Log(CompactionLogEntry entry)
    {
        for (var attempt = 1; _log is not null && attempt <= 2; attempt++)
        {
            try { _log(entry); return; }
            catch (Exception ex) when (attempt == 2)
            {
                Console.Error.WriteLine($"total-recall: a move to cold was not logged: {ex.Message}");
            }
            catch (Exception) { }
        }
    }

    private bool IsDue(long now)
    {
        if (!long.TryParse(_meta.GetMeta(LastRunKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var last))
            return true;
        // A clock that moved backwards must not park the sweep in the future.
        return last > now || now - last >= _config.WarmSweepIntervalDays * 24L * 60L * 60L * 1000L;
    }
}

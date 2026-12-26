using System.Globalization;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>What a sync run is doing now.</summary>
public enum SyncPhase
{
    Idle,
    Lock,
    Check,
    Fetch,
    Apply,
}

/// <summary>
/// One consistent reading of <see cref="SyncProgress"/>. <see cref="Done"/>, <see cref="Total"/> and
/// <see cref="BytesReceived"/> belong to the stage that is running and are 0 when it has not reported them.
/// </summary>
public readonly record struct SyncProgressSnapshot(
    SyncPhase Phase, long Done, long Total, long BytesReceived, DateTimeOffset LastProgressAt);

/// <summary>
/// The progress of one sync run (#183): the writer side reports phases and counts, a reader on any thread takes a
/// <see cref="Snapshot"/>. While a stage with a total runs, at most one line per interval goes to the report action,
/// the first no sooner than one interval after the stage began; ending a stage prints nothing. The lines carry no
/// prefix: the report action adds it.
/// </summary>
public sealed class SyncProgress
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<string>? _report;
    private readonly TimeSpan _minInterval;

    private SyncPhase _phase = SyncPhase.Idle;
    private string _stage = "";
    private long _done;
    private long _total;
    private long _bytes;
    private DateTimeOffset _lastProgressAt;
    private DateTimeOffset _lastLineAt;

    public SyncProgress(Func<DateTimeOffset> clock, Action<string>? report = null, TimeSpan? minInterval = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _report = report;
        _minInterval = minInterval ?? DefaultInterval;
        _lastProgressAt = _lastLineAt = clock();
    }

    /// <summary>A run starts: nothing of the previous one is left.</summary>
    public void Begin() => Reset(SyncPhase.Idle, "");

    /// <summary>A stage starts: its counters are 0. <paramref name="stage"/> is the name its lines start with.</summary>
    public void Enter(SyncPhase phase, string stage) => Reset(phase, stage);

    /// <summary>The run is over, however it ended.</summary>
    public void End() => Reset(SyncPhase.Idle, "");

    public void Counted(long done, long total) => Advance(done, total, null);

    public void Bytes(long received) => Advance(null, null, received);

    /// <summary>
    /// One segment of `git fetch --progress` standard error. A part the line does not have keeps its last value, and a
    /// segment that is not a progress line still counts as progress. Outside <see cref="SyncPhase.Fetch"/> it does
    /// nothing: standard error can arrive late, when the counters already belong to another stage.
    /// </summary>
    public void FetchLine(string stderrSegment)
    {
        var line = SyncGitProgress.parse(stderrSegment)?.Value;
        long? done = null, total = null;
        if (line?.Done is { } d && line.Total is { } t)
        {
            done = d.Value;
            total = t.Value;
        }

        Advance(done, total, line?.Bytes?.Value, only: SyncPhase.Fetch);
    }

    public SyncProgressSnapshot Snapshot()
    {
        lock (_gate)
            return new SyncProgressSnapshot(_phase, _done, _total, _bytes, _lastProgressAt);
    }

    private void Reset(SyncPhase phase, string stage)
    {
        lock (_gate)
        {
            _phase = phase;
            _stage = stage;
            _done = _total = _bytes = 0;
            _lastProgressAt = _lastLineAt = _clock();
        }
    }

    private void Advance(long? done, long? total, long? bytes, SyncPhase? only = null)
    {
        string? text = null;
        lock (_gate)
        {
            if (only is { } phase && _phase != phase)
                return;
            _done = done ?? _done;
            _total = total ?? _total;
            _bytes = bytes ?? _bytes;
            var now = _clock();
            _lastProgressAt = now;
            if (_report is not null && _phase != SyncPhase.Idle && _total > 0 && now - _lastLineAt >= _minInterval)
            {
                _lastLineAt = now;
                text = LineText();
            }
        }

        if (text is null)
            return;
        try
        {
            _report!(text);
        }
        catch (Exception)
        {
            // A progress line is best effort: a closed or broken stream must not fail the run.
        }
    }

    private string LineText()
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{_stage} {_done}/{_total}");
        return _phase == SyncPhase.Fetch && _bytes > 0 ? text + ", " + Size(_bytes) : text;
    }

    private static string Size(long bytes)
    {
        var (unit, size) = bytes switch
        {
            >= 1L << 30 => ("GiB", bytes / (double)(1L << 30)),
            >= 1L << 20 => ("MiB", bytes / (double)(1L << 20)),
            >= 1L << 10 => ("KiB", bytes / (double)(1L << 10)),
            _ => ("bytes", bytes),
        };
        return size.ToString("0.#", CultureInfo.InvariantCulture) + " " + unit;
    }
}

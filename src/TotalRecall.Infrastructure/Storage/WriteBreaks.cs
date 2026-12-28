using System;
using System.Threading;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// Lets other connections write during a long series of short write transactions. SQLite has no queue for its write
/// lock: a waiting connection sleeps and tries again, after a short while only every 100 ms. Transactions that follow
/// each other directly leave it no moment to get in, so it waits until the whole series ends.
/// </summary>
/// <remarks>Call <see cref="WaitForTurn"/> before each transaction and <see cref="Wrote"/> after it. Not thread-safe.</remarks>
public sealed class WriteBreaks
{
    /// <summary>How long transactions may follow each other: about the longest wait of another writer.</summary>
    public static readonly TimeSpan MaxStretch = TimeSpan.FromMilliseconds(150);

    /// <summary>Longer than the 100 ms between two tries, so that every waiting connection tries at least once.</summary>
    public static readonly TimeSpan Break = TimeSpan.FromMilliseconds(150);

    private readonly TimeProvider _time;
    private readonly Action<TimeSpan, CancellationToken> _pause;
    private long _stretchStart;
    private long? _lastWrite;

    /// <param name="pause">Blocks for the given time or until cancelled; tests replace it.</param>
    public WriteBreaks(TimeProvider? time = null, Action<TimeSpan, CancellationToken>? pause = null)
    {
        _time = time ?? TimeProvider.System;
        _pause = pause ?? ((length, ct) => ct.WaitHandle.WaitOne(length));
    }

    /// <summary>
    /// Pauses when the transactions so far followed each other for <see cref="MaxStretch"/>. Time spent on something
    /// else between two of them counts as a break when it was long enough. Must be called outside a transaction.
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled, before or during the pause.</exception>
    public void WaitForTurn(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetTimestamp();
        if (_lastWrite is not { } last || _time.GetElapsedTime(last, now) >= Break)
        {
            _stretchStart = now;
        }
        else if (_time.GetElapsedTime(_stretchStart, now) >= MaxStretch)
        {
            _pause(Break, ct);
            ct.ThrowIfCancellationRequested();
            _stretchStart = _time.GetTimestamp();
        }
    }

    /// <summary>A transaction has ended.</summary>
    public void Wrote() => _lastWrite = _time.GetTimestamp();
}

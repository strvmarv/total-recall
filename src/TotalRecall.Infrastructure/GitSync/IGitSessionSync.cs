using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

// Git sync at session start and end (#184): what the session handlers use, implemented by GitSessionSync.

/// <summary>
/// The git sync of one server's sessions. In <see cref="StartAsync"/> and <see cref="EndAsync"/> no ending and no failure
/// of a sync throws; only a cancel of the given token does. <see cref="ReadReport"/>, <see cref="ReadBlock"/> and <see cref="ClearArrivals"/> may
/// throw (a handler guards them); they use the request connection, so call them only from a handler.
/// </summary>
public interface IGitSessionSync
{
    /// <summary>Pulls before the session starts, waiting as the settings say; dispose the result once the response is built.</summary>
    /// <remarks>
    /// While the call waits, <paramref name="progress"/> gets one line of counts and sizes no more than every 2 seconds;
    /// what it throws is ignored.
    /// </remarks>
    Task<ISessionSyncStart> StartAsync(CancellationToken ct, Action<string>? progress = null);

    /// <summary>
    /// Runs a full cycle at the end of a session and waits for it within the end limit;
    /// <paramref name="waitAllowed"/> false reports <c>continuing</c> at once.
    /// </summary>
    Task<SessionSyncOutcome> EndAsync(bool waitAllowed, CancellationToken ct);

    /// <summary>The waiting counts and items and what arrived.</summary>
    SessionSyncReport ReadReport();

    /// <summary>The waiting counts and the last success alone, without the review list or the arrivals.</summary>
    SyncReport.Block ReadBlock();

    /// <summary>Forgets the arrivals if the stored value is still <paramref name="readValue"/>; null does nothing.</summary>
    void ClearArrivals(string? readValue);
}

/// <summary>
/// A session start's sync. Disposing it says the response is built: a held pull goes on, and a full cycle follows it
/// if it ends <c>done</c>.
/// </summary>
public interface ISessionSyncStart : IDisposable
{
    SessionSyncOutcome Outcome { get; }

    /// <summary>The wait reached <c>session_start_soft_seconds</c>.</summary>
    bool WaitedPastSoft { get; }
}

/// <param name="State">The run's ending, or <c>continuing</c> or <c>off</c>.</param>
/// <param name="Reason">The ending's sanitised line; null when it has none.</param>
/// <param name="Seconds">How long the call waited.</param>
/// <param name="Applied">Entries a done run inserted, updated or removed.</param>
/// <param name="Remaining">Entries still to apply, when <c>continuing</c> while entries are being applied.</param>
/// <param name="PriorError">The stored error line, sanitised, as it was before this call's run.</param>
/// <param name="EtaSeconds">
/// For an early hand-over only: the estimated seconds left in the step that was running, not in the whole sync.
/// </param>
public sealed record SessionSyncOutcome(
    string State, string? Reason, double Seconds, int? Applied, long? Remaining, string? PriorError,
    long? EtaSeconds = null);

/// <param name="ArrivalsRaw">The stored arrivals value as read, to clear it by; null: clear nothing.</param>
public sealed record SessionSyncReport(
    SyncReport.Block Block, IReadOnlyList<ReviewItem> Waiting, string? ArrivalsRaw, SyncArrivals.Arrivals Arrivals);

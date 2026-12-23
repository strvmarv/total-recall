using TotalRecall.Core;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// The tier sweep's own writes. They are housekeeping, not edits: <c>updated_at</c> stays as it was, so
/// "recently updated" does not reorder and a cortex pull is not made to look older than this write. Only
/// the local stores implement it, so nothing written here is queued for sync (#257).
/// </summary>
public interface ITierMaintenance
{
    /// <summary>Store a recomputed decay score.</summary>
    void SetDecayScore(Tier tier, ContentType type, string id, double score);

    /// <summary>Move an entry and its vector to another tier.</summary>
    void MoveForMaintenance(Tier fromTier, Tier toTier, ContentType type, string id);
}

using System.Collections.Generic;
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

    /// <summary>Memories in any tier that have no search vector, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<MemoryWithoutVector> ListMemoriesWithoutVector(int limit);
}

/// <summary>A memory row whose search vector is missing.</summary>
public sealed record MemoryWithoutVector(Tier Tier, string Id, string Content);

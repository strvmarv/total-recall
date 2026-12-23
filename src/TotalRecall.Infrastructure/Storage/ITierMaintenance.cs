using System;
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

    /// <summary>
    /// Move an entry and its vector to another tier, only if it is still unused since it was read: the same
    /// <paramref name="accessCount"/> and <paramref name="lastAccessedAt"/>.
    /// </summary>
    /// <returns>False when the entry is gone or was used meanwhile.</returns>
    bool MoveForMaintenance(
        Tier fromTier, Tier toTier, ContentType type, string id, int accessCount, long lastAccessedAt);

    /// <summary>Memories in any tier that have no search vector, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<MemoryWithoutVector> ListMemoriesWithoutVector(int limit);

    /// <summary>
    /// Store a vector for a memory, only if it still holds <paramref name="content"/> and still has none:
    /// another writer may have edited it while it was being embedded.
    /// </summary>
    bool TryRestoreVector(Tier tier, string id, string content, ReadOnlyMemory<float> embedding);
}

/// <summary>A memory row whose search vector is missing.</summary>
public sealed record MemoryWithoutVector(Tier Tier, string Id, string Content);

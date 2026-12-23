using System;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Infrastructure.Memory;

/// <summary>
/// Embeds memories that lost their search vector, a few at a time. Before #257 an automatic hot-to-warm
/// demotion moved the row without its vector.
/// </summary>
public sealed class VectorRepair
{
    private const int DefaultLimit = 50;

    /// <summary>
    /// The repair runs inside session start, so it starts no further row once this much time has passed.
    /// A call already under way is not interrupted: a hung remote embedder holds it for its own timeout.
    /// </summary>
    private const long BudgetMs = 5000;

    private readonly ITierMaintenance _rows;
    private readonly IMetaStore _meta;
    private readonly IEmbedder _embedder;
    private readonly int _limit;
    private readonly Func<long> _clockMs;

    public VectorRepair(
        ITierMaintenance rows, IMetaStore meta, IEmbedder embedder, int limit = DefaultLimit,
        Func<long>? clockMs = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(embedder);
        _rows = rows;
        _meta = meta;
        _embedder = embedder;
        _limit = limit;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    /// <returns>How many memories got a vector back.</returns>
    public int Run()
    {
        var missing = _rows.ListMemoriesWithoutVector(_limit);
        // Never mix vector spaces: repair only with the embedder that made the stored vectors.
        if (missing.Count == 0
            || EmbedderFingerprint.Check(_meta, _embedder, out _) != EmbedderFingerprint.FingerprintState.Match)
            return 0;

        var started = _clockMs();
        var repaired = 0;
        foreach (var row in missing)
        {
            if (_clockMs() - started >= BudgetMs) break;
            try
            {
                if (_rows.TryRestoreVector(row.Tier, row.Id, row.Content, _embedder.Embed(row.Content)))
                    repaired++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"total-recall: could not restore the vector of {row.Id}: {ex.Message}");
            }
        }
        return repaired;
    }
}

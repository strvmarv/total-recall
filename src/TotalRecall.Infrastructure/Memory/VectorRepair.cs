using System;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Infrastructure.Memory;

/// <summary>
/// Embeds memories that lost their search vector, a few at a time. Before #257 an automatic hot-to-warm
/// demotion moved the row without its vector.
/// </summary>
public sealed class VectorRepair
{
    private const int DefaultLimit = 50;

    private readonly ITierMaintenance _rows;
    private readonly IVectorSearch _vec;
    private readonly IMetaStore _meta;
    private readonly IEmbedder _embedder;
    private readonly int _limit;

    public VectorRepair(
        ITierMaintenance rows, IVectorSearch vec, IMetaStore meta, IEmbedder embedder, int limit = DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(vec);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(embedder);
        _rows = rows;
        _vec = vec;
        _meta = meta;
        _embedder = embedder;
        _limit = limit;
    }

    /// <returns>How many memories got a vector back.</returns>
    public int Run()
    {
        var missing = _rows.ListMemoriesWithoutVector(_limit);
        // Never mix vector spaces: repair only with the embedder that made the stored vectors.
        if (missing.Count == 0
            || EmbedderFingerprint.Check(_meta, _embedder, out _) != EmbedderFingerprint.FingerprintState.Match)
            return 0;

        var repaired = 0;
        foreach (var row in missing)
        {
            try
            {
                _vec.InsertEmbedding(row.Tier, ContentType.Memory, row.Id, _embedder.Embed(row.Content));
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

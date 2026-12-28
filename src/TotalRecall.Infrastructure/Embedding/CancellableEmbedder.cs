using System;
using System.Threading;
using TotalRecall.Infrastructure.Importers;

namespace TotalRecall.Infrastructure.Embedding;

/// <summary>
/// Makes an import cancellable between two embeddings, the only long step it
/// has, without a token in every importer. A call already under way finishes.
/// It throws <see cref="ImportStoppedException"/> and not
/// <see cref="OperationCanceledException"/>, which a remote embedder also
/// throws on a time-out, and that is only one file's error.
/// </summary>
public sealed class CancellableEmbedder(IEmbedder inner, CancellationToken ct) : IEmbedder, IDisposable
{
    private readonly IEmbedder _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public float[] Embed(string text)
    {
        ThrowIfCancelled();
        return _inner.Embed(text);
    }

    // Explicit: the interface default would drop the inner embedder's query prefix.
    public float[] EmbedQuery(string text)
    {
        ThrowIfCancelled();
        return _inner.EmbedQuery(text);
    }

    public EmbedderDescriptor Descriptor => _inner.Descriptor;

    public void Dispose() => (_inner as IDisposable)?.Dispose();

    private void ThrowIfCancelled()
    {
        if (ct.IsCancellationRequested) throw new ImportStoppedException(ImportStopReason.Cancelled);
    }
}

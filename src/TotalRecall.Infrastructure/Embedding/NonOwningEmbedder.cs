using System;

namespace TotalRecall.Infrastructure.Embedding;

/// <summary>
/// Lends the composition's embedder to the git sync runner, which may dispose
/// what it is given; the owner keeps the real one, so <see cref="Dispose"/>
/// does nothing. Not an <see cref="IEmbedderReadiness"/> reporter.
/// </summary>
public sealed class NonOwningEmbedder(IEmbedder inner) : IEmbedder, IDisposable
{
    private readonly IEmbedder _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public float[] Embed(string text) => _inner.Embed(text);

    // Explicit: the interface default would drop the inner embedder's query prefix.
    public float[] EmbedQuery(string text) => _inner.EmbedQuery(text);

    public EmbedderDescriptor Descriptor => _inner.Descriptor;

    public void Dispose()
    {
    }
}

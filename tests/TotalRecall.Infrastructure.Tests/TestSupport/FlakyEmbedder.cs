using System;
using TotalRecall.Infrastructure.Embedding;

namespace TotalRecall.Infrastructure.Tests.TestSupport;

/// <summary>Succeeds <see cref="Left"/> more times, then throws, like a remote embedder that goes down.</summary>
public sealed class FlakyEmbedder : IEmbedder
{
    private readonly FakeEmbedder _inner = new();

    public int Left { get; set; } = int.MaxValue;

    public EmbedderDescriptor Descriptor => _inner.Descriptor;

    public float[] Embed(string text)
    {
        if (Left <= 0) throw new InvalidOperationException("embedder unavailable");
        Left--;
        return _inner.Embed(text);
    }
}

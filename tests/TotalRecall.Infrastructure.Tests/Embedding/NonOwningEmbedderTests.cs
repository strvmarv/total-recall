using System;
using TotalRecall.Infrastructure.Embedding;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Embedding;

public sealed class NonOwningEmbedderTests
{
    private sealed class FakeInner : IEmbedder, IDisposable
    {
        public static readonly EmbedderDescriptor Desc = new("test", "inner", "", 1);
        public int DisposeCalls;
        public float[] Embed(string text) => [1f];
        public float[] EmbedQuery(string text) => [2f];
        public EmbedderDescriptor Descriptor => Desc;
        public void Dispose() => DisposeCalls++;
    }

    [Fact]
    public void Embed_EmbedQuery_AndDescriptor_AreForwarded()
    {
        IEmbedder wrapper = new NonOwningEmbedder(new FakeInner());
        Assert.Equal([1f], wrapper.Embed("x"));
        Assert.Equal([2f], wrapper.EmbedQuery("x"));
        Assert.Equal(FakeInner.Desc, wrapper.Descriptor);
    }

    [Fact]
    public void Dispose_LeavesTheInnerEmbedderUsable()
    {
        var inner = new FakeInner();
        var wrapper = new NonOwningEmbedder(inner);
        wrapper.Dispose();
        Assert.Equal([1f], wrapper.Embed("x"));
        Assert.Equal(0, inner.DisposeCalls);
    }

    [Fact]
    public void ItIsNotAReadinessReporter()
    {
        object wrapper = new NonOwningEmbedder(new FakeInner());
        Assert.False(wrapper is IEmbedderReadiness);
    }

    [Fact]
    public void ANullInner_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new NonOwningEmbedder(null!));
    }
}

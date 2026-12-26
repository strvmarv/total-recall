using TotalRecall.Infrastructure.Ingestion;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

public sealed class HierarchicalIndexFailureTests : IngestFailureTestBase
{
    [Fact]
    public void CreateCollection_WhenTheEmbedderFails_WritesNothing()
    {
        Embedder.Left = 0;

        Assert.ThrowsAny<System.Exception>(() => Index.CreateCollection(new CreateCollectionOpts("c", "/c")));

        Assert.Equal(0, Rows());
    }

    [Theory]
    [InlineData(0)] // the document
    [InlineData(1)] // the first chunk
    [InlineData(2)] // the second chunk
    public void AddDocument_WhenTheEmbedderFails_WritesNothing(int embeds)
    {
        var collection = Index.CreateCollection(new CreateCollectionOpts("c", "/c"));
        Embedder.Left = embeds;

        Assert.ThrowsAny<System.Exception>(() => Index.AddDocumentToCollection(
            new AddDocumentOpts(collection, "/c/a.md", [new ChunkInput("one"), new ChunkInput("two")])));

        Assert.Equal(1, Rows());
    }
}

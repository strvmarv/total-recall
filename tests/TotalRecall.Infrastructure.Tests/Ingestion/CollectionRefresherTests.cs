using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

public sealed class CollectionRefresherTests : IngestFailureTestBase
{
    private readonly string _source;
    private readonly string _collection;
    private readonly string[] _before;

    public CollectionRefresherTests()
    {
        _source = Path.Combine(Dir, "source");
        Markdown("source/a.md");
        Markdown("source/b.md");
        _collection = Ingester.IngestDirectory(_source).CollectionId;
        _before = Ids();
    }

    private string[] Ids() =>
        Store.List(Tier.Cold, ContentType.Knowledge, null).Select(e => e.Id).Order().ToArray();

    private CollectionRefreshResult Refresh() =>
        CollectionRefresher.Refresh(Store, Vec, Ingester, _collection, _source, scope: null);

    private void AssertRefused(string expected)
    {
        var result = Refresh();

        Assert.NotNull(result.Error);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
        Assert.Equal(_before, Ids());
    }

    [Fact]
    public void AFileStoredWhileTheOldCopyIsRemoved_IsRemovedToo()
    {
        var late = new ImportRow(
            Tier.Cold, ContentType.Knowledge,
            new InsertEntryOpts("late", Id: "late", ParentId: _collection, CollectionId: _collection),
            new float[384]);
        var vectors = new MeanwhileVectorSearch(
            Vec, () => new SqliteImportWriter(Store).Write(new ImportBatch(new[] { late })));

        var result = CollectionRefresher.Refresh(Store, vectors, Ingester, _collection, _source, scope: null);

        Assert.Null(result.Error);
        Assert.DoesNotContain("late", Ids());
    }

    /// <summary>Runs <paramref name="meanwhile"/> at the first vector delete: after the members were listed.</summary>
    private sealed class MeanwhileVectorSearch(IVectorSearch inner, Action meanwhile) : IVectorSearch
    {
        private Action? _meanwhile = meanwhile;

        public void DeleteEmbedding(Tier tier, ContentType type, long rowid)
        {
            Interlocked.Exchange(ref _meanwhile, null)?.Invoke();
            inner.DeleteEmbedding(tier, type, rowid);
        }

        public void InsertEmbedding(Tier tier, ContentType type, string entryId, ReadOnlyMemory<float> embedding) =>
            inner.InsertEmbedding(tier, type, entryId, embedding);

        public IReadOnlyList<VectorSearchResult> SearchByVector(
            Tier tier, ContentType type, ReadOnlyMemory<float> queryVec, VectorSearchOpts opts) =>
            inner.SearchByVector(tier, type, queryVec, opts);

        public IReadOnlyList<VectorSearchResult> SearchMultipleTiers(
            IReadOnlyList<(Tier Tier, ContentType Type)> targets, ReadOnlyMemory<float> queryVec, VectorSearchOpts opts) =>
            inner.SearchMultipleTiers(targets, queryVec, opts);
    }

    [Fact]
    public void Success_ReplacesTheContent()
    {
        File.Delete(Path.Combine(_source, "b.md"));

        var result = Refresh();

        Assert.Null(result.Error);
        Assert.Equal(1, result.Files);
        Assert.Equal(1, Documents());
        Assert.DoesNotContain(_collection, Ids());
    }

    [Fact]
    public void MissingSource_KeepsTheCollection()
    {
        Directory.Delete(_source, recursive: true);

        AssertRefused("Source path does not exist");
    }

    [Theory]
    [InlineData(0)] // the new collection row
    [InlineData(1)] // the first file
    [InlineData(4)] // a later file
    public void FailingEmbedder_KeepsTheCollection(int embeds)
    {
        Embedder.Left = embeds;

        try { Assert.NotNull(Refresh().Error); }
        catch (InvalidOperationException) { }

        Assert.Equal(_before, Ids());
    }

    [Fact]
    public void AFileThatCannotBeRead_KeepsTheCollection_AndIsNamed()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        File.SetUnixFileMode(Path.Combine(_source, "b.md"), UnixFileMode.None);

        AssertRefused("b.md");
    }

    [Fact]
    public void AnEmptiedFolder_KeepsTheCollection()
    {
        File.Delete(Path.Combine(_source, "a.md"));
        File.Delete(Path.Combine(_source, "b.md"));

        AssertRefused("no files");
    }

    [Fact]
    public void AnUnreadableSingleFileSource_KeepsTheCollection_AndIsNamed()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var file = Path.Combine(_source, "a.md");
        File.SetUnixFileMode(file, UnixFileMode.None);

        var result = CollectionRefresher.Refresh(Store, Vec, Ingester, _collection, file, scope: null);

        Assert.Contains("a.md", result.Error, StringComparison.Ordinal);
        Assert.Equal(_before, Ids());
    }

    [Fact]
    public void ASingleFileSource_IsReplaced()
    {
        var file = Path.Combine(_source, "a.md");

        var result = CollectionRefresher.Refresh(Store, Vec, Ingester, _collection, file, scope: null);

        Assert.Null(result.Error);
        Assert.Equal(1, result.Files);
        Assert.Equal(1, Documents());
    }
}

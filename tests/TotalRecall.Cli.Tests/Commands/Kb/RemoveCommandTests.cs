using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Kb;
using TotalRecall.Cli.Tests.TestSupport;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Kb;

[Collection("ConsoleCapture")]
public sealed class RemoveCommandTests : IDisposable
{
    private readonly TextWriter _origOut;
    private readonly TextWriter _origErr;
    private readonly StringWriter _outWriter = new();
    private readonly StringWriter _errWriter = new();

    public RemoveCommandTests()
    {
        _origOut = Console.Out;
        _origErr = Console.Error;
        Console.SetOut(_outWriter);
        Console.SetError(_errWriter);
    }

    public void Dispose()
    {
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
    }

    [Fact]
    public async Task MissingId_ReturnsExit2()
    {
        var cmd = new RemoveCommand(new FakeStore(), new FakeVectorSearch(), new StringWriter());
        var code = await cmd.RunAsync(Array.Empty<string>());
        Assert.Equal(2, code);
        Assert.Contains("<id>", _errWriter.ToString());
    }

    [Fact]
    public async Task NotFound_ReturnsExit1()
    {
        var cmd = new RemoveCommand(new FakeStore(), new FakeVectorSearch(), new StringWriter(),
            confirmDelegate: _ => true);
        var code = await cmd.RunAsync(new[] { "nope", "--yes" });
        Assert.Equal(1, code);
        Assert.Contains("not found", _errWriter.ToString());
    }

    [Fact]
    public async Task HappyPath_NoCascade_DeletesRootOnly()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "coll-a",
            metadataJson: "{\"type\":\"collection\",\"name\":\"Alpha\"}"));
        // seed an unrelated child
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "other-1", collectionId: "coll-a"));
        var injected = new StringWriter();
        var cmd = new RemoveCommand(store, vec, injected);

        var code = await cmd.RunAsync(new[] { "coll-a", "--yes" });

        Assert.Equal(0, code);
        Assert.Single(vec.Deletes);
        // coll-a is the first entry seeded → synthetic rowid 1 in FakeStore.
        Assert.Equal(1L, vec.Deletes[0].Rowid);
        Assert.Single(store.DeleteCalls);
        Assert.Equal("coll-a", store.DeleteCalls[0].Id);
        Assert.Contains("removed coll-a", injected.ToString());
    }

    [Fact]
    public async Task HappyPath_Cascade_DeletesChildrenAndRoot()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "coll-a",
            metadataJson: "{\"type\":\"collection\",\"name\":\"Alpha\"}"));
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "doc-1", collectionId: "coll-a"));
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "chunk-1", parentId: "doc-1", collectionId: "coll-a"));
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "chunk-2", parentId: "doc-1", collectionId: "coll-a"));
        var injected = new StringWriter();
        var cmd = new RemoveCommand(store, vec, injected);

        var code = await cmd.RunAsync(new[] { "coll-a", "--cascade", "--yes" });

        Assert.Equal(0, code);
        // 3 children + 1 root = 4
        Assert.Equal(4, vec.Deletes.Count);
        Assert.Equal(4, store.DeleteCalls.Count);
        Assert.Contains("removed coll-a + 3 children", injected.ToString());
    }

    [Fact]
    public async Task Cascade_AlsoRemovesAFileStoredDuringTheRemoval()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("collection", Id: "coll"));
        store.Insert(Tier.Cold, ContentType.Knowledge,
            new InsertEntryOpts("first", Id: "first", CollectionId: "coll"));
        var late = new ImportRow(
            Tier.Cold, ContentType.Knowledge,
            new InsertEntryOpts("late", Id: "late", CollectionId: "coll"), new float[384]);
        var vectors = new MeanwhileVectorSearch(
            new VectorSearch(conn),
            () => new SqliteImportWriter(store).Write(new ImportBatch(new[] { late }, RequiredCollectionId: "coll")));
        var output = new StringWriter();

        var code = await new RemoveCommand(store, vectors, output).RunAsync(new[] { "coll", "--cascade", "--yes" });

        Assert.Equal(0, code);
        Assert.Contains("removed coll + 2 children", output.ToString());
        Assert.Empty(store.List(Tier.Cold, ContentType.Knowledge, null));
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
    public async Task ConfirmDelegate_Declines_PrintsAbortedExitZero()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "coll-a",
            metadataJson: "{\"type\":\"collection\",\"name\":\"Alpha\"}"));
        var injected = new StringWriter();
        var cmd = new RemoveCommand(store, vec, injected, confirmDelegate: _ => false);

        var code = await cmd.RunAsync(new[] { "coll-a" });

        Assert.Equal(0, code);
        Assert.Empty(vec.Deletes);
        Assert.Empty(store.DeleteCalls);
        Assert.Contains("aborted", injected.ToString());
    }

    [Fact]
    public async Task ConfirmDelegate_Accepts_Deletes()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "coll-a",
            metadataJson: "{\"type\":\"collection\",\"name\":\"Alpha\"}"));
        var injected = new StringWriter();
        var cmd = new RemoveCommand(store, vec, injected, confirmDelegate: _ => true);

        var code = await cmd.RunAsync(new[] { "coll-a" });

        Assert.Equal(0, code);
        Assert.Single(vec.Deletes);
        Assert.Single(store.DeleteCalls);
    }

    [Fact]
    public async Task Yes_BypassesPrompt()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(
            id: "coll-a",
            metadataJson: "{\"type\":\"collection\",\"name\":\"Alpha\"}"));
        var injected = new StringWriter();
        // confirmDelegate would reject, but --yes bypasses it.
        var cmd = new RemoveCommand(store, vec, injected, confirmDelegate: _ => false);

        var code = await cmd.RunAsync(new[] { "coll-a", "--yes" });

        Assert.Equal(0, code);
        Assert.Single(store.DeleteCalls);
    }
}

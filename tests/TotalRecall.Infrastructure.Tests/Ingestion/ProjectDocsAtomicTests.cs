using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

/// <summary>
/// A project docs file is stored whole or not at all, so that an import that is
/// killed at any moment leaves no half of a document behind.
/// </summary>
public sealed class ProjectDocsAtomicTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tr-docs-atomic-{Guid.NewGuid():N}");
    private readonly string _cwd;
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly VectorSearch _vec;
    private readonly ImportLog _log;
    private readonly SqliteImportWriter _writer;

    public ProjectDocsAtomicTests()
    {
        _cwd = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_cwd);
        _conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
        _vec = new VectorSearch(_conn);
        _log = new ImportLog(_conn);
        _writer = new SqliteImportWriter(_store, new SyncQueue(_conn));
    }

    public void Dispose()
    {
        _store.Dispose();
        _conn.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    /// <summary>Three sections, each too long to share a chunk with the next.</summary>
    private void WriteDoc(string name = "README.md", string word = "walrus")
    {
        var section = string.Join(' ', Enumerable.Repeat(word, 300));
        File.WriteAllText(
            Path.Combine(_cwd, name),
            $"# One\n\n{section}\n\n## Two\n\n{section}\n\n## Three\n\n{section}\n");
    }

    private ProjectDocsImporter Importer(IEmbedder? embedder = null)
    {
        var e = embedder ?? new FakeEmbedder();
        var index = new HierarchicalIndex(_store, e, _vec, _writer);
        var ingester = new FileIngester(index, new IngestValidator(e, _vec, _store));
        return new ProjectDocsImporter(ingester, index, _log, _cwd);
    }

    private void CreateCollectionFirst() =>
        new HierarchicalIndex(_store, new FakeEmbedder(), _vec)
            .CreateCollection(new CreateCollectionOpts("repo-project-docs", _cwd));

    private long Scalar(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>Knowledge rows, their vectors, queue rows and import_log rows.</summary>
    private (long, long, long, long) Counts() => (
        Scalar("SELECT COUNT(*) FROM cold_knowledge"),
        Scalar("SELECT COUNT(*) FROM cold_knowledge_vec"),
        Scalar("SELECT COUNT(*) FROM sync_queue"),
        Scalar("SELECT COUNT(*) FROM import_log"));

    [Theory]
    [InlineData("insert-row", 1)]
    [InlineData("insert-row", 2)]
    [InlineData("insert-vec", 2)]
    [InlineData("enqueue", 2)]
    [InlineData("log-import", 1)]
    public void AFaultInsideAFile_StoresNothingOfIt_AndTheNextRunStoresItOnce(string step, int nth)
    {
        WriteDoc();
        CreateCollectionFirst();
        var seen = 0;
        _writer.BeforeStep = s => { if (s == step && ++seen == nth) throw new IOException("killed"); };

        var failed = Importer().ImportKnowledge();

        Assert.Single(failed.Errors);
        Assert.Equal((1, 1, 0, 0), Counts()); // only the collection
        _writer.BeforeStep = null;

        var r = Importer().ImportKnowledge();

        Assert.Equal((1, 3), (r.Imported, r.Chunks));
        // Collection, document and three chunks.
        Assert.Equal((5, 5, 4, 1), Counts());
    }

    [Fact]
    public void ACancelInTheMiddleOfAFile_StoresNothingOfIt()
    {
        WriteDoc();
        CreateCollectionFirst();
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedEmbedder();
        // The document is embedded first, then the chunks.
        inner.OnCall = _ => { if (inner.Calls.Count == 2) cts.Cancel(); };

        Assert.Throws<ImportStoppedException>(
            () => Importer(new CancellableEmbedder(inner, cts.Token)).ImportKnowledge());

        Assert.Equal((1, 1, 0, 0), Counts());
    }

    [Fact]
    public void ACancelInTheIngestCheck_KeepsTheFile_AndItIsNotImportedAgain()
    {
        WriteDoc();
        CreateCollectionFirst();
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedEmbedder();
        // Document and three chunks; the check's first probe is the fifth call.
        inner.OnCall = _ => { if (inner.Calls.Count == 4) cts.Cancel(); };

        Assert.Throws<ImportStoppedException>(
            () => Importer(new CancellableEmbedder(inner, cts.Token)).ImportKnowledge());

        Assert.Equal(4, inner.Calls.Count);
        Assert.Equal((5, 5, 4, 1), Counts());
        var r = Importer().ImportKnowledge();
        Assert.Equal((0, 1), (r.Imported, r.Skipped));
    }

    [Fact]
    public void TheCollectionRemovedBetweenTwoFiles_StopsAndIsNotRecreated()
    {
        WriteDoc();
        WriteDoc("CLAUDE.md", "otter");
        var importer = Importer();
        importer.Progress = (done, _) =>
        {
            if (done != 1) return;
            foreach (var entry in _store.List(Tier.Cold, ContentType.Knowledge))
            {
                _store.Delete(Tier.Cold, ContentType.Knowledge, entry.Id);
            }
        };

        var ex = Assert.Throws<ImportStoppedException>(() => importer.ImportKnowledge());

        Assert.Equal(ImportStopReason.CollectionGone, ex.Reason);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM cold_knowledge"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM import_log"));
    }

    [Fact]
    public void AFaultWhileTheCollectionIsCreated_LeavesNoRowWithoutAVector()
    {
        WriteDoc();
        _writer.BeforeStep = s => { if (s == "insert-vec") throw new IOException("killed"); };

        Assert.Throws<IOException>(() => Importer().ImportKnowledge());

        Assert.Equal((0, 0, 0, 0), Counts());
    }

    [Fact]
    public void Progress_CountsFilesLookedAt()
    {
        WriteDoc();
        WriteDoc("CONTRIBUTING.md", "otter");
        File.WriteAllText(Path.Combine(_cwd, "CLAUDE.md"), "  \n");
        Importer().ImportKnowledge();
        // README is now already imported, CLAUDE is empty and CONTRIBUTING is new again.
        WriteDoc("CONTRIBUTING.md", "seal");
        var seen = new List<(int, int)>();
        var importer = Importer();
        importer.Progress = (done, total) => seen.Add((done, total));

        importer.ImportKnowledge();

        Assert.Equal(new[] { (0, 3), (1, 3), (2, 3), (3, 3) }, seen);
    }
}

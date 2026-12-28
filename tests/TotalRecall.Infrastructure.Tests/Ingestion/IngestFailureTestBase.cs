using System;
using System.IO;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using SqliteOpener = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

/// <summary>A real in-memory store with an embedder that can be made to fail, and a temp directory.</summary>
public abstract class IngestFailureTestBase : IDisposable
{
    protected readonly string Dir = Path.Combine(Path.GetTempPath(), "tr-ingest-" + Guid.NewGuid().ToString("N"));
    protected readonly Microsoft.Data.Sqlite.SqliteConnection Conn = SqliteOpener.Open(":memory:");
    protected readonly FlakyEmbedder Embedder = new();
    protected readonly SqliteStore Store;
    protected readonly VectorSearch Vec;
    protected readonly HierarchicalIndex Index;
    protected readonly FileIngester Ingester;

    protected IngestFailureTestBase()
    {
        Directory.CreateDirectory(Dir);
        MigrationRunner.RunMigrations(Conn);
        Store = new SqliteStore(Conn);
        Vec = new VectorSearch(Conn);
        Index = new HierarchicalIndex(
            Store, Embedder, Vec, new PlainImportWriter(Store, Vec, new ImportLog(Conn)));
        Ingester = new FileIngester(Index, new IngestValidator(Embedder, Vec, Store));
    }

    public virtual void Dispose()
    {
        Store.Dispose();
        Conn.Dispose();
        Directory.Delete(Dir, recursive: true);
    }

    /// <summary>A markdown file long enough for several chunks.</summary>
    protected string Markdown(string relative = "README.md")
    {
        var path = Path.Combine(Dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "# Title\n\nzebra facts here.\n\n## Second\n\n" + string.Join(' ', Enumerable.Repeat("walrus", 700)));
        return path;
    }

    protected int Rows(Tier? tier = null) => Store.List(tier ?? Tier.Cold, ContentType.Knowledge, null).Count;

    protected int Documents() => Store.List(Tier.Cold, ContentType.Knowledge, null)
        .Count(e => e.MetadataJson.Contains("\"type\":\"document\""));
}

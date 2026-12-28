using System;
using System.IO;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>
/// A writer that finds the content logged by another process while this one
/// embedded answers <see cref="ImportWriteResult.AlreadyImported"/>: the
/// importers that call the writer themselves must count that as skipped.
/// </summary>
public sealed class AlreadyImportedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tr-already-{Guid.NewGuid():N}");
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly VectorSearch _vec;
    private readonly ImportLog _log;

    public AlreadyImportedTests()
    {
        Directory.CreateDirectory(_root);
        _conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
        _vec = new VectorSearch(_conn);
        _log = new ImportLog(_conn);
    }

    public void Dispose()
    {
        _store.Dispose();
        _conn.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private sealed class ImportedMeanwhile : IImportWriter
    {
        public ImportWriteResult Write(ImportBatch batch) => ImportWriteResult.AlreadyImported;
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("cline")]
    [InlineData("hermes")]
    public void AnEntryImportedMeanwhile_CountsAsSkipped(string host)
    {
        var result = host switch
        {
            "cursor" => Cursor(),
            "cline" => Cline(),
            _ => Hermes(),
        };

        Assert.Empty(result.Errors);
        Assert.Equal((0, 1), (result.Imported, result.Skipped));
    }

    private ImportResult Cursor()
    {
        var dir = Path.Combine(_root, "config", "User", "globalStorage");
        Directory.CreateDirectory(dir);
        using (var conn = new MsSqliteConnection($"Data Source={Path.Combine(dir, "state.vscdb")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE ItemTable (key TEXT, value TEXT);" +
                "INSERT INTO ItemTable VALUES ('aicontext.personalContext', 'Be brief.')";
            cmd.ExecuteNonQuery();
        }
        return new CursorImporter(
            _store, new FakeEmbedder(), _vec, _log,
            Path.Combine(_root, "config"), Path.Combine(_root, "ext"), new ImportedMeanwhile()).ImportKnowledge();
    }

    private ImportResult Cline()
    {
        Write("data/state/taskHistory.json", """[{"id":"1","task":"Do it"}]""");
        return new ClineImporter(
            _store, new FakeEmbedder(), _vec, _log,
            dataPath: Path.Combine(_root, "data"),
            legacyPath: Path.Combine(_root, "legacy"),
            globalRulesPath: Path.Combine(_root, "rules"),
            globalRulesFallback: Path.Combine(_root, "rules-fallback"),
            writer: new ImportedMeanwhile()).ImportKnowledge();
    }

    private ImportResult Hermes()
    {
        Write("memories/MEMORY.md", "A piece.");
        return new HermesImporter(
            _store, new FakeEmbedder(), _vec, _log, _root, new ImportedMeanwhile()).ImportMemories();
    }

    private void Write(string relative, string contents)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }
}

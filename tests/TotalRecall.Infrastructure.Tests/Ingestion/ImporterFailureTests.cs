using System.IO;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Telemetry;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

/// <summary>An import that fails to embed writes nothing, so its retry stores the source once (#306).</summary>
public sealed class ImporterFailureTests : IngestFailureTestBase
{
    private ImportLog Log() => new(Conn);

    private void FailsThenStoresOnce(System.Func<ImportResult> import, Tier tier)
    {
        Embedder.Left = 0;
        Assert.NotEmpty(import().Errors);
        Assert.NotEmpty(import().Errors);
        Assert.Equal(0, Rows(tier));

        Embedder.Left = int.MaxValue;
        import();
        import();

        Assert.Equal(1, Rows(tier));
    }

    [Fact]
    public void HostToolMarkdownKnowledge()
    {
        var file = Markdown("CLAUDE.md");
        var log = Log();

        FailsThenStoresOnce(() =>
        {
            var outcome = ImportUtils.ImportMarkdownFile(
                Store, Embedder, new PlainImportWriter(Store, Vec, log), log, "claude-code", SourceTool.ClaudeCode, file,
                Tier.Cold, ContentType.Knowledge, ["claude-md"], prependFrontmatterName: false);
            return new ImportResult(0, 0, outcome.Error is null ? [] : [outcome.Error], 0);
        }, Tier.Cold);
    }

    [Fact]
    public void CursorGlobalRules()
    {
        var dbDir = Path.Combine(Dir, "config", "User", "globalStorage");
        Directory.CreateDirectory(dbDir);
        using (var seed = new MsSqliteConnection($"Data Source={Path.Combine(dbDir, "state.vscdb")};Pooling=False"))
        {
            seed.Open();
            using var cmd = seed.CreateCommand();
            cmd.CommandText = "CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value TEXT);" +
                "INSERT INTO ItemTable VALUES ('aicontext.personalContext', 'be concise')";
            cmd.ExecuteNonQuery();
        }
        var importer = new CursorImporter(
            Store, Embedder, Vec, Log(), Path.Combine(Dir, "config"), Path.Combine(Dir, "ext"));

        FailsThenStoresOnce(importer.ImportKnowledge, Tier.Warm);
    }

    [Fact]
    public void ClineTaskSummaries()
    {
        var state = Path.Combine(Dir, "data", "state");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "taskHistory.json"), "[{\"id\":\"1\",\"task\":\"tidy up\"}]");
        var importer = new ClineImporter(
            Store, Embedder, Vec, Log(), Path.Combine(Dir, "data"), Path.Combine(Dir, "legacy"),
            Path.Combine(Dir, "rules"), Path.Combine(Dir, "rules2"));

        FailsThenStoresOnce(importer.ImportKnowledge, Tier.Cold);
    }
}

// tests/TotalRecall.Server.Tests/ImportSwitchTests.cs
//
// TOTAL_RECALL_NO_IMPORT keeps other tools' files out of the store. Shown with project docs, the one importer
// that reads a place a test can choose, and with a skill scanner that finds one skill.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Skills;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using TotalRecall.Infrastructure.WhatsNew;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

[Collection("process-environment-console")]
public sealed class ImportSwitchTests : IDisposable
{
    private readonly Dictionary<string, string?> _saved = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-import-switch-" + Guid.NewGuid().ToString("N"));
    private readonly string _cwd = Environment.CurrentDirectory;

    public ImportSwitchTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "data"));
        Directory.CreateDirectory(Path.Combine(_dir, "project"));
        File.WriteAllText(Path.Combine(_dir, "project", "README.md"), "# Heron\n\nThe heron project keeps its builds in the quarry bucket.\n");
        Set("TOTAL_RECALL_HOME", Path.Combine(_dir, "data"));
        Set("TOTAL_RECALL_DB_PATH", null);
        Set(UpdateSettings.NoUpdateCheckEnvVar, "1");
        Environment.CurrentDirectory = Path.Combine(_dir, "project");
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _cwd;
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private async Task<string[]> ImportersThatRan(string db)
    {
        using var handles = ServerComposition.OpenLocalForCatalog(db);
        await Assert.IsType<BackgroundLoader>(handles.Loader).RunToEnd();
        Assert.True(handles.Registry.TryGet("session_start", out var handler));
        using var args = JsonDocument.Parse("{}");
        var result = await handler!.ExecuteAsync(args.RootElement, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        return doc.RootElement.GetProperty("importSummary").EnumerateArray()
            .Select(r => r.GetProperty("tool").GetString()!).ToArray();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("yes", true)]
    public void The_value_follows_the_update_check_rule(string? value, bool off)
    {
        Set(ImportSwitch.EnvVar, value);

        Assert.Equal(off, ImportSwitch.ImportsOff);
    }

    [Fact]
    public void Token_usage_is_not_read_while_the_server_runs_when_the_switch_is_on()
    {
        Set(ImportSwitch.EnvVar, "1");
        using var sqlite = ServerComposition.OpenLocalForCatalog(Path.Combine(_dir, "data", "usage.db"));
        using var cortex = ServerComposition.OpenCortexForTest(
            Path.Combine(_dir, "data", "cortex.db"), "https://cortex.test", "tr_test123");

        Assert.Null(sqlite.UsageRefresh);
        Assert.Null(cortex.UsageRefresh);
    }

    [BgeModelFact]
    public async Task Project_docs_are_ingested_unless_the_switch_is_on()
    {
        BgeModel.Require();

        Set(ImportSwitch.EnvVar, null);
        Assert.Contains("project-docs", await ImportersThatRan(Path.Combine(_dir, "data", "on.db")));
        MsSqliteConnection.ClearAllPools();

        Set(ImportSwitch.EnvVar, "1");
        Assert.Empty(await ImportersThatRan(Path.Combine(_dir, "data", "off.db")));
    }

    private static async Task<string[]> ImportHostSources()
    {
        var handler = new ImportHostHandler();
        using var args = JsonDocument.Parse("{\"source\":\"project-docs\",\"dry_run\":true}");
        var result = await handler.ExecuteAsync(args.RootElement, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        return doc.RootElement.GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("source").GetString()!).ToArray();
    }

    [BgeModelFact]
    public async Task The_import_host_tool_imports_nothing_when_the_switch_is_on()
    {
        BgeModel.Require();

        Set(ImportSwitch.EnvVar, null);
        Assert.Contains("project-docs", await ImportHostSources());
        MsSqliteConnection.ClearAllPools();

        Set(ImportSwitch.EnvVar, "1");
        Assert.Empty(await ImportHostSources());
    }

    private sealed class OneSkillScanner : IClaudeCodeSkillScanner
    {
        public int Scans { get; private set; }
        public Task<ClaudeCodeScanResult> ScanAsync(string? projectPath, CancellationToken ct)
        {
            Scans++;
            var skill = new ImportedSkill("personal-skill", "A skill from the user profile", "content", "{}",
                Array.Empty<ImportedSkillFile>(), "/home/someone/.claude/skills/personal-skill/SKILL.md",
                "user", "someone", Array.Empty<string>());
            return Task.FromResult(new ClaudeCodeScanResult(new[] { skill }, Array.Empty<ScanError>()));
        }
    }

    // session_start and the skill_import_host tool both import through ImportAsync
    [Fact]
    public async Task The_skill_import_reads_nothing_when_the_switch_is_on()
    {
        var scanner = new OneSkillScanner();
        var service = new SkillImportService(scanner, NullSkillClient.Instance);

        Set(ImportSwitch.EnvVar, null);
        Assert.Equal(1, Assert.Single(await service.ImportAsync(null, CancellationToken.None)).Scanned);

        Set(ImportSwitch.EnvVar, "1");
        Assert.Empty(await service.ImportAsync(null, CancellationToken.None));
        Assert.Equal(1, scanner.Scans);
    }
}

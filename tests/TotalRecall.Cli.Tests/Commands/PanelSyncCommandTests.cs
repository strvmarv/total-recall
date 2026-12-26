using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Infrastructure.Config;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

// in the non-parallel collection, as the other panel commands' tests: the command registry is process-wide
[Collection("ConsoleCapture")]
public sealed class PanelSyncCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-synccmd-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public PanelSyncCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private PanelSyncCommand Command() => new(
        () => new ConfigLoader().LoadEffectiveTable(Path.Combine(_root, "config.toml")), // absent: the defaults
        () => Path.Combine(_root, "total-recall.db"), _out, _err);

    private string[] Lines() => _out.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task Json_PrintsOneLineAndExits0()
    {
        Assert.Equal(0, await Command().RunAsync(["--json"]));

        var line = Assert.Single(Lines());
        Assert.StartsWith("{\"git\":{\"state\":\"notSetUp\"},\"archive\":{\"enabled\":false,", line);
    }

    [Fact]
    public async Task Plain_PrintsBothSections()
    {
        Assert.Equal(0, await Command().RunAsync([]));

        Assert.Equal(
            [
                "git sync: notSetUp",
                "transcripts: off",
                "  supported: true",
                "  sessions: unknown",
                "  chunks: unknown",
                "  waiting: unknown",
                "  failed: unknown",
                "  uncounted: absent",
                "  embedder ready: unknown",
                "  embedder reason: unknown",
                "  last run at: unknown",
                "  last run embedded: unknown",
                "  last run remaining: unknown",
                "  last run how: unknown",
            ],
            Lines());
    }

    [Fact]
    public async Task Plain_UnreadableConfig_SaysUnknown()
    {
        File.WriteAllText(Path.Combine(_root, "config.toml"), "not toml [");

        Assert.Equal(0, await Command().RunAsync([]));

        Assert.Equal(["git sync: unknown", "transcripts: unknown"], Lines());
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("--project-dir")]
    public async Task UnknownArgument_Returns2(string argument)
    {
        Assert.Equal(2, await Command().RunAsync([argument]));
        Assert.Contains("Usage: total-recall panel sync [--json]", _err.ToString());
    }

    [Fact]
    public void IsRegisteredAsPanelSync() =>
        Assert.Contains(CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "sync");
}

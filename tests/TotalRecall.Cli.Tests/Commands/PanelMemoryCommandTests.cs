using System;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

// in the non-parallel collection, as the other panel commands' tests: the command registry is process-wide
[Collection("ConsoleCapture")]
public sealed class PanelMemoryCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panelmemcmd-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public PanelMemoryCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string Db => Path.Combine(_root, "total-recall.db");

    private Core.Config.TotalRecallConfig Config() =>
        new ConfigLoader().LoadEffectiveConfig(Path.Combine(_root, "config.toml")); // absent: the defaults

    private PanelPinsCommand PinsCommand() => new(Config, () => Db, _out, _err);
    private PanelShowCommand ShowCommand() => new(Config, () => Db, _out, _err);

    private void SeedPin(string id, string content)
    {
        using var conn = SqliteConnection.Open(Db, pooling: false);
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));
        store.SetSticky(ContentType.Memory, id, true);
    }

    private string[] Lines() => _out.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task Pins_Json_IsOneLine()
    {
        SeedPin("a", "one\ntwo");

        Assert.Equal(0, await PinsCommand().RunAsync(["--json"]));

        Assert.Equal(
            """{"pins":[{"id":"a","content_type":"memory","content":"one\ntwo","project":null}],"total":1}""",
            Assert.Single(Lines()));
    }

    [Fact]
    public async Task Pins_Plain_PrintsTheTextBehindABar()
    {
        SeedPin("a", "one\ntotal: 9");

        Assert.Equal(0, await PinsCommand().RunAsync([]));

        Assert.Equal(["pinned: 1", "id: a", "  type: memory", "  project: -", "  | one", "  | total: 9"], Lines());
    }

    [Fact]
    public async Task Show_IdStartingWithADash_IsAnId()
    {
        SeedPin("-x1", "text");
        SeedPin("--json", "other");

        Assert.Equal(0, await ShowCommand().RunAsync(["-x1", "--json"]));
        Assert.Equal(0, await ShowCommand().RunAsync(["--json", "--json"]));

        Assert.Equal(
            [
                """{"state":"shown","content_type":"memory","project":null,"text":"text"}""",
                """{"state":"shown","content_type":"memory","project":null,"text":"other"}""",
            ],
            Lines());
    }

    [Fact]
    public async Task Show_Plain_PrintsTheWholeText()
    {
        SeedPin("a", "one\ntwo");

        Assert.Equal(0, await ShowCommand().RunAsync(["a"]));

        Assert.Equal(["state: shown", "type: memory", "project: -", "| one", "| two"], Lines());
    }

    [Fact]
    public async Task Show_WithoutId_Exits2WithUsage()
    {
        Assert.Equal(2, await ShowCommand().RunAsync([]));
        Assert.Contains("Usage: total-recall panel show <id> [--json]", _err.ToString());
        Assert.Empty(_out.ToString());
    }

    [Fact]
    public async Task UnknownArguments_Exit2WithUsage()
    {
        Assert.Equal(2, await PinsCommand().RunAsync(["--nope"]));
        Assert.Equal(2, await ShowCommand().RunAsync(["a", "b"]));
        Assert.Contains("Usage: total-recall panel pins [--json]", _err.ToString());
    }

    [Fact]
    public async Task Unread_StillExits0()
    {
        static Core.Config.TotalRecallConfig Broken() => throw new InvalidOperationException("bad config");

        Assert.Equal(0, await new PanelPinsCommand(Broken, () => Db, _out, _err).RunAsync(["--json"]));
        Assert.Equal(0, await new PanelShowCommand(Broken, () => Db, _out, _err).RunAsync(["a", "--json"]));
        Assert.Equal(0, await new PanelPinsCommand(Broken, () => Db, _out, _err).RunAsync([]));

        Assert.Equal(["""{"pins":null,"total":null}""", """{"state":"unreadable"}""", "pinned: unknown"], Lines());
    }

    [Fact]
    public void BothCommands_AreRegistered()
    {
        Assert.Contains(CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "pins");
        Assert.Contains(CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "show");
    }
}

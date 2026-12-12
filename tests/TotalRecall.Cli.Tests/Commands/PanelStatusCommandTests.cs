using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

// in the non-parallel collection: the working directory and the command registry are process-wide
[Collection("ConsoleCapture")]
public sealed class PanelStatusCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panelcmd-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly string _repo;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public PanelStatusCommandTests()
    {
        _db = Path.Combine(_root, "data", "total-recall.db");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.GetDirectoryName(_db)!);
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        File.WriteAllText(
            Path.Combine(_repo, ".git", "config"),
            "[remote \"origin\"]\n\turl = https://github.com/acme/widgets.git\n");

        // one global pin and one of the repo's project
        using var conn = SqliteConnection.Open(_db, pooling: false);
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        foreach (var (content, project) in new[] { ("never delete prod", (string?)null), ("widgets rule", "acme/widgets") })
        {
            var id = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Project: project));
            store.SetSticky(ContentType.Memory, id, true);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private PanelStatusCommand Command(Func<string>? dbPath = null)
    {
        var config = Path.Combine(_root, "config.toml"); // absent: the defaults
        return new PanelStatusCommand(
            () => new ConfigLoader().LoadEffectiveConfig(config), dbPath ?? (() => _db), _out, _err);
    }

    private string[] Lines() => _out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.TrimEnd('\r')).ToArray();

    private int PinCount()
    {
        using var doc = JsonDocument.Parse(_out.ToString());
        return doc.RootElement.GetProperty("pins").GetProperty("count").GetInt32();
    }

    [Fact]
    public async Task Json_PrintsOneLine()
    {
        var code = await Command().RunAsync(["--json", "--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Single(Lines());
        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.Equal("sqlite", doc.RootElement.GetProperty("storage").GetString());
        Assert.Equal(2, PinCount());
    }

    [Fact]
    public async Task Plain_PrintsStorageAndPins()
    {
        var code = await Command().RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        var lines = Lines();
        Assert.Equal(2, lines.Length);
        Assert.Equal("storage: sqlite", lines[0]);
        Assert.Matches(@"^pins: 2 \(~[1-9][0-9]* tokens each injection\)$", lines[1]);
    }

    [Fact]
    public async Task Unreadable_SaysUnavailable_AndExitsZero()
    {
        var command = new PanelStatusCommand(
            () => throw new InvalidDataException("bad toml"), () => _db, _out, _err);

        var code = await command.RunAsync([]);

        Assert.Equal(0, code);
        Assert.Equal(["storage: unavailable", "pins: unavailable"], Lines());
    }

    [Fact]
    public async Task ProjectDir_SelectsThePins()
    {
        var code = await Command().RunAsync(["--json", "--project-dir", Path.Combine(_root, "data")]);

        Assert.Equal(0, code);
        Assert.Equal(1, PinCount()); // outside a repository: the global pin only
    }

    [Fact]
    public async Task ProjectDir_DefaultsToTheWorkingDirectory()
    {
        var before = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _repo;

            var code = await Command().RunAsync(["--json"]);

            Assert.Equal(0, code);
            Assert.Equal(2, PinCount());
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("extra")]
    [InlineData("--project-dir")]
    public async Task UnknownArgument_ExitsTwo(string argument)
    {
        var asked = false;

        var code = await Command(() => { asked = true; return _db; }).RunAsync(["--json", argument]);

        Assert.Equal(2, code);
        Assert.Contains("Usage: total-recall panel status", _err.ToString());
        Assert.Empty(_out.ToString());
        Assert.False(asked);
    }

    [Fact]
    public void IsRegistered_AndHiddenFromTopLevelHelp()
    {
        var command = Assert.Single(
            CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "status");

        Assert.IsType<PanelStatusCommand>(command);
        Assert.True(command.Hidden);
    }
}

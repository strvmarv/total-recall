using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.GitSync;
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

    /// <summary>Adds to the two pins: 1 hot, 3 warm and 4 cold memories, 2 collections and 5 chunks.</summary>
    private void SeedMemoryAndKnowledge()
    {
        using var conn = SqliteConnection.Open(_db, pooling: false);
        var store = new SqliteStore(conn);
        foreach (var (tier, type, count, metadata) in new (Tier, ContentType, int, string?)[]
        {
            (Tier.Hot, ContentType.Memory, 1, null),
            (Tier.Warm, ContentType.Memory, 3, null),
            (Tier.Cold, ContentType.Memory, 4, null),
            (Tier.Cold, ContentType.Knowledge, 2, """{"type":"collection","name":"c"}"""),
            (Tier.Cold, ContentType.Knowledge, 5, null),
        })
        {
            for (var i = 0; i < count; i++)
                store.Insert(tier, type, new InsertEntryOpts($"row {i}", MetadataJson: metadata));
        }
    }

    [Fact]
    public async Task Plain_PrintsEveryValue()
    {
        SeedMemoryAndKnowledge();

        var code = await Command().RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        var lines = Lines();
        Assert.Equal(4, lines.Length);
        Assert.Equal("storage: sqlite", lines[0]);
        Assert.Matches(@"^pins: 2 \(~[1-9][0-9]* tokens each injection\)$", lines[1]);
        Assert.Equal("memory: 1 hot, 3 warm, 4 cold", lines[2]);
        Assert.Equal("knowledge: 2 collections, 5 chunks", lines[3]);
    }

    [Fact]
    public async Task Plain_CountsOfOneReadSingular()
    {
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            var store = new SqliteStore(conn);
            store.Insert(Tier.Cold, ContentType.Knowledge,
                new InsertEntryOpts("c", MetadataJson: """{"type":"collection","name":"c"}"""));
            store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("chunk"));
        }

        var code = await Command().RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Equal("knowledge: 1 collection, 1 chunk", Lines()[3]);
    }

    [Fact]
    public async Task Unreadable_SaysUnavailable_AndExitsZero()
    {
        var command = new PanelStatusCommand(
            () => throw new InvalidDataException("bad toml"), () => _db, _out, _err);

        var code = await command.RunAsync([]);

        Assert.Equal(0, code);
        Assert.Equal(
            ["storage: unavailable", "pins: unavailable", "memory: unavailable", "knowledge: unavailable"], Lines());
    }

    [Fact]
    public async Task ProjectDir_SelectsThePins()
    {
        // a repository the working directory is not in, with a pin of its own
        var gadgets = Path.Combine(_root, "gadgets");
        Directory.CreateDirectory(Path.Combine(gadgets, ".git"));
        File.WriteAllText(
            Path.Combine(gadgets, ".git", "config"),
            "[remote \"origin\"]\n\turl = https://github.com/acme/gadgets.git\n");
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            var store = new SqliteStore(conn);
            var id = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("gadgets rule", Project: "acme/gadgets"));
            store.SetSticky(ContentType.Memory, id, true);
        }

        var code = await Command().RunAsync(["--json", "--project-dir", gadgets]);

        Assert.Equal(0, code);
        Assert.Equal(2, PinCount()); // the global pin and gadgets'; an ignored flag would count the global one only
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

    /// <summary>Runs <paramref name="command"/> and returns what it wrote to the process's stderr.</summary>
    private static async Task<string> Stderr(PanelStatusCommand command)
    {
        var before = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            Assert.Equal(0, await command.RunAsync(["--json"]));
        }
        finally
        {
            Console.SetError(before);
        }

        return captured.ToString();
    }

    [Fact]
    public async Task UnreadableConfig_NamesTheCauseOnStderrOnly()
    {
        var stderr = await Stderr(new PanelStatusCommand(
            () => throw new InvalidDataException("bad toml"), () => _db, _out, _err));

        Assert.Contains("InvalidDataException: bad toml", stderr);
        Assert.Equal(["{\"storage\":null,\"pins\":null,\"memory\":null,\"knowledge\":null}"], Lines());
    }

    [Fact]
    public async Task BadDatabasePath_NamesTheCauseOnStderrOnly()
    {
        var stderr = await Stderr(Command(() => throw new SqliteDbPathException("bad database path")));

        Assert.Contains("SqliteDbPathException: bad database path", stderr);
        Assert.Equal(["{\"storage\":\"sqlite\",\"pins\":null,\"memory\":null,\"knowledge\":null}"], Lines());
    }

    [Fact]
    public async Task DatabaseLeftUnopened_NamesTheReasonOnStderrOnly()
    {
        File.WriteAllText(_db + "-wal", "pending");

        var stderr = await Stderr(Command());

        Assert.Contains(ReadOnlyDatabase.PendingWalText, stderr);
        Assert.Equal(["{\"storage\":\"sqlite\",\"pins\":null,\"memory\":null,\"knowledge\":null}"], Lines());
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

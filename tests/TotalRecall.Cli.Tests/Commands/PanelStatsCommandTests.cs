using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

// in the non-parallel collection, as the other panel command's tests: the command registry is process-wide
[Collection("ConsoleCapture")]
public sealed class PanelStatsCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-statscmd-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly string _db;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public PanelStatsCommandTests()
    {
        _data = Path.Combine(_root, "data");
        _db = Path.Combine(_data, "total-recall.db");
        Directory.CreateDirectory(_data);
        using var conn = SqliteConnection.Open(_db, pooling: false);
        MigrationRunner.RunMigrations(conn);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private PanelStatsCommand Command(Func<string>? dbPath = null, Func<string>? dataDir = null) => new(
        () => new ConfigLoader().LoadEffectiveConfig(Path.Combine(_root, "config.toml")), // absent: the defaults
        dbPath ?? (() => _db), dataDir ?? (() => _data), _out, _err);

    [Fact]
    public async Task Json_prints_the_figures_on_one_line()
    {
        Assert.Equal(0, await Command().RunAsync(["--json"]));

        var line = _out.ToString().TrimEnd();
        Assert.StartsWith("{\"databaseBytes\":", line);
        Assert.Contains("\"warm\":{\"total\":0,\"neverRecalled\":0}", line);
        Assert.DoesNotContain("\n", line);
    }

    [Fact]
    public async Task Project_dir_is_accepted_and_changes_nothing()
    {
        Assert.Equal(0, await Command().RunAsync(["--json", "--project-dir", "/nowhere"]));
        Assert.StartsWith("{\"databaseBytes\":", _out.ToString());
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("--project-dir")]
    public async Task An_unknown_argument_prints_usage(string argument)
    {
        Assert.Equal(2, await Command().RunAsync([argument]));
        Assert.Contains("Usage: total-recall panel stats", _err.ToString());
    }

    [Fact]
    public async Task Plain_output_says_what_it_could_not_read()
    {
        var missing = Path.Combine(_root, "none");

        Assert.Equal(0, await Command(() => Path.Combine(missing, "x.db"), () => missing).RunAsync([]));

        Assert.Equal(
            ["database: unavailable", "data folder: unavailable", "warm never recalled: unavailable",
                "last 14 days: unavailable"],
            _out.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Plain_output_gives_the_figures()
    {
        Assert.Equal(0, await Command().RunAsync([]));

        var text = _out.ToString();
        Assert.Contains("warm never recalled: 0 of 0", text);
        Assert.Contains("last 14 days: 0 stored, 0 searches", text);
    }

    [Fact]
    public void Is_registered()
    {
        Assert.Contains(CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "stats");
    }
}

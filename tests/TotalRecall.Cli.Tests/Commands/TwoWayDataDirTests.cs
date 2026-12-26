using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Cli;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

/// <summary>A data directory or database path that names two places (see TwoWayPath), as each command meets it.</summary>
[Collection("ConsoleCapture")]
public sealed class TwoWayDataDirTests : IDisposable
{
    private static readonly string[] Names = ["TOTAL_RECALL_HOME", "TOTAL_RECALL_DB_PATH"];
    private readonly string?[] _before = Names.Select(Environment.GetEnvironmentVariable).ToArray();
    private readonly string _tmp = Directory.CreateTempSubdirectory("tr-two-way-cli-").FullName;

    public TwoWayDataDirTests()
    {
        Directory.CreateDirectory(Path.Combine(_tmp, "real", "inner"));
        if (!OperatingSystem.IsWindows())
            Directory.CreateSymbolicLink(Path.Combine(_tmp, "link"), Path.Combine(_tmp, "real", "inner"));
        Environment.SetEnvironmentVariable("TOTAL_RECALL_DB_PATH", null);
    }

    public void Dispose()
    {
        foreach (var (name, value) in Names.Zip(_before)) Environment.SetEnvironmentVariable(name, value);
        Directory.Delete(_tmp, recursive: true);
    }

    private static async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        var (stdout, stderr, stdin) = (Console.Out, Console.Error, Console.In);
        var (o, e) = (new StringWriter(), new StringWriter());
        try
        {
            Console.SetOut(o);
            Console.SetError(e);
            Console.SetIn(new StringReader("{}"));
            return (await CliApp.RunAsync(args), o.ToString(), e.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Console.SetIn(stdin);
        }
    }

    private void NothingCreated()
    {
        Assert.False(Path.Exists(Path.Combine(_tmp, "store")));
        Assert.False(Path.Exists(Path.Combine(_tmp, "real", "store")));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("config", "set", "tiers.warm.similarity_threshold", "0.6")]
    [InlineData("usage")]
    public async Task ACommandThatNeedsTheDataDirectory_FailsNamingTheSetting(params string[] args)
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", _tmp + "/link/../store");

        var (code, _, err) = await Run(args);

        Assert.Equal(1, code);
        Assert.Contains("TOTAL_RECALL_HOME", err);
        Assert.Contains("two different places", err);
        NothingCreated();
    }

    [Theory]
    [InlineData("{}", "pinned-floor", "--host", "claude-code")]
    [InlineData("{}", "whats-new", "--host", "claude-code", "--format", "claude-code")]
    [InlineData("{\"storage\":null", "panel", "status", "--json")]
    [InlineData("database: unavailable", "panel", "stats")]
    public async Task AFailSafeCommand_KeepsItsExitCodeAndShape(string start, params string[] args)
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", _tmp + "/link/../store");

        var (code, output, _) = await Run(args);

        Assert.Equal(0, code);
        Assert.StartsWith(start, output);
        NothingCreated();
    }

    [Fact]
    public async Task ATwoWayDatabasePath_StatusFails_ConfigSetStillWrites()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Path.Combine(_tmp, "home");
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", home);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_DB_PATH", _tmp + "/link/../store/x.db");

        var status = await Run("status");
        Assert.Equal(1, status.Code);
        Assert.Contains("TOTAL_RECALL_DB_PATH", status.Err);
        NothingCreated();

        var set = await Run("config", "set", "tiers.warm.similarity_threshold", "0.6");
        Assert.Equal(0, set.Code);
        Assert.Contains("snapshot failed", set.Err);
        Assert.Contains("TOTAL_RECALL_DB_PATH", set.Err);
        Assert.True(File.Exists(Path.Combine(home, "config.toml")));
        NothingCreated();
    }

    [Fact]
    public async Task ATwoWayArchivePath_OnlyTheArchiveIsRefused()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Path.Combine(_tmp, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.toml"), $"[transcripts]\ndb_path = \"{_tmp}/link/../store/a.db\"\n");
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", home);

        var status = await Run("transcripts", "status");
        Assert.Contains("transcripts.db_path", status.Out + status.Err);
        NothingCreated();

        var panel = await Run("panel", "status", "--json");
        Assert.Equal(0, panel.Code);
        NothingCreated();
    }
}

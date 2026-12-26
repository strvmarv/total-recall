// src/TotalRecall.Cli/Commands/Panel/PanelStatsCommand.cs
//
// `total-recall panel stats [--json] [--project-dir <dir>]`: the read-only store
// health figures of the panel's Stats view. Exits 0 whatever could be read; a
// figure that could not be read is null (plain output: "unavailable"). The
// project directory is taken so that the panel calls both its commands alike;
// the figures are of all projects.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Panel;

namespace TotalRecall.Cli.Commands.Panel;

public sealed class PanelStatsCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall panel stats [--json] [--project-dir <dir>]";

    private readonly Func<Core.Config.TotalRecallConfig> _loadConfig;
    private readonly Func<string> _dbPath;
    private readonly Func<string> _dataDir;
    private readonly TextWriter? _out;
    private readonly TextWriter? _err;

    public PanelStatsCommand()
    {
        _loadConfig = static () => new ConfigLoader().LoadEffectiveConfig();
        _dbPath = ConfigLoader.GetDbPath; // not called here: a bad path must not fail the registry
        _dataDir = ConfigLoader.GetDataDir;
    }

    public PanelStatsCommand(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, Func<string> dataDir,
        TextWriter output, TextWriter error)
    {
        _loadConfig = loadConfig ?? throw new ArgumentNullException(nameof(loadConfig));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _err = error ?? throw new ArgumentNullException(nameof(error));
    }

    public string Name => "stats";
    public string? Group => "panel";
    public string Description => "Print the store health figures the Claude Code panel shows (read-only)";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        var json = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json")
            {
                json = true;
            }
            else if (args[i] == "--project-dir" && i + 1 < args.Length)
            {
                i++;
            }
            else
            {
                (_err ?? Console.Error).WriteLine(Usage);
                return 2;
            }
        }

        var stats = PanelStatsReader.Read(_loadConfig, _dbPath, _dataDir);
        var output = _out ?? Console.Out;
        if (json)
        {
            output.WriteLine(PanelStatsReader.ToJson(stats));
            return 0;
        }

        output.WriteLine($"database: {Bytes(stats.DatabaseBytes)}");
        output.WriteLine($"data folder: {Bytes(stats.FolderBytes)}");
        output.WriteLine(stats.Warm is { } warm
            ? $"warm never recalled: {Number(warm.NeverRecalled)} of {Number(warm.Total)}"
            : "warm never recalled: unavailable");
        output.WriteLine(stats.Days is { } days
            ? $"last 14 days: {Number(days.Sum(d => d.Stored))} stored, {Number(days.Sum(d => d.Searched))} searches"
            : "last 14 days: unavailable");
        return 0;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Bytes(long? bytes) => bytes is { } value
        ? value.ToString(CultureInfo.InvariantCulture) + " bytes"
        : "unavailable";
}

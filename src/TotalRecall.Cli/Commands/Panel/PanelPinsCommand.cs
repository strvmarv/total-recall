// src/TotalRecall.Cli/Commands/Panel/PanelPinsCommand.cs
//
// `total-recall panel pins [--json]`: the pinned entries of all projects, for a
// panel with no total-recall server to ask. Read-only. Exits 0 whatever could
// be read; pins that could not be read are null (plain output: "unknown").

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Panel;

namespace TotalRecall.Cli.Commands.Panel;

public sealed class PanelPinsCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall panel pins [--json]";

    private readonly Func<Core.Config.TotalRecallConfig> _loadConfig;
    private readonly Func<string> _dbPath;
    private readonly TextWriter? _out;
    private readonly TextWriter? _err;

    public PanelPinsCommand()
    {
        _loadConfig = static () => new ConfigLoader().LoadEffectiveConfig();
        _dbPath = ConfigLoader.GetDbPath; // not called here: a bad path must not fail the registry
    }

    public PanelPinsCommand(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, TextWriter output, TextWriter error)
    {
        _loadConfig = loadConfig ?? throw new ArgumentNullException(nameof(loadConfig));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _err = error ?? throw new ArgumentNullException(nameof(error));
    }

    public string Name => "pins";
    public string? Group => "panel";
    public string Description => "Print the pinned entries for a panel (read-only)";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        var json = false;
        foreach (var arg in args)
        {
            if (arg != "--json")
            {
                (_err ?? Console.Error).WriteLine(Usage);
                return 2;
            }
            json = true;
        }

        var list = PanelMemoryReader.Pins(_loadConfig, _dbPath);
        var output = _out ?? Console.Out;
        if (json)
        {
            output.WriteLine(PanelMemoryReader.ToJson(list));
            return 0;
        }

        PanelText.Line(output, "", "pinned", list is null ? "unknown" : list.Total.ToString(CultureInfo.InvariantCulture));
        foreach (var pin in list?.Pins ?? [])
        {
            PanelText.Line(output, "", "id", pin.Id);
            PanelText.Line(output, "  ", "type", pin.ContentType);
            PanelText.Line(output, "  ", "project", pin.Project);
            PanelText.TextLines(output, "  ", pin.Content);
        }
        return 0;
    }
}

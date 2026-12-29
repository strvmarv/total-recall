// src/TotalRecall.Cli/Commands/Panel/PanelShowCommand.cs
//
// `total-recall panel show <id> [--json]`: one entry with its whole text, for a
// panel with no total-recall server to ask. Read-only: unlike memory_get it
// counts no access. Exits 0 whatever could be read; the state says what was.

using System;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Panel;

namespace TotalRecall.Cli.Commands.Panel;

public sealed class PanelShowCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall panel show <id> [--json]";

    private readonly Func<Core.Config.TotalRecallConfig> _loadConfig;
    private readonly Func<string> _dbPath;
    private readonly TextWriter? _out;
    private readonly TextWriter? _err;

    public PanelShowCommand()
    {
        _loadConfig = static () => new ConfigLoader().LoadEffectiveConfig();
        _dbPath = ConfigLoader.GetDbPath; // not called here: a bad path must not fail the registry
    }

    public PanelShowCommand(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, TextWriter output, TextWriter error)
    {
        _loadConfig = loadConfig ?? throw new ArgumentNullException(nameof(loadConfig));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _err = error ?? throw new ArgumentNullException(nameof(error));
    }

    public string Name => "show";
    public string? Group => "panel";
    public string Description => "Print one entry in full for a panel (read-only)";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        // the first argument is the id whatever it looks like: an id may start with a dash
        if (args.Length is 0 or > 2 || (args.Length == 2 && args[1] != "--json"))
        {
            (_err ?? Console.Error).WriteLine(Usage);
            return 2;
        }

        var entry = PanelMemoryReader.Show(_loadConfig, _dbPath, args[0]);
        var output = _out ?? Console.Out;
        if (args.Length == 2)
        {
            output.WriteLine(PanelMemoryReader.ToJson(entry));
            return 0;
        }

        PanelText.Line(output, "", "state", entry.State);
        if (entry.State == "shown")
        {
            PanelText.Line(output, "", "type", entry.ContentType);
            PanelText.Line(output, "", "project", entry.Project);
            PanelText.TextLines(output, "", entry.Text);
        }
        return 0;
    }
}

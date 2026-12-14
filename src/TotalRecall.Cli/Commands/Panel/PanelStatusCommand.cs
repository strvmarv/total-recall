// src/TotalRecall.Cli/Commands/Panel/PanelStatusCommand.cs
//
// `total-recall panel status [--json] [--project-dir <dir>]`: the read-only
// values the Claude Code panel draws. Exits 0 whatever could be read; a value
// that could not be read is null (plain output: "unavailable").

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.WhatsNew;

namespace TotalRecall.Cli.Commands.Panel;

public sealed class PanelStatusCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall panel status [--json] [--project-dir <dir>]";

    private readonly Func<Core.Config.TotalRecallConfig> _loadConfig;
    private readonly Func<string> _dbPath;
    private readonly Func<string?> _readUpdate;
    private readonly TextWriter? _out;
    private readonly TextWriter? _err;
    private readonly Func<DateTimeOffset>? _now;
    private readonly TimeZoneInfo? _zone;
    private readonly PanelSyncEnvironment? _sync;

    public PanelStatusCommand()
    {
        _loadConfig = static () => new ConfigLoader().LoadEffectiveConfig();
        _dbPath = ConfigLoader.GetDbPath; // not called here: a bad path must not fail the registry
        _readUpdate = static () => PanelUpdate.Read(
            WhatsNewState.DefaultDir(),
            CliApp.CurrentVersion,
            ConfigLoader.LoadUpdatesNoticeEnabled(),
            ConfigLoader.LoadUpdatesCheckEnabled(),
            Environment.GetEnvironmentVariable(UpdateSettings.NoUpdateCheckEnvVar));
    }

    public PanelStatusCommand(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, TextWriter output, TextWriter error,
        Func<string?>? readUpdate = null, Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null,
        PanelSyncEnvironment? sync = null)
    {
        _loadConfig = loadConfig ?? throw new ArgumentNullException(nameof(loadConfig));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _err = error ?? throw new ArgumentNullException(nameof(error));
        _readUpdate = readUpdate ?? (static () => null);
        _now = now;
        _zone = zone;
        _sync = sync;
    }

    public string Name => "status";
    public string? Group => "panel";
    public string Description => "Print the values the Claude Code panel shows (read-only)";

    // user documentation arrives with the panel's last part
    public bool Hidden => true;

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        var json = false;
        var projectDir = "."; // the working directory; the resolver fails soft if it is gone
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json")
            {
                json = true;
            }
            else if (args[i] == "--project-dir" && i + 1 < args.Length)
            {
                projectDir = args[++i];
            }
            else
            {
                (_err ?? Console.Error).WriteLine(Usage);
                return 2;
            }
        }

        var status = PanelStatusReader.Read(
            _loadConfig, _dbPath, projectDir, _readUpdate, now: _now, zone: _zone, sync: _sync);
        var output = _out ?? Console.Out;
        if (json)
        {
            output.WriteLine(PanelStatusReader.ToJson(status));
            return 0;
        }

        output.WriteLine($"storage: {status.Storage ?? "unavailable"}");
        output.WriteLine(status.Pins is { } pins
            ? $"pins: {pins.Count} (~{pins.Tokens} tokens each injection)"
            : "pins: unavailable");
        output.WriteLine(status.Memory is { } memory
            ? $"memory: {memory.Hot} hot, {memory.Warm} warm, {memory.Cold} cold"
            : "memory: unavailable");
        output.WriteLine(status.Knowledge is { } knowledge
            ? $"knowledge: {Counted(knowledge.Collections, "collection")}, {Counted(knowledge.Chunks, "chunk")}"
            : "knowledge: unavailable");
        output.WriteLine(status.Reembed is { } reembed
            ? $"embeddings: {(reembed ? "out of date" : "current")}"
            : "embeddings: unavailable");
        if (status.Tokens is { } tokens)
        {
            output.WriteLine(Spent("today", tokens.Today));
            output.WriteLine(Spent("7 days", tokens.Week));
            output.WriteLine(Spent("30 days", tokens.Month));
            output.WriteLine($"tokens counted: {LocalTime(tokens.CountedAt)}");
        }
        else
        {
            output.WriteLine("tokens: unavailable");
        }

        // no line without a value: someone who never set sync up sees nothing about it
        if (status.Sync is { } sync)
            output.WriteLine(SyncLine(sync));

        output.WriteLine(status.Update is { } update ? $"update: {update} is available" : "update: none");
        return 0;
    }

    private string SyncLine(PanelSync sync)
    {
        if (!sync.Joined)
            return "sync: stopped (this machine is not joined)";
        // no success and no error: nothing says that a run ever ended
        var lastRun = sync.LastError ? "last run failed"
            : sync.LastSuccess is null ? "no run recorded"
            : "last run ok";
        var background = sync.IntervalSeconds == 0
            ? "background off"
            : $"every {sync.IntervalSeconds.ToString(CultureInfo.InvariantCulture)}s";
        return $"sync: last success {LocalTime(sync.LastSuccess)}, {lastRun}, "
            + $"{sync.Review} to review, {sync.Blocked} held back, {background}";
    }

    private static string Spent(string window, PanelTokenWindow tokens) =>
        $"tokens {window}: {Figure(tokens.In)} in, {Figure(tokens.Out)} out";

    private static string Figure(long? tokens) => tokens?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private string LocalTime(long? milliseconds) => milliseconds is { } at
        ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), _zone ?? TimeZoneInfo.Local)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
        : "never";

    private static string Counted(long count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}

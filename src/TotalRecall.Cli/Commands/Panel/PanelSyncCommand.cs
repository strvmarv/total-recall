// src/TotalRecall.Cli/Commands/Panel/PanelSyncCommand.cs
//
// `total-recall panel sync [--json]`: the read-only git sync and transcript
// archive state of the panel's Sync view. Exits 0 whatever could be read; a
// value that could not be read is null (plain output: "unknown"). The config is
// read as it is on disk now.

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Tomlyn.Model;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Panel;

namespace TotalRecall.Cli.Commands.Panel;

public sealed class PanelSyncCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall panel sync [--json]";

    private readonly Func<TomlTable> _loadTable;
    private readonly Func<string> _dbPath;
    private readonly TextWriter? _out;
    private readonly TextWriter? _err;
    private readonly PanelSyncEnvironment? _sync;
    private readonly Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? _inspect;

    public PanelSyncCommand()
    {
        _loadTable = static () => new ConfigLoader().LoadEffectiveTable();
        _dbPath = ConfigLoader.GetDbPath; // not called here: a bad path must not fail the registry
    }

    public PanelSyncCommand(
        Func<TomlTable> loadTable, Func<string> dbPath, TextWriter output, TextWriter error,
        PanelSyncEnvironment? sync = null, Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect = null)
    {
        _loadTable = loadTable ?? throw new ArgumentNullException(nameof(loadTable));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _err = error ?? throw new ArgumentNullException(nameof(error));
        _sync = sync;
        _inspect = inspect;
    }

    public string Name => "sync";
    public string? Group => "panel";
    public string Description => "Print the git sync and transcript archive state the Claude Code panel shows (read-only)";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        var json = false;
        foreach (var argument in args)
        {
            if (argument != "--json")
            {
                (_err ?? Console.Error).WriteLine(Usage);
                return 2;
            }
            json = true;
        }

        var view = PanelSyncViewReader.Read(_loadTable, _dbPath, _sync, _inspect);
        var output = _out ?? Console.Out;
        if (json)
        {
            output.WriteLine(PanelSyncViewReader.ToJson(view));
            return 0;
        }

        PrintGit(output, view.Git);
        PrintArchive(output, view.Archive);
        return 0;
    }

    private static void PrintGit(TextWriter output, PanelGitSection? git)
    {
        output.WriteLine($"git sync: {git?.State ?? "unknown"}");
        switch (git?.State)
        {
            case "unavailable":
                Line(output, "storage", git.Storage);
                break;
            case "broken":
                Line(output, "reason", git.Reason);
                break;
            case "notJoined":
                Line(output, "remote", git.Remote);
                Line(output, "branch", git.Branch);
                break;
            case "joined":
                Line(output, "remote", git.Remote);
                Line(output, "branch", git.Branch);
                Line(output, "last success", Number(git.LastSuccess));
                Line(output, "last error", Flag(git.LastError));
                Line(output, "waiting", Number(git.Waiting));
                Line(output, "blocked", Number(git.Blocked));
                break;
        }
    }

    private static void PrintArchive(TextWriter output, PanelArchiveSection? archive)
    {
        if (archive is null)
        {
            output.WriteLine("transcripts: unknown");
            return;
        }

        output.WriteLine($"transcripts: {(archive.Enabled ? "on" : "off")}");
        Line(output, "supported", Flag(archive.Supported));
        Line(output, "sessions", Number(archive.Counts?.Sessions));
        Line(output, "chunks", Number(archive.Counts?.Chunks));
        Line(output, "waiting", Number(archive.Counts?.Waiting));
        Line(output, "failed", Number(archive.Counts?.Failed));
        Line(output, "uncounted", archive.Uncounted);
        Line(output, "embedder ready", archive.Embedder is { } e ? Flag(e.Ready) : null);
        Line(output, "embedder reason", archive.Embedder?.Reason);
        Line(output, "last run at", Number(archive.LastRun?.At));
        Line(output, "last run embedded", Number(archive.LastRun?.Embedded));
        Line(output, "last run remaining", Number(archive.LastRun?.Remaining));
        Line(output, "last run how", archive.LastRun?.How);
    }

    private static void Line(TextWriter output, string name, string? value) =>
        output.WriteLine($"  {name}: {value ?? "unknown"}");

    private static string Flag(bool value) => value ? "true" : "false";

    private static string? Number(long? value) => value?.ToString(CultureInfo.InvariantCulture);
}

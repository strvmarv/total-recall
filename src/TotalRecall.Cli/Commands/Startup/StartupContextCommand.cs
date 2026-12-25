// src/TotalRecall.Cli/Commands/Startup/StartupContextCommand.cs
//
// `total-recall startup-context --host <id>`: the backend of a host's session-start
// hook. It puts the pinned directives and the hot memories into the session, so that
// they are there even when the model never calls session_start.
//
// It only reads. Memory that can't be loaded is always reported, to the model and to
// the person, by a fixed text: an error message can hold a connection string.

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Cli.Commands.Startup;

public sealed class StartupContextCommand : ICliCommand
{
    public const string BadConfig = "the configuration can't be read";
    public const string BadPayload = "the hook's input can't be read";

    // The server starts at the same moment and may be creating or migrating the database. Must stay below the time limit
    // of the hook script (hooks/startup-context/run-engine.js).
    private static readonly TimeSpan DefaultRetryFor = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(200);

    private readonly Func<Core.Config.TotalRecallConfig> _loadConfig = () => new ConfigLoader().LoadEffectiveConfig();
    private readonly Func<string> _dbPath = ConfigLoader.GetDbPath;
    private readonly TextReader? _in;
    private readonly TextWriter? _out;
    private readonly TimeSpan _retryFor = DefaultRetryFor;

    public StartupContextCommand() { }

    public StartupContextCommand(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, TextReader input, TextWriter output,
        TimeSpan retryFor)
    {
        _loadConfig = loadConfig ?? throw new ArgumentNullException(nameof(loadConfig));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _in = input ?? throw new ArgumentNullException(nameof(input));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _retryFor = retryFor;
    }

    public string Name => "startup-context";
    public string? Group => null;
    public string Description => "Session-start hook: print the pinned directives and hot memories (--host claude-code)";

    public Task<int> RunAsync(string[] args)
    {
        var id = args is ["--host", var value] ? value : null;
        if (StartupHost.For(id) is not { } host)
        {
            Console.Error.WriteLine("startup-context: usage: total-recall startup-context --host claude-code");
            return Task.FromResult(2);
        }

        (_out ?? Console.Out).WriteLine(host.Format(Read(host)));
        return Task.FromResult(0);
    }

    private StartupOutput Read(StartupHost host)
    {
        string? source, cwd;
        try
        {
            (source, cwd) = ParsePayload((_in ?? Console.In).ReadToEnd());
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("startup-context: the hook's input could not be read", ex);
            return StartupOutput.NotLoaded(BadPayload, host.ToolFor(null));
        }

        if (host.KeepsMemory(source))
            return StartupOutput.StillThere;

        var tool = host.ToolFor(source);
        Core.Config.TotalRecallConfig config;
        string dbPath;
        try
        {
            config = _loadConfig();
            dbPath = _dbPath();
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("startup-context: the config could not be read", ex);
            return StartupOutput.NotLoaded(BadConfig, tool);
        }

        var clock = Stopwatch.StartNew();
        while (true)
        {
            var (output, failure) = TryLoad(config, dbPath, cwd ?? Environment.CurrentDirectory, host.MaxChars, tool);
            if (failure is null)
                return output;
            if (failure == ReadOnlyStore.LoginRefused || clock.Elapsed >= _retryFor)
                return StartupOutput.NotLoaded(failure, tool);
            Thread.Sleep(RetryEvery);
        }
    }

    /// <summary>An empty payload is a start in the current directory: the command was run by hand.</summary>
    private static (string? Source, string? Cwd) ParsePayload(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null);
        using var doc = JsonDocument.Parse(json);
        return (GetString(doc.RootElement, "source"), GetString(doc.RootElement, "cwd"));
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static (StartupOutput Output, string? Failure) TryLoad(
        Core.Config.TotalRecallConfig config, string dbPath, string projectDir, int maxChars, string tool)
    {
        try
        {
            using var opened = ReadOnlyStore.Open(config, dbPath);
            return opened.Store is { } store
                ? (Render(store, config, projectDir, maxChars, tool), null)
                : (StartupOutput.Nothing, opened.Failure);
        }
        catch (Exception ex)
        {
            ExceptionLogger.LogChain("startup-context: the memory could not be read", ex);
            return (StartupOutput.Nothing, ReadOnlyStore.Unreadable);
        }
    }

    /// <summary>Lists what <c>session_start</c> puts into its context, in the same order and with the same settings.</summary>
    private static StartupOutput Render(
        IStore store, Core.Config.TotalRecallConfig config, string projectDir, int maxChars, string tool)
    {
        var pinned = config.Tiers.Pinned;
        var projectScoping = !FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(pinned) || pinned.Value.ProjectScoping;
        var sticky = (PinnedScope.OptsFor(new ProjectResolver().Resolve(projectDir), projectScoping)
            ?? new ListEntriesOpts()) with { StickyOnly = true };
        var budget = config.Tiers.Hot.TokenBudget;

        return StartupOutput.Loaded(
            store.List(Tier.Hot, ContentType.Memory, sticky),
            store.List(Tier.Hot, ContentType.Knowledge, sticky),
            store.List(Tier.Hot, ContentType.Memory, new ListEntriesOpts { ExcludeSticky = true }),
            budget > 0 ? budget : new BuildContextOptions().TokenBudget,
            maxChars,
            tool);
    }
}

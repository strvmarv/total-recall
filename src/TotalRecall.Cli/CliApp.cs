// Plan 5 Task 5.1 (pivot) — hand-rolled subcommand dispatcher.
//
// Task 5.0 pinned Spectre.Console.Cli 0.55.0 and claimed AOT-clean, but that
// verification was hollow: no code actually instantiated CommandApp, so the
// library was trimmed as unreachable. The first real use triggered
// IL2026/IL3050/IL3053/IL3000/IL2104 warnings from inside the library itself.
// Plan 5 Task 5.0 pre-authorized a hand-rolled fallback — this is it.
//
// Design constraints:
//   * Zero reflection. Everything explicit and switch-based.
//   * Shape mirrors Spectre.Console.Cli conceptually (register commands in a
//     registry; dispatcher routes by verb) so we can swap back later with
//     minimal churn once upstream lands an AOT-clean release.
//   * Two-level dispatch: top-level verbs or group verbs (e.g. "eval report",
//     "memory promote", "kb list", "config get").
//   * `--help` / `--version` at top level; `<verb> --help` per command.
//   * Spectre.Console (the rendering package, without .Cli) IS AOT-clean on
//     its own, so AnsiConsole.WriteLine is used on the --version path to give
//     us a real AOT smoke test of the rendering dependency from Main.

using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Spectre.Console;
using TotalRecall.Infrastructure.Config;

namespace TotalRecall.Cli;

/// <summary>
/// A single CLI leaf command. Task 5.2+ adds implementations and registers
/// them in <see cref="CliApp.BuildRegistry"/>.
/// </summary>
public interface ICliCommand
{
    /// <summary>Verb name (e.g. "migrate", "report", "promote").</summary>
    string Name { get; }

    /// <summary>
    /// Optional group name for two-level verbs (e.g. "eval" for "eval report").
    /// Null for top-level commands.
    /// </summary>
    string? Group { get; }

    /// <summary>One-line description shown in --help output.</summary>
    string Description { get; }

    /// <summary>
    /// Optional usage line(s) shown under the description in <c>--help</c>. Null for none.
    /// </summary>
    string? Usage => null;

    /// <summary>
    /// True for a command that still dispatches and answers its own <c>--help</c> but is left out of the top-level help
    /// (and a group whose commands are all hidden is left out too). The group help lists every command of the group.
    /// </summary>
    bool Hidden => false;

    /// <summary>
    /// Runs the command with the residual args (after the verb). Returns
    /// the process exit code. Async because some commands (e.g. migrate)
    /// perform I/O and embedding generation that are naturally awaitable.
    /// </summary>
    Task<int> RunAsync(string[] args);
}

public static class CliApp
{
    private const string AppName = "total-recall";

    // Read the version from the entry-point assembly's InformationalVersion
    // attribute at runtime. This is set by `dotnet publish -p:Version=X` in
    // the release workflow; local dev builds without an explicit Version
    // fall back to the csproj default (1.0.0) which is fine for non-release
    // use. Reflection over assembly attributes is AOT-safe — attributes are
    // metadata, not IL, and are preserved through trimming.
    //
    // Prior implementation hardcoded "0.1.0" as a const; that stuck in every
    // release binary including 0.8.0-beta.4, so `total-recall --version`
    // always lied. See Fix C in the beta-native-deps PR for the wiring.
    private static readonly string AppVersion = ResolveAppVersion();

    /// <summary>The running app version (build metadata stripped), for commands that need it.</summary>
    internal static string CurrentVersion => AppVersion;

    private const int ExitOk = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 2;

    private static string ResolveAppVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(CliApp).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            // AssemblyInformationalVersion can carry a +<sha> suffix added by
            // SourceLink; strip it for human-facing output.
            var plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "unknown";
    }

    // Overrideable for tests. Null => use the real registry.
    private static IReadOnlyList<ICliCommand>? _overrideRegistry;

    /// <summary>
    /// Async dispatcher. Plan 6 Task 6.3a flipped the entry point async as
    /// part of making Host.Program.Main <c>async Task&lt;int&gt;</c>; this
    /// closes Plan 5 carry-forward #7 (sync-over-async at CliApp dispatch).
    /// </summary>
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            return await DispatchAsync(args).ConfigureAwait(false);
        }
        // A command that reads a path setting outside its own error handling says why instead of crashing.
        catch (SqliteDbPathException ex)
        {
            Console.Error.WriteLine($"{AppName}: {ex.Message}");
            return ExitFailure;
        }
    }

    private static async Task<int> DispatchAsync(string[] args)
    {
        if (args.Length == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help")
        {
            PrintTopLevelHelp();
            return ExitOk;
        }

        if (args[0] == "--version" || args[0] == "-v")
        {
            // Intentionally rendered through Spectre.Console so every AOT
            // publish smoke-tests the rendering dependency from Main.
            AnsiConsole.WriteLine($"{AppName} {AppVersion}");
            return ExitOk;
        }

        var registry = _overrideRegistry ?? BuildRegistry();
        var head = args[0];

        // Group dispatch: "eval report --flag" -> look up (group="eval", name="report").
        if (IsKnownGroup(registry, head))
        {
            // `--json` may stand ahead of the sync verb (#401): it moves behind it, and with it a missing or
            // unknown verb is a usage object instead of help on standard output
            if (head == "sync" && args.Contains("--json"))
            {
                string[] rest1 = [.. args.Skip(1).SkipWhile(a => a == "--json")];
                var verb = rest1.Length > 0 ? rest1[0] : null;
                if (verb is "--help" or "-h")
                    args = [head, .. rest1];
                else if (verb is null)
                    return Commands.Sync.SyncOutput.NoCommand("sync: a command is required", "a command is required");
                else if (FindCommand(registry, head, verb) is null)
                    return Commands.Sync.SyncOutput.NoCommand($"{AppName}: unknown command '{head} {verb}'", "unknown command");
                else if (args[1] == "--json")
                    args = [head, verb, "--json", .. rest1[1..]];
            }

            if (args.Length < 2 || args[1] == "--help" || args[1] == "-h")
            {
                PrintGroupHelp(registry, head);
                return ExitOk;
            }

            var groupVerb = args[1];
            var groupCmd = FindCommand(registry, head, groupVerb);
            if (groupCmd is null)
            {
                Console.Error.WriteLine($"{AppName}: unknown command '{head} {groupVerb}'");
                PrintTopLevelHelp();
                return ExitUsage;
            }

            var rest = new string[args.Length - 2];
            Array.Copy(args, 2, rest, 0, rest.Length);
            if (HasHelpFlag(rest))
            {
                PrintCommandHelp(groupCmd);
                return ExitOk;
            }
            return await groupCmd.RunAsync(rest).ConfigureAwait(false);
        }

        // Leaf dispatch: top-level verb.
        var leaf = FindCommand(registry, null, head);
        if (leaf is null)
        {
            Console.Error.WriteLine($"{AppName}: unknown command '{head}'");
            PrintTopLevelHelp();
            return ExitUsage;
        }

        var leafRest = new string[args.Length - 1];
        Array.Copy(args, 1, leafRest, 0, leafRest.Length);
        if (HasHelpFlag(leafRest))
        {
            PrintCommandHelp(leaf);
            return ExitOk;
        }
        return await leaf.RunAsync(leafRest).ConfigureAwait(false);
    }

    /// <summary>
    /// Sync shim over <see cref="RunAsync"/> for callers (and tests) that
    /// predate the Plan 6 async flip. Prefer <see cref="RunAsync"/> in new
    /// code. This shim is a straight GetAwaiter().GetResult() because the
    /// async body never posts to a SynchronizationContext — console apps
    /// run on the default context.
    /// </summary>
    public static int Run(string[] args) =>
        RunAsync(args).GetAwaiter().GetResult();

    /// <summary>
    /// Test seam: swap in a synthetic registry for the duration of a test.
    /// Pass null to restore the real registry. Public because the CLI test
    /// project is a separate assembly; no InternalsVisibleTo needed.
    /// </summary>
    public static void SetRegistryForTestsInternal(IReadOnlyList<ICliCommand>? registry)
    {
        _overrideRegistry = registry;
    }

    /// <summary>
    /// Test seam: the registry a run would use right now (the override when one is set, else the production one), so a
    /// test can enumerate every command or build a registry that lacks some of them.
    /// </summary>
    public static IReadOnlyList<ICliCommand> GetRegistryForTestsInternal() => _overrideRegistry ?? BuildRegistry();

    /// <summary>
    /// Builds the production command registry. Task 5.2+ adds entries here.
    /// Intentionally a plain list — no plugin model, no reflection.
    /// </summary>
    private static IReadOnlyList<ICliCommand> BuildRegistry()
    {
        return new List<ICliCommand>
        {
            new Commands.CompactCommand(),
            new Commands.ImportHostCommand(),
            new Commands.StatusCommand(),
            new Commands.PinnedFloorCommand(),
            new Commands.Panel.PanelStatusCommand(),
            new Commands.Panel.PanelStatsCommand(),
            new Commands.Panel.PanelSyncCommand(),
            new Commands.Panel.PanelReviewCommand(),
            new Commands.Panel.PanelPinsCommand(),
            new Commands.Panel.PanelShowCommand(),
            new Commands.WhatsNewCommand(),
            new Commands.UsageCommand(),
            new Commands.MigrateCommand(),
            new Commands.ReindexEmbeddingsCommand(),
            new Commands.Eval.BenchmarkCommand(),
            new Commands.Eval.ReportCommand(),
            new Commands.Eval.CompareCommand(),
            new Commands.Eval.SnapshotCommand(),
            new Commands.Eval.GrowCommand(),
            new Commands.Memory.DemoteCommand(),
            new Commands.Memory.ExportCommand(),
            new Commands.Memory.HistoryCommand(),
            new Commands.Memory.ImportCommand(),
            new Commands.Memory.RecentCommand(),
            new Commands.Memory.InspectCommand(),
            new Commands.Memory.LineageCommand(),
            new Commands.Memory.PromoteCommand(),
            new Commands.Memory.PinCommand(),
            new Commands.Memory.UnpinCommand(),
            new Commands.Kb.ListCommand(),
            new Commands.Kb.RefreshCommand(),
            new Commands.Kb.RemoveCommand(),
            new Commands.Config.GetCommand(),
            new Commands.Config.SetCommand(),
            new Commands.Sync.InitCommand(),
            new Commands.Sync.JoinCommand(),
            new Commands.Sync.NowCommand(),
            new Commands.Sync.LeaveCommand(),
            new Commands.Sync.StatusCommand(),
            new Commands.Sync.DoctorCommand(),
            new Commands.Sync.UnblockCommand(),
            new Commands.Sync.ReviewCommand(),
            new Commands.Transcripts.EnableCommand(),
            new Commands.Transcripts.DisableCommand(),
            new Commands.Transcripts.StatusCommand(),
            new Commands.Transcripts.BackfillCommand(),
            new Commands.Transcripts.EmbedCommand(),
            new Commands.Transcripts.ForgetCommand(),
            new Commands.Transcripts.PruneCommand(),
            new Commands.Transcripts.RescanCommand(),
            new Commands.Transcripts.ReprojectCommand(),
            new Commands.Transcripts.UnforgetCommand(),
        };
    }

    private static bool IsKnownGroup(IReadOnlyList<ICliCommand> registry, string token)
    {
        foreach (var c in registry)
        {
            if (c.Group is not null && string.Equals(c.Group, token, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static ICliCommand? FindCommand(IReadOnlyList<ICliCommand> registry, string? group, string name)
    {
        foreach (var c in registry)
        {
            if (string.Equals(c.Group, group, StringComparison.Ordinal) &&
                string.Equals(c.Name, name, StringComparison.Ordinal))
            {
                return c;
            }
        }
        return null;
    }

    private static bool HasHelpFlag(string[] rest)
    {
        foreach (var a in rest)
        {
            if (a == "--help" || a == "-h")
            {
                return true;
            }
        }
        return false;
    }

    // NOTE: Help/group/command-help rendering intentionally uses plain
    // Console.WriteLine instead of AnsiConsole.WriteLine. Spectre.Console's
    // AnsiConsole binds its internal IAnsiConsole to Console.Out at type
    // init, which makes in-process Console.SetOut capture unreliable for
    // tests. The --version path still goes through AnsiConsole to give us
    // an AOT smoke test of the Spectre.Console rendering dependency from
    // Main (see Run above).
    private static void PrintTopLevelHelp()
    {
        var registry = _overrideRegistry ?? BuildRegistry();
        Console.WriteLine($"{AppName} {AppVersion}");
        Console.WriteLine("Usage: total-recall <command> [options]");
        Console.WriteLine("       total-recall <group> <command> [options]");
        Console.WriteLine("");
        Console.WriteLine("Options:");
        Console.WriteLine("  -h, --help       Show this help text");
        Console.WriteLine("  -v, --version    Show the total-recall version");
        Console.WriteLine("");
        Console.WriteLine("Server:");
        Console.WriteLine("  serve            Run the MCP stdio server (default)");
        Console.WriteLine("  ui               Launch the local web UI (total-recall ui --help)");
        Console.WriteLine("");

        if (registry.Count == 0)
        {
            Console.WriteLine("Commands: (no subcommands registered yet — Plan 5.2+)");
            return;
        }

        // Top-level leaves first (alphabetical), then groups (alphabetical).
        Console.WriteLine("Commands:");
        var leaves = new List<ICliCommand>();
        foreach (var c in registry)
        {
            if (c.Group is null && !c.Hidden) leaves.Add(c);
        }
        leaves.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var c in leaves)
        {
            Console.WriteLine($"  {c.Name,-16} {c.Description}");
        }

        var groupNames = new List<string>();
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in registry)
        {
            if (c.Group is not null && !c.Hidden && seenGroups.Add(c.Group))
            {
                groupNames.Add(c.Group);
            }
        }
        groupNames.Sort(StringComparer.Ordinal);
        foreach (var g in groupNames)
        {
            Console.WriteLine($"  {g,-16} <command> — use 'total-recall {g} --help'");
        }
    }

    private static void PrintGroupHelp(IReadOnlyList<ICliCommand> registry, string group)
    {
        Console.WriteLine($"Usage: total-recall {group} <command> [options]");
        Console.WriteLine("");
        Console.WriteLine("Commands:");
        foreach (var c in registry)
        {
            if (string.Equals(c.Group, group, StringComparison.Ordinal))
            {
                Console.WriteLine($"  {c.Name,-16} {c.Description}");
            }
        }
    }

    private static void PrintCommandHelp(ICliCommand cmd)
    {
        // A command with its own usage text gets no generated usage line beside it.
        if (cmd.Usage is null)
        {
            Console.WriteLine(cmd.Group is null
                ? $"Usage: total-recall {cmd.Name} [options]"
                : $"Usage: total-recall {cmd.Group} {cmd.Name} [options]");
            Console.WriteLine("");
        }
        Console.WriteLine(cmd.Description);
        if (cmd.Usage is not null)
        {
            Console.WriteLine("");
            Console.WriteLine(cmd.Usage);
        }
    }
}

// Shared by the `sync` setup commands: argument parsing and printing only. Everything else is SyncSetupService.
//
// Output (spec decision 3): results go to standard output; standard error carries notices and git's progress as they
// happen, then one `refused: <name>: <text>` line, then any `note:` lines. Exit 0 (done), 1 (refused or failed), 2 (usage).
// A failing write to standard output (a closed pipe) never changes the exit code.

using System;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

public abstract class SyncCommandBase : ICliCommand
{
    public abstract string Name { get; }
    public string? Group => "sync";
    public abstract string Description { get; }

    protected abstract string Usage { get; }

    /// <summary>The parsed arguments; a command reads only the fields it parses.</summary>
    protected sealed record SetupArgs(string? Address, string? Branch, string? Name = null, bool UseExisting = false, bool NoSync = false);

    /// <summary>The parsed arguments, or null after a usage error was printed.</summary>
    protected abstract SetupArgs? Parse(string[] args);

    protected abstract Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args);

    /// <summary>The environment the service gets; a test replaces parts of it.</summary>
    private protected virtual SyncSetupEnvironment Adjust(SyncSetupEnvironment env) => env;

    /// <summary>Runs after the result was printed and the setup service released its lock and connection.</summary>
    protected virtual Task AfterAsync(SetupArgs args, SetupResult result) => Task.CompletedTask;

    public async Task<int> RunAsync(string[] args)
    {
        var parsed = Parse(args);
        if (parsed is null)
            return 2;

        SetupResult result;
        var env = SyncSetupFactory.Create(line => Console.Error.WriteLine(line), out var probe);
        using (probe)
        {
            result = await RunServiceAsync(new SyncSetupService(Adjust(env)), parsed).ConfigureAwait(false);
            Print(result);
        }
        await AfterAsync(parsed, result).ConfigureAwait(false);
        return result.ExitCode;
    }

    internal static void Print(SetupResult result)
    {
        foreach (var line in result.Lines)
        {
            try
            {
                Console.Out.WriteLine(line);
            }
            catch (IOException)
            {
                // a closed pipe: the operation is done, whatever the reader saw
            }
        }
        if (result.Refusal is not null)
            Console.Error.WriteLine($"refused: {SyncSetup.refusalName(result.Refusal)}: {result.RefusalText}");
        foreach (var note in result.Notes)
            Console.Error.WriteLine(note);
    }

    protected int UsageError(string message)
    {
        Console.Error.WriteLine($"sync {Name}: {message}");
        Console.Error.WriteLine(Usage);
        return 2;
    }

    /// <summary>For the commands that take no arguments.</summary>
    protected SetupArgs? ParseNone(string[] args)
    {
        if (args.Length > 0)
        {
            UsageError("unexpected extra argument");
            return null;
        }
        return new SetupArgs(null, null);
    }
}

// Shared by the `sync` setup commands: argument parsing and printing only. Everything else is SyncSetupService.
//
// Output (spec decision 3): results go to standard output; standard error carries notices and git's progress as they
// happen, then one `refused: <name>: <text>` line, then any `note:` lines. Exit 0 (done), 1 (refused or failed), 2 (usage).
// A failing write to standard output (a closed pipe) never changes the exit code. `--json` is `SyncOutput`.

using System;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary>Whether a <c>sync</c> command takes a command line, asked without running it (no file, network or process).</summary>
internal interface ISyncArgumentCheck
{
    /// <param name="args">What follows the verb.</param>
    bool Accepts(string[] args);
}

public abstract class SyncCommandBase : ICliCommand, ISyncArgumentCheck
{
    public abstract string Name { get; }
    public string? Group => "sync";
    public abstract string Description { get; }

    protected abstract string Usage { get; }

    /// <summary>The parsed arguments; a command reads only the fields it parses.</summary>
    protected sealed record SetupArgs(string? Address, string? Branch, string? Name = null, bool UseExisting = false, bool NoSync = false);

    /// <summary>The parsed arguments, or null after <see cref="SyncOutput.Usage"/>.</summary>
    private protected abstract SetupArgs? Parse(SyncOutput output, string[] args);

    protected abstract Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args);

    /// <summary>The environment the service gets; a test replaces parts of it.</summary>
    private protected virtual SyncSetupEnvironment Adjust(SyncSetupEnvironment env) => env;

    /// <summary>The <c>--json</c> object, when the result's facts alone do not give it.</summary>
    private protected virtual SyncJson? Body(SetupArgs args, SetupResult result) => null;

    /// <summary>Reports the result, after the setup service released its lock and connection.</summary>
    private protected virtual Task<int> FinishAsync(SyncOutput output, SetupArgs args, SetupResult result) =>
        Task.FromResult(output.Finish(result, Body(args, result)));

    public Task<int> RunAsync(string[] args) => SyncOutput.RunAsync(Name, Usage, args, ExecuteAsync);

    bool ISyncArgumentCheck.Accepts(string[] args) => Accepts(args);

    internal bool Accepts(string[] args) => SyncOutput.Accepts(Name, args, (output, rest) => Parse(output, rest) is not null);

    private async Task<int> ExecuteAsync(SyncOutput output, string[] args)
    {
        var parsed = Parse(output, args);
        if (parsed is null)
            return 2;

        SetupResult result;
        var env = SyncSetupFactory.Create(line => Console.Error.WriteLine(line), out var probe);
        using (probe)
            result = await RunServiceAsync(new SyncSetupService(Adjust(env)), parsed).ConfigureAwait(false);
        return await FinishAsync(output, parsed, result).ConfigureAwait(false);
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

    /// <summary>For the commands that take no arguments.</summary>
    private protected static SetupArgs? ParseNone(SyncOutput output, string[] args)
    {
        if (args.Length > 0)
        {
            output.Usage("unexpected extra argument");
            return null;
        }
        return new SetupArgs(null, null);
    }
}

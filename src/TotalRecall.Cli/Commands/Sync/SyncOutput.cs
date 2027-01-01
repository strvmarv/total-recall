// Where a `sync` command writes (#401): text as before, or with `--json` exactly one single-line object on standard
// output. Standard error is the same either way, and so is the exit code.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

internal sealed class SyncOutput
{
    private const string Flag = "--json";
    private readonly string _usage;
    private bool _written;
    private bool _quiet;

    private SyncOutput(string command, string usage, bool json)
    {
        Command = command;
        _usage = usage;
        Json = json;
    }

    public bool Json { get; }

    /// <summary>The <c>command</c> field: the subcommand, with the <c>review</c> form once it is known.</summary>
    public string Command { get; set; }

    /// <summary>
    /// Takes every <c>--json</c> out of <paramref name="args"/> and runs the command. With it, an unexpected failure is
    /// status <c>failed</c>, exit 1; without it, the exception passes through.
    /// </summary>
    public static async Task<int> RunAsync(string command, string usage, string[] args, Func<SyncOutput, string[], Task<int>> run)
    {
        var json = args.Contains(Flag);
        var output = new SyncOutput(command, usage, json);
        var rest = args.Where(a => a != Flag).ToArray();
        if (!json)
            return await run(output, rest).ConfigureAwait(false);
        try
        {
            return await run(output, rest).ConfigureAwait(false);
        }
        catch (SqliteDbPathException ex)
        {
            Console.Error.WriteLine($"total-recall: {ex.Message}"); // the line `CliApp` writes without --json
            return output.Failed(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Console.Error, "sync " + output.Command, ex);
            return output.Failed(ex.Message);
        }
    }

    /// <summary><c>sync --json</c> with no command, or one that does not exist: a usage object and no help.</summary>
    public static int NoCommand(string error, string message)
    {
        Console.Error.WriteLine(error);
        var exitCode = SyncOutcome.exitCodeOf(SyncOutcome.StatusUsage);
        var output = new SyncOutput("sync", "", json: true);
        return output.Write(SyncJson.Empty("sync") with { Status = SyncOutcome.StatusUsage, Message = message }, exitCode);
    }

    private int Failed(string message)
    {
        var failed = SyncSetup.refusalName(SyncSetup.Refusal.Failed);
        return Write(SyncJson.Empty(Command) with { Status = failed, Message = message }, SyncOutcome.exitCodeOf(failed));
    }

    /// <summary>A line of the text output; dropped with <c>--json</c>.</summary>
    public void Line(string text)
    {
        if (!Json)
            WriteOut(text);
    }

    /// <summary>What a result prints: everything as text; with <c>--json</c> only what goes to standard error.</summary>
    public void Report(SetupResult result) => SyncCommandBase.Print(Json ? result with { Lines = [] } : result);

    /// <summary>
    /// Whether <paramref name="parse"/> takes <paramref name="args"/>, without the command running: <c>--json</c> is
    /// dropped as <see cref="RunAsync"/> drops it, and a usage error prints nothing.
    /// </summary>
    public static bool Accepts(string command, string[] args, Func<SyncOutput, string[], bool> parse) =>
        parse(new SyncOutput(command, "", json: false) { _quiet = true }, args.Where(a => a != Flag).ToArray());

    public int Usage(string message)
    {
        if (_quiet)
            return SyncOutcome.exitCodeOf(SyncOutcome.StatusUsage);
        Console.Error.WriteLine($"sync {Command.Split(' ')[0]}: {message}");
        Console.Error.WriteLine(_usage);
        var exitCode = SyncOutcome.exitCodeOf(SyncOutcome.StatusUsage);
        return Json
            ? Write(SyncJson.Empty(Command) with { Status = SyncOutcome.StatusUsage, Message = message }, exitCode)
            : exitCode;
    }

    public int Refused(SyncSetup.Refusal refusal, string text) => Finish(SetupResult.Refused(refusal, text));

    /// <summary><see cref="Report"/>, then the object of the result.</summary>
    public int Finish(SetupResult result, SyncJson? body = null)
    {
        Report(result);
        return Complete(result, body);
    }

    /// <summary>The object of a result that has been reported; without <c>--json</c>, just its exit code.</summary>
    public int Complete(SetupResult result, SyncJson? body = null)
    {
        if (!Json)
            return result.ExitCode;
        var fields = body ?? SyncJson.From(Command, result.Facts);
        if (fields is SetupJson setup && result.Refusal is not null)
            fields = setup with { Warnings = null };
        return Write(fields with { Status = result.Status, Next = result.Next, Message = result.RefusalText }, result.ExitCode);
    }

    /// <summary>Writes the object, once (<c>--json</c> only).</summary>
    public int Write(SyncJson body, int exitCode)
    {
        if (!Json || _written)
            return exitCode;
        var named = body with { Command = Command };
        var text = JsonSerializer.Serialize(named, named.GetType(), SyncJsonContext.Default);
        _written = true;
        WriteOut(text);
        return exitCode;
    }

    private static void WriteOut(string line)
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
}

// `sync init` and `sync join` (#400): their arguments, Ctrl-C over the setup call, and the first sync after it.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <param name="embedder">The embedder of the first sync; null means the one the configuration names.</param>
/// <param name="cancellation">An injected token (it skips the Ctrl-C scope); null in production.</param>
public abstract class SetupCommandBase(Func<IEmbedder>? embedder, CancellationToken? cancellation) : SyncCommandBase
{
    /// <summary>Set when Ctrl-C arrived during the setup call, whether or not a step was left to notice it.</summary>
    private bool _setupCancelled;

    /// <summary>Test seam: replaces how <c>gh</c> is looked for.</summary>
    internal Func<IGhClient?>? Gh { get; init; }

    /// <summary>Test seam: replaces other parts of the setup's environment.</summary>
    internal Func<SyncSetupEnvironment, SyncSetupEnvironment>? Environment { get; init; }

    private protected override SyncSetupEnvironment Adjust(SyncSetupEnvironment env)
    {
        var adjusted = Gh is null ? env : env with { Gh = Gh };
        return Environment is null ? adjusted : Environment(adjusted);
    }

    private protected Task<SetupResult> Cancellable(Func<CancellationToken, Task<SetupResult>> run)
    {
        async Task<SetupResult> Observed(CancellationToken ct)
        {
            var result = await run(ct).ConfigureAwait(false);
            _setupCancelled = ct.IsCancellationRequested; // the scope's token is gone once this returns
            return result;
        }

        return cancellation is { } token ? Observed(token) : CancelKeyScope.RunAsync(Observed);
    }

    private protected override async Task<int> FinishAsync(SyncOutput output, SetupArgs args, SetupResult result)
    {
        output.Report(result);
        SetupResult? first = null;
        if (result.ExitCode == 0 && !args.NoSync)
        {
            // a second scope would forget the press that was meant to stop the command
            if (_setupCancelled || cancellation is { IsCancellationRequested: true })
            {
                Console.Error.WriteLine("note: the first sync did not run (cancelled): run `total-recall sync now`");
                first = SetupResult.Refused(SyncSetup.Refusal.Cancelled, "cancelled");
            }
            else
            {
                first = await FirstSync.RunAsync(output, embedder, cancellation).ConfigureAwait(false);
            }
        }
        if (!output.Json)
            return result.ExitCode;

        var body = SyncJson.From(output.Command, result.Facts);
        if (body is SetupJson setup && first is not null)
            body = setup with { FirstSync = FirstSyncJson.Of(first) };
        return output.Complete(result.ExitCode == 0 ? result with { Next = NextAfter(first) } : result, body);
    }

    /// <summary><c>next</c> of a setup that worked: by how its first sync ended (null: it was not asked for).</summary>
    private static string? NextAfter(SetupResult? first) =>
        first is { Status: SyncOutcome.StatusOk or SyncOutcome.StatusDeletionsHeld } ? first.Next : SyncOutcome.SyncNow;

    /// <summary>
    /// Reads the options of <c>init</c> (<paramref name="isInit"/>) or <c>join</c>; null (after printing usage) on an
    /// argument error. No message repeats a value: it may be an address that holds a credential.
    /// </summary>
    private protected SetupArgs? ParseSetup(SyncOutput output, string[] args, bool isInit)
    {
        string? address = null, branch = null, name = null;
        var useExisting = false;
        var noSync = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--branch")
            {
                if (!TakeValue(output, args, ref i, ref branch)) return null;
            }
            else if (isInit && a == "--url")
            {
                if (!TakeValue(output, args, ref i, ref address)) return null;
            }
            else if (isInit && a == "--name")
            {
                if (!TakeValue(output, args, ref i, ref name)) return null;
            }
            else if (isInit && a == "--use-existing")
            {
                if (useExisting) return Fail(output, "--use-existing was given twice");
                useExisting = true;
            }
            else if (a == "--no-sync")
            {
                if (noSync) return Fail(output, "--no-sync was given twice");
                noSync = true;
            }
            else if (a.StartsWith('-') && a.Length > 1)
            {
                // the text before an `=` only: `--url=https://user:pw@host/x` must not be echoed
                var eq = a.IndexOf('=');
                return Fail(output, $"unknown option '{(eq > 0 ? a[..eq] : a)}'");
            }
            else if (!isInit && address is null)
            {
                address = a;
            }
            else
            {
                return Fail(output, "unexpected extra argument");
            }
        }

        if (!isInit && address is null)
            return Fail(output, "a repository address is required");
        if (isInit && address is not null && (name is not null || useExisting))
            return Fail(output, "--url cannot be combined with --name or --use-existing");
        if (name is not null)
        {
            var normalized = SyncGitHub.normalizeName(name);
            if (!FSharpOption<string>.get_IsSome(normalized))
                return Fail(output, "--name is not a repository name (ASCII letters, digits, '.', '_' and '-'; 1 to 100 characters)");
            name = normalized.Value;
        }
        return new SetupArgs(address, branch, name, useExisting, noSync);
    }

    /// <summary>The value after the option at <paramref name="i"/>; an option that follows it is not a value.</summary>
    private static bool TakeValue(SyncOutput output, string[] args, ref int i, ref string? value)
    {
        if (value is not null || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            output.Usage($"{args[i]} needs one value");
            return false;
        }
        value = args[++i];
        return true;
    }

    private static SetupArgs? Fail(SyncOutput output, string message)
    {
        output.Usage(message);
        return null;
    }
}

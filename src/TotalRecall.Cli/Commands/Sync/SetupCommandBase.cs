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
    private protected Task<SetupResult> Cancellable(Func<CancellationToken, Task<SetupResult>> run) =>
        cancellation is { } token ? run(token) : CancelKeyScope.RunAsync(run);

    protected override Task AfterAsync(SetupArgs args, SetupResult result) =>
        result.ExitCode == 0 && !args.NoSync ? FirstSync.RunAsync(embedder, cancellation) : Task.CompletedTask;

    /// <summary>
    /// Reads the options of <c>init</c> (<paramref name="isInit"/>) or <c>join</c>; null (after printing usage) on an
    /// argument error. No message repeats a value: it may be an address that holds a credential.
    /// </summary>
    protected SetupArgs? ParseSetup(string[] args, bool isInit)
    {
        string? address = null, branch = null, name = null;
        var useExisting = false;
        var noSync = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--branch")
            {
                if (!TakeValue(args, ref i, ref branch)) return null;
            }
            else if (isInit && a == "--url")
            {
                if (!TakeValue(args, ref i, ref address)) return null;
            }
            else if (isInit && a == "--name")
            {
                if (!TakeValue(args, ref i, ref name)) return null;
            }
            else if (isInit && a == "--use-existing")
            {
                if (useExisting) return Fail("--use-existing was given twice");
                useExisting = true;
            }
            else if (a == "--no-sync")
            {
                if (noSync) return Fail("--no-sync was given twice");
                noSync = true;
            }
            else if (a.StartsWith('-') && a.Length > 1)
            {
                // the text before an `=` only: `--url=https://user:pw@host/x` must not be echoed
                var eq = a.IndexOf('=');
                return Fail($"unknown option '{(eq > 0 ? a[..eq] : a)}'");
            }
            else if (!isInit && address is null)
            {
                address = a;
            }
            else
            {
                return Fail("unexpected extra argument");
            }
        }

        if (!isInit && address is null)
            return Fail("a repository address is required");
        if (isInit && address is not null && (name is not null || useExisting))
            return Fail("--url cannot be combined with --name or --use-existing");
        if (name is not null)
        {
            var normalized = SyncGitHub.normalizeName(name);
            if (!FSharpOption<string>.get_IsSome(normalized))
                return Fail("--name is not a repository name (ASCII letters, digits, '.', '_' and '-'; 1 to 100 characters)");
            name = normalized.Value;
        }
        return new SetupArgs(address, branch, name, useExisting, noSync);
    }

    /// <summary>The value after the option at <paramref name="i"/>; an option that follows it is not a value.</summary>
    private bool TakeValue(string[] args, ref int i, ref string? value)
    {
        if (value is not null || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            UsageError($"{args[i]} needs one value");
            return false;
        }
        value = args[++i];
        return true;
    }

    private SetupArgs? Fail(string message)
    {
        UsageError(message);
        return null;
    }
}

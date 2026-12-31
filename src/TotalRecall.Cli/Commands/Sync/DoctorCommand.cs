using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary><c>total-recall sync doctor</c>: a thin command over <see cref="SyncDoctor"/>, which changes nothing.</summary>
public sealed class DoctorCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall sync doctor [--name <repo>] [--json]";

    private readonly CancellationToken? _cancellation;

    /// <summary>The production command: Ctrl-C through <see cref="CancelKeyScope"/>.</summary>
    public DoctorCommand()
        : this(null)
    {
    }

    /// <summary>The command with the cancellation token injected (a token skips the Ctrl-C scope).</summary>
    public DoctorCommand(CancellationToken? cancellation) => _cancellation = cancellation;

    /// <summary>Test seam: replaces parts of the environment (how <c>gh</c> is looked for, the public check).</summary>
    internal Func<SyncSetupEnvironment, SyncSetupEnvironment>? Adjust { get; init; }

    public string Name => "doctor";
    public string? Group => "sync";
    public string Description => "Say why git sync does not work, changing nothing: sync doctor [--name <repo>] [--json]";

    public Task<int> RunAsync(string[] args) => SyncOutput.RunAsync(Name, Usage, args, ExecuteAsync);

    private async Task<int> ExecuteAsync(SyncOutput output, string[] args)
    {
        string? name = null;
        for (var i = 0; i < args.Length; i++)
        {
            // never echo a value: it may be an address that holds a credential
            if (args[i] != "--name")
                return output.Usage("unexpected extra argument");
            if (name is not null || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return output.Usage("--name needs one value");
            var normalized = SyncGitHub.normalizeName(args[++i]);
            if (!FSharpOption<string>.get_IsSome(normalized))
                return output.Usage("--name is not a repository name (ASCII letters, digits, '.', '_' and '-'; 1 to 100 characters)");
            name = normalized.Value;
        }

        var env = SyncSetupFactory.Create(line => Console.Error.WriteLine(line), out var probe);
        using (probe)
        {
            var doctor = new SyncDoctor(Adjust is null ? env : Adjust(env));
            var result = _cancellation is { } token
                ? await doctor.RunAsync(name, token).ConfigureAwait(false)
                : await CancelKeyScope.RunAsync(ct => doctor.RunAsync(name, ct)).ConfigureAwait(false);
            return output.Finish(result);
        }
    }
}

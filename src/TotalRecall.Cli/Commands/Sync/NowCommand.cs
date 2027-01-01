// Git sync now (spec D8, D12): a thin command over SyncNowService. It takes no arguments; the service refuses or syncs
// once and returns the exit code (D2), which SyncCommandBase.Print reports: results on standard output, then the
// `refused:` line and any `note:` lines on standard error. Ctrl-C runs through CancelKeyScope unless a test injects a token.

using System;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary><c>total-recall sync now</c>: runs one git sync in the foreground and reports what changed.</summary>
public sealed class NowCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall sync now [--json]";

    private readonly Func<IEmbedder>? _embedder;
    private readonly CancellationToken? _cancellation;

    /// <summary>The production command: the embedder from the configuration, Ctrl-C through <see cref="CancelKeyScope"/>.</summary>
    public NowCommand()
        : this(null, null)
    {
    }

    /// <summary>The command with the embedder factory and the cancellation token injected (a token skips the Ctrl-C scope).</summary>
    public NowCommand(Func<IEmbedder>? embedder, CancellationToken? cancellation)
    {
        _embedder = embedder;
        _cancellation = cancellation;
    }

    public string Name => "now";
    public string? Group => "sync";
    public string Description => "Run one git sync in the foreground and report what changed: sync now [--json]";

    public Task<int> RunAsync(string[] args) => SyncOutput.RunAsync(Name, Usage, args, ExecuteAsync);

    private async Task<int> ExecuteAsync(SyncOutput output, string[] args)
    {
        // never echo the value: it may be an address that holds a credential
        if (args.Length > 0)
            return output.Usage("unexpected extra argument");

        var env = SyncSetupFactory.CreateReview(line => Console.Error.WriteLine(line), out var probe);
        using (probe)
        {
            if (_embedder is not null)
                env = env with { Embedder = _embedder };
            var service = new SyncNowService(env);
            var result = _cancellation is { } token
                ? await service.RunAsync(token).ConfigureAwait(false)
                : await CancelKeyScope.RunAsync(service.RunAsync).ConfigureAwait(false);
            return output.Finish(result);
        }
    }
}

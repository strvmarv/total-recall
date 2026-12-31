using System;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary><c>total-recall sync join</c>: adopts an existing sync repository and runs the first sync.</summary>
public sealed class JoinCommand : SetupCommandBase
{
    /// <summary>The production command: the embedder from the configuration, Ctrl-C through <see cref="CancelKeyScope"/>.</summary>
    public JoinCommand()
        : this(null, null)
    {
    }

    /// <summary>The command with the embedder factory and the cancellation token injected.</summary>
    public JoinCommand(Func<IEmbedder>? embedder, CancellationToken? cancellation)
        : base(embedder, cancellation)
    {
    }

    public override string Name => "join";
    public override string Description =>
        "Join an existing git sync repository, then sync: sync join <repository | owner/name> [--branch <name>] [--no-sync] [--json]";
    protected override string Usage => "Usage: total-recall sync join <repository | owner/name> [--branch <name>] [--no-sync] [--json]";
    private protected override SetupArgs? Parse(SyncOutput output, string[] args) => ParseSetup(output, args, isInit: false);
    protected override Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args) =>
        Cancellable(ct => service.JoinAsync(args.Address!, args.Branch, syncFollows: !args.NoSync, ct));
}

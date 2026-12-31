using System;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary>
/// <c>total-recall sync init</c>: creates a private GitHub repository (or takes <c>--url</c>, an empty remote), sets this
/// machine up and runs the first sync.
/// </summary>
public sealed class InitCommand : SetupCommandBase
{
    /// <summary>The production command: the embedder from the configuration, Ctrl-C through <see cref="CancelKeyScope"/>.</summary>
    public InitCommand()
        : this(null, null)
    {
    }

    /// <summary>The command with the embedder factory and the cancellation token injected.</summary>
    public InitCommand(Func<IEmbedder>? embedder, CancellationToken? cancellation)
        : base(embedder, cancellation)
    {
    }

    public override string Name => "init";
    public override string Description =>
        "Start a git sync repository, then sync: sync init [--name <repo>] [--use-existing] [--branch <name>] [--no-sync] [--json], "
        + "or sync init --url <repository> [--branch <name>] [--no-sync] [--json]";
    protected override string Usage =>
        "Usage: total-recall sync init [--name <repo>] [--use-existing] [--branch <name>] [--no-sync] [--json]\n"
        + "       total-recall sync init --url <repository> [--branch <name>] [--no-sync] [--json]";
    private protected override SetupArgs? Parse(SyncOutput output, string[] args) => ParseSetup(output, args, isInit: true);
    protected override Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args) =>
        Cancellable(ct => args.Address is { } url
            ? service.InitAsync(url, args.Branch, syncFollows: !args.NoSync, ct)
            : service.InitCreateAsync(args.Name, args.UseExisting, args.Branch, syncFollows: !args.NoSync, ct));
}

using System.Threading.Tasks;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary><c>total-recall sync status</c>: what this machine knows about its sync setup. Read-only, no network, creates nothing.</summary>
public sealed class StatusCommand : SyncCommandBase
{
    public override string Name => "status";
    public override string Description => "Show this machine's git sync setup and state (read-only): sync status [--json]";
    protected override string Usage => "Usage: total-recall sync status [--json]";
    private protected override SetupArgs? Parse(SyncOutput output, string[] args) => ParseNone(output, args);
    protected override Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args) =>
        service.StatusAsync();
}

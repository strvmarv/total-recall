using System.Threading.Tasks;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary><c>total-recall sync leave</c>: turns git mode off; changes nothing else.</summary>
public sealed class LeaveCommand : SyncCommandBase
{
    public override string Name => "leave";
    public override string Description => "Turn git mode off (memories and the repository are untouched): sync leave [--json]";
    protected override string Usage => "Usage: total-recall sync leave [--json]";
    private protected override SetupArgs? Parse(SyncOutput output, string[] args) => ParseNone(output, args);
    protected override Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args) =>
        service.LeaveAsync();
}

using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary>
/// <c>total-recall sync unblock &lt;id&gt; [--shown &lt;hash&gt;]</c> (#161, spec decision D7): allows the current fields
/// of a memory held back because a secret was found in it, on this machine; with <c>--shown</c>, only while they are still
/// the ones that hash was taken from. The id travels in the address slot of <see cref="Parse"/> and the hash in the
/// branch slot.
/// </summary>
public sealed class UnblockCommand : SyncCommandBase
{
    public override string Name => "unblock";
    public override string Description => "Allow a memory held back because a secret was found in it: sync unblock <id> [--shown <hash>] [--json]";
    protected override string Usage => "Usage: total-recall sync unblock <id> [--shown <hash>] [--json]";

    private protected override SetupArgs? Parse(SyncOutput output, string[] args)
    {
        string? id = null;
        string? shown = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--shown")
            {
                if (i + 1 >= args.Length || shown is not null) { output.Usage("--shown needs one value"); return null; }
                shown = args[++i].ToLowerInvariant();
                if (shown.Length != 64 || !shown.All(char.IsAsciiHexDigitLower))
                {
                    output.Usage("--shown needs a hash of 64 hex digits");
                    return null;
                }
            }
            else if (id is null && a.StartsWith('-') && a.Length > 1)
            {
                // the text before an `=` only, as the other sync commands print an unknown option
                var eq = a.IndexOf('=');
                output.Usage($"unknown option '{(eq > 0 ? a[..eq] : a)}'");
                return null;
            }
            else if (id is null)
            {
                id = a;
            }
            else
            {
                // never echo the values: one may be something the user pasted by mistake
                output.Usage("unexpected extra argument");
                return null;
            }
        }
        if (id is null)
        {
            output.Usage("a memory id is required");
            return null;
        }
        return new SetupArgs(id, shown);
    }

    // a refusal has no facts, and still says which memory it was about; anything that is no id may be a pasted secret
    private protected override SyncJson? Body(SetupArgs args, SetupResult result) =>
        result.Facts is null
            ? new UnblockJson { Id = SyncValidation.isEligibleId(args.Address!) ? args.Address : null }
            : null;

    protected override Task<SetupResult> RunServiceAsync(SyncSetupService service, SetupArgs args) =>
        service.UnblockAsync(args.Address!, args.Branch);
}

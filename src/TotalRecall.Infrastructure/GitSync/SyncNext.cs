using Microsoft.FSharp.Core;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>The arguments <c>sync now</c> and <c>sync status</c> give <c>SyncOutcome.reportNext</c>.</summary>
internal static class SyncNext
{
    /// <param name="block">The <c>sync</c> block, when one was read; an unreadable one has nothing waiting.</param>
    public static string? For(string status, SyncSetupEnvironment env, SyncReport.Block? block)
    {
        var branch = env.Settings.Branch;
        var waiting = block is not null && block.PinsAwaitingReview + block.Conflicts + block.HeldDeletions > 0;
        var next = SyncOutcome.reportNext(
            status,
            env.EffectiveMode,
            env.Settings.Remote,
            // join takes the configured branch by itself; it is named only when it is not the default
            FSharpOption<string>.get_IsSome(branch) && branch.Value != "main" ? branch : FSharpOption<string>.None,
            waiting);
        return FSharpOption<string>.get_IsSome(next) ? next.Value : null;
    }
}

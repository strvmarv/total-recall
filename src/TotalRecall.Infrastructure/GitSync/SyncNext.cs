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
        // `sync join` would be refused, or would mean another repository: say what to fix instead
        if (status == SyncSetup.refusalName(SyncSetup.Refusal.NotJoined))
        {
            if (FSharpOption<string>.get_IsNone(branch))
                return SyncDoctorRules.branchUnusable;
            if (!RemoteUsable(env))
                return SyncOutcome.remoteUnusable;
        }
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

    /// <summary>False when a remote is set in the config but cannot be used; true when none is set.</summary>
    public static bool RemoteUsable(SyncSetupEnvironment env) =>
        !env.Settings.RemoteRejected
        && !(FSharpOption<string>.get_IsSome(env.Settings.Remote)
            && SyncSetupService.CheckAddress(
                env.Settings.Remote.Value, null, env.Settings, OperatingSystem.IsWindows(), out _, out _) is { IsBadRemote: true });
}

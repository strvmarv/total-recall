// src/TotalRecall.Infrastructure/GitSync/GitSyncStartupCheck.cs
//
// Whether a git sync can be attempted at all, judged from the settings and the
// PATH alone: the `git` storage mode refuses to start on it, and the panel
// reports the same reason.

using System;
using Microsoft.FSharp.Core;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

public static class GitSyncStartupCheck
{
    /// <summary>
    /// Null when a sync can be attempted, else the reason, which never carries the address (it may hold
    /// credentials). Runs no git command and makes no network call.
    /// </summary>
    public static string? Problem(Core.Config.GitSyncConfig settings, bool windows, string? pathVariable)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!FSharpOption<string>.get_IsSome(settings.Remote))
            return "[git_sync] remote is not set or is not a usable repository address";

        var valid = SyncGit.validateRemote(windows, settings.Remote.Value);
        if (valid.IsError)
            return "[git_sync] remote: " + valid.ErrorValue;
        if (!FSharpOption<string>.get_IsSome(settings.Branch))
            return "[git_sync] branch is not a usable branch name";
        if (GitExecutable.TryFind(pathVariable) is null)
            return "no git executable was found on the PATH";
        return null;
    }
}

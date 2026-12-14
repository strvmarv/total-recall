// src/TotalRecall.Infrastructure/Panel/PanelSyncReader.cs
//
// The git sync state the Claude Code panel draws, read without changing
// anything: no network, no lock, nothing created. The join check is the one
// `sync status` prints and the counts are the ones it counts.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>
/// The git sync state of a machine that recorded a repository. When <see cref="Joined"/> is false the other values
/// mean nothing and are not written out. <see cref="LastSuccess"/> is in Unix milliseconds, null when there was none;
/// <see cref="LastError"/> says only whether there is one; <see cref="Review"/> counts the items a person can still
/// answer and <see cref="Blocked"/> the memories held back.
/// </summary>
public sealed record PanelSync(bool Joined, long? LastSuccess, bool LastError, int IntervalSeconds, int Review, int Blocked);

/// <summary>What the join check needs from the machine; <c>Host</c> makes the identity for a database path.</summary>
public sealed record PanelSyncEnvironment(
    string? PathVariable, IGitProcess Process, Func<string, HostIdentity> Host, bool CaseInsensitive)
{
    public static PanelSyncEnvironment ForCurrentMachine() => new(
        null, new GitProcess(), HostIdentity.ForCurrentMachine,
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
}

public static class PanelSyncReader
{
    // a hung git must not use up the time the panel gives the whole command: one limit for each call, one for the check
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// For a machine in git mode. Null when no repository is recorded for it or the state cannot be read; a read error
    /// other than the counts' propagates to the caller.
    /// </summary>
    public static PanelSync? Read(
        MsSqliteConnection connection, Core.Config.GitSyncConfig settings, string databasePath, PanelSyncEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(databasePath);
        ArgumentNullException.ThrowIfNull(env);

        var meta = new ReadOnlyMeta(connection);
        var stored = new GitSyncIdentityStore(meta).Read();
        if (FSharpOption<string>.get_IsNone(stored.Remote) || FSharpOption<string>.get_IsNone(stored.RepoId))
            return null;

        var remote = FSharpOption<string>.get_IsSome(settings.Remote) ? settings.Remote.Value : null;
        // the one reason the local check cannot see: a repository recreated on the server is found after a fetch
        var recreated = meta.GetMeta(SyncIdentity.MetaKeys.LastError)?.Contains(
            SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.RepositoryReplaced), StringComparison.Ordinal) == true;
        if (recreated || !IsJoinedAsync(meta, settings, remote, databasePath, env).GetAwaiter().GetResult())
            return new PanelSync(false, null, false, 0, 0, 0);

        var block = GitSyncStatusReader.Read(connection, new SyncStatusSource(remote, null, null));
        if (block.Unreadable is not null)
            return null;
        return new PanelSync(
            true,
            block.LastSuccess is { } at ? at.Value.ToUnixTimeMilliseconds() : null,
            block.LastError is not null,
            settings.IntervalSeconds,
            block.PinsAwaitingReview + block.Conflicts + block.HeldDeletions,
            block.Blocked);
    }

    private static async Task<bool> IsJoinedAsync(
        ReadOnlyMeta meta, Core.Config.GitSyncConfig settings, string? remote, string databasePath,
        PanelSyncEnvironment env)
    {
        // For refuses a missing remote; the check then answers without touching the clone
        var paths = GitSyncPaths.For(databasePath, remote ?? "none", env.CaseInsensitive);
        var executable = GitExecutable.TryFind(env.PathVariable);
        // the client would create these two on its first call, and nothing is created here
        var client = executable is null || !Directory.Exists(paths.NoHooksDirectory) || !File.Exists(paths.EmptyFile)
            ? null
            : new GitClient(env.Process, executable, paths, new GitClientOptions { LocalTimeout = GitTimeout });

        var guard = new RepoGuard(
            settings, meta, client, env.Host(databasePath), new NoProbe(), static () => DateTimeOffset.UtcNow);
        // a cancelled git call reads as an unreadable manifest, so the local facts still answer
        using var deadline = new CancellationTokenSource(JoinTimeout);
        var verdict = await guard.EvaluateIdentityAsync(null, deadline.Token).ConfigureAwait(false);
        return verdict.Join.IsJoined;
    }

    /// <summary>The identity check asks nothing over the network.</summary>
    private sealed class NoProbe : IPublicRepoProbe
    {
        public Task<int?> GetStatusAsync(string owner, string repo, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("panel status does not use the network");
    }
}

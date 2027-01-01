using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

public sealed partial class SyncSetupService
{
    // ---- leave (decision 7) -----------------------------------------------------------------------------------

    /// <summary>
    /// Turns git mode off: writes <c>storage.mode = "local"</c> and nothing else. Its paths come from the database path
    /// alone, so it works when the remote is missing or unusable and with <c>git</c> missing. It reads no repository.
    /// </summary>
    public async Task<SetupResult> LeaveAsync(CancellationToken ct = default)
    {
        try
        {
            _phase = "reading the settings";
            if (env.LoadError is not null)
                return Failed(env.LoadError);
            if (env.EffectiveMode != "git")
                return SetupResult.Done("this machine is not in git mode; nothing changed") with { Facts = new LeaveFacts(false) };

            _phase = "taking the sync lock";
            var paths = GitSyncPaths.ForDatabase(env.DatabasePath, env.CaseInsensitive);
            paths.EnsureCreated();
            using var handle = await SyncLock.TryAcquireAsync(paths.LockPath, LockWait, ct).ConfigureAwait(false);
            if (handle is null)
                return Refuse(SyncSetup.Refusal.Busy, "another total-recall process is syncing this database: try again in a moment");

            WriteConfig([("storage.mode", "local")]);
            return SetupResult.Done(
                "storage.mode is now \"local\"",
                "your memories, this machine's sync state and the repository are untouched; [git_sync] is kept,",
                "so `sync join <address>` later restores git mode") with { Facts = new LeaveFacts(true) };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailedFrom("leave", ex);
        }
    }

    // ---- status (decision 8) ----------------------------------------------------------------------------------

    /// <summary>
    /// What this machine knows about its sync setup. Read-only: no network, no lock, nothing created (a database that
    /// does not exist is opened by no one). Exit 0 whatever it finds; a fact it cannot read prints as
    /// <c>unknown (reason)</c> and the rest carries on.
    /// </summary>
    public async Task<SetupResult> StatusAsync(CancellationToken ct = default)
    {
        var local = await ReadLocalAsync(ct).ConfigureAwait(false);
        var finding = SyncOutcome.statusFinding(local.Status, local.HostVerified, local.Block.FormatTooNew);
        return new SetupResult(0, null, null, SyncSetup.renderStatus(local.Status).ToArray(), [])
        {
            Finding = finding,
            Next = SyncNext.For(finding, env, local.Block),
            Facts = new StatusSyncFacts(local.Status, local.Block),
        };
    }

    /// <summary>What <see cref="StatusAsync"/> reads, for <c>sync doctor</c> to share: read-only, as the report is.</summary>
    /// <param name="scratchDirectory">
    /// An existing folder outside the data directory for the two files git needs. With it a clone is read even when the
    /// sync directory lacks them; without it such a clone is not read.
    /// </param>
    internal async Task<LocalSyncFacts> ReadLocalAsync(CancellationToken ct, string? scratchDirectory = null)
    {
        var loadError = env.LoadError;
        var remote = FSharpOption<string>.get_IsSome(env.Settings.Remote) ? env.Settings.Remote.Value : null;
        var branch = FSharpOption<string>.get_IsSome(env.Settings.Branch) ? env.Settings.Branch.Value : null;

        var mode = loadError is null ? SyncSetup.Fact.NewKnown(env.EffectiveMode) : SyncSetup.Fact.NewUnknown(loadError);
        var configuredRemote = loadError is null ? Shown(Opt(remote)) : SyncSetup.Fact.NewUnknown(loadError);
        var configuredBranch = loadError is null
            ? Opt(branch)
            : SyncSetup.Fact.NewUnknown(loadError);
        SyncSetup.Fact storedRemote = Unknown(loadError), repoId = Unknown(loadError), machineId = Unknown(loadError);
        var host = loadError is null ? SyncSetup.HostCheck.NotRecorded : SyncSetup.HostCheck.NewHostUnknown(loadError);
        var blocked = loadError is null ? SyncSetup.BlockedFact.NoDatabase : SyncSetup.BlockedFact.NewBlockedUnreadable(loadError);
        // replaced by the reading below unless the settings could not be read
        var join = SyncSetup.JoinFact.NewJoinUnknown(loadError ?? "not read");
        var clone = SyncSetup.Fact.NewUnknown(loadError ?? "not read");
        ManifestRead? manifestRead = null;
        var shownRemote = remote is null ? null : FSharpOption<string>.Some(SyncSetup.displayRemote(remote));
        var shownBranch = branch is null ? null : FSharpOption<string>.Some(branch);
        var block = SyncReport.unreadable(shownRemote, shownBranch, loadError ?? "no database");

        // git: asked even when the settings could not be read (over a path that is never used, so nothing is created)
        SyncSetup.GitFact git;
        GitSyncPaths? paths = null;
        GitClient? client = null;
        string? pathsError = null;
        try
        {
            try
            {
                paths = GitSyncPaths.For(
                    loadError is null ? env.DatabasePath : Path.Combine(Path.GetTempPath(), "tr-status-none", "x.db"),
                    remote ?? "none",
                    env.CaseInsensitive);
                if (scratchDirectory is not null)
                {
                    paths = paths.WithSyncDirectory(scratchDirectory);
                    paths.EnsureCreated();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                pathsError = ex.Message;
                paths = GitSyncPaths.For(Path.Combine(Path.GetTempPath(), "tr-status-none", "x.db"), "none", false);
            }

            var executable = GitExecutable.TryFind(env.PathVariable);
            if (executable is null)
            {
                git = SyncSetup.GitFact.GitNotFound;
            }
            else
            {
                client = new GitClient(env.Process, executable, paths, env.GitOptions);
                var version = await client.VersionAsync(ct).ConfigureAwait(false);
                git = version.IsOk
                    ? SyncSetup.GitFact.NewGitVersion(version.Value.Major, version.Value.Minor)
                    : version.Failure.Failure is { IsGitTooOld: true } ? SyncSetup.GitFact.GitOld : SyncSetup.GitFact.GitNoVersion;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            git = SyncSetup.GitFact.NewGitUnknown(ex.Message);
        }

        MsSqliteConnection? connection = null;
        try
        {
            if (loadError is null)
            {
                var open = ReadOnlyDatabase.Open(env.DatabasePath);
                connection = open.Connection;
                var meta = new ReadOnlyMeta(connection);
                if (open.Unknown is not null)
                {
                    storedRemote = repoId = machineId = SyncSetup.Fact.NewUnknown(open.Unknown);
                    host = SyncSetup.HostCheck.NewHostUnknown(open.Unknown);
                    blocked = SyncSetup.BlockedFact.NewBlockedUnreadable(open.Unknown);
                }
                else
                {
                    storedRemote = Shown(ReadFact(meta, SyncIdentity.MetaKeys.Remote));
                    repoId = ReadFact(meta, SyncIdentity.MetaKeys.RepoId);
                    machineId = ReadFact(meta, SyncIdentity.MetaKeys.Machine);
                    host = ReadHost(meta);
                    if (connection is not null)
                        blocked = ReadBlocked(connection);
                }

                if (open.Unknown is not null)
                    block = SyncReport.unreadable(shownRemote, shownBranch, open.Unknown);
                else if (connection is not null)
                    block = GitSyncStatusReader.Read(
                        connection,
                        new SyncStatusSource(remote, branch, pathsError is null && remote is not null && paths is not null ? paths.CloneDirectory : null));

                (join, clone, manifestRead) = await JoinAndCloneAsync(open, meta, remote, pathsError is null ? paths : null, pathsError, client, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            connection?.Dispose();
        }

        var status = new SyncSetup.StatusFacts(mode, git, configuredRemote, configuredBranch, storedRemote, repoId, machineId, host, join, clone, blocked,
            SyncReport.renderBlock(env.Clock(), block));
        return new LocalSyncFacts(status, block, HostVerified(), manifestRead);
    }

    /// <summary>Whether this machine can be identified, as the commands that sync require.</summary>
    private bool HostVerified()
    {
        try
        {
            return env.Host.Fingerprint is not null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    internal const string NoSyncStateText = "the database has no git sync state: start total-recall once";

    /// <summary>
    /// The <c>blocked</c> section of <c>sync status</c> (#161, D8): the active sync rows that carry a reason, at most
    /// <see cref="SyncSetup.blockedShownLimit"/> of them ordinal by id, and how many there are, from one statement on the
    /// connection it is given (one snapshot; it writes nothing and takes no lock). The columns are read directly, never
    /// through <see cref="GitSyncRows"/>, so a row with a state this build does not know is simply not listed. No
    /// <c>git_sync_entry</c> table (an unmigrated database), or any read error, is <c>BlockedUnreadable</c>.
    /// </summary>
    internal static SyncSetup.BlockedFact ReadBlocked(MsSqliteConnection connection)
    {
        try
        {
            using (var probe = connection.CreateCommand())
            {
                probe.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'git_sync_entry'";
                if ((long)probe.ExecuteScalar()! == 0)
                    return SyncSetup.BlockedFact.NewBlockedUnreadable(NoSyncStateText);
            }

            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT entry_id, blocked_reason, count(*) OVER () FROM git_sync_entry
                WHERE state = 'active' AND blocked_reason IS NOT NULL
                ORDER BY entry_id COLLATE BINARY
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", SyncSetup.blockedShownLimit);
            var total = 0;
            var shown = new List<Tuple<string, string>>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    shown.Add(Tuple.Create(reader.GetString(0), reader.GetString(1)));
                    total = checked((int)reader.GetInt64(2));
                }
            }
            return SyncSetup.BlockedFact.NewListed(total, ListModule.OfSeq(shown));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return SyncSetup.BlockedFact.NewBlockedUnreadable(ex.Message);
        }
    }

    /// <summary>An address fact as it may be shown: no fact of the report holds a credential.</summary>
    private static SyncSetup.Fact Shown(SyncSetup.Fact address) =>
        address is SyncSetup.Fact.Known known ? SyncSetup.Fact.NewKnown(SyncSetup.displayRemote(known.Item)) : address;

    private static SyncSetup.Fact Opt(string? value) =>
        value is null ? SyncSetup.Fact.Missing : SyncSetup.Fact.NewKnown(value);

    private static SyncSetup.Fact Unknown(string? reason) =>
        reason is null ? SyncSetup.Fact.Missing : SyncSetup.Fact.NewUnknown(reason);

    private static SyncSetup.Fact ReadFact(IMetaStore meta, string key)
    {
        try
        {
            var value = meta.GetMeta(key);
            return string.IsNullOrEmpty(value) ? SyncSetup.Fact.Missing : SyncSetup.Fact.NewKnown(value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return SyncSetup.Fact.NewUnknown(ex.Message);
        }
    }

    private SyncSetup.HostCheck ReadHost(IMetaStore meta)
    {
        try
        {
            var stored = meta.GetMeta(SyncIdentity.MetaKeys.Host);
            if (string.IsNullOrEmpty(stored))
                return SyncSetup.HostCheck.NotRecorded;
            var current = env.Host.Fingerprint;
            if (current is null)
                return SyncSetup.HostCheck.Unavailable;
            return string.Equals(stored, current, StringComparison.Ordinal) ? SyncSetup.HostCheck.Matches : SyncSetup.HostCheck.Differs;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return SyncSetup.HostCheck.NewHostUnknown(ex.Message);
        }
    }

    /// <summary>
    /// The join state (from the 1a-2 guard, local reads only) and whether a clone exists, with the manifest the guard
    /// read from it (null when it read none).
    /// </summary>
    private async Task<(SyncSetup.JoinFact Join, SyncSetup.Fact Clone, ManifestRead? Manifest)> JoinAndCloneAsync(
        ReadOnlyOpen open, IMetaStore meta, string? remote, GitSyncPaths? paths, string? pathsError, GitClient? client, CancellationToken ct)
    {
        if (remote is null)
            return (SyncSetup.JoinFact.NewNotJoinedFor(SyncIdentity.NotJoinedReason.NotConfigured), SyncSetup.Fact.Missing, null);

        string? cloneText = null; // null: no clone
        SyncSetup.Fact CloneFact(string? suffix = null) =>
            cloneText is null
                ? pathsError is null ? SyncSetup.Fact.Missing : SyncSetup.Fact.NewUnknown(pathsError)
                : SyncSetup.Fact.NewKnown(suffix is null ? cloneText : $"{cloneText}; {suffix}");
        var helperFilesMissing = false;
        try
        {
            if (paths is not null)
            {
                var dotGit = Path.Combine(paths.CloneDirectory, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    cloneText = $"clone at {paths.CloneDirectory}";
                    // reading the manifest runs git commands that would create these two files: status creates nothing
                    helperFilesMissing = !Directory.Exists(paths.NoHooksDirectory) || !File.Exists(paths.EmptyFile);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            pathsError = ex.Message;
            cloneText = null;
        }

        if (open.Unknown is not null)
            return (SyncSetup.JoinFact.NewJoinUnknown(open.Unknown), CloneFact(), null);
        try
        {
            var guard = new RepoGuard(env.Settings, meta, helperFilesMissing ? null : client, env.Host, env.Probe, env.Clock);
            var verdict = await guard.EvaluateIdentityAsync(null, ct).ConfigureAwait(false);
            var join = verdict.Join.IsJoined
                ? SyncSetup.JoinFact.Joined
                : SyncSetup.JoinFact.NewNotJoinedFor(((SyncIdentity.JoinState.NotJoined)verdict.Join).Item);
            var manifest = verdict.Manifest.Kind switch
            {
                ManifestReadKind.Ok => "manifest ok",
                ManifestReadKind.Newer => $"manifest written by a newer total-recall (format {verdict.Manifest.NewerVersion}): update total-recall",
                ManifestReadKind.Invalid => $"manifest invalid: {verdict.Manifest.Reason}",
                ManifestReadKind.Unreadable => $"manifest unreadable: {verdict.Manifest.Reason}",
                ManifestReadKind.NoManifest => "the clone has no manifest",
                _ => null,
            };
            if (helperFilesMissing)
                manifest = "manifest not read (the sync directory is incomplete: run a sync command once)";
            // without a clone the guard has no manifest to speak of
            var read = helperFilesMissing || verdict.Manifest.Kind == ManifestReadKind.NoClone ? null : verdict.Manifest;
            return (join, CloneFact(manifest), read);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return (SyncSetup.JoinFact.NewJoinUnknown(ex.Message), CloneFact(), null);
        }
    }
}

/// <summary>What this machine knows of its sync setup without a network.</summary>
/// <param name="HostVerified">False when this machine cannot be identified.</param>
/// <param name="Manifest">The clone's manifest; null when it was not read.</param>
internal sealed record LocalSyncFacts(SyncSetup.StatusFacts Status, SyncReport.Block Block, bool HostVerified, ManifestRead? Manifest);

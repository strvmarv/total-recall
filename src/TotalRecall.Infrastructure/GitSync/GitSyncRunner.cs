using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>What started a run: <c>sync now</c> (<see cref="Manual"/>) or the background timer (<see cref="Timer"/>).</summary>
public enum GitSyncRunKind
{
    Manual,
    Timer,
}

/// <summary>
/// <see cref="OneShot"/>: every run does the whole preflight and disposes what it opened (<c>sync now</c>).
/// <see cref="LongLived"/>: the server's runner (git sync milestone 2 part 1, D2).
/// </summary>
public enum GitSyncRunnerLifetime
{
    OneShot,
    LongLived,
}

/// <param name="Lifetime">See <see cref="GitSyncRunnerLifetime"/>.</param>
/// <param name="CycleLockWait">How long the cycle waits for the sync lock.</param>
/// <param name="LogLabel">The label of a logged exception: <c>"&lt;LogLabel&gt; (&lt;phase&gt;)"</c>.</param>
/// <param name="MachineLabel">The machine name written to commits; null: <see cref="Environment.MachineName"/>.</param>
/// <param name="OwnedProbe">Disposed with the runner.</param>
/// <param name="Errors">The runner's own lines; null: <see cref="Console.Error"/>.</param>
public sealed record GitSyncRunnerOptions(
    GitSyncRunnerLifetime Lifetime,
    TimeSpan CycleLockWait,
    string LogLabel,
    string? MachineLabel = null,
    IDisposable? OwnedProbe = null,
    TextWriter? Errors = null);

/// <summary>
/// The result of one run (D1): the <see cref="Ending"/> Core named, and exactly one of <see cref="Stop"/> (a preflight
/// refusal, with <see cref="StopText"/>) and <see cref="Cycle"/> (the raw cycle outcome).
/// </summary>
public sealed record GitSyncRunResult(
    SyncRunner.RunEnding Ending,
    SyncSetup.Refusal? Stop,
    string? StopText,
    CycleOutcome? Cycle,
    DateTimeOffset? RetryNotBefore);

/// <summary>
/// Git sync milestone 2 part 1 (#182), D1 to D3: the one composer of a <see cref="GitSyncCycle"/>. A run refuses before it
/// creates anything when the settings, the storage mode, the remote, the branch, the database or this machine's identity
/// (read-only, with no git client) say this machine cannot sync; then it finds git, takes the sync lock, migrates the
/// database and runs the public-repository check, releases the lock (the cycle takes it itself), makes the embedder and
/// runs the cycle once, then the caller's hook on the same connection. Runs are serialised by a gate; the sync lock is
/// released on every path, and a one-shot run disposes its connection and embedder. <see cref="RunAsync"/> never
/// throws except <see cref="OutOfMemoryException"/>: a cancel and any other exception are stops.
/// </summary>
public sealed class GitSyncRunner(ReviewEnvironment env, GitSyncRunnerOptions options) : IDisposable
{
    internal const string CancelText = "the sync was stopped; nothing was recorded and the next sync starts over";
    internal const string BusyText = "another total-recall process is syncing this database: try again in a moment";

    /// <summary>The preflight's wait for the sync lock (the setup's, not the cycle's).</summary>
    internal static readonly TimeSpan PreflightLockWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Test seam: when set, called with the cycle token instead of the built cycle's <c>RunAsync</c>, after the whole
    /// setup (the cycle is still built).
    /// </summary>
    internal Func<CancellationToken, Task<CycleOutcome>>? RunCycle { get; set; }

    private volatile bool _connectionOpen;

    /// <summary>Test seam: true while the runner holds an open read-write connection (during a run, and for a cached long-lived setup).</summary>
    internal bool ConnectionOpen => _connectionOpen;

    private readonly SemaphoreSlim _gate = new(1, 1);

    // the current phase, for the failure text of an unexpected exception; runs are serialised by the gate
    private string _phase = "starting";

    public async Task<GitSyncRunResult> RunAsync(
        GitSyncRunKind kind,
        CancellationToken ct,
        Action<MsSqliteConnection, SyncStatusSource>? afterCycle = null)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Stop(SyncSetup.Refusal.Cancelled, CancelText);
        }

        try
        {
            _phase = "starting";
            try
            {
                return await RunCoreAsync(ct, afterCycle).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Stop(SyncSetup.Refusal.Cancelled, CancelText);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExceptionLogger.LogChain(Errors, $"{options.LogLabel} ({_phase})", ex);
                return Stop(SyncSetup.Refusal.Failed, GitSyncStatusReader.Sanitise($"{_phase}: {ex.Message}"));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => options.OwnedProbe?.Dispose();

    private TextWriter Errors => options.Errors ?? Console.Error;

    private async Task<GitSyncRunResult> RunCoreAsync(
        CancellationToken ct, Action<MsSqliteConnection, SyncStatusSource>? afterCycle)
    {
        var setup = env.Setup;

        // 1. the settings
        _phase = "reading the settings";
        if (setup.LoadError is not null)
            return Stop(SyncSetup.Refusal.Failed, setup.LoadError);

        // 2. the storage mode (what stops a sync after sync leave, which keeps the identity)
        _phase = "checking the storage mode";
        if (!string.Equals(setup.EffectiveMode, "git", StringComparison.Ordinal))
        {
            return Stop(
                SyncSetup.Refusal.WrongMode,
                $"sync now runs only in git mode; storage.mode is \"{setup.EffectiveMode}\": `total-recall sync join <address>` turns it on");
        }

        // 3. the remote and the branch
        _phase = "checking the remote";
        if (!FSharpOption<string>.get_IsSome(setup.Settings.Remote))
            return NotJoined(SyncIdentity.NotJoinedReason.NotConfigured);
        var remote = setup.Settings.Remote.Value;
        var usable = SyncGit.validateRemote(OperatingSystem.IsWindows(), remote);
        if (usable.IsError)
            return Stop(SyncSetup.Refusal.BadRemote, usable.ErrorValue);
        if (!FSharpOption<string>.get_IsSome(setup.Settings.Branch))
            return Stop(SyncSetup.Refusal.BadBranch, "the configured git_sync.branch is not a usable branch name");
        var branch = setup.Settings.Branch.Value;

        // 4. the database (nothing is opened or created when it is missing)
        _phase = "looking for the database";
        if (!File.Exists(setup.DatabasePath))
            return NotJoined(SyncIdentity.NotJoinedReason.NeverJoined);

        // 5. the local identity, read-only, before anything is created
        _phase = "checking this machine's identity";
        if (await EarlyIdentityAsync(ct).ConfigureAwait(false) is { } early)
            return early;

        // 6. git
        _phase = "looking for git";
        var executable = GitExecutable.TryFind(setup.PathVariable);
        if (executable is null)
            return Stop(SyncSetup.Refusal.NoGit, "git was not found on the PATH: install git 2.28 or newer");
        var paths = GitSyncPaths.For(setup.DatabasePath, remote, setup.CaseInsensitive);
        var client = new GitClient(setup.Process, executable, paths, setup.GitOptions);
        var version = await client.VersionAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Stop(SyncSetup.Refusal.Cancelled, CancelText);
        if (!version.IsOk)
        {
            var kind = version.Failure.Failure;
            if (kind is { IsGitTooOld: true })
                return Stop(SyncSetup.Refusal.GitTooOld, "git is older than 2.28: update git");
            if (kind is { IsNoGit: true })
                return Stop(SyncSetup.Refusal.NoGit, "git could not be started: install git 2.28 or newer");
            return Stop(SyncSetup.Refusal.Failed, "git did not report a usable version");
        }

        // 7. the lock, then the database
        _phase = "taking the sync lock";
        paths.EnsureCreated();
        var handle = await SyncLock.TryAcquireAsync(paths.LockPath, PreflightLockWait, ct).ConfigureAwait(false);
        if (handle is null)
            return Stop(SyncSetup.Refusal.Busy, BusyText);

        MsSqliteConnection? connection = null;
        SqliteStore store;
        RepoGuard guard;
        var keepConnection = false;
        try
        {
            _phase = "checking the database";
            var legacy = LegacyDatabaseProbe.Check(setup.DatabasePath);
            if (legacy is not null)
                return Stop(SyncSetup.Refusal.Failed, legacy);

            _phase = "opening the database";
            connection = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(setup.DatabasePath, pooling: false);
            _connectionOpen = true;
            MigrationRunner.RunMigrations(connection);
            store = new SqliteStore(connection); // borrowed: it does not own the connection and runs no orphan sweep
            guard = new RepoGuard(setup.Settings, store, client, setup.Host, setup.Probe, setup.Clock);

            // 8. the public check (the cycle has none)
            _phase = "checking whether the repository is public";
            var pub = await guard.CheckPublicAsync(ct).ConfigureAwait(false);
            if (pub.Notice is not null)
                setup.Report(pub.Notice);
            ct.ThrowIfCancellationRequested();
            if (pub.Verdict.IsPublic)
            {
                return Stop(
                    SyncSetup.Refusal.PublicRepo,
                    "this repository is public: memories must not be synced to a public repository. Make it private, or use another one");
            }
            keepConnection = true;
        }
        finally
        {
            // every path releases the lock here: a refusal, a throw, and (9) success, because the cycle takes the lock
            // itself and a second exclusive open in this process would fail
            try
            {
                if (!keepConnection)
                {
                    connection?.Dispose();
                    _connectionOpen = false;
                }
            }
            finally
            {
                handle.Dispose();
            }
        }

        // 9. the embedder and the cycle
        IEmbedder? embedder = null;
        try
        {
            setup.Report($"syncing with {SyncSetup.displayRemote(remote)} (branch {branch})...");
            _phase = "creating the embedder";
            try
            {
                embedder = env.Embedder();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Stop(SyncSetup.Refusal.Failed, "the embedder could not be created: " + GitSyncStatusReader.Sanitise(ex.Message));
            }

            _phase = "running the sync";
            var cycle = new GitSyncCycle(
                client,
                guard,
                store,
                embedder,
                paths,
                new CycleSettings(
                    remote,
                    branch,
                    options.MachineLabel ?? Environment.MachineName,
                    env.HotMaxContentChars,
                    options.CycleLockWait,
                    setup.Settings.DeleteGuardPercent),
                setup.Clock,
                () => setup.Clock().ToUnixTimeMilliseconds());
            var outcome = await (RunCycle?.Invoke(ct) ?? cycle.RunAsync(ct)).ConfigureAwait(false);

            // 10. the caller's hook, on the same connection, then the ending
            _phase = "reading the sync state";
            try
            {
                afterCycle?.Invoke(connection, new SyncStatusSource(remote, branch, paths.CloneDirectory));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExceptionLogger.LogChain(Errors, $"{options.LogLabel} (reading the sync state)", ex);
            }
            return FromCycle(outcome);
        }
        finally
        {
            try
            {
                (embedder as IDisposable)?.Dispose();
            }
            finally
            {
                connection.Dispose();
                _connectionOpen = false;
            }
        }
    }

    /// <summary>
    /// Step 5: the join state from a read-only open with no git client. Null when this machine may go on: joined, or the
    /// check skipped because the database could not be opened read-only (a pending write-ahead log, an open error) or a
    /// read threw; the cycle's own check under the lock stays the authority. The read-only connection is always closed.
    /// </summary>
    private async Task<GitSyncRunResult?> EarlyIdentityAsync(CancellationToken ct)
    {
        var setup = env.Setup;
        var open = ReadOnlyDatabase.Open(setup.DatabasePath);
        try
        {
            if (open.Unknown is not null)
                return null;
            var guard = new RepoGuard(setup.Settings, new ReadOnlyMeta(open.Connection), null, setup.Host, setup.Probe, setup.Clock);
            var verdict = await guard.EvaluateIdentityAsync(null, ct).ConfigureAwait(false);
            if (verdict.Join is SyncIdentity.JoinState.NotJoined notJoined)
                return NotJoined(notJoined.Item);
            if (verdict.HostUnverified)
                return Stop(SyncSetup.Refusal.HostUnverified, "this machine's identity could not be determined, so it could never sync");
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            open.Connection?.Dispose();
        }
    }

    // ---- the result ----

    private static GitSyncRunResult FromCycle(CycleOutcome outcome)
    {
        SyncRunner.RunFacts facts = outcome switch
        {
            CycleOutcome.Done => SyncRunner.RunFacts.CycleDone,
            CycleOutcome.NotJoined => SyncRunner.RunFacts.CycleNotJoined,
            CycleOutcome.Refused refused => SyncRunner.RunFacts.NewCycleRefused(GitSyncStatusReader.Sanitise(refused.Reason), refused.Step),
            CycleOutcome.Busy => SyncRunner.RunFacts.NewCycleBusy(BusyText),
            CycleOutcome.Failed failed => SyncRunner.RunFacts.NewCycleFailed(
                failed.Step, failed.Kind, GitSyncStatusReader.Sanitise(failed.Message)),
            CycleOutcome.Cancelled => SyncRunner.RunFacts.CycleCancelled,
            _ => throw new InvalidOperationException("unknown cycle outcome " + outcome.GetType().Name),
        };
        return new GitSyncRunResult(SyncRunner.endingOf(facts), null, null, outcome, null);
    }

    private static GitSyncRunResult Stop(SyncSetup.Refusal refusal, string text) =>
        new(SyncRunner.endingOf(SyncRunner.RunFacts.NewStopped(refusal, text)), refusal, text, null, null);

    private static GitSyncRunResult NotJoined(SyncIdentity.NotJoinedReason reason) =>
        Stop(SyncSetup.Refusal.NotJoined, SyncIdentity.reasonText(reason));
}

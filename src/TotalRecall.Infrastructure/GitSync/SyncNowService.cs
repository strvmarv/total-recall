using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// <c>sync now</c> (milestone 1b-iii part 6, spec D1): the production composition of one <see cref="GitSyncCycle"/>, and
/// its only caller. It refuses before it creates anything when the settings, the storage mode, the remote, the branch,
/// the database or this machine's identity (read-only, with no git client) say this machine cannot sync; then it finds
/// git, takes the sync lock, migrates the database and runs the public-repository check, releases the lock (the cycle
/// takes it itself), makes the embedder and runs the cycle once. The outcome, the cycle's counts and the <c>sync</c>
/// block read after it are reduced to <see cref="SyncReport.NowFacts"/>, which Core renders and maps to the exit code
/// (D2, D3). The sync lock is released on every path, and the connection and the embedder are disposed. An instance
/// is single-use: call <see cref="RunAsync"/> once (it keeps the current phase in instance state for its failure text).
/// </summary>
public sealed class SyncNowService(ReviewEnvironment env, string? machineLabel = null)
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(3);

    internal const string CancelText = "the sync was stopped; nothing was recorded and the next sync starts over";
    internal const string BusyText = "another total-recall process is syncing this database: try again in a moment";

    private string _phase = "starting";

    /// <summary>Test seam: the reader of the <c>sync</c> block after the cycle.</summary>
    internal Func<MsSqliteConnection, SyncStatusSource, SyncReport.Block> ReadStatus { get; set; } = GitSyncStatusReader.Read;

    public async Task<SetupResult> RunAsync(CancellationToken ct = default)
    {
        SyncReport.NowFacts facts;
        try
        {
            facts = await RunCoreAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            facts = Stop(SyncSetup.Refusal.Cancelled, CancelText);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Console.Error, $"sync now ({_phase})", ex);
            facts = Stop(SyncSetup.Refusal.Failed, GitSyncStatusReader.Sanitise($"{_phase}: {ex.Message}"));
        }

        var refusal = SyncReport.nowRefusal(facts);
        var some = FSharpOption<Tuple<SyncSetup.Refusal, string>>.get_IsSome(refusal);
        return new SetupResult(
            SyncReport.nowExitCode(facts),
            some ? refusal.Value.Item1 : null,
            some ? refusal.Value.Item2 : null,
            [.. SyncReport.renderNow(facts)],
            [.. SyncReport.nowNotes(facts)]);
    }

    private async Task<SyncReport.NowFacts> RunCoreAsync(CancellationToken ct)
    {
        var setup = env.Setup;

        // 1. the settings
        _phase = "reading the settings";
        if (setup.LoadError is not null)
            return Stop(SyncSetup.Refusal.Failed, setup.LoadError);

        // 2. the storage mode (what stops sync now after sync leave, which keeps the identity)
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
        var handle = await SyncLock.TryAcquireAsync(paths.LockPath, LockWait, ct).ConfigureAwait(false);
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
            MigrationRunner.RunMigrations(connection);
            store = new SqliteStore(connection); // borrowed: it does not own the connection and runs no orphan sweep
            guard = new RepoGuard(setup.Settings, store, client, setup.Host, setup.Probe, setup.Clock);

            // 8. the public check (the cycle has none; a sync now process runs exactly one cycle)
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
                    connection?.Dispose();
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
                    machineLabel ?? Environment.MachineName,
                    env.HotMaxContentChars,
                    LockWait,
                    setup.Settings.DeleteGuardPercent),
                setup.Clock,
                () => setup.Clock().ToUnixTimeMilliseconds());
            var outcome = await cycle.RunAsync(ct).ConfigureAwait(false);

            // 10. the block, on the same connection, and the ending
            _phase = "reading the sync state";
            var block = ReadBlock(connection, new SyncStatusSource(remote, branch, paths.CloneDirectory), remote, branch);
            return Facts(outcome, block);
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
            }
        }
    }

    /// <summary>
    /// Step 5: the join state from a read-only open with no git client. Null when this machine may go on: joined, or the
    /// check skipped because the database could not be opened read-only (a pending write-ahead log, an open error) or a
    /// read threw; the cycle's own check under the lock stays the authority. The read-only connection is always closed.
    /// </summary>
    private async Task<SyncReport.NowFacts?> EarlyIdentityAsync(CancellationToken ct)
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

    private SyncReport.Block ReadBlock(MsSqliteConnection connection, SyncStatusSource source, string remote, string branch)
    {
        try
        {
            return ReadStatus(connection, source);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return SyncReport.unreadable(
                FSharpOption<string>.Some(SyncSetup.displayRemote(remote)),
                FSharpOption<string>.Some(branch),
                GitSyncStatusReader.Sanitise(ex.Message));
        }
    }

    // ---- the ending ----

    private static SyncReport.NowFacts Facts(CycleOutcome outcome, SyncReport.Block block)
    {
        var read = FSharpOption<SyncReport.Block>.Some(block);
        var none = FSharpOption<SyncReport.NowSummary>.None;
        return outcome switch
        {
            CycleOutcome.Done done => new SyncReport.NowFacts(
                SyncReport.NowEnding.Finished, FSharpOption<SyncReport.NowSummary>.Some(Summary(done.Summary)), false, read),
            CycleOutcome.NotJoined => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewNotJoinedEnd(SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined)), none, false, read),
            CycleOutcome.Refused refused => new SyncReport.NowFacts(
                SyncReport.refusedEnding(GitSyncStatusReader.Sanitise(refused.Reason), refused.Step), none, false, read),
            CycleOutcome.Busy => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewStopped(SyncSetup.Refusal.Busy, BusyText), none, false, read),
            CycleOutcome.Failed failed => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewStopped(
                    SyncSetup.Refusal.Failed, GitSyncStatusReader.Sanitise($"{failed.Step} {failed.Kind}: {failed.Message}")),
                none,
                failed.Published.IsYes || failed.Published.IsUnknown,
                read),
            CycleOutcome.Cancelled => new SyncReport.NowFacts(
                SyncReport.NowEnding.NewStopped(SyncSetup.Refusal.Cancelled, CancelText), none, false, read),
            _ => throw new InvalidOperationException("unknown cycle outcome " + outcome.GetType().Name),
        };
    }

    /// <summary>The counts <c>sync now</c> prints (D3): no memory text, tag, project, scope or id.</summary>
    private static SyncReport.NowSummary Summary(CycleSummary s)
    {
        var apply = s.Apply;
        var (pushReport, pushSummary) = s.Push switch
        {
            PushOutcome.Pushed pushed => (SyncReport.PushReport.NewPushedCommit(pushed.Summary.Commit ?? ""), pushed.Summary),
            PushOutcome.NothingToPush nothing => (SyncReport.PushReport.NothingPushed, nothing.Summary),
            _ => (SyncReport.PushReport.PushNotRun, null),
        };
        var pushedAnything = s.Push is PushOutcome.Pushed;
        return new SyncReport.NowSummary(
            cloned: s.Cloned,
            sidelinedClone: s.SidelinedClone is null ? FSharpOption<string>.None : FSharpOption<string>.Some(s.SidelinedClone),
            localNew: s.Scan.New,
            localContent: s.Scan.Content,
            localTags: s.Scan.Tags,
            localSticky: s.Scan.Sticky,
            localTier: s.Scan.Tier,
            localDeleted: s.Scan.LocalDeletions.Count,
            newlyBlocked: s.Scan.Blocked.Count,
            nothingNew: s.Fetch?.NothingNew ?? false,
            pulledNew: apply?.Inserted ?? 0,
            pulledUpdated: apply?.Updated ?? 0,
            pulledDeleted: apply?.Deleted.Count ?? 0,
            pulledColder: apply?.ColderTier.Count ?? 0,
            held: apply?.Held.Count ?? 0,
            guardTripped: (apply?.GuardTripped.Count ?? 0) > 0,
            proven: apply?.Proven ?? true,
            applyFailed: apply?.Failed.Count ?? 0,
            rejected: apply?.Rejected.Count ?? 0,
            pullDeferred: apply?.Deferred.Count ?? 0,
            push: pushReport,
            pushedNew: pushedAnything ? pushSummary!.New : 0,
            pushedChanged: pushedAnything ? pushSummary!.Changed : 0,
            pushedRemoved: pushedAnything ? pushSummary!.Removed.Count : 0,
            pushBlocked: pushSummary?.Blocked.Count ?? 0,
            pushDeferred: pushSummary?.Deferred.Count ?? 0,
            attempts: s.Attempts);
    }

    private static SyncReport.NowFacts Stop(SyncSetup.Refusal refusal, string text) =>
        new(SyncReport.NowEnding.NewStopped(refusal, text), FSharpOption<SyncReport.NowSummary>.None, false,
            FSharpOption<SyncReport.Block>.None);

    private static SyncReport.NowFacts NotJoined(SyncIdentity.NotJoinedReason reason) =>
        new(SyncReport.NowEnding.NewNotJoinedEnd(SyncIdentity.reasonText(reason)), FSharpOption<SyncReport.NowSummary>.None, false,
            FSharpOption<SyncReport.Block>.None);
}

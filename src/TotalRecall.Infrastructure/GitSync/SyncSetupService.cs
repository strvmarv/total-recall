using Microsoft.Data.Sqlite;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// Everything the setup service needs from the outside world, passed in so a test drives a command against a real
/// bare repository and a real store without touching the environment (spec decision 1).
/// </summary>
/// <param name="DatabasePath">The database file (the same one every other command uses).</param>
/// <param name="CaseInsensitive">True on Windows and macOS, as <see cref="HostIdentity.ForCurrentMachine"/> decides it.</param>
/// <param name="Settings">The configured <c>[git_sync]</c> settings (the defaults when the table is absent).</param>
/// <param name="EffectiveMode">The storage mode the server would run in (<c>SyncSetup.effectiveMode</c>).</param>
/// <param name="PathVariable">The PATH to look for <c>git</c> on; null means the process's own.</param>
/// <param name="Report">Notices and git progress, as they happen (the commands write them to standard error).</param>
/// <param name="Fault">Test seam: called with <c>after-placement</c> and <c>after-database</c> between the record steps.</param>
/// <param name="Move">Test seam: the directory rename used for sidelining and for moving a clone; null means <see cref="Directory.Move"/>.</param>
/// <param name="LoadError">Set when the config or the database path could not be resolved; the verbs report it.</param>
/// <param name="Gh">Looks for <c>gh</c>; null, or a null result, means there is none.</param>
public sealed record SyncSetupEnvironment(
    string DatabasePath,
    bool CaseInsensitive,
    Core.Config.GitSyncConfig Settings,
    string EffectiveMode,
    string? PathVariable,
    IGitProcess Process,
    GitClientOptions? GitOptions,
    IPublicRepoProbe Probe,
    IUserConfigFile Config,
    HostIdentity Host,
    Func<DateTimeOffset> Clock,
    Func<int, byte[]> Random,
    string AppVersion,
    Action<string> Report,
    Func<string, Task>? Fault,
    Action<string, string>? Move,
    string? LoadError,
    Func<IGhClient?>? Gh = null);

/// <summary>What a setup command did: an exit code, the refusal if it stopped, the lines to print and the notes after a refusal.</summary>
public sealed record SetupResult(
    int ExitCode,
    SyncSetup.Refusal? Refusal,
    string? RefusalText,
    IReadOnlyList<string> Lines,
    IReadOnlyList<string> Notes)
{
    public static SetupResult Done(params string[] lines) => new(0, null, null, lines, []);

    public static SetupResult Refused(SyncSetup.Refusal refusal, string text, IReadOnlyList<string>? notes = null) =>
        new(SyncOutcome.refusalExitCode(refusal), refusal, text, [], notes ?? []);

    /// <summary>The same as fields, when the command has any.</summary>
    public SyncFacts? Facts { get; init; }

    /// <summary>The command or the sentence that goes on from here; null when there is none to name.</summary>
    public string? Next { get; init; }

    /// <summary>A report's status (<c>sync status</c>, <c>sync doctor</c>); null elsewhere.</summary>
    public string? Finding { get; init; }

    public string Status =>
        Finding
        ?? (Refusal is not null ? SyncSetup.refusalName(Refusal)
            : ExitCode == SyncOutcome.exitCodeOf(SyncOutcome.StatusDeletionsHeld) ? SyncOutcome.StatusDeletionsHeld
            : SyncOutcome.StatusOk);
}

internal enum RecordKind { Init, JoinDifferent, JoinSame }

/// <param name="Kind">Which record this is (decision 10).</param>
/// <param name="RepoId">The repository id to write (a fresh one for <c>init</c>, the manifest's for <c>join</c>).</param>
/// <param name="SameRepository">True for the same repository (rows kept).</param>
internal sealed record RecordPlan(RecordKind Kind, string RepoId, bool SameRepository);

/// <summary>What the checks that need no address opened. It owns the lock and the connection; disposing it releases both.</summary>
internal sealed class LocalSetup : IDisposable
{
    public required string Executable { get; init; }
    public required string Branch { get; init; }
    public required MsSqliteConnection Connection { get; init; }
    public required SqliteStore Store { get; init; }
    public required SyncIdentity.StoredIdentity Stored { get; init; }
    /// <summary>The branch configured before this command (null when the configured one was refused).</summary>
    public required string? PreviousBranch { get; init; }
    public required string Fingerprint { get; init; }
    public required SyncLockHandle Lock { get; init; }

    public void Dispose()
    {
        try
        {
            Connection.Dispose();
        }
        finally
        {
            Lock.Dispose();
        }
    }
}

/// <summary>A precondition pass bound to one address. Disposing it disposes the <see cref="LocalSetup"/> it was bound from.</summary>
internal sealed class Prepared(LocalSetup local) : IDisposable
{
    public required string Address { get; init; }
    public required GitSyncPaths Paths { get; init; }
    public required GitClient Client { get; init; }
    public required RepoGuard Guard { get; init; }
    public string Branch => local.Branch;
    public MsSqliteConnection Connection => local.Connection;
    public IMetaStore Meta => local.Store;
    public SyncIdentity.StoredIdentity Stored => local.Stored;
    public string? PreviousBranch => local.PreviousBranch;
    public string Fingerprint => local.Fingerprint;

    public void Dispose() => local.Dispose();
}

/// <summary>
/// The setup commands as one service (spec decision 1): <c>init</c> starts a sync repository, <c>join</c> adopts one,
/// <c>leave</c> turns git mode off, <c>status</c> reads, <c>unblock</c> releases a memory held back by a secret (#161). The
/// commands in the CLI only parse arguments and print.
/// </summary>
public sealed partial class SyncSetupService(SyncSetupEnvironment env)
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(3);
    private const string PublicText =
        "this repository is public: memories must not be synced to a public repository. Make it private, or use another one";

    private string _phase = "starting";

    /// <summary>The <c>note:</c> lines a refusal prints: what this run left behind (decision 11).</summary>
    private readonly List<string> _notes = [];

    /// <summary>What <c>init</c> and <c>join</c> have learned so far; every step fills in its part.</summary>
    private SetupFacts _facts = new(null, null, null, null, []);

    private void Repository(Func<RepositoryFacts, RepositoryFacts> change) =>
        _facts = _facts with
        {
            Repository = change(_facts.Repository ?? new RepositoryFacts(null, null, null, null, null, null, null, null)),
        };

    /// <summary>The <c>--branch</c> a suggested command names: given, or not <c>main</c>.</summary>
    private static FSharpOption<string> BranchArgument(string? givenBranch, string branch) =>
        givenBranch is not null || branch != "main" ? FSharpOption<string>.Some(branch) : FSharpOption<string>.None;

    private static FSharpOption<string> Given(string? value) =>
        value is null ? FSharpOption<string>.None : FSharpOption<string>.Some(value);

    /// <summary>The warnings of a success: its note and warning lines, and the advice to sync.</summary>
    private static IReadOnlyList<string> Warnings(IEnumerable<string> lines) =>
    [
        .. lines.Where(l => l.StartsWith("warning:", StringComparison.Ordinal)
                            || l.StartsWith("note:", StringComparison.Ordinal)
                            || l == SetUpLine(syncFollows: false)),
    ];

    /// <summary>
    /// A Ctrl-C can end a step with another refusal (git reports what it was doing): after one, a refusal is
    /// <c>cancelled</c>. It keeps its text, notes and facts, and names no next step. A success stays a success.
    /// </summary>
    private static SetupResult CancelledIfAsked(SetupResult result, CancellationToken ct) =>
        result.Refusal is null || !ct.IsCancellationRequested
            ? result
            : result with
            {
                ExitCode = SyncOutcome.refusalExitCode(SyncSetup.Refusal.Cancelled),
                Refusal = SyncSetup.Refusal.Cancelled,
                Next = null,
            };

    /// <summary>The last step of <c>init</c> and <c>join</c>.</summary>
    private SetupResult Finished(SetupResult result, CancellationToken ct) =>
        CancelledIfAsked(result with { Facts = _facts }, ct);

    /// <summary>
    /// The notes of a successful run that the record step did not produce: where a clone that was moved aside went. The
    /// clone now in use is not "kept" (it is the one the machine uses), so that note is left out.
    /// </summary>
    private IEnumerable<string> SidelineNotes(IEnumerable<string> already) =>
        _notes.Distinct().Where(n => !n.StartsWith("note: a clone was kept at", StringComparison.Ordinal) && !already.Contains(n));

    /// <summary>A refusal carries the notes of what the run changed before it stopped (each once).</summary>
    private SetupResult WithNotes(SetupResult result) =>
        result.ExitCode == 0 ? result : result with { Notes = [.. result.Notes.Concat(_notes).Distinct()] };

    // ---- result helpers ---------------------------------------------------------------------------------------

    private static SetupResult Refuse(SyncSetup.Refusal refusal, string text, params string[] notes) =>
        SetupResult.Refused(refusal, text, notes);

    private static SetupResult NoGit(string text) =>
        Refuse(SyncSetup.Refusal.NoGit, text) with { Next = SyncOutcome.installGit };

    private static SetupResult Cancelled(params string[] notes) =>
        SetupResult.Refused(SyncSetup.Refusal.Cancelled, "cancelled", notes);

    private static SetupResult Failed(string text, params string[] notes) =>
        SetupResult.Refused(SyncSetup.Refusal.Failed, text, notes);

    private SetupResult FailedFrom(string verb, Exception ex)
    {
        ExceptionLogger.LogChain(Console.Error, $"sync {verb} ({_phase})", ex);
        return Failed($"{_phase}: {ex.Message}");
    }

    private static string SetUpLine(bool syncFollows) =>
        "this machine is set up for git sync (storage.mode = \"git\")"
        + (syncFollows ? "" : "; run `total-recall sync now` to sync your memories");

    // ---- the three keys init and join write -------------------------------------------------------------------

    internal static IReadOnlyList<(string Key, object Value)> ConfigKeys(string address, string branch) =>
    [
        ("storage.mode", "git"),
        ("git_sync.remote", address),
        ("git_sync.branch", branch),
    ];

    // ---- the address and the branch (decision 4.1) ------------------------------------------------------------

    /// <summary>
    /// Checks the address and the branch without any side effect. Null when both are fine, with the branch to use.
    /// The texts never hold the address.
    /// </summary>
    internal static SyncSetup.Refusal? CheckAddress(
        string address, string? branchOverride, Core.Config.GitSyncConfig settings, bool windows, out string text, out string branch)
    {
        text = "";
        branch = "";
        var usable = SyncGit.validateRemote(windows, address);
        if (usable.IsError)
        {
            text = usable.ErrorValue;
            return SyncSetup.Refusal.BadRemote;
        }
        var credential = SyncSetup.addressRefusal(address);
        if (FSharpOption<string>.get_IsSome(credential))
        {
            text = credential.Value;
            return SyncSetup.Refusal.BadRemote;
        }

        if (branchOverride is not null)
        {
            if (!Core.Config.GitSyncSettings.isUsableBranch(branchOverride))
            {
                text = "not a usable branch name";
                return SyncSetup.Refusal.BadBranch;
            }
            branch = branchOverride;
            return null;
        }
        if (!FSharpOption<string>.get_IsSome(settings.Branch))
        {
            text = "the configured git_sync.branch is not a usable branch name: give one with --branch";
            return SyncSetup.Refusal.BadBranch;
        }
        branch = settings.Branch.Value;
        return null;
    }

    // ---- the preconditions (decision 4) -----------------------------------------------------------------------

    /// <summary>The test entry point: the preconditions, returning what they opened (the caller disposes it) or the refusal.</summary>
    internal async Task<(Prepared? Prepared, SetupResult? Refusal)> PrepareForTestsAsync(
        string address, string? branchOverride, CancellationToken ct) =>
        await PrepareAsync(address, branchOverride, ct).ConfigureAwait(false);

    /// <summary>Both halves, for an address that is known from the start; the caller disposes what they opened.</summary>
    private async Task<(Prepared? Prepared, SetupResult? Refusal)> PrepareAsync(
        string address, string? branchOverride, CancellationToken ct)
    {
        if (CheckAddress(address, branchOverride, env.Settings, OperatingSystem.IsWindows(), out _, out _) is null)
            Repository(r => r with { Address = SyncSetup.displayRemote(address) });
        var (local, localRefusal) = await PrepareLocalAsync(address, branchOverride, ct).ConfigureAwait(false);
        if (local is null)
            return (null, localRefusal);
        try
        {
            var bound = await BindAsync(local, address, ct).ConfigureAwait(false);
            if (bound.Prepared is null)
                local.Dispose();
            return bound;
        }
        catch
        {
            local.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Every check that needs no repository. The create path, whose address is not known yet, passes a placeholder: only
    /// the address check, the config preflight and the client of the version call use the address here.
    /// </summary>
    private async Task<(LocalSetup? Local, SetupResult? Refusal)> PrepareLocalAsync(
        string address, string? branchOverride, CancellationToken ct)
    {
        _phase = "reading the settings";
        if (env.LoadError is not null)
            return (null, Failed(env.LoadError));

        // 4.1 the address, the branch and the config text it would write
        _phase = "checking the address";
        var addressRefusal = CheckAddress(address, branchOverride, env.Settings, OperatingSystem.IsWindows(), out var addressText, out var branch);
        if (addressRefusal is not null)
            return (null, Refuse(addressRefusal, addressText));
        _facts = _facts with { Branch = branch };
        _phase = "rendering the config";
        env.Config.Render(ConfigKeys(address, branch)); // a value the TOML writer cannot write fails now, before any network call

        // 4.2 the storage mode
        _phase = "checking the storage mode";
        var verdict = SyncSetup.modeVerdict(env.EffectiveMode);
        if (verdict.IsError)
            return (null, Refuse(SyncSetup.Refusal.WrongMode, verdict.ErrorValue));

        // 4.3 git
        _phase = "looking for git";
        var executable = GitExecutable.TryFind(env.PathVariable);
        if (executable is null)
            return (null, NoGit("git was not found on the PATH: install git 2.28 or newer"));
        var paths = GitSyncPaths.For(env.DatabasePath, address, env.CaseInsensitive);
        var client = new GitClient(env.Process, executable, paths, env.GitOptions);
        var version = await client.VersionAsync(ct).ConfigureAwait(false);
        if (!version.IsOk)
        {
            ct.ThrowIfCancellationRequested(); // a cancelled check says nothing about git
            var kind = version.Failure.Failure;
            if (kind is { IsGitTooOld: true })
                return (null, Refuse(SyncSetup.Refusal.GitTooOld, "git is older than 2.28: update git") with { Next = SyncOutcome.updateGit });
            if (kind is { IsNoGit: true })
                return (null, NoGit("git could not be started: install git 2.28 or newer"));
            return (null, Failed("git did not report a usable version"));
        }

        // 4.4 the host fingerprint
        _phase = "identifying this machine";
        var fingerprint = env.Host.Fingerprint;
        if (fingerprint is null)
            return (null, Refuse(SyncSetup.Refusal.HostUnverified, "this machine's identity could not be determined, so it could never sync"));

        // 4.5 the lock, then the database
        _phase = "taking the sync lock";
        paths.EnsureCreated();
        var handle = await SyncLock.TryAcquireAsync(paths.LockPath, LockWait, ct).ConfigureAwait(false);
        if (handle is null)
            return (null, Refuse(SyncSetup.Refusal.Busy, "another total-recall process is syncing this database: try again in a moment"));

        MsSqliteConnection? connection = null;
        try
        {
            _phase = "checking the database";
            var legacy = LegacyDatabaseProbe.Check(env.DatabasePath);
            if (legacy is not null)
            {
                handle.Dispose();
                return (null, Failed(legacy));
            }

            _phase = "opening the database";
            connection = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(env.DatabasePath, pooling: false);
            MigrationRunner.RunMigrations(connection);
            var store = new SqliteStore(connection); // borrowed: it does not own the connection and runs no orphan sweep
            var stored = new GitSyncIdentityStore(store).Read();

            return (new LocalSetup
            {
                Executable = executable,
                Branch = branch,
                Connection = connection,
                Store = store,
                Stored = stored,
                PreviousBranch = FSharpOption<string>.get_IsSome(env.Settings.Branch) ? env.Settings.Branch.Value : null,
                Fingerprint = fingerprint,
                Lock = handle,
            }, null);
        }
        catch
        {
            connection?.Dispose();
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The half that needs the (checked) address: the clone paths, the client and the public check. It never disposes
    /// <paramref name="local"/>.
    /// </summary>
    private async Task<(Prepared? Prepared, SetupResult? Refusal)> BindAsync(LocalSetup local, string address, CancellationToken ct)
    {
        var paths = GitSyncPaths.For(env.DatabasePath, address, env.CaseInsensitive);
        var client = new GitClient(env.Process, local.Executable, paths, env.GitOptions);

        Repository(r => r with { Address = SyncSetup.displayRemote(address) });

        // 4.6 the public check, on a guard for the address being set up
        _phase = "checking whether the repository is public";
        var guard = new RepoGuard(ForAddress(env.Settings, address, local.Branch), local.Store, client, env.Host, env.Probe, env.Clock);
        var pub = await guard.CheckPublicAsync(ct).ConfigureAwait(false);
        if (pub.Notice is not null)
            env.Report(pub.Notice);
        if (pub.Verdict.IsPublic)
        {
            Repository(r => r with { Visibility = "public" });
            return (null, Refuse(SyncSetup.Refusal.PublicRepo, PublicText));
        }

        return (new Prepared(local) { Address = address, Paths = paths, Client = client, Guard = guard }, null);
    }

    /// <summary>The settings with another address and branch.</summary>
    internal static Core.Config.GitSyncConfig ForAddress(Core.Config.GitSyncConfig settings, string address, string branch) =>
        new(
            FSharpOption<string>.Some(address),
            FSharpOption<string>.Some(branch),
            settings.IntervalSeconds,
            settings.SessionStart,
            settings.SessionStartSoftSeconds,
            settings.SessionStartMaxSeconds,
            settings.SessionStartStallSeconds,
            settings.SessionEnd,
            settings.SessionEndSeconds,
            settings.DeleteGuardPercent,
            settings.Warnings,
            remoteRejected: false);

    // ---- the commands -----------------------------------------------------------------------------------------

    /// <summary>
    /// The config, last (decision 10.3): the keys are set in the file as it is now, so a <c>config set</c> that ran
    /// meanwhile is kept, and written once.
    /// </summary>
    private void WriteConfig(IReadOnlyList<(string Key, object Value)> keys)
    {
        _phase = "writing config.toml";
        env.Config.Set(keys);
    }
}

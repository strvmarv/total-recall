using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using Rules = TotalRecall.Core.SyncDoctorRules;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// <c>sync doctor</c> (#401): makes the checks whose rules are in <c>TotalRecall.Core.SyncDoctorRules</c>. It changes
/// nothing in the data directory, <c>config.toml</c> or the remote: git's two helper files are in a temporary folder that
/// is removed, the lock is only probed and the public check's cache is neither read nor written. A check that cannot be
/// made is unknown, with the reason, and the others go on.
/// </summary>
public sealed class SyncDoctor(SyncSetupEnvironment env)
{
    private static readonly TimeSpan NetworkLimit = TimeSpan.FromSeconds(30);

    /// <summary>The temporary folder of the last run; it is gone when the run has ended.</summary>
    internal string? ScratchDirectory { get; private set; }

    /// <param name="name"><c>--name</c>, already through <c>SyncGitHub.normalizeName</c>; it overrides a configured remote.</param>
    public async Task<SetupResult> RunAsync(string? name, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var scratch = Directory.CreateTempSubdirectory("tr-doctor-").FullName;
            ScratchDirectory = scratch;
            try
            {
                var facts = await GatherAsync(name, scratch, ct).ConfigureAwait(false);
                var next = Rules.next(facts);
                return new SetupResult(0, null, null, Rules.render(facts).ToArray(), [])
                {
                    Finding = Rules.status(facts),
                    Next = next is null ? null : next.Value,
                    Facts = new DoctorSyncFacts(facts),
                };
            }
            finally
            {
                RemoveScratch(scratch);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return SetupResult.Refused(SyncSetup.Refusal.Cancelled, "cancelled");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Console.Error, "sync doctor", ex);
            return SetupResult.Refused(SyncSetup.Refusal.Failed, GitSyncStatusReader.Sanitise(ex.Message));
        }
    }

    private static void RemoveScratch(string scratch)
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an empty folder left in the temporary directory is no reason to lose the report
        }
    }

    private async Task<Rules.Facts> GatherAsync(string? name, string scratch, CancellationToken ct)
    {
        var local = await new SyncSetupService(env).ReadLocalAsync(ct, scratch).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested(); // a cancelled git call reads as a git without a version
        var client = await CheckGhAsync(ct).ConfigureAwait(false);
        var (repository, auth) = await CheckRepositoryAsync(name, scratch, local, client.Gh, client.Check, ct).ConfigureAwait(false);

        var branch = env.Settings.Branch;
        return new Rules.Facts(
            mode: local.Status.Mode,
            git: local.Status.Git,
            gh: client.Check,
            join: local.Status.Join,
            host: local.Status.Host,
            hostVerified: local.HostVerified,
            // the commands take the configured branch by themselves; it is named only when it is not the default
            branch: FSharpOption<string>.get_IsSome(branch) && branch.Value != "main" ? branch : FSharpOption<string>.None,
            branchUsable: FSharpOption<string>.get_IsSome(branch),
            remoteUsable: !repository.Source.IsConfigured
                || SyncSetupService.CheckAddress(
                    env.Settings.Remote.Value, null, env.Settings, OperatingSystem.IsWindows(), out _, out _) is not { IsBadRemote: true },
            repository: repository,
            auth: auth,
            @lock: CheckLock(),
            clone: local.Status.Clone,
            lastSyncNewerFormat: local.Block.FormatTooNew);
    }

    /// <summary>True for a failure of one check, false for a cancel, which ends the run.</summary>
    private static bool IsCheckFailure(Exception ex, CancellationToken ct) =>
        ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    // ---- gh and the lock --------------------------------------------------------------------------------------

    private async Task<(IGhClient? Gh, Rules.GhCheck Check)> CheckGhAsync(CancellationToken ct)
    {
        try
        {
            if (env.Gh?.Invoke() is not { } gh)
                return (null, Rules.GhCheck.GhMissing);
            var login = await gh.LoginAsync(ct).ConfigureAwait(false);
            if (login.Failure is GhFailure.NotSignedIn)
                return (null, Rules.GhCheck.GhSignedOut);
            if (!login.IsOk)
                return (null, Rules.GhCheck.NewGhNotKnown(GitSyncStatusReader.Sanitise(login.Message)));
            var protocol = await gh.ProtocolAsync(ct).ConfigureAwait(false);
            return (gh, Rules.GhCheck.NewGhSignedIn(login.Value!, Option(protocol)));
        }
        catch (Exception ex) when (IsCheckFailure(ex, ct))
        {
            return (null, Rules.GhCheck.NewGhNotKnown(GitSyncStatusReader.Sanitise(ex.Message)));
        }
    }

    private Rules.LockCheck CheckLock()
    {
        if (env.LoadError is not null)
            return Rules.LockCheck.NewLockNotKnown(GitSyncStatusReader.Sanitise(env.LoadError));
        try
        {
            var path = GitSyncPaths.ForDatabase(env.DatabasePath, env.CaseInsensitive).LockPath;
            return SyncLock.Probe(path) == LockState.Held ? Rules.LockCheck.LockHeld : Rules.LockCheck.LockFree;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Rules.LockCheck.NewLockNotKnown(GitSyncStatusReader.Sanitise(ex.Message));
        }
    }

    // ---- the repository ---------------------------------------------------------------------------------------

    /// <summary>What the checks of one repository have learned; each fills in its part.</summary>
    private sealed class Findings(string unknown)
    {
        public Rules.Check<bool> Exists { get; set; } = Rules.Check<bool>.NewNotKnown(unknown);
        public Rules.Check<bool> Empty { get; set; } = Rules.Check<bool>.NewNotKnown(unknown);
        public Rules.Check<Rules.Visibility> Visibility { get; set; } = Rules.Check<Rules.Visibility>.NewNotKnown(unknown);

        /// <summary>Null: gh did not say.</summary>
        public SyncGitHub.ManifestFact? Manifest { get; set; }
        public Rules.AuthCheck Auth { get; set; } = Rules.AuthCheck.NewAuthNotKnown(unknown);
        public bool IsOwnGitHub { get; set; }

        public bool IsAbsent => Exists is Rules.Check<bool>.Value { Item: false };
        public bool IsPublic => Visibility is Rules.Check<Rules.Visibility>.Value { Item.IsVisiblePublic: true };
    }

    private async Task<(Rules.Repository Repository, Rules.AuthCheck Auth)> CheckRepositoryAsync(
        string? name, string scratch, LocalSyncFacts local, IGhClient? gh, Rules.GhCheck ghCheck, CancellationToken ct)
    {
        var configured = FSharpOption<string>.get_IsSome(env.Settings.Remote) ? env.Settings.Remote.Value : null;
        var source = name is not null ? Rules.Source.ByName : configured is not null ? Rules.Source.Configured : Rules.Source.Default;
        var account = ghCheck is Rules.GhCheck.GhSignedIn signedIn ? signedIn : null;

        string? address = null;
        string? notChecked = null; // why no check of the repository is made
        if (env.LoadError is not null)
        {
            notChecked = GitSyncStatusReader.Sanitise(env.LoadError); // which repository it would be is not known
        }
        else if (source.IsConfigured)
        {
            address = configured;
            var refusal = SyncSetupService.CheckAddress(configured!, null, env.Settings, OperatingSystem.IsWindows(), out var text, out _);
            if (refusal is not null)
                notChecked = refusal.IsBadBranch ? Rules.branchUnusable : text; // doctor has no --branch
        }
        else if (account is null)
        {
            notChecked = ghCheck.IsGhMissing ? "gh was not found"
                : ghCheck.IsGhSignedOut ? "gh is not signed in"
                : "gh did not say which account is signed in";
        }
        else if (!SyncGitHub.isOwner(account.account))
        {
            notChecked = "the signed-in GitHub account name is not supported here";
        }
        else
        {
            var protocol = FSharpOption<string>.get_IsSome(account.protocol) ? account.protocol.Value : "https";
            address = SyncGitHub.address(protocol, account.account, name ?? SyncGitHub.DefaultRepositoryName);
        }

        var slugOption = address is null || notChecked is not null ? null : SyncPublic.parseGitHubSlug(address);
        var slug = slugOption is null ? null : slugOption.Value;
        var found = new Findings(notChecked ?? "not checked");
        if (notChecked is null)
        {
            if (slug is null)
                found.Visibility = Rules.Check<Rules.Visibility>.NewNotKnown("only checked for a github.com repository");
            var seenByGh = slug is not null && gh is not null
                && await AskGhAsync(gh, slug, account!.account, found, ct).ConfigureAwait(false);
            if (found.IsAbsent)
            {
                found.Auth = Rules.AuthCheck.AuthNotRun;
            }
            else
            {
                if (slug is not null && !found.IsPublic)
                    await AskPublicAsync(address!, found, ct).ConfigureAwait(false);
                await AskGitAsync(address!, scratch, local.Status.Git, seenByGh, found, ct).ConfigureAwait(false);
            }
        }

        var manifest = found.Manifest
            ?? (source.IsConfigured && notChecked is null ? CloneManifest(local.Manifest) : SyncGitHub.ManifestFact.ManifestUnknown);
        var repository = new Rules.Repository(
            source,
            address is null ? FSharpOption<string>.None : FSharpOption<string>.Some(SyncSetup.displayRemote(address)),
            Option(slug?.Owner),
            Option(slug?.Repo),
            Option(name),
            found.IsOwnGitHub,
            found.Exists,
            found.Visibility,
            found.Empty,
            manifest);
        return (repository, found.Auth);
    }

    /// <summary>What gh says of a github.com repository. True when it has seen it.</summary>
    private async Task<bool> AskGhAsync(IGhClient gh, SyncPublic.GitHubSlug slug, string account, Findings found, CancellationToken ct)
    {
        var seen = false;
        try
        {
            var isOwn = string.Equals(slug.Owner, account, StringComparison.OrdinalIgnoreCase);
            found.IsOwnGitHub = isOwn;
            var answer = await gh.GetAsync(slug.Owner, slug.Repo, ct).ConfigureAwait(false);
            if (answer.Failure is GhFailure.NotFound && isOwn)
            {
                const string absent = "the repository does not exist";
                found.Exists = Rules.Check<bool>.NewValue(false);
                found.Empty = Rules.Check<bool>.NewNotKnown(absent);
                found.Visibility = Rules.Check<Rules.Visibility>.NewNotKnown(absent);
                return false;
            }
            if (!answer.IsOk)
            {
                // for another owner "not found" may also mean "no access": git is asked
                SetUnknown(found, GitSyncStatusReader.Sanitise(answer.Message));
                return false;
            }

            seen = true;
            var repository = answer.Value!;
            found.Exists = Rules.Check<bool>.NewValue(true);
            // GitHub answers for a renamed or moved repository under its new name, which `sync init` by name refuses
            found.IsOwnGitHub = isOwn
                && string.Equals(repository.Owner, slug.Owner, StringComparison.OrdinalIgnoreCase)
                && string.Equals(repository.Name, slug.Repo, StringComparison.OrdinalIgnoreCase);
            found.Visibility = repository.Private switch
            {
                true => Rules.Check<Rules.Visibility>.NewValue(Rules.Visibility.VisiblePrivate),
                false => Rules.Check<Rules.Visibility>.NewValue(Rules.Visibility.VisiblePublic),
                null => Rules.Check<Rules.Visibility>.NewNotKnown("gh did not say"),
            };

            var refs = await gh.HasRefsAsync(slug.Owner, slug.Repo, ct).ConfigureAwait(false);
            found.Empty = refs.IsOk
                ? Rules.Check<bool>.NewValue(!refs.Value)
                : Rules.Check<bool>.NewNotKnown(GitSyncStatusReader.Sanitise(refs.Message));
            if (FSharpOption<string>.get_IsSome(env.Settings.Branch))
            {
                var file = await gh.ReadFileAsync(slug.Owner, slug.Repo, "manifest.json", env.Settings.Branch.Value, ct).ConfigureAwait(false);
                if (file.IsOk || file.Failure is GhFailure.NotFound)
                    found.Manifest = SyncSetupService.ManifestOf(file);
            }
        }
        catch (Exception ex) when (IsCheckFailure(ex, ct))
        {
            SetUnknown(found, GitSyncStatusReader.Sanitise(ex.Message));
        }
        return seen;
    }

    /// <summary>Gives the reason to every fact that is still unknown.</summary>
    private static void SetUnknown(Findings found, string reason)
    {
        SetExistsUnknown(found, reason);
        if (found.Visibility.IsNotKnown)
            found.Visibility = Rules.Check<Rules.Visibility>.NewNotKnown(reason);
    }

    /// <summary>
    /// The check without credentials. It can only find that the repository is public: GitHub answers for an absent
    /// repository as for a private one.
    /// </summary>
    private async Task AskPublicAsync(string address, Findings found, CancellationToken ct)
    {
        string reason;
        try
        {
            // no store: the cached answer is neither read nor written
            var guard = new RepoGuard(
                SyncSetupService.ForAddress(env.Settings, address, "main"), new ReadOnlyMeta(null), null, env.Host, env.Probe, env.Clock);
            var verdict = (await guard.CheckPublicAsync(ct).ConfigureAwait(false)).Verdict;
            if (verdict.IsPublic)
            {
                found.Visibility = Rules.Check<Rules.Visibility>.NewValue(Rules.Visibility.VisiblePublic);
                return;
            }
            reason = verdict switch
            {
                SyncPublic.PublicVerdict.Unknown unknown => unknown.Item,
                SyncPublic.PublicVerdict.Skipped skipped => skipped.Item,
                _ => "GitHub shows no public repository there: it is private or does not exist",
            };
        }
        catch (Exception ex) when (IsCheckFailure(ex, ct))
        {
            reason = ex.Message;
        }
        if (found.Visibility.IsNotKnown)
            found.Visibility = Rules.Check<Rules.Visibility>.NewNotKnown(GitSyncStatusReader.Sanitise(reason));
    }

    /// <summary>One <c>ls-remote</c>: whether git can authenticate, and what gh did not say.</summary>
    /// <param name="seenByGh">gh has seen the repository, so git not finding it means that git is signed in as someone else.</param>
    private async Task AskGitAsync(
        string address, string scratch, SyncSetup.GitFact git, bool seenByGh, Findings found, CancellationToken ct)
    {
        string reason;
        try
        {
            if (!git.IsGitVersion || GitExecutable.TryFind(env.PathVariable) is not { } executable)
            {
                reason = "git: " + SyncSetup.gitText(git);
            }
            else
            {
                // the database directory of these paths, git's ceiling, is the scratch folder
                var paths = GitSyncPaths.For(Path.Combine(scratch, "x.db"), "none", env.CaseInsensitive);
                var client = new GitClient(env.Process, executable, paths, env.GitOptions);
                var refs = await client.LsRemoteRefsAsync(address, NetworkLimit, cancellationToken: ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (refs.IsOk)
                {
                    found.Auth = Rules.AuthCheck.AuthOk;
                    if (found.Exists.IsNotKnown)
                        found.Exists = Rules.Check<bool>.NewValue(true);
                    if (found.Empty.IsNotKnown)
                        found.Empty = Rules.Check<bool>.NewValue(refs.Value.Count == 0);
                    return;
                }

                var kind = refs.Failure.Failure;
                reason = GitSyncStatusReader.Sanitise(refs.Failure.StderrText).Trim();
                if (reason.Length == 0)
                    reason = "git failed: " + (kind is null ? "no reason given" : SyncGit.kindName(kind));
                switch (kind)
                {
                    case { IsAuth: true }:
                        found.Auth = Rules.AuthCheck.AuthNeeded;
                        break;
                    case { IsNetwork: true } or { IsTimedOut: true }:
                        found.Auth = Rules.AuthCheck.AuthUnreachable;
                        break;
                    case { IsRemoteNotFound: true } when seenByGh:
                        found.Auth = Rules.AuthCheck.AuthNeeded;
                        break;
                    case { IsRemoteNotFound: true }:
                        found.Exists = Rules.Check<bool>.NewValue(false);
                        reason = "the repository was not found";
                        break;
                }
            }
        }
        catch (Exception ex) when (IsCheckFailure(ex, ct))
        {
            reason = GitSyncStatusReader.Sanitise(ex.Message);
        }
        // git was the last to be asked, so its reason stands; it says nothing of the visibility
        if (found.Auth.IsAuthNotKnown)
            found.Auth = Rules.AuthCheck.NewAuthNotKnown(reason);
        SetExistsUnknown(found, reason);
    }

    private static void SetExistsUnknown(Findings found, string reason)
    {
        if (found.Exists.IsNotKnown)
            found.Exists = Rules.Check<bool>.NewNotKnown(reason);
        if (found.Empty.IsNotKnown)
            found.Empty = Rules.Check<bool>.NewNotKnown(reason);
    }

    private static SyncGitHub.ManifestFact CloneManifest(ManifestRead? manifest) => manifest?.Kind switch
    {
        ManifestReadKind.Ok => SyncGitHub.ManifestFact.NewReadable(1), // the one format this version reads
        ManifestReadKind.Newer => SyncGitHub.ManifestFact.NewNewer(manifest.NewerVersion),
        ManifestReadKind.NoManifest => SyncGitHub.ManifestFact.NoManifest,
        _ => SyncGitHub.ManifestFact.ManifestUnknown,
    };

    private static FSharpOption<string> Option(string? value) =>
        value is null ? FSharpOption<string>.None : FSharpOption<string>.Some(value);
}

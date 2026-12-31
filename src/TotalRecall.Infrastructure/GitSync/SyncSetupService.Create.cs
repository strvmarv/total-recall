using System.Globalization;
using Microsoft.FSharp.Core;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// <c>sync init</c> without an address (#400): <c>gh</c> creates a private github.com repository under the signed-in
/// account, or an existing one is taken on request, and the machine is set up against it as <c>init --url</c> does.
/// Nothing is pushed unless <c>gh</c> says the repository is private, and nothing is ever removed from GitHub.
/// </summary>
public sealed partial class SyncSetupService
{
    /// <summary>Stands for the address in the local checks, which run before the account is known.</summary>
    private const string PlaceholderAddress = "https://github.com/owner/" + SyncGitHub.DefaultRepositoryName + ".git";

    private const string OtherNameNote = "note: choose another name with --name";
    private const string VisibilityUnknownText = "gh did not say whether the repository is private: nothing was pushed to it";

    /// <summary>The repository this run is about and the commands that lead back to it.</summary>
    /// <param name="Branch">The branch in use, given or configured.</param>
    private sealed record Target(string Owner, string Name, string? GivenName, string? GivenBranch, string Branch)
    {
        public string Display => Owner + "/" + Name;

        /// <summary>GitHub answers for a renamed or moved repository under its new name.</summary>
        public bool Is(GhRepository repository) =>
            string.Equals(repository.Owner, Owner, StringComparison.OrdinalIgnoreCase)
            && string.Equals(repository.Name, Name, StringComparison.OrdinalIgnoreCase);

        public string UseExisting => SyncGitHub.initCommand(Option(GivenName), Option(GivenBranch), true);

        public string Join => SyncGitHub.joinCommand(Owner, Name, GivenBranch is not null, Branch);

        public string ExistsNote => $"note: the repository {Display} exists on GitHub";

        public string MayExistNote => $"note: the repository may have been created: run `{UseExisting}`";

        private static FSharpOption<string> Option(string? value) =>
            value is null ? FSharpOption<string>.None : FSharpOption<string>.Some(value);
    }

    /// <summary>Creates the sync repository on GitHub, or takes an empty private one, and sets this machine up.</summary>
    /// <param name="name">The repository name, already through <c>SyncGitHub.normalizeName</c>; null for the default.</param>
    /// <param name="useExisting">Go on when the repository exists, is private and has no refs.</param>
    /// <param name="syncFollows">True when the caller runs the first sync itself: the advice to run it is left out.</param>
    public async Task<SetupResult> InitCreateAsync(
        string? name, bool useExisting, string? branch, bool syncFollows = false, CancellationToken ct = default) =>
        Finished(await CreateLockedAsync(name, useExisting, branch, syncFollows, ct).ConfigureAwait(false), ct);

    private async Task<SetupResult> CreateLockedAsync(
        string? name, bool useExisting, string? branch, bool syncFollows, CancellationToken ct)
    {
        if (env.EffectiveMode == "git")
            return AlreadySetUp();

        try
        {
            var (local, refusal) = await PrepareLocalAsync(PlaceholderAddress, branch, ct).ConfigureAwait(false);
            if (local is null)
                return refusal!;
            using (local)
            {
                // a `sync join` may have recorded a repository while this run waited for the lock
                _phase = "checking the storage mode";
                if (env.Config.StorageMode() == "git")
                    return AlreadySetUp();
                return await CreateCoreAsync(local, name, useExisting, branch, syncFollows, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailedFrom("init", ex);
        }
    }

    private static SetupResult AlreadySetUp() =>
        Refuse(
            SyncSetup.Refusal.AlreadySetUp,
            "this machine is already set up for git sync: run `total-recall sync now` to sync, or `total-recall sync leave` before setting up another repository")
        // only gh could say which repository this run means, so no command that syncs the configured one is suggested
        with { Next = "this machine is already set up for git sync: `total-recall sync status` shows the repository; to set up another one, run `total-recall sync leave` first" };

    private async Task<SetupResult> CreateCoreAsync(
        LocalSetup local, string? name, bool useExisting, string? branch, bool syncFollows, CancellationToken ct)
    {
        _phase = "asking gh for the account";
        var initUrl = "`total-recall sync init --url <repository>" + (branch is null ? "" : " --branch " + branch) + "`";
        if (env.Gh?.Invoke() is not { } gh)
        {
            return Refuse(
                SyncSetup.Refusal.NoGh,
                "gh, the GitHub command line tool, was not found on the PATH: install it and sign in with `gh auth login`, or give an empty private repository with " + initUrl)
                with { Next = SyncOutcome.noGhNext(Given(name), Given(branch), useExisting) };
        }
        var login = await gh.LoginAsync(ct).ConfigureAwait(false);
        if (login.Failure is GhFailure.NotSignedIn)
        {
            return Refuse(
                SyncSetup.Refusal.NeedsAuth,
                "gh is not signed in to github.com: sign in with `gh auth login`, or give an empty private repository with " + initUrl)
                with { Next = SyncOutcome.ghSignInNext(Given(name), Given(branch), useExisting) };
        }
        if (!login.IsOk)
            return GhRefusal(login, "gh could not say which account is signed in");
        if (!SyncGitHub.isOwner(login.Value!)) // checked before the name goes into any path, command or output
        {
            return Failed("the signed-in GitHub account name is not supported here: use " + initUrl);
        }
        env.Report("GitHub account: " + login.Value);
        _facts = _facts with { Account = login.Value };

        var target = new Target(login.Value!, name ?? SyncGitHub.DefaultRepositoryName, name, branch, local.Branch);

        Repository(r => r with { Owner = target.Owner, Name = target.Name });

        _phase = "looking for the repository on GitHub";
        var found = await gh.GetAsync(target.Owner, target.Name, ct).ConfigureAwait(false);
        var created = false;
        SetupResult? refusal;
        if (found.IsOk)
        {
            refusal = await CheckPresentAsync(gh, target, found.Value!, useExisting, ct).ConfigureAwait(false);
        }
        else if (found.Failure is GhFailure.NotFound)
        {
            refusal = await CreateRepositoryAsync(gh, target, ct).ConfigureAwait(false);
            created = true;
        }
        else
        {
            refusal = GhRefusal(found, $"gh could not look up {target.Display}");
        }
        return refusal ?? await SetUpAsync(local, gh, target, created, syncFollows, ct).ConfigureAwait(false);
    }

    private static SetupResult GhRefusal<T>(GhResult<T> result, string what, params string[] notes) =>
        Refuse(
            result.Failure is GhFailure.Unreachable ? SyncSetup.Refusal.Unreachable : SyncSetup.Refusal.Failed,
            $"{what}: {result.Message}",
            notes);

    private static SetupResult Redirected(Target target) =>
        Refuse(
            SyncSetup.Refusal.RepoExists,
            $"GitHub answers for {target.Display} with a repository of another owner or name (it was renamed or moved): choose another name with --name")
        with { Next = OtherNameNext };

    /// <summary>A creation answered with another owner or name: that repository exists now. Only valid names are printed.</summary>
    private static string CreatedElsewhereNote(GhRepository repository)
    {
        var name = SyncGitHub.normalizeName(repository.Name);
        return SyncGitHub.isOwner(repository.Owner) && FSharpOption<string>.get_IsSome(name)
            ? $"note: a repository {repository.Owner}/{name.Value} was created on GitHub"
            : "note: a repository of another name was created on GitHub";
    }

    /// <summary>Null when the present repository may be used; its refs are for git to look at.</summary>
    private async Task<SetupResult?> CheckPresentAsync(
        IGhClient gh, Target target, GhRepository repository, bool useExisting, CancellationToken ct)
    {
        if (!target.Is(repository))
            return Redirected(target);
        if (!useExisting)
        {
            var facts = await ReadFactsAsync(gh, target, repository.Private, ct).ConfigureAwait(false);
            var (notes, next) = FactNotes(target, facts);
            return SetupResult.Refused(
                SyncSetup.Refusal.RepoExists, $"the repository {target.Display} already exists on GitHub", notes)
                with { Next = next };
        }
        Repository(r => r with { Created = false, Visibility = VisibilityOf(repository.Private) });
        return repository.Private switch
        {
            true => null,
            false => Refuse(SyncSetup.Refusal.PublicRepo, PublicText),
            null => Failed(VisibilityUnknownText),
        };
    }

    /// <summary>Null when <c>gh</c> says it created this repository and that it is private.</summary>
    private async Task<SetupResult?> CreateRepositoryAsync(IGhClient gh, Target target, CancellationToken ct)
    {
        _phase = "creating the repository";
        ct.ThrowIfCancellationRequested();
        GhResult<GhRepository> made;
        try
        {
            made = await gh.CreatePrivateAsync(target.Name, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled(target.MayExistNote);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailedFrom("init", ex) with { Notes = [target.MayExistNote] };
        }

        if (made.Failure is GhFailure.NameExists)
        {
            return Refuse(
                SyncSetup.Refusal.RepoExists,
                $"GitHub says the name {target.Display} is taken: run this command again to see what it holds; if the name still looks absent, check gh's access to your repositories or choose another name with --name")
                with { Next = OtherNameNext };
        }
        if (!made.IsOk)
            return GhRefusal(made, $"gh did not confirm that it created {target.Display}", target.MayExistNote);
        if (!target.Is(made.Value!))
            return Redirected(target) with { Notes = [CreatedElsewhereNote(made.Value!)] };
        Repository(r => r with { Created = true, Visibility = VisibilityOf(made.Value!.Private) });
        return made.Value!.Private switch
        {
            true => null,
            false => Refuse(SyncSetup.Refusal.PublicRepo, PublicText, target.ExistsNote, "note: run: " + target.UseExisting),
            null => Failed(VisibilityUnknownText, target.MayExistNote),
        };
    }

    /// <summary>
    /// Sets the machine up against a repository that <c>gh</c> says is private. Every refusal, a cancellation and an
    /// unexpected exception included, names the repository that is there and says how to go on.
    /// </summary>
    private async Task<SetupResult> SetUpAsync(
        LocalSetup local, IGhClient gh, Target target, bool created, bool syncFollows, CancellationToken ct)
    {
        SetupResult result;
        try
        {
            _phase = "asking gh for the git protocol";
            var protocol = await gh.ProtocolAsync(ct).ConfigureAwait(false) ?? "https";
            var address = SyncGitHub.address(protocol, target.Owner, target.Name);
            var (prepared, refusal) = await BindAsync(local, address, ct).ConfigureAwait(false);
            result = prepared is null
                ? refusal!
                : WithNotes(await InitCoreAsync(prepared, target.GivenBranch, syncFollows, ct).ConfigureAwait(false)); // `local` is the caller's to dispose
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = WithNotes(Cancelled());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = WithNotes(FailedFrom("init", ex));
        }

        // the notes below say precisely how to go on, so the push refusal's own advice is left out
        if (_firstCommit == FirstCommit.Pushing && result.RefusalText is { } pushText)
            result = result with { RefusalText = pushText.Replace(PushRetryAdvice, "", StringComparison.Ordinal) };

        if (result.ExitCode == 0)
        {
            return created
                ? result with { Lines = [$"created the private repository {target.Display}", .. result.Lines] }
                : result;
        }

        // gh has just seen the repository, so git not finding it means that git is signed in as someone else
        if (IsNotFound(result) || result.Refusal is { IsNeedsAuth: true })
        {
            result = result with
            {
                ExitCode = SyncOutcome.refusalExitCode(SyncSetup.Refusal.NeedsAuth),
                Refusal = SyncSetup.Refusal.NeedsAuth,
                RefusalText = $"git cannot use {target.Display} with the credentials it has: set up an ssh key for the account {target.Owner}, or run `gh auth setup-git`",
                // running the same command again would stop on `repo-exists`: name the one that goes on
                Next = "set up an ssh key, or run `gh auth setup-git`, then run `"
                    + (_firstCommit == FirstCommit.Pushed ? target.Join : target.UseExisting) + "`",
            };
        }

        var (notes, next) = await NextStepNotesAsync(gh, target, result, ct).ConfigureAwait(false);
        // what the repository holds decides here, not the address as `init --url` would have it
        if (result.Refusal is { IsRepoExists: true } or { IsNotEmpty: true })
            result = result with { Next = next };
        return result with { Notes = [.. result.Notes, target.ExistsNote, .. notes] };
    }

    /// <returns>The notes, and the next step of a refusal about what the repository holds.</returns>
    private async Task<(IReadOnlyList<string> Notes, string? Next)> NextStepNotesAsync(
        IGhClient gh, Target target, SetupResult result, CancellationToken ct)
    {
        switch (_firstCommit)
        {
            case FirstCommit.Pushed:
                return (["note: run: " + target.Join], null);
            // a push rejected as non-fast-forward is known not to have arrived, and the repository has refs
            case FirstCommit.Pushing when result.Refusal is not { IsRepoExists: true }:
                return (
                [
                    "note: if the first commit did not arrive, run: " + target.UseExisting,
                    "note: if it did, run: " + target.Join,
                ], null);
        }

        // these two come from git's look at the refs: with refs in it, --use-existing would only be refused again
        if (result.Refusal is { IsNotEmpty: true })
            return ([OtherNameNote], UseEmptyNext + ", or choose another name with --name");
        if (result.Refusal is { IsRepoExists: true })
        {
            try
            {
                return FactNotes(target, await ReadFactsAsync(gh, target, isPrivate: true, ct, hasRefs: true).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ([], null); // the refusal's own text says what to do
            }
        }
        return (["note: run: " + target.UseExisting], null);
    }

    /// <summary>What <c>gh</c> can say of a present repository; what cannot be read is unknown.</summary>
    /// <param name="hasRefs">Set when git has already seen refs.</param>
    private async Task<SyncGitHub.Facts> ReadFactsAsync(
        IGhClient gh, Target target, bool? isPrivate, CancellationToken ct, bool? hasRefs = null)
    {
        if (hasRefs is null)
        {
            var refs = await gh.HasRefsAsync(target.Owner, target.Name, ct).ConfigureAwait(false);
            hasRefs = refs.IsOk ? refs.Value : null;
        }
        var file = await gh.ReadFileAsync(target.Owner, target.Name, "manifest.json", target.Branch, ct).ConfigureAwait(false);
        var commit = await gh.LastCommitAsync(target.Owner, target.Name, target.Branch, ct).ConfigureAwait(false);
        var held = ManifestOf(file);
        Repository(r => r with
        {
            Visibility = VisibilityOf(isPrivate),
            Empty = !hasRefs,
            Manifest = held,
            LastCommit = commit.IsOk ? commit.Value : null,
        });
        Repository(r => r with { Created = r.Created ?? false });
        return new SyncGitHub.Facts(
            Known(isPrivate),
            Known(!hasRefs),
            held,
            commit.IsOk
                ? FSharpOption<string>.Some(commit.Value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : FSharpOption<string>.None);
    }

    private static string? VisibilityOf(bool? isPrivate) =>
        isPrivate switch { true => "private", false => "public", null => null };

    private static FSharpOption<bool> Known(bool? value) =>
        value is { } known ? FSharpOption<bool>.Some(known) : FSharpOption<bool>.None;

    internal static SyncGitHub.ManifestFact ManifestOf(GhResult<byte[]> file)
    {
        if (file.Failure is GhFailure.NotFound)
            return SyncGitHub.ManifestFact.NoManifest;
        if (!file.IsOk)
            return SyncGitHub.ManifestFact.ManifestUnknown;
        var parsed = ManifestFile.Parse(file.Value);
        return parsed.Kind switch
        {
            ManifestParseKind.Ok => SyncGitHub.ManifestFact.NewReadable(1), // the one format this version reads
            ManifestParseKind.Newer => SyncGitHub.ManifestFact.NewNewer(parsed.NewerVersion),
            _ => SyncGitHub.ManifestFact.ManifestUnknown,
        };
    }

    private const string OtherNameNext = "choose another name with --name";

    private static (IReadOnlyList<string> Notes, string Next) FactNotes(Target target, SyncGitHub.Facts facts)
    {
        var suggestion = SyncGitHub.suggest(facts);
        var (note, next) =
            suggestion.IsUseExisting ? ("note: run: " + target.UseExisting, target.UseExisting)
            : suggestion.IsJoin ? ("note: run: " + target.Join, target.Join)
            : suggestion.IsUpdateThenJoin
                ? ("note: update total-recall, then run: " + target.Join, $"update total-recall, then run `{target.Join}`")
                : (OtherNameNote, OtherNameNext);
        return ([.. SyncGitHub.factLines(facts), note], next);
    }
}

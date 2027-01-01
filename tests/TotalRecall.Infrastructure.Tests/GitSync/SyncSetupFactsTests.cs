using System.Text;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>The typed facts and the next step (#401) that init, join, leave and unblock carry beside their text.</summary>
public sealed class SyncSetupFactsTests
{
    private const string Address = "https://github.com/acct/total-recall-sync.git";

    private static readonly DateTimeOffset Committed = new(2026, 12, 1, 23, 30, 0, TimeSpan.FromHours(-5));

    private static SetupRig Rig(FakeGh? gh = null, BareRemote? remote = null, string address = Address)
    {
        var rig = new SetupRig { Gh = gh };
        if (remote is not null)
            rig.Redirect(address, remote.Path);
        return rig;
    }

    private static GhResult<byte[]> Manifest(string format = "total-recall/v1") =>
        FakeGh.Ok(Encoding.UTF8.GetBytes(
            "{\"format\":\"" + format + "\",\"repo_id\":\"0123456789abcdef0123456789abcdef\",\"created_by\":\"x\",\"created_at\":\"y\"}"));

    private static SetupFacts Facts(SetupResult result) => Assert.IsType<SetupFacts>(result.Facts);

    private static string? MachineId(SetupRig rig)
    {
        using var connection = SyncDb.OpenMigrated(rig.DbPath);
        return new SqliteStore(connection).GetMeta(SyncIdentity.MetaKeys.Machine);
    }

    /// <summary>A command that a next step names also occurs in what was printed (up to the prefix and the address).</summary>
    private static void AssertNamed(SetupResult result, string command)
    {
        var verb = command["total-recall ".Length..];
        var address = verb.IndexOf(" --url ", StringComparison.Ordinal);
        if (address >= 0)
            verb = verb[..address];
        else if (verb.StartsWith("sync join ", StringComparison.Ordinal))
            verb = "sync join";
        Assert.Contains(verb, string.Join("\n", result.Notes.Prepend(result.RefusalText ?? "")));
    }

    private static void AssertNext(SetupResult result, SyncSetup.Refusal refusal, string? next)
    {
        Assert.Equal(refusal, result.Refusal);
        Assert.Equal(next, result.Next);
        Assert.Equal(SyncSetup.refusalName(refusal), result.Status);
    }

    [GitFact]
    public async Task InitByUrl_CarriesAddressBranchAndMachineId()
    {
        using var remote = BareRemote.Create(0);
        using var rig = Rig();

        var result = await rig.Service().InitAsync(remote.Url, "dev");

        Assert.True(result.ExitCode == 0, result.RefusalText);
        Assert.Equal("ok", result.Status);
        Assert.Null(result.Next);
        var facts = Facts(result);
        Assert.Null(facts.Account);
        Assert.Equal(SyncSetup.displayRemote(remote.Url), facts.Repository!.Address);
        Assert.Null(facts.Repository.Created);
        Assert.True(facts.Repository.Empty);
        Assert.Equal("dev", facts.Branch);
        Assert.Equal(MachineId(rig), facts.MachineId);
        Assert.Equal(result.Lines.Skip(1), facts.Warnings); // every line but the headline: advice and notes

        using var other = Rig();
        var joined = await other.Service().JoinAsync(remote.Url, "dev", syncFollows: true);
        Assert.True(joined.ExitCode == 0, joined.RefusalText);
        Assert.Equal(SyncGitHub.ManifestFact.NewReadable(1), Facts(joined).Repository!.Manifest);
        Assert.False(Facts(joined).Repository!.Empty);
        Assert.Equal(MachineId(other), Facts(joined).MachineId);
        Assert.Empty(Facts(joined).Warnings);
    }

    [GitFact]
    public async Task InitCreate_CarriesAccountAndCreated()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh();
        using var rig = Rig(gh, remote);

        var result = await rig.Service().InitCreateAsync(null, false, null);

        Assert.True(result.ExitCode == 0, result.RefusalText);
        var facts = Facts(result);
        Assert.Equal("acct", facts.Account);
        var repository = facts.Repository!;
        Assert.Equal((Address, "acct", "total-recall-sync"), (repository.Address, repository.Owner, repository.Name));
        Assert.True(repository.Created);
        Assert.Equal("private", repository.Visibility);
        Assert.Equal("main", facts.Branch);
        Assert.Equal(MachineId(rig), facts.MachineId);

        using var second = BareRemote.Create(0);
        using var existing = Rig(new FakeGh().Present(true), second);
        var taken = await existing.Service().InitCreateAsync(null, true, null);
        Assert.True(taken.ExitCode == 0, taken.RefusalText);
        Assert.False(Facts(taken).Repository!.Created);
    }

    [GitFact]
    public async Task InitCreate_OnAnExistingRepository_CarriesWhatTheNotesSay()
    {
        const string other = "choose another name with --name";
        var cases = new (bool? Private, bool HasRefs, GhResult<byte[]> File, string? Visibility, SyncGitHub.ManifestFact Manifest, string Next, string Command)[]
        {
            (true, false, FakeGh.Fail<byte[]>(GhFailure.NotFound), "private", SyncGitHub.ManifestFact.NoManifest,
                "total-recall sync init --use-existing", "total-recall sync init --use-existing"),
            (true, true, Manifest(), "private", SyncGitHub.ManifestFact.NewReadable(1),
                "total-recall sync join acct/total-recall-sync", "total-recall sync join acct/total-recall-sync"),
            (true, true, Manifest("total-recall/v3"), "private", SyncGitHub.ManifestFact.NewNewer(3),
                "update total-recall, then run `total-recall sync join acct/total-recall-sync`", "total-recall sync join acct/total-recall-sync"),
            (false, true, Manifest(), "public", SyncGitHub.ManifestFact.NewReadable(1), other, other),
            (null, false, FakeGh.Fail<byte[]>(GhFailure.Other), null, SyncGitHub.ManifestFact.ManifestUnknown, other, other),
        };
        foreach (var c in cases)
        {
            var gh = new FakeGh { HasRefs = FakeGh.Ok(c.HasRefs), File = c.File, LastCommit = FakeGh.Ok(Committed) }.Present(c.Private);
            using var rig = Rig(gh);

            var result = await rig.Service().InitCreateAsync(null, false, null);

            AssertNext(result, SyncSetup.Refusal.RepoExists, c.Next);
            Assert.Contains(result.Notes, n => n.Contains(c.Command));
            var facts = Facts(result);
            Assert.Equal("acct", facts.Account);
            Assert.Empty(facts.Warnings);
            var repository = facts.Repository!;
            Assert.Equal(("acct", "total-recall-sync"), (repository.Owner, repository.Name));
            Assert.False(repository.Created);
            Assert.Equal(c.Visibility, repository.Visibility);
            Assert.Equal(!c.HasRefs, repository.Empty);
            Assert.Equal(c.Manifest, repository.Manifest);
            Assert.Equal(Committed, repository.LastCommit);
        }
    }

    [GitFact]
    public async Task EachRefusalWithARemedy_HasItsNext()
    {
        const string other = "choose another name with --name";

        // repo-exists, --url: the branch is there, or someone pushed first
        using (var remote = BareRemote.Create())
        {
            using var rig = Rig();
            var result = await rig.Service().InitAsync(remote.Url, null);
            AssertNext(result, SyncSetup.Refusal.RepoExists, "total-recall sync join " + remote.Url);
            AssertNamed(result, result.Next!);
        }
        using (var remote = BareRemote.Create(0))
        {
            using var rig = Rig();
            rig.Fault = c => c.IsPush ? FaultingGitProcess.Failure(SyncGit.FailureKind.NonFastForward) : null;
            var result = await rig.Service().InitAsync(remote.Url, "dev");
            AssertNext(result, SyncSetup.Refusal.RepoExists, "total-recall sync join " + remote.Url + " --branch dev");
            AssertNamed(result, result.Next!);
        }

        // repo-exists, gh: redirected, a taken name, and refs found by git
        using (var rig = Rig(new FakeGh { Get = (_, _) => FakeGh.Ok(new GhRepository("acct", "renamed", true)) }))
            AssertNext(await rig.Service().InitCreateAsync(null, false, null), SyncSetup.Refusal.RepoExists, other);
        using (var rig = Rig(new FakeGh { Create = _ => FakeGh.Fail<GhRepository>(GhFailure.NameExists) }))
            AssertNext(await rig.Service().InitCreateAsync(null, false, null), SyncSetup.Refusal.RepoExists, other);
        using (var remote = BareRemote.Create())
        {
            using var rig = Rig(new FakeGh { HasRefs = FakeGh.Ok(true), File = Manifest() }.Present(true), remote);
            var result = await rig.Service().InitCreateAsync(null, true, null);
            AssertNext(result, SyncSetup.Refusal.RepoExists, "total-recall sync join acct/total-recall-sync");
            AssertNamed(result, result.Next!);
        }

        // not-empty
        using (var remote = BareRemote.Create(0))
        {
            remote.AddRef("refs/tags/v1", remote.AddEmptyCommit());
            using (var rig = Rig())
                AssertNext(await rig.Service().InitAsync(remote.Url, null), SyncSetup.Refusal.NotEmpty, "use an empty repository with --url");
            using (var rig = Rig(new FakeGh().Present(true), remote))
                AssertNext(
                    await rig.Service().InitCreateAsync(null, true, null), SyncSetup.Refusal.NotEmpty,
                    "use an empty repository with --url, or choose another name with --name");
        }

        // already-set-up
        // a plain re-run, or a name that may stand for another repository: `sync now` is never suggested
        foreach (var (name, useExisting) in new (string?, bool)[] { (null, false), ("notes", false), (null, true) })
        {
            using var rig = Rig(new FakeGh());
            rig.Mode = "git";
            AssertNext(
                await rig.Service().InitCreateAsync(name, useExisting, null), SyncSetup.Refusal.AlreadySetUp,
                "this machine is already set up for git sync: `total-recall sync status` shows the repository; to set up another one, run `total-recall sync leave` first");
        }

        // needs-auth from git, by address, by owner/name and after gh has seen the repository
        using (var remote = BareRemote.Create(0))
        {
            foreach (var join in new[] { Address, "acct/notes", null })
            {
                using var rig = Rig(join is null ? new FakeGh() : null, remote);
                rig.Fault = c => c.IsLsRemote || c.IsLsRemoteRefs ? FaultingGitProcess.Failure(SyncGit.FailureKind.Auth) : null;
                var result = join is null
                    ? await rig.Service().InitCreateAsync(null, false, null)
                    : await rig.Service().JoinAsync(join, null);
                AssertNext(result, SyncSetup.Refusal.NeedsAuth, join is null
                    ? "set up an ssh key, or run `gh auth setup-git`, then run `total-recall sync init --use-existing`"
                    : SyncOutcome.gitAuth);
            }
        }

        // format-too-new
        using (var remote = BareRemote.Create())
        {
            remote.PushCommit("manifest.json", "{\"format\":\"total-recall/v2\"}");
            using var rig = Rig();
            var result = await rig.Service().JoinAsync(remote.Url, null);
            AssertNext(result, SyncSetup.Refusal.FormatTooNew, SyncOutcome.updateTotalRecall);
            Assert.Equal(SyncGitHub.ManifestFact.NewNewer(2), Facts(result).Repository!.Manifest);
        }

        // git
        using (var rig = Rig())
        {
            rig.PathVariable = Directory.CreateDirectory(Path.Combine(rig.Root, "no-path")).FullName;
            AssertNext(await rig.Service().InitAsync(Address, null), SyncSetup.Refusal.NoGit, SyncOutcome.installGit);
        }
        using (var rig = Rig())
        {
            rig.Fault = c => c.IsVersion ? FaultingGitProcess.Failure(SyncGit.FailureKind.NoGit) : null;
            AssertNext(await rig.Service().JoinAsync(Address, null), SyncSetup.Refusal.NoGit, SyncOutcome.installGit);
        }
        using (var rig = Rig())
        {
            rig.Fault = c => c.IsVersion ? FaultingGitProcess.Text("git version 2.20.0\n") : null;
            AssertNext(await rig.Service().JoinAsync(Address, null), SyncSetup.Refusal.GitTooOld, SyncOutcome.updateGit);
        }

        // anything else
        using (var rig = Rig())
            AssertNext(await rig.Service().InitAsync("./x", null), SyncSetup.Refusal.BadRemote, null);
        using (var rig = Rig())
        {
            rig.Fault = c => c.IsLsRemoteRefs ? FaultingGitProcess.Failure(SyncGit.FailureKind.Network) : null;
            AssertNext(await rig.Service().InitAsync(Address, null), SyncSetup.Refusal.Unreachable, null);
        }
        using (var rig = Rig(new FakeGh().Present(false)))
            AssertNext(await rig.Service().InitCreateAsync(null, true, null), SyncSetup.Refusal.PublicRepo, null);
    }

    [GitFact]
    public async Task InitCreate_NeedingAuth_NextIsTheCommandThatGoesOn()
    {
        // at the push, nothing arrived: the repository is there and empty, so it is taken with --use-existing
        using (var remote = BareRemote.Create(0))
        {
            using var rig = Rig(new FakeGh(), remote);
            rig.Fault = c => c.IsPush ? FaultingGitProcess.Failure(SyncGit.FailureKind.Auth) : null;
            var result = await rig.Service().InitCreateAsync("total-recall-sync", false, null);
            AssertNext(
                result, SyncSetup.Refusal.NeedsAuth,
                "set up an ssh key, or run `gh auth setup-git`, then run `total-recall sync init --use-existing --name total-recall-sync`");
        }
    }

    [GitFact]
    public async Task ACancelAfterTheRecord_LeavesASuccessASuccess()
    {
        using var remote = BareRemote.Create(0);
        using var rig = Rig();
        using var cancel = new CancellationTokenSource();
        rig.RecordFault = name =>
        {
            if (name == "after-database")
                cancel.Cancel();
            return Task.CompletedTask;
        };

        var result = await rig.Service().InitAsync(remote.Url, null, ct: cancel.Token);

        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.Refusal);
        Assert.Equal("ok", result.Status);
    }

    [GitFact]
    public async Task Join_NothingToJoin_NextKeepsAddressAndBranch()
    {
        using var remote = BareRemote.Create(0);
        using (var rig = Rig())
        {
            var result = await rig.Service().JoinAsync(remote.Url, "dev");
            AssertNext(result, SyncSetup.Refusal.NothingToJoin, "total-recall sync init --url " + remote.Url + " --branch dev");
        }
        using (var rig = Rig())
        {
            var result = await rig.Service().JoinAsync(remote.Url, null);
            AssertNext(result, SyncSetup.Refusal.NothingToJoin, "total-recall sync init --url " + remote.Url);
            Assert.Equal("main", Facts(result).Branch);
        }
    }

    [GitFact]
    public async Task InitCreate_NoGhOrSignedOut_NextKeepsNameAndBranch()
    {
        var name = Microsoft.FSharp.Core.FSharpOption<string>.Some("notes");
        var branch = Microsoft.FSharp.Core.FSharpOption<string>.Some("dev");
        using (var rig = Rig(null))
        {
            var result = await rig.Service().InitCreateAsync("notes", false, "dev");
            AssertNext(result, SyncSetup.Refusal.NoGh, SyncOutcome.noGhNext(name, branch, false));
            Assert.Contains("total-recall sync init --name notes --branch dev", result.Next);
        }
        using (var rig = Rig(new FakeGh { Login = FakeGh.Fail<string>(GhFailure.NotSignedIn) }))
        {
            var result = await rig.Service().InitCreateAsync("notes", true, "dev");
            AssertNext(result, SyncSetup.Refusal.NeedsAuth, SyncOutcome.ghSignInNext(name, branch, true));
            Assert.Contains("total-recall sync init --use-existing --name notes --branch dev", result.Next);
        }
    }

    [Fact]
    public async Task Leave_CarriesChanged()
    {
        using var rig = Rig();
        rig.Mode = "git";
        var left = await rig.Service().LeaveAsync();
        Assert.True(Assert.IsType<LeaveFacts>(left.Facts).Changed);
        Assert.Equal("ok", left.Status);

        rig.Mode = "local";
        Assert.False(Assert.IsType<LeaveFacts>((await rig.Service().LeaveAsync()).Facts).Changed);
    }

    [Fact]
    public async Task Unblock_CarriesTheCategories()
    {
        const string id = "3f9c2a7e";
        var token = new FakeSecrets(59).Get("github-token");
        using var rig = Rig();
        void Block()
        {
            using var connection = SyncDb.OpenMigrated(rig.DbPath);
            var store = new SqliteStore(connection);
            store.SetMeta("git_sync_machine", ScanRig.MachineId);
            if (store.Get(Tier.Warm, ContentType.Memory, id) is null)
                store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts(Content: "the token is " + token, Id: id));
            Assert.IsType<ScanOutcome.Done>(new GitSyncScanner(connection, () => 1_800_000_000_000L).Scan());
            var row = GitSyncRows.Read(connection, id)!;
            GitSyncRows.Write(connection, row with { AllowedHash = null, BlockedReason = SyncSecret.blockReason, BlockedHash = row.BlockedHash ?? row.AllowedHash });
        }
        Block();
        GitSyncPaths.ForDatabase(rig.DbPath, rig.CaseInsensitive).EnsureCreated();

        var result = await rig.Service().UnblockAsync(id);

        Assert.True(result.ExitCode == 0, result.RefusalText);
        var facts = Assert.IsType<UnblockFacts>(result.Facts);
        Assert.Equal(id, facts.Id);
        Assert.Equal(["API token or secret"], facts.SecretsFound);
        Assert.Empty(facts.Warnings);

        Block();
        var service = rig.Service();
        service.SecretDetector = _ => throw new InvalidOperationException("broken");
        var notChecked = await service.UnblockAsync(id);
        Assert.True(notChecked.ExitCode == 0, notChecked.RefusalText);
        var unknown = Assert.IsType<UnblockFacts>(notChecked.Facts);
        Assert.Null(unknown.SecretsFound);
        Assert.Equal(["the categories could not be checked"], unknown.Warnings);
    }
}

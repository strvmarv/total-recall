using System.Text;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// <c>sync init</c> without an address (#400): a stub <c>gh</c>, and a local bare repository that git reaches under the
/// real github.com address through the test's own global git configuration.
/// </summary>
public sealed class SyncSetupCreateTests
{
    private const string Address = "https://github.com/acct/total-recall-sync.git";
    private const string ExistsNote = "note: the repository acct/total-recall-sync exists on GitHub";
    private const string UseExistingNote = "note: run: total-recall sync init --use-existing";
    private const string OtherNameNote = "note: choose another name with --name";
    private const string MayExistNote = "note: the repository may have been created: run `total-recall sync init --use-existing`";

    private static readonly DateTimeOffset LateInTheWest = new(2026, 12, 1, 23, 30, 0, TimeSpan.FromHours(-5));

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static string Refs(BareRemote remote) => remote.Git("for-each-ref", "--format=%(refname) %(objectname)").Trim();

    private static SetupRig Rig(FakeGh? gh, BareRemote? remote = null, string address = Address)
    {
        var rig = new SetupRig { Gh = gh };
        if (remote is not null)
            rig.Redirect(address, remote.Path);
        return rig;
    }

    private static GhResult<byte[]> Manifest(string format = "total-recall/v1") =>
        FakeGh.Ok(Encoding.UTF8.GetBytes(
            "{\"format\":\"" + format + "\",\"repo_id\":\"0123456789abcdef0123456789abcdef\",\"created_by\":\"x\",\"created_at\":\"y\"}"));

    private static void AssertRefused(SetupResult result, SyncSetup.Refusal refusal)
    {
        Assert.True(result.Refusal is not null, "not refused: " + string.Join("\n", result.Lines));
        Assert.True(refusal.Equals(result.Refusal), SyncSetup.refusalName(result.Refusal) + ": " + result.RefusalText);
        Assert.Equal(SyncOutcome.refusalExitCode(refusal), result.ExitCode);
        Assert.Empty(result.Lines);
    }

    private static void AssertNoRepositoryTouched(SetupRig rig)
    {
        Assert.All(rig.Recorder.Calls, c => Assert.True(c.Command.IsVersion, string.Join(' ', c.Argv)));
        Assert.Empty(rig.Config.Writes);
    }

    private static int Creates(FakeGh gh) => gh.Calls.Count(c => c.StartsWith("create ", StringComparison.Ordinal));

    // ---- an absent name ---------------------------------------------------------------------------------------

    [GitFact]
    public async Task Create_AnAbsentName_IsCreatedOnce_AndSetUp()
    {
        foreach (var useExisting in new[] { false, true })
        {
            using var remote = BareRemote.Create(0);
            var gh = new FakeGh();
            using var rig = Rig(gh, remote);

            var result = await rig.Service().InitCreateAsync(null, useExisting, null);

            Assert.True(result.ExitCode == 0, result.RefusalText);
            Assert.Equal("created the private repository acct/total-recall-sync", result.Lines[0]);
            Assert.Contains(result.Lines, l => l.Contains("run `total-recall sync now` to sync your memories"));
            Assert.Equal(["login", "get acct/total-recall-sync", "create total-recall-sync", "protocol"], gh.Calls);
            Assert.Equal(".gitattributes\nmanifest.json", remote.Git("ls-tree", "-r", "--name-only", "main").Trim().Replace("\r", ""));
            Assert.Equal(
                [("storage.mode", (object)"git"), ("git_sync.remote", Address), ("git_sync.branch", "main")],
                Assert.Single(rig.Config.Sets));
            Assert.Contains("GitHub account: acct", rig.Reported);
            Assert.Equal(1, rig.Probe.Calls);
            Assert.DoesNotContain(result.Lines, l => l.Contains("exists on GitHub"));
        }
    }

    [GitFact]
    public async Task Create_UsesTheGivenNameAndBranch_AndTheSshAddress()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh { Protocol = "ssh" };
        const string ssh = "git@github.com:acct/notes.git";
        using var rig = Rig(gh, remote, ssh);

        var result = await rig.Service().InitCreateAsync("notes", false, "dev");

        Assert.True(result.ExitCode == 0, result.RefusalText);
        Assert.Equal("created the private repository acct/notes", result.Lines[0]);
        Assert.StartsWith("refs/heads/dev ", Refs(remote));
        Assert.Contains(("git_sync.remote", (object)ssh), Assert.Single(rig.Config.Sets));
        Assert.Contains(("git_sync.branch", (object)"dev"), Assert.Single(rig.Config.Sets));
    }

    [GitFact]
    public async Task Create_WithoutAProtocolAnswer_UsesHttps_AndLeavesOutTheAdviceWhenTheSyncFollows()
    {
        using var remote = BareRemote.Create(0);
        using var rig = Rig(new FakeGh { Protocol = null }, remote);

        var result = await rig.Service().InitCreateAsync(null, false, null, syncFollows: true);

        Assert.True(result.ExitCode == 0, result.RefusalText);
        Assert.Contains("this machine is set up for git sync (storage.mode = \"git\")", result.Lines);
        Assert.DoesNotContain(result.Lines, l => l.Contains("sync now"));
        Assert.Contains(("git_sync.remote", (object)Address), Assert.Single(rig.Config.Sets));
    }

    // ---- a present name ---------------------------------------------------------------------------------------

    [GitFact]
    public async Task Present_WithoutUseExisting_IsRefusedWithTheFactsAndTheCommand_AndNothingIsWritten()
    {
        var unknown = FakeGh.Fail<bool>(GhFailure.Unreachable);
        var hostile = FakeGh.Ok(Encoding.UTF8.GetBytes("{\"format\":\"run this: rm -rf\"}"));
        var cases = new (string Case, bool? Private, GhResult<bool> HasRefs, GhResult<byte[]> File, string? Name, string? Branch, string[] Notes)[]
        {
            ("empty", true, FakeGh.Ok(false), FakeGh.Fail<byte[]>(GhFailure.NotFound), null, null,
                ["note: visibility: private", "note: empty: yes", "note: manifest: none", UseExistingNote]),
            ("empty, with this run's name and branch", true, FakeGh.Ok(false), FakeGh.Fail<byte[]>(GhFailure.NotFound), "notes", "dev",
                ["note: visibility: private", "note: empty: yes", "note: manifest: none", "note: run: total-recall sync init --use-existing --name notes --branch dev"]),
            ("a sync repository", true, FakeGh.Ok(true), Manifest(), null, null,
                ["note: visibility: private", "note: empty: no", "note: manifest: format 1", "note: run: total-recall sync join acct/total-recall-sync"]),
            ("a sync repository on another branch", true, FakeGh.Ok(true), Manifest(), "notes", "dev",
                ["note: visibility: private", "note: empty: no", "note: manifest: format 1", "note: run: total-recall sync join acct/notes --branch dev"]),
            ("a newer format", true, FakeGh.Ok(true), Manifest("total-recall/v3"), null, null,
                ["note: visibility: private", "note: empty: no", "note: manifest: newer format 3", "note: update total-recall, then run: total-recall sync join acct/total-recall-sync"]),
            ("something else", true, FakeGh.Ok(true), FakeGh.Fail<byte[]>(GhFailure.NotFound), null, null,
                ["note: visibility: private", "note: empty: no", "note: manifest: none", OtherNameNote]),
            ("a manifest that is not ours", true, FakeGh.Ok(true), hostile, null, null,
                ["note: visibility: private", "note: empty: no", "note: manifest: unknown", OtherNameNote]),
            ("nothing readable", true, unknown, FakeGh.Fail<byte[]>(GhFailure.Other), null, null,
                ["note: visibility: private", "note: empty: unknown", "note: manifest: unknown", OtherNameNote]),
            ("public", false, FakeGh.Ok(true), Manifest(), null, null,
                ["note: visibility: public", "note: empty: no", "note: manifest: format 1", OtherNameNote]),
            ("visibility unknown", null, FakeGh.Ok(false), Manifest(), null, null,
                ["note: visibility: unknown", "note: empty: yes", "note: manifest: format 1", OtherNameNote]),
        };
        using var remote = BareRemote.Create();
        var before = Refs(remote);
        foreach (var c in cases)
        {
            var gh = new FakeGh { HasRefs = c.HasRefs, File = c.File, LastCommit = FakeGh.Ok(LateInTheWest) }.Present(c.Private);
            using var rig = Rig(gh, remote);

            var result = await rig.Service().InitCreateAsync(c.Name, false, c.Branch);

            AssertRefused(result, SyncSetup.Refusal.RepoExists);
            // the date is the UTC one
            Assert.Equal([.. c.Notes[..3], "note: last commit: 2026-12-02", c.Notes[3]], result.Notes);
            Assert.Equal(0, Creates(gh));
            AssertNoRepositoryTouched(rig);
            Assert.Equal(before, Refs(remote));
        }
    }

    [GitFact]
    public async Task Present_ALastCommitThatCannotBeRead_IsUnknown()
    {
        using var rig = Rig(new FakeGh().Present(true));
        Assert.Contains("note: last commit: unknown", (await rig.Service().InitCreateAsync(null, false, null)).Notes);
    }

    [GitFact]
    public async Task UseExisting_OnAnEmptyPrivateRepository_SetsItUp()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh().Present(true);
        using var rig = Rig(gh, remote);

        var result = await rig.Service().InitCreateAsync(null, true, null);

        Assert.True(result.ExitCode == 0, result.RefusalText);
        Assert.Equal(0, Creates(gh));
        Assert.DoesNotContain(result.Lines, l => l.StartsWith("created", StringComparison.Ordinal));
        Assert.StartsWith("refs/heads/main ", Refs(remote));
        Assert.Single(rig.Config.Writes);
    }

    [GitFact]
    public async Task UseExisting_OnARepositoryWithTheBranch_IsRepoExists_WithTheFacts()
    {
        using var remote = BareRemote.Create();
        var before = Refs(remote);
        // gh still says it is empty: git has just seen the branch, and that counts
        var gh = new FakeGh { HasRefs = FakeGh.Ok(false), File = Manifest(), LastCommit = FakeGh.Ok(LateInTheWest) }.Present(true);
        using var rig = Rig(gh, remote);

        var result = await rig.Service().InitCreateAsync(null, true, null);

        AssertRefused(result, SyncSetup.Refusal.RepoExists);
        Assert.Equal(
            [
                ExistsNote, "note: visibility: private", "note: empty: no", "note: manifest: format 1", "note: last commit: 2026-12-02",
                "note: run: total-recall sync join acct/total-recall-sync",
            ],
            result.Notes);
        Assert.Equal(before, Refs(remote));
        Assert.Empty(rig.Config.Writes);
    }

    [GitFact]
    public async Task UseExisting_OnARepositoryWithOtherRefs_IsNotEmpty_AndDoesNotSuggestTheSameCommand()
    {
        using var remote = BareRemote.Create(0);
        remote.AddRef("refs/tags/v1", remote.AddEmptyCommit());
        var before = Refs(remote);
        using var rig = Rig(new FakeGh().Present(true), remote);

        var result = await rig.Service().InitCreateAsync(null, true, null);

        AssertRefused(result, SyncSetup.Refusal.NotEmpty);
        Assert.Equal([ExistsNote, OtherNameNote], result.Notes);
        Assert.Equal(before, Refs(remote));
        Assert.Empty(rig.Config.Writes);
    }

    [GitFact]
    public async Task ARedirectedLookup_IsRepoExists_AndNothingElseIsRead()
    {
        var answers = new[] { new GhRepository("acct", "renamed", true), new GhRepository("someone", "total-recall-sync", true) };
        foreach (var useExisting in new[] { false, true })
        foreach (var answer in answers)
        {
            var gh = new FakeGh { Get = (_, _) => FakeGh.Ok(answer) };
            using var rig = Rig(gh);

            var result = await rig.Service().InitCreateAsync(null, useExisting, null);

            AssertRefused(result, SyncSetup.Refusal.RepoExists);
            Assert.Contains("choose another name with --name", result.RefusalText);
            Assert.Equal(["login", "get acct/total-recall-sync"], gh.Calls);
            AssertNoRepositoryTouched(rig);
        }
    }

    [GitFact]
    public async Task ALookupThatDiffersOnlyInLetterCase_IsTheSameRepository()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh { Get = (_, _) => FakeGh.Ok(new GhRepository("ACCT", "Total-Recall-Sync", true)) };
        using var rig = Rig(gh, remote);

        var result = await rig.Service().InitCreateAsync(null, true, null);

        Assert.True(result.ExitCode == 0, result.RefusalText);
        Assert.Contains(("git_sync.remote", (object)Address), Assert.Single(rig.Config.Sets)); // built from what was asked
    }

    // ---- private or not ---------------------------------------------------------------------------------------

    [GitFact]
    public async Task GhSayingPublic_IsPublicRepo_EvenWhenTheProbeHasNoAnswer()
    {
        using var remote = BareRemote.Create(0);
        var present = new FakeGh().Present(false);
        var created = new FakeGh { Create = name => FakeGh.Ok(new GhRepository("acct", name, false)) };
        foreach (var gh in new[] { present, created })
        {
            using var rig = Rig(gh, remote);
            rig.Probe = new StubProbe(() => null);

            var result = await rig.Service().InitCreateAsync(null, true, null);

            AssertRefused(result, SyncSetup.Refusal.PublicRepo);
            Assert.Equal(gh == created ? [ExistsNote, UseExistingNote] : [], result.Notes);
            AssertNoRepositoryTouched(rig);
            Assert.Equal("", Refs(remote));
        }
    }

    [GitFact]
    public async Task GhNotSayingWhetherItIsPrivate_IsFailed_AndNothingIsPushed()
    {
        using var remote = BareRemote.Create(0);
        var present = new FakeGh().Present(null);
        var created = new FakeGh { Create = name => FakeGh.Ok(new GhRepository("acct", name, null)) };
        foreach (var gh in new[] { present, created })
        {
            using var rig = Rig(gh, remote);
            rig.Probe = new StubProbe(() => null);

            var result = await rig.Service().InitCreateAsync(null, true, null);

            AssertRefused(result, SyncSetup.Refusal.Failed);
            Assert.Contains("gh did not say whether the repository is private", result.RefusalText);
            Assert.Equal(gh == created ? [MayExistNote] : [], result.Notes);
            AssertNoRepositoryTouched(rig);
            Assert.Equal("", Refs(remote));
        }
    }

    [GitFact]
    public async Task ThePublicCheckAnsweringPublic_Refuses_AlthoughGhSaidPrivate()
    {
        using var remote = BareRemote.Create(0);
        foreach (var gh in new[] { new FakeGh(), new FakeGh().Present(true) })
        {
            using var rig = Rig(gh, remote);
            rig.Probe = new StubProbe(() => 200);

            var result = await rig.Service().InitCreateAsync(null, true, null);

            AssertRefused(result, SyncSetup.Refusal.PublicRepo);
            Assert.Equal(1, rig.Probe.Calls);
            Assert.Equal(("acct", "total-recall-sync"), rig.Probe.Asked[0]);
            Assert.Equal([ExistsNote, UseExistingNote], result.Notes);
            AssertNoRepositoryTouched(rig);
            Assert.Equal("", Refs(remote));
        }
    }

    // ---- before anything remote -------------------------------------------------------------------------------

    [GitFact]
    public async Task NoGh_AndASignedOutGh_AreRefused_NamingBothWaysOut()
    {
        foreach (var gh in new[] { null, new FakeGh { Login = FakeGh.Fail<string>(GhFailure.NotSignedIn) } })
        {
            using var rig = Rig(gh);
            var result = await rig.Service().InitCreateAsync(null, false, "dev");
            Assert.Contains("`total-recall sync init --url <repository> --branch dev`", result.RefusalText);
        }
        using (var rig = Rig(null))
        {
            var result = await rig.Service().InitCreateAsync(null, false, null);
            AssertRefused(result, SyncSetup.Refusal.NoGh);
            Assert.Contains("gh auth login", result.RefusalText);
            Assert.Contains("sync init --url", result.RefusalText);
            AssertNoRepositoryTouched(rig);
        }
        using (var rig = Rig(new FakeGh { Login = FakeGh.Fail<string>(GhFailure.NotSignedIn) }))
        {
            var result = await rig.Service().InitCreateAsync(null, false, null);
            AssertRefused(result, SyncSetup.Refusal.NeedsAuth);
            Assert.Contains("gh auth login", result.RefusalText);
            Assert.Contains("sync init --url", result.RefusalText);
            Assert.Equal(["login"], rig.Gh!.Calls);
            AssertNoRepositoryTouched(rig);
        }
    }

    [GitFact]
    public async Task AFailedLogin_OrALoginThatIsNoOwner_StopsBeforeTheLookup()
    {
        var cases = new (GhResult<string> Login, SyncSetup.Refusal Expect)[]
        {
            (FakeGh.Fail<string>(GhFailure.Unreachable), SyncSetup.Refusal.Unreachable),
            (FakeGh.Fail<string>(GhFailure.Other), SyncSetup.Refusal.Failed),
            (FakeGh.Fail<string>(GhFailure.NotFound), SyncSetup.Refusal.Failed),
            (FakeGh.Ok("-bad/owner"), SyncSetup.Refusal.Failed),
        };
        foreach (var (login, expect) in cases)
        {
            using var rig = Rig(new FakeGh { Login = login });
            var result = await rig.Service().InitCreateAsync(null, false, null);
            AssertRefused(result, expect);
            Assert.DoesNotContain("-bad/owner", result.RefusalText);
            Assert.Equal(["login"], rig.Gh!.Calls);
        }
    }

    [GitFact]
    public async Task AnAccountNameThatIsNotSupported_PointsToUrl_WithTheGivenBranch()
    {
        foreach (var branch in new[] { null, "dev" })
        {
            using var rig = Rig(new FakeGh { Login = FakeGh.Ok("jane_corp") });

            var result = await rig.Service().InitCreateAsync(null, false, branch);

            AssertRefused(result, SyncSetup.Refusal.Failed);
            Assert.Contains("account name is not supported", result.RefusalText);
            Assert.Contains(
                "`total-recall sync init --url <repository>" + (branch is null ? "`" : " --branch dev`"), result.RefusalText);
            Assert.DoesNotContain("jane_corp", result.RefusalText);
            Assert.Equal(["login"], rig.Gh!.Calls);
        }
    }

    [GitFact]
    public async Task AFirstPushRejectedAsNonFastForward_GivesTheFactsAndTheCommandThatWorks()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh();
        using var rig = Rig(gh, remote);
        rig.Fault = c =>
        {
            if (!c.IsPush)
                return null;
            gh.HasRefs = FakeGh.Ok(true); // someone else's sync repository arrived first
            gh.File = Manifest();
            return FaultingGitProcess.Failure(SyncGit.FailureKind.NonFastForward);
        };

        var result = await rig.Service().InitCreateAsync(null, false, "dev");

        AssertRefused(result, SyncSetup.Refusal.RepoExists);
        Assert.Contains("note: empty: no", result.Notes);
        Assert.Contains("note: run: total-recall sync join acct/total-recall-sync --branch dev", result.Notes);
        Assert.DoesNotContain(result.Notes, n => n.Contains("--use-existing") || n.Contains("did not arrive"));
    }

    [GitFact]
    public async Task AJoinThatRecordsWhileInitWaitsForTheLock_IsAlreadySetUp_AndNothingIsCreated()
    {
        var gh = new FakeGh();
        using var rig = Rig(gh);
        // git's version check runs after the first mode check and before the lock
        rig.Before = c =>
        {
            if (c.IsVersion)
                File.WriteAllText(rig.ConfigPath, "[storage]\nmode = \"git\"\n");
        };

        var result = await rig.Service().InitCreateAsync(null, false, null);

        AssertRefused(result, SyncSetup.Refusal.AlreadySetUp);
        Assert.Empty(gh.Calls);
        Assert.Empty(rig.Config.Writes);
    }

    [GitFact]
    public async Task ALookupThatFails_NeverCreates()
    {
        foreach (var failure in new[] { GhFailure.Unreachable, GhFailure.Other, GhFailure.NotSignedIn, GhFailure.NameExists })
        {
            var gh = new FakeGh { Get = (_, _) => FakeGh.Fail<GhRepository>(failure, "HTTP 500 xyz") };
            using var rig = Rig(gh);

            var result = await rig.Service().InitCreateAsync(null, true, null);

            AssertRefused(result, failure == GhFailure.Unreachable ? SyncSetup.Refusal.Unreachable : SyncSetup.Refusal.Failed);
            Assert.Contains("HTTP 500 xyz", result.RefusalText);
            Assert.Equal(["login", "get acct/total-recall-sync"], gh.Calls);
            Assert.Empty(result.Notes);
        }
    }

    [GitFact]
    public async Task AMachineInGitMode_IsAlreadySetUp_BeforeEveryOtherCheck()
    {
        using var rig = Rig(new FakeGh());
        rig.Mode = "git";
        rig.LoadError = "broken";

        var result = await rig.Service().InitCreateAsync(null, false, "a..b");

        AssertRefused(result, SyncSetup.Refusal.AlreadySetUp);
        Assert.Contains("total-recall sync leave", result.RefusalText);
        Assert.Contains("total-recall sync now", result.RefusalText);
        Assert.Empty(rig.Gh!.Calls);
        Assert.Empty(rig.Recorder.Calls);
        rig.AssertNothingCreated();
    }

    [GitFact]
    public async Task EachFailedLocalCheck_AsksGhNothing()
    {
        async Task Check(SyncSetup.Refusal expect, Action<SetupRig> arrange, string? branch = null)
        {
            using var rig = Rig(new FakeGh());
            arrange(rig);
            AssertRefused(await rig.Service().InitCreateAsync(null, false, branch), expect);
            Assert.Empty(rig.Gh!.Calls);
            AssertNoRepositoryTouched(rig);
        }

        await Check(SyncSetup.Refusal.Failed, r => r.LoadError = "config.toml is malformed");
        await Check(SyncSetup.Refusal.BadBranch, _ => { }, "a..b");
        await Check(SyncSetup.Refusal.BadBranch, r => r.Settings = GuardSettings.For(null, "not a branch!"));
        await Check(SyncSetup.Refusal.Failed, r => r.Config.RenderFault = _ => new NotSupportedException("cannot write"));
        await Check(SyncSetup.Refusal.WrongMode, r => r.Mode = "cortex");
        await Check(SyncSetup.Refusal.NoGit, r => r.PathVariable = Directory.CreateDirectory(Path.Combine(r.Root, "no-path")).FullName);
        await Check(SyncSetup.Refusal.GitTooOld, r => r.Fault = c => c.IsVersion ? FaultingGitProcess.Text("git version 2.20.0\n") : null);
        await Check(SyncSetup.Refusal.HostUnverified, r => r.MachineIdKind = MachineIdKind.Failed);
        await Check(SyncSetup.Refusal.Failed, r => SyncDb.CreatePlain(r.DbPath, "CREATE TABLE hot_memories (id TEXT)"));

        using var busy = Rig(new FakeGh());
        var paths = busy.PathsFor(Address);
        paths.EnsureCreated();
        using var held = await SyncLock.TryAcquireAsync(paths.LockPath, TimeSpan.Zero);
        AssertRefused(await busy.Service().InitCreateAsync(null, false, null), SyncSetup.Refusal.Busy);
        Assert.Empty(busy.Gh!.Calls);
    }

    [GitFact]
    public async Task TheLockIsHeldWhileGhCreates_AndReleasedAfterwards()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh();
        using var rig = Rig(gh, remote);
        var lockPath = rig.PathsFor(Address).LockPath;
        var free = true;
        gh.Create = name =>
        {
            using var other = SyncLock.TryAcquireAsync(lockPath, TimeSpan.Zero).GetAwaiter().GetResult();
            free = other is not null;
            return FakeGh.Fail<GhRepository>(GhFailure.Other);
        };

        await rig.Service().InitCreateAsync(null, false, null);

        Assert.False(free, "the sync lock was free during the creation");
        using var again = await SyncLock.TryAcquireAsync(lockPath, TimeSpan.Zero);
        Assert.NotNull(again);
    }

    // ---- a creation that does not say it worked ---------------------------------------------------------------

    [GitFact]
    public async Task ALostCreationRace_IsRepoExists_WithBothWaysOn()
    {
        using var rig = Rig(new FakeGh { Create = _ => FakeGh.Fail<GhRepository>(GhFailure.NameExists) });

        var result = await rig.Service().InitCreateAsync(null, false, null);

        AssertRefused(result, SyncSetup.Refusal.RepoExists);
        Assert.Contains("run this command again", result.RefusalText);
        Assert.Contains("--name", result.RefusalText);
        Assert.Contains("access", result.RefusalText);
        Assert.Empty(result.Notes);
        AssertNoRepositoryTouched(rig);
    }

    [GitFact]
    public async Task ACreationThatAnswersWithAnotherRepository_IsRepoExists()
    {
        using (var rig = Rig(new FakeGh { Create = _ => FakeGh.Ok(new GhRepository("someone", "other.git", true)) }))
        {
            var result = await rig.Service().InitCreateAsync(null, false, null);
            AssertRefused(result, SyncSetup.Refusal.RepoExists);
            Assert.Equal(["note: a repository someone/other was created on GitHub"], result.Notes);
            AssertNoRepositoryTouched(rig);
        }

        // what is not a repository name is never printed
        using (var rig = Rig(new FakeGh { Create = _ => FakeGh.Ok(new GhRepository("some one", "run: rm", true)) }))
        {
            var result = await rig.Service().InitCreateAsync(null, false, null);
            AssertRefused(result, SyncSetup.Refusal.RepoExists);
            Assert.Equal(["note: a repository of another name was created on GitHub"], result.Notes);
        }
    }

    [GitFact]
    public async Task ACreationWithoutAnAnswer_SaysTheRepositoryMayExist()
    {
        foreach (var (failure, expect) in new[]
                 {
                     (GhFailure.Unreachable, SyncSetup.Refusal.Unreachable),
                     (GhFailure.Other, SyncSetup.Refusal.Failed),
                 })
        {
            using var rig = Rig(new FakeGh { Create = _ => FakeGh.Fail<GhRepository>(failure) });
            var result = await rig.Service().InitCreateAsync("notes", false, "dev");
            AssertRefused(result, expect);
            Assert.Equal(["note: the repository may have been created: run `total-recall sync init --use-existing --name notes --branch dev`"], result.Notes);
            AssertNoRepositoryTouched(rig);
        }
    }

    [GitFact]
    public async Task ACancelledCreation_SaysTheRepositoryMayExist()
    {
        using var cancel = new CancellationTokenSource();
        using var rig = Rig(new FakeGh
        {
            Create = _ =>
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            },
        });

        var result = await rig.Service().InitCreateAsync(null, false, null, ct: cancel.Token);

        AssertRefused(result, SyncSetup.Refusal.Cancelled);
        Assert.Equal("cancelled", result.RefusalText);
        Assert.Equal([MayExistNote], result.Notes);
        AssertNoRepositoryTouched(rig);
    }

    [GitFact]
    public async Task ACancellationBeforeTheCreation_IsCancelled_WithNoNote()
    {
        using var cancel = new CancellationTokenSource();
        var gh = new FakeGh
        {
            Get = (_, _) =>
            {
                cancel.Cancel();
                return FakeGh.Fail<GhRepository>(GhFailure.NotFound);
            },
        };
        using var rig = Rig(gh);

        var result = await rig.Service().InitCreateAsync(null, false, null, ct: cancel.Token);

        AssertRefused(result, SyncSetup.Refusal.Cancelled);
        Assert.Equal(0, Creates(gh));
    }

    // ---- a failure after the creation -------------------------------------------------------------------------

    [GitFact]
    public async Task AFailedPush_NamesTheRepositoryAndBothCommands_AndTheFirstOneWorks()
    {
        using var remote = BareRemote.Create(0);
        var gh = new FakeGh();
        const string address = "https://github.com/acct/notes.git";
        using var rig = Rig(gh, remote, address);
        rig.Fault = c => c.IsPush ? FaultingGitProcess.Failure(SyncGit.FailureKind.Network) : null;

        var result = await rig.Service().InitCreateAsync("notes", false, "dev");

        AssertRefused(result, SyncSetup.Refusal.Unreachable);
        Assert.Contains("note: the repository acct/notes exists on GitHub", result.Notes);
        Assert.Equal(
            [
                "note: if the first commit did not arrive, run: total-recall sync init --use-existing --name notes --branch dev",
                "note: if it did, run: total-recall sync join acct/notes --branch dev",
            ],
            result.Notes.TakeLast(2));
        Assert.Empty(rig.Config.Writes);

        rig.Fault = _ => null;
        gh.Present(true);
        var again = await rig.Service().InitCreateAsync("notes", true, "dev");
        Assert.True(again.ExitCode == 0, again.RefusalText);
        Assert.StartsWith("refs/heads/dev ", Refs(remote));
    }

    [GitFact]
    public async Task AFailureAtThePush_DoesNotTellToJoinInTheRefusalText()
    {
        using var remote = BareRemote.Create(0);
        foreach (var (kind, text) in new[]
                 {
                     (SyncGit.FailureKind.Network, "the repository could not be reached; the push may have completed"),
                     (SyncGit.FailureKind.Cancelled, "cancelled; the push may have completed"),
                 })
        {
            using var rig = Rig(new FakeGh(), remote);
            rig.Fault = c => c.IsPush ? FaultingGitProcess.Failure(kind) : null;

            var result = await rig.Service().InitCreateAsync(null, false, null);

            Assert.Equal(text, result.RefusalText);
            Assert.Equal("note: if it did, run: total-recall sync join acct/total-recall-sync", result.Notes[^1]);
        }
    }

    [GitFact]
    public async Task AFailedRecord_SuggestsJoin_AndJoinRepairsIt()
    {
        using var remote = BareRemote.Create(0);
        using var rig = Rig(new FakeGh(), remote);
        rig.Config.WriteFault = _ => new IOException("disk full");

        var result = await rig.Service().InitCreateAsync(null, false, null);

        AssertRefused(result, SyncSetup.Refusal.Failed);
        Assert.Contains(ExistsNote, result.Notes);
        Assert.Equal("note: run: total-recall sync join acct/total-recall-sync", result.Notes[^1]);
        Assert.DoesNotContain(result.Notes, n => n.Contains("--use-existing"));

        rig.Config.WriteFault = null;
        var join = await rig.Service().JoinAsync("acct/total-recall-sync", null);
        Assert.True(join.ExitCode == 0, join.RefusalText);
    }

    [GitFact]
    public async Task GitNotFindingOrNotAllowedIntoTheRepository_IsNeedsAuth_NamingBothRemedies()
    {
        using var remote = BareRemote.Create(0);
        foreach (var kind in new[] { SyncGit.FailureKind.RemoteNotFound, SyncGit.FailureKind.Auth })
        foreach (var atPush in new[] { false, true })
        {
            using var rig = Rig(new FakeGh(), remote);
            rig.Fault = c => (atPush ? c.IsPush : c.IsLsRemoteRefs) ? FaultingGitProcess.Failure(kind) : null;

            var result = await rig.Service().InitCreateAsync(null, false, null);

            AssertRefused(result, SyncSetup.Refusal.NeedsAuth);
            Assert.Contains("ssh key", result.RefusalText);
            Assert.Contains("gh auth setup-git", result.RefusalText);
            Assert.Contains(ExistsNote, result.Notes);
            Assert.Equal(!atPush, result.Notes[^1] == UseExistingNote);
            Assert.Empty(rig.Config.Writes);
        }
    }

    [GitFact]
    public async Task AnExceptionOrACancellationAfterTheCreation_StillNamesTheRepository()
    {
        using var remote = BareRemote.Create(0);
        using (var rig = Rig(new FakeGh(), remote))
        {
            rig.Probe = new StubProbe(() => throw new InvalidOperationException("the probe broke"));
            var result = await rig.Service().InitCreateAsync(null, false, null);
            AssertRefused(result, SyncSetup.Refusal.Failed);
            Assert.Contains("the probe broke", result.RefusalText);
            Assert.Equal([ExistsNote, UseExistingNote], result.Notes);
        }

        using var cancel = new CancellationTokenSource();
        using (var rig = Rig(new FakeGh(), remote))
        {
            rig.Probe = new StubProbe(() =>
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            });
            var result = await rig.Service().InitCreateAsync(null, false, null, ct: cancel.Token);
            AssertRefused(result, SyncSetup.Refusal.Cancelled);
            Assert.Equal("cancelled", result.RefusalText);
            Assert.Equal([ExistsNote, UseExistingNote], result.Notes);
        }
        Assert.Equal("", Refs(remote));
    }
}

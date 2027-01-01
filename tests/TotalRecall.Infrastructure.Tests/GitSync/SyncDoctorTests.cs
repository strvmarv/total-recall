using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// <c>sync doctor</c> (#401) over a stub <c>gh</c>, a stub public check and local bare repositories: what each state is
/// reported as, and that looking changes nothing.
/// </summary>
public sealed class SyncDoctorTests
{
    private const string Address = "https://github.com/acct/total-recall-sync.git";
    private const string OtherAddress = "https://github.com/other/notes.git";

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static GhResult<byte[]> Manifest(string format = "total-recall/v1") =>
        FakeGh.Ok(Encoding.UTF8.GetBytes(
            "{\"format\":\"" + format + "\",\"repo_id\":\"0123456789abcdef0123456789abcdef\",\"created_by\":\"x\",\"created_at\":\"y\"}"));

    /// <summary>A gh that sees a private repository with refs and a manifest.</summary>
    private static FakeGh Synced() => new FakeGh { HasRefs = FakeGh.Ok(true), File = Manifest() }.Present(true);

    /// <summary>Runs doctor and checks what holds for every run: exit 0, and no scratch folder left.</summary>
    private static async Task<SetupResult> Run(SetupRig rig, string? name = null)
    {
        var doctor = new SyncDoctor(rig.Env());
        var result = await doctor.RunAsync(name);
        Assert.True(result.ExitCode == 0, result.RefusalText);
        Assert.Null(result.Refusal);
        Assert.NotNull(doctor.ScratchDirectory);
        Assert.False(Directory.Exists(doctor.ScratchDirectory), "the scratch folder is still there");
        Assert.Equal(result.Lines, SyncDoctorRules.render(Facts(result)));
        Assert.Equal(result.Finding, SyncDoctorRules.status(Facts(result)));
        return result;
    }

    private static SyncDoctorRules.Facts Facts(SetupResult result) => Assert.IsType<DoctorSyncFacts>(result.Facts).Doctor;

    private static SyncDoctorRules.Repository Repository(SetupResult result) => Facts(result).Repository;

    private static T Value<T>(SyncDoctorRules.Check<T> check) =>
        Assert.IsAssignableFrom<SyncDoctorRules.Check<T>.Value>(check).Item;

    private static string Reason<T>(SyncDoctorRules.Check<T> check) =>
        Assert.IsAssignableFrom<SyncDoctorRules.Check<T>.NotKnown>(check).reason;

    private static void AssertNoRepositoryCall(SetupRig rig) =>
        Assert.All(rig.Recorder.Calls, c => Assert.True(c.Command.IsVersion, string.Join(' ', c.Argv)));

    // ---- nothing changes --------------------------------------------------------------------------------------

    [GitTheory]
    [InlineData("no-gh")]
    [InlineData("no-git")]
    [InlineData("not-joined")]
    [InlineData("joined")]
    [InlineData("public")]
    [InlineData("writer-open")]
    public async Task EachState_IsByteIdenticalAfterwards(string state)
    {
        using var now = new NowRig();
        var rig = now.Rig;
        var expected = "ok";
        File.WriteAllText(rig.ConfigPath, "# mine\n");
        switch (state)
        {
            case "no-gh":
                SyncDb.CreateMigrated(rig.DbPath);
                expected = "no-gh";
                break;
            case "no-git":
                SyncDb.CreateMigrated(rig.DbPath);
                rig.PathVariable = Path.Combine(rig.Root, "no-git-here");
                expected = "no-git";
                break;
            case "not-joined":
                SyncDb.CreateMigrated(rig.DbPath);
                rig.Settings = GuardSettings.For(now.Remote.Url);
                expected = "not-joined";
                break;
            case "joined":
            case "writer-open":
                await now.InitAsync();
                break;
            case "public":
                now.SeedJoinedIdentity(OtherAddress);
                rig.Mode = "git";
                rig.Settings = GuardSettings.For(OtherAddress);
                rig.Redirect(OtherAddress, now.Remote.Path);
                rig.Probe = new StubProbe(() => 200);
                expected = "public-repo";
                break;
        }
        MsSqliteConnection.ClearAllPools();
        // a running server: its commits are in the -wal; the -shm is SQLite's shared memory, which a reader also marks
        using var writer = state == "writer-open" ? SyncDb.OpenMigrated(rig.DbPath) : null;
        if (writer is not null)
        {
            SyncDb.Exec(writer, "INSERT INTO _meta (key, value) VALUES ('doctor_test', 'x')");
            Assert.True(new FileInfo(rig.DbPath + "-wal").Length > 0);
        }
        var ignored = writer is null ? null : "-shm";
        var before = SyncDb.Snapshot(rig.Root, ignored);
        var home = SyncDb.Snapshot(rig.GitEnv.Root);
        var bare = SyncDb.Snapshot(now.Remote.Path);

        var result = await Run(rig);

        Assert.Equal(expected, result.Status);
        SyncDb.AssertUnchanged(before, rig.Root, ignored);
        SyncDb.AssertUnchanged(home, rig.GitEnv.Root);
        SyncDb.AssertUnchanged(bare, now.Remote.Path);
    }

    [GitFact]
    public async Task WithNoDataDirectory_CreatesNothing()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(remote.Url) };
        Directory.Delete(Path.GetDirectoryName(rig.DbPath)!);

        var result = await Run(rig);

        Assert.Equal("not-joined", result.Status);
        Assert.True(Facts(result).Lock.IsLockFree);
        Assert.False(Directory.Exists(Path.GetDirectoryName(rig.DbPath)));
        Assert.Empty(rig.Config.Writes);
    }

    // ---- each status ------------------------------------------------------------------------------------------

    [GitTheory]
    [InlineData("no-git", "no-git", "install git 2.28 or newer, then run this command again")]
    [InlineData("git-too-old", "git-too-old", "update git to 2.28 or newer, then run this command again")]
    [InlineData("wrong-mode", "wrong-mode", "*")]
    [InlineData("load-error", "wrong-mode", "fix config.toml so that it can be read, then run this command again")]
    [InlineData("host-unverified", "host-unverified", "*")]
    [InlineData("no-gh", "no-gh", "install gh and run `gh auth login`, then run `total-recall sync init` again, or run `total-recall sync init --url <repository>`")]
    [InlineData("gh-signed-out", "needs-auth", "run `gh auth login`, then run `total-recall sync init` again, or run `total-recall sync init --url <repository>`")]
    [InlineData("git-auth", "needs-auth", "set up an ssh key, or run `gh auth setup-git`, then run this command again")]
    [InlineData("git-sees-less-than-gh", "needs-auth", "set up an ssh key, or run `gh auth setup-git`, then run this command again")]
    [InlineData("network", "unreachable", "check the repository's address and the network, then run this command again")]
    [InlineData("timeout", "unreachable", "check the repository's address and the network, then run this command again")]
    [InlineData("public-by-gh", "public-repo", "*")]
    [InlineData("newer-by-gh", "format-too-new", "*")]
    [InlineData("local-with-manifest", "not-joined", "total-recall sync join " + Address)]
    [InlineData("local-absent", "not-joined", "total-recall sync init")]
    [InlineData("local-empty", "not-joined", "total-recall sync init --use-existing")]
    [InlineData("git-not-recorded", "not-joined", "total-recall sync join " + Address)]
    [InlineData("ok", "ok", null)]
    public async Task EachStatus_ComesFromARealState(string state, string status, string? next)
    {
        using var now = new NowRig();
        var rig = now.Rig;
        rig.Redirect(Address, now.Remote.Path);
        SyncDb.CreateMigrated(rig.DbPath);
        rig.Gh = Synced();
        switch (state)
        {
            case "no-git":
                rig.PathVariable = Path.Combine(rig.Root, "no-git-here");
                break;
            case "git-too-old":
                rig.Fault = c => c.IsVersion ? FaultingGitProcess.Text("git version 2.20.0\n") : null;
                break;
            case "wrong-mode":
                rig.Mode = "postgres";
                break;
            case "load-error":
                rig.LoadError = "the configuration could not be read: line 3";
                break;
            case "host-unverified":
                rig.MachineIdKind = MachineIdKind.Failed;
                break;
            case "no-gh":
                rig.Gh = null;
                break;
            case "gh-signed-out":
                rig.Gh.Login = FakeGh.Fail<string>(GhFailure.NotSignedIn);
                break;
            case "git-auth":
                rig.Fault = c => c.IsLsRemoteRefs ? FaultingGitProcess.Failure(SyncGit.FailureKind.Auth) : null;
                break;
            case "git-sees-less-than-gh":
                rig.Fault = c => c.IsLsRemoteRefs ? FaultingGitProcess.Failure(SyncGit.FailureKind.RemoteNotFound) : null;
                break;
            case "network":
                rig.Fault = c => c.IsLsRemoteRefs ? FaultingGitProcess.Failure(SyncGit.FailureKind.Network) : null;
                break;
            case "timeout":
                rig.Fault = c => c.IsLsRemoteRefs ? FaultingGitProcess.Failure(SyncGit.FailureKind.TimedOut) : null;
                break;
            case "public-by-gh":
                rig.Gh.Present(false);
                break;
            case "newer-by-gh":
                rig.Gh.File = Manifest("total-recall/v2");
                break;
            case "local-absent":
                rig.Gh = new FakeGh();
                break;
            case "local-empty":
                rig.Gh = new FakeGh().Present(true);
                break;
            case "git-not-recorded":
                rig.Mode = "git";
                rig.Settings = GuardSettings.For(Address);
                break;
            case "ok":
                rig.Mode = "git";
                rig.Settings = GuardSettings.For(Address);
                now.SeedJoinedIdentity(Address);
                break;
        }

        var result = await Run(rig);

        Assert.True(status == result.Status, string.Join("\n", result.Lines));
        if (next == "*")
            Assert.False(string.IsNullOrEmpty(result.Next));
        else
            Assert.Equal(next, result.Next);
        Assert.Contains("status: " + status, result.Lines);
    }

    [GitFact]
    public async Task ASettledMachine_ReportsEveryCheck()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Rig.Gh = new FakeGh { Protocol = "ssh" };

        var facts = Facts(await Run(now.Rig));

        Assert.Equal(SyncDoctorRules.GhCheck.NewGhSignedIn("acct", FSharpOption<string>.Some("ssh")), facts.Gh);
        Assert.True(facts.Join.IsJoined);
        Assert.True(facts.Host.IsMatches);
        Assert.True(facts.Auth.IsAuthOk);
        Assert.True(facts.Lock.IsLockFree);
        Assert.True(facts.Clone.IsKnown);
        Assert.Null(facts.Branch); // `main` need not be named
        var repository = facts.Repository;
        Assert.True(repository.Source.IsConfigured);
        Assert.Equal(now.Remote.Url, repository.Address.Value);
        Assert.False(repository.IsOwnGitHub);
        Assert.True(Value(repository.Exists));
        Assert.False(Value(repository.Empty));
        Assert.Equal(SyncGitHub.ManifestFact.NewReadable(1), repository.Manifest); // from the clone
        Assert.Equal(["login", "protocol"], now.Rig.Gh.Calls); // not a github.com repository
        Assert.Equal(0, now.Rig.Probe.Calls);
    }

    [GitFact]
    public async Task ABranchThatIsNotMain_IsNamed()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(remote.Url, "dev") };

        var result = await Run(rig);

        Assert.Equal("dev", Facts(result).Branch.Value);
        Assert.Equal($"total-recall sync join {remote.Url} --branch dev", result.Next);
    }

    [GitFact]
    public async Task AnUnusableConfiguredBranch_IsToBeFixedInTheConfig()
    {
        const string text = "the configured git_sync.branch is not a usable branch name: fix it in config.toml";
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(remote.Url, "not a branch") };

        var result = await Run(rig);

        Assert.Equal("not-joined", result.Status);
        Assert.Equal(text, Reason(Repository(result).Exists));
        Assert.Equal(text, result.Next);
    }

    [GitTheory]
    [InlineData("local")]
    [InlineData("git")]
    public async Task AnUnusableConfiguredRemote_IsToBeFixedInTheConfig(string mode)
    {
        // `sync join team/memories` would mean github.com/team/memories, another repository
        using var rig = new SetupRig { Mode = mode, Settings = GuardSettings.For("team/memories") };

        var result = await Run(rig);

        Assert.Equal("not-joined", result.Status);
        Assert.Equal("the configured git_sync.remote cannot be used: fix `[git_sync] remote` in config.toml", result.Next);
    }

    [GitTheory]
    [InlineData("local", "ok", "not-joined")]
    [InlineData("git", "ok", "not-joined")]
    [InlineData("local", "no-gh", "no-gh")]
    [InlineData("local", "signed-out", "needs-auth")]
    public async Task ARejectedConfiguredRemote_IsToBeFixedInTheConfig(string mode, string gh, string status)
    {
        // the settings drop it, so the default repository is checked: no command may act on that one instead
        var fake = new FakeGh().Present(true);
        if (gh == "signed-out")
            fake.Login = FakeGh.Fail<string>(GhFailure.NotSignedIn);
        using var remote = BareRemote.Create(0);
        using var rig = new SetupRig
        {
            Mode = mode,
            Settings = GuardSettings.For("git@host:my memories.git"),
            Gh = gh == "no-gh" ? null : fake,
        };

        rig.Redirect(Address, remote.Path); // the default repository, under the fake account

        var result = await Run(rig);

        Assert.Equal(status, result.Status);
        Assert.Equal(SyncOutcome.remoteUnusable, result.Next);
    }

    // ---- which repository -------------------------------------------------------------------------------------

    [GitFact]
    public async Task ANameOverridesTheConfiguredRemote()
    {
        using var remote = BareRemote.Create(0);
        using var rig = new SetupRig { Settings = GuardSettings.For(OtherAddress), Gh = new FakeGh() };

        var result = await Run(rig, "notes2");

        var repository = Repository(result);
        Assert.True(repository.Source.IsByName);
        Assert.Equal("https://github.com/acct/notes2.git", repository.Address.Value);
        Assert.Equal(["login", "protocol", "get acct/notes2"], rig.Gh!.Calls);
        Assert.False(Value(repository.Exists));
        Assert.True(Facts(result).Auth.IsAuthNotRun);
        Assert.Equal("total-recall sync init --name notes2", result.Next);
        AssertNoRepositoryCall(rig); // known to be absent
        Assert.Equal(0, rig.Probe.Calls);
    }

    [GitFact]
    public async Task AnotherOwnersRepository_ThatGhCannotSee_IsAskedOfGit()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(OtherAddress), Gh = new FakeGh() };
        rig.Redirect(OtherAddress, remote.Path);

        var result = await Run(rig);

        Assert.Contains("get other/notes", rig.Gh!.Calls);
        Assert.True(Value(Repository(result).Exists));
        Assert.False(Value(Repository(result).Empty));
        Assert.True(Facts(result).Auth.IsAuthOk);
        Assert.Equal("total-recall sync join " + OtherAddress, result.Next);
    }

    [GitFact]
    public async Task ARepositoryThatGitHubAnswersUnderAnotherName_IsNotOfferedByName()
    {
        using var remote = BareRemote.Create(0);
        using var rig = new SetupRig
        {
            Gh = new FakeGh { Get = (_, _) => FakeGh.Ok(new GhRepository("acct", "renamed", true)) },
        };
        rig.Redirect(Address, remote.Path);

        var result = await Run(rig);

        Assert.False(Repository(result).IsOwnGitHub);
        Assert.Equal("total-recall sync init --url " + Address, result.Next);
    }

    [GitTheory]
    [InlineData("local", "not-joined")]
    [InlineData("git", "unreachable")]
    public async Task AMissingLocalRemote_IsAbsent(string mode, string status)
    {
        using var rig = new SetupRig { Mode = mode };
        rig.Settings = GuardSettings.For(new Uri(Path.Combine(rig.Root, "gone.git")).AbsoluteUri);

        var result = await Run(rig);

        Assert.Equal(status, result.Status);
        Assert.False(Value(Repository(result).Exists));
        Assert.True(Facts(result).Auth.IsAuthNotKnown);
    }

    [GitFact]
    public async Task ACredentialInTheRemote_StartsNoGit_AndIsNotShown()
    {
        const string secret = "s3cretpassword";
        using var rig = new SetupRig
        {
            Settings = GuardSettings.For($"https://me:{secret}@github.com/o/r.git"),
            Gh = new FakeGh(),
        };

        var result = await Run(rig);

        AssertNoRepositoryCall(rig);
        Assert.Equal(["login", "protocol"], rig.Gh.Calls);
        Assert.Equal(0, rig.Probe.Calls);
        Assert.Equal("not-joined", result.Status);
        Assert.Equal(SyncOutcome.remoteUnusable, result.Next);
        Assert.Contains("must not hold a password", Reason(Repository(result).Exists));
        Assert.Contains("must not hold a password", Assert.IsAssignableFrom<SyncDoctorRules.AuthCheck.AuthNotKnown>(Facts(result).Auth).Item);
        var shown = string.Join("\n", [.. result.Lines, result.Next!, .. rig.Reported, Repository(result).Address.Value]);
        Assert.DoesNotContain(secret, shown);
        Assert.Contains("***@github.com/o/r.git", shown);
    }

    // ---- visibility -------------------------------------------------------------------------------------------

    [GitFact]
    public async Task APublicCheckOf404_WithoutGh_LeavesVisibilityUnknown()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(OtherAddress) };
        rig.Redirect(OtherAddress, remote.Path);

        var result = await Run(rig);

        Assert.Equal(1, rig.Probe.Calls);
        Assert.True(Repository(result).Visibility.IsNotKnown);
    }

    [GitFact]
    public async Task AnotherHostsRepository_SaysWhyVisibilityIsUnknown()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(remote.Url) };

        Assert.Equal("only checked for a github.com repository", Reason(Repository(await Run(rig)).Visibility));
    }

    [GitFact]
    public async Task GhSaysPrivate_VisibilityIsPrivate()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Gh = Synced() };
        rig.Redirect(Address, remote.Path);

        Assert.True(Value(Repository(await Run(rig)).Visibility).IsVisiblePrivate);
    }

    [GitFact]
    public async Task ThePublicCheck_IgnoresAndKeepsTheCache()
    {
        using var now = new NowRig();
        now.SeedJoinedIdentity(OtherAddress);
        var rig = now.Rig;
        rig.Mode = "git";
        rig.Settings = GuardSettings.For(OtherAddress);
        rig.Redirect(OtherAddress, now.Remote.Path);
        rig.Probe = new StubProbe(() => 200);
        var cached = SyncPublic.formatCache(new SyncPublic.GitHubSlug("other", "notes"), rig.Now.ToUnixTimeSeconds());
        using (var conn = SyncDb.OpenMigrated(rig.DbPath))
            SyncDb.Exec(conn, "INSERT INTO _meta (key, value) VALUES ($k, $v)", ("$k", SyncIdentity.MetaKeys.PublicCheck), ("$v", cached));

        var result = await Run(rig);

        Assert.Equal("public-repo", result.Status);
        Assert.Equal(cached, now.Meta(SyncIdentity.MetaKeys.PublicCheck));
    }

    // ---- lock, clone, failures, cancel ------------------------------------------------------------------------

    [GitFact]
    public async Task WhileAnotherHolderHasTheLock_SaysHeld()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(remote.Url) };
        using var holder = await SyncLock.TryAcquireAsync(rig.PathsFor(remote.Url).LockPath, TimeSpan.Zero);

        var result = await Run(rig);

        Assert.True(Facts(result).Lock.IsLockHeld);
        Assert.Contains("lock: held", result.Lines);
    }

    [GitFact]
    public async Task AMissingHelperFile_StillReadsTheClone()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var paths = now.Rig.PathsFor(now.Remote.Url);
        File.Delete(paths.EmptyFile);
        Directory.Delete(paths.NoHooksDirectory);

        var result = await Run(now.Rig);

        Assert.Equal(SyncGitHub.ManifestFact.NewReadable(1), Repository(result).Manifest);
        Assert.False(File.Exists(paths.EmptyFile));
        Assert.False(Directory.Exists(paths.NoHooksDirectory));
        var status = await now.Rig.Service().StatusAsync();
        Assert.Contains(status.Lines, l => l.Contains("manifest not read", StringComparison.Ordinal));
    }

    [GitFact]
    public async Task ACheckThatThrows_IsUnknown_AndTheOthersGoOn()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig
        {
            Settings = GuardSettings.For(OtherAddress),
            Gh = new FakeGh { Get = (_, _) => throw new InvalidOperationException("odd\nanswer") },
            Probe = new StubProbe(() => throw new InvalidOperationException("no luck")),
        };
        rig.Redirect(OtherAddress, remote.Path);

        var result = await Run(rig);

        Assert.True(Facts(result).Gh.IsGhSignedIn);
        Assert.Equal("no luck", Reason(Repository(result).Visibility));
        Assert.True(Value(Repository(result).Exists)); // git answered
        Assert.True(Facts(result).Auth.IsAuthOk);

        rig.Gh.Login = FakeGh.Fail<string>(GhFailure.Unreachable, "gh did not answer in time");
        Assert.Contains("gh: unknown (gh did not answer in time)", (await Run(rig)).Lines);
    }

    [GitFact]
    public async Task ACancel_RemovesTheScratchFolder()
    {
        using var remote = BareRemote.Create();
        using var rig = new SetupRig { Settings = GuardSettings.For(remote.Url) };
        using var cancel = new CancellationTokenSource();
        var scratchSeen = false;
        var doctor = new SyncDoctor(rig.Env());
        rig.Before = c =>
        {
            if (!c.IsLsRemoteRefs)
                return;
            scratchSeen = Directory.Exists(doctor.ScratchDirectory);
            cancel.Cancel();
        };

        var result = await doctor.RunAsync(null, cancel.Token);

        Assert.True(scratchSeen);
        Assert.Equal(SyncSetup.Refusal.Cancelled, result.Refusal);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("cancelled", result.Status);
        Assert.False(Directory.Exists(doctor.ScratchDirectory));
    }
}

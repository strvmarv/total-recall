using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Milestone 1b-iii part 6 (#166), D1 and D2: <see cref="SyncNowService"/> composes one cycle, refuses before it creates
/// anything when a check fails, and always releases the sync lock it took.
/// </summary>
public sealed class SyncNowServiceTests
{
    private const string Secret = "tokenSECRET";
    private const string Marker = "MARKER-7f3a9c";
    private const string CancelText = "the sync was stopped; nothing was recorded and the next sync starts over";
    private const string GitHubRemote = "git@github.com:o/r.git";

    /// <summary>
    /// AC 14 and D3: no credential, no memory text (the memories here carry <see cref="Marker"/>, which the secret scan does
    /// not flag) and no inserted memory id in the report or, when a rig is given, in what it was told.
    /// </summary>
    private static void AssertClean(SetupResult result, NowRig? now = null)
    {
        string[] banned = [Secret, Marker, .. now?.Inserted ?? []];
        string[] texts = [result.RefusalText ?? "", .. result.Lines, .. result.Notes, .. now?.Rig.Reported ?? []];
        foreach (var text in texts)
            foreach (var word in banned)
                Assert.False(text.Contains(word, StringComparison.Ordinal), $"'{word}' leaked into: {text}");
    }

    private static void AssertRefused(SetupResult result, int code, string name, string? text = null, NowRig? now = null)
    {
        Assert.Equal(code, result.ExitCode);
        Assert.NotNull(result.Refusal);
        Assert.Equal(name, SyncSetup.refusalName(result.Refusal));
        if (text is not null)
            Assert.Equal(text, result.RefusalText);
        AssertClean(result, now);
    }

    private static async Task AssertLockFree(NowRig now)
    {
        using var handle = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero);
        Assert.NotNull(handle);
    }

    private static long EntryRows(NowRig now, string id)
    {
        using var conn = SyncDb.OpenMigrated(now.DbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM git_sync_entry WHERE entry_id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return (long)cmd.ExecuteScalar()!;
    }

    // ---- a database with one sidecar ----

    [GitFact]
    public async Task ADatabaseWithOnlyAWalSidecar_SkipsTheEarlyCheck_AndIsRefusedByTheProbe()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Insert("a7a1-0001", "Remember the sidecar test " + Marker + ".");
        var first = await now.Now();
        Assert.Equal(0, first.ExitCode);
        Assert.Contains(first.Lines, l => l.StartsWith("pushed ", StringComparison.Ordinal) && l.EndsWith(": 1 new", StringComparison.Ordinal));
        AssertClean(first, now);
        Assert.Equal(1, EntryRows(now, "a7a1-0001")); // eligible: the scan stamped it and the push carried it
        var lastOk = now.Meta(SyncIdentity.MetaKeys.LastOk); // read before the sidecar is planted: it opens read-write

        if (File.Exists(now.DbPath + "-shm"))
            File.Delete(now.DbPath + "-shm");
        Assert.False(File.Exists(now.DbPath + "-shm"));
        File.WriteAllBytes(now.DbPath + "-wal", []);
        Assert.Equal(ReadOnlyDatabase.PendingWalText, ReadOnlyDatabase.Open(now.DbPath).Unknown);
        var dbBefore = SyncDb.Snapshot(Path.GetDirectoryName(now.DbPath)!)
            .Where(kv => kv.Key.StartsWith(Path.GetFileName(now.DbPath), StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var callsBefore = now.Rig.Recorder.Calls.Count;
        var reportedBefore = now.Rig.Reported.Count;

        var result = await now.Now();

        // the early read-only check is skipped (Unknown is never read as NeverJoined); the probe under the lock refuses
        AssertRefused(result, 1, "failed", "checking the database: " + ReadOnlyDatabase.PendingWalText, now);
        Assert.Empty(result.Lines); // a preflight stop renders no block; the CLI prints `refused: failed: <text>`
        // no cycle ran: only `git --version`, no start line
        Assert.All(now.Rig.Recorder.Calls.Skip(callsBefore), c => Assert.True(c.Command.IsVersion, string.Join(' ', c.Argv)));
        Assert.DoesNotContain(now.Rig.Reported.Skip(reportedBefore), l => l.StartsWith("syncing with", StringComparison.Ordinal));
        // never opened read-write or migrated: the database, its log and the absent -shm are untouched
        var dbAfter = SyncDb.Snapshot(Path.GetDirectoryName(now.DbPath)!)
            .Where(kv => kv.Key.StartsWith(Path.GetFileName(now.DbPath), StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(dbBefore, dbAfter);
        Assert.False(File.Exists(now.DbPath + "-shm"));
        await AssertLockFree(now);

        // nothing was recorded either (read after the lock check: this read-write open replays the log)
        Assert.Equal(lastOk, now.Meta(SyncIdentity.MetaKeys.LastOk));
    }

    // ---- not joined ----

    [GitFact]
    public async Task ANeverJoinedMachineWithADatabase_IsNotJoined_ExitFive_AndCreatesNothing()
    {
        using var now = new NowRig();
        SyncDb.CreateMigrated(now.DbPath);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(now.Remote.Url);
        var before = SyncDb.Snapshot(now.Rig.Root);

        var result = await now.Now();

        AssertRefused(result, 5, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined));
        SyncDb.AssertUnchanged(before, now.Rig.Root);
        Assert.False(Directory.Exists(now.Rig.SyncDirectory));
    }

    [GitTheory]
    [InlineData("team/memories", "main", "bad-remote")]
    [InlineData("git@example.invalid:o/r.git", "not a branch", "bad-branch")]
    public async Task AnUnusableSetting_IsRefused_AndNoCommandIsSuggested(string remote, string branch, string status)
    {
        using var now = new NowRig();
        SyncDb.CreateMigrated(now.DbPath);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(remote, branch);

        var result = await now.Now();

        Assert.Equal(status, result.Status);
        Assert.Null(result.Next);
    }

    [GitFact]
    public async Task ARejectedRemote_IsNotJoined_AndSaysToFixIt()
    {
        using var now = new NowRig();
        SyncDb.CreateMigrated(now.DbPath);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For("git@host:my memories.git");

        var result = await now.Now();

        Assert.Equal("not-joined", result.Status);
        Assert.Equal(SyncOutcome.remoteUnusable, result.Next);
    }

    // ---- the early refusals ----

    public static TheoryData<string> EarlyCases() => new()
    {
        "load-error", "local-mode", "no-remote", "bad-remote", "no-database", "copied", "remote-changed", "host-unverified", "no-git",
    };

    [GitTheory]
    [MemberData(nameof(EarlyCases))]
    public async Task EachEarlyRefusal_CreatesNothing(string name)
    {
        using var now = new NowRig();
        var rig = now.Rig;
        rig.Mode = "git";
        rig.Settings = GuardSettings.For(now.Remote.Url);
        var withDatabase = false;
        int code;
        string refusal;
        string? text = null;

        switch (name)
        {
            case "load-error":
                rig.LoadError = "config.toml could not be read";
                (code, refusal, text) = (1, "failed", "config.toml could not be read");
                break;
            case "local-mode":
                rig.Mode = "local";
                (code, refusal) = (1, "wrong-mode");
                break;
            case "no-remote":
                rig.Settings = GuardSettings.For(null);
                (code, refusal, text) = (5, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NotConfigured));
                break;
            case "bad-remote":
                rig.Settings = new TotalRecall.Core.Config.GitSyncConfig(
                    FSharpOption<string>.Some("-x"),
                    FSharpOption<string>.Some("main"),
                    rig.Settings.IntervalSeconds,
                    rig.Settings.SessionStart,
                    rig.Settings.SessionStartSoftSeconds,
                    rig.Settings.SessionStartMaxSeconds,
                    rig.Settings.SessionStartStallSeconds,
                    rig.Settings.SessionEnd,
                    rig.Settings.SessionEndSeconds,
                    rig.Settings.DeleteGuardPercent,
                    rig.Settings.Warnings,
                    false);
                (code, refusal) = (1, "bad-remote");
                break;
            case "no-database":
                (code, refusal, text) = (5, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined));
                break;
            case "copied":
                now.SeedJoinedIdentity(now.Remote.Url, host: "0123456789abcdef0123456789abcdef");
                withDatabase = true;
                (code, refusal, text) = (5, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.DataDirectoryMoved));
                break;
            case "remote-changed":
                now.SeedJoinedIdentity("https://example.com/other/repo.git");
                withDatabase = true;
                (code, refusal, text) = (5, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.RemoteChanged));
                break;
            case "host-unverified":
                // the host identity is computed once, so it is made to fail before anything reads it
                rig.MachineIdKind = MachineIdKind.Failed;
                now.SeedJoinedIdentity(now.Remote.Url);
                withDatabase = true;
                (code, refusal, text) = (1, "host-unverified", "this machine's identity could not be determined, so it could never sync");
                break;
            case "no-git":
                now.SeedJoinedIdentity(now.Remote.Url);
                withDatabase = true;
                rig.PathVariable = Path.Combine(rig.Root, "no-git-here");
                (code, refusal, text) = (9, "no-git", "git was not found on the PATH: install git 2.28 or newer");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }

        var before = SyncDb.Snapshot(rig.Root);

        var result = await now.Now();

        AssertRefused(result, code, refusal, text);
        Assert.Empty(result.Lines);
        if (withDatabase)
        {
            SyncDb.AssertUnchanged(before, rig.Root);
            Assert.False(Directory.Exists(rig.SyncDirectory), "the sync directory was created");
        }
        else
        {
            rig.AssertNothingCreated();
        }
    }

    [GitFact]
    public async Task AfterLeave_IsWrongMode_AndCreatesOrLocksNothing()
    {
        using var now = new NowRig();
        await now.InitAsync();
        Assert.Equal(0, (await now.Now()).ExitCode);
        Assert.Equal(0, (await now.Rig.Service().LeaveAsync()).ExitCode);
        now.Rig.Mode = "local";
        var before = SyncDb.Snapshot(now.Rig.Root);

        var result = await now.Now();

        AssertRefused(result, 1, "wrong-mode");
        Assert.Contains("storage.mode is \"local\"", result.RefusalText, StringComparison.Ordinal);
        SyncDb.AssertUnchanged(before, now.Rig.Root);
        await AssertLockFree(now);
    }

    // ---- the lock ----

    [GitFact]
    public async Task ALockHeldByAnotherProcess_IsBusy_ExitOne_AndLeavesNoRow()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Insert("b05e-0001", "Remember the busy test " + Marker + ".");

        SetupResult result;
        using (var held = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero))
        {
            Assert.NotNull(held);
            result = await now.Now();
        }

        AssertRefused(result, 1, "busy", "another total-recall process is syncing this database: try again in a moment", now);
        Assert.Equal(0, EntryRows(now, "b05e-0001")); // an eligible id: a scan would have stamped it
        Assert.Null(now.Meta(SyncIdentity.MetaKeys.LastError));
    }

    [GitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledToken_IsCancelled_AndRecordsNothing(bool duringPublicCheck)
    {
        using var now = new NowRig();
        using var cts = new CancellationTokenSource();
        if (duringPublicCheck)
        {
            // a GitHub address, so the public check asks the probe, which cancels while the lock is held
            now.SeedJoinedIdentity(GitHubRemote);
            now.Rig.Mode = "git";
            now.Rig.Settings = GuardSettings.For(GitHubRemote);
            now.Rig.Probe = new StubProbe(() =>
            {
                cts.Cancel();
                return 404;
            });
        }
        else
        {
            await now.InitAsync();
            cts.Cancel();
        }
        var lastOk = now.Meta(SyncIdentity.MetaKeys.LastOk);
        var lastError = now.Meta(SyncIdentity.MetaKeys.LastError);

        var result = await now.Now(cts.Token);

        AssertRefused(result, 1, "cancelled", CancelText);
        Assert.Equal(lastOk, now.Meta(SyncIdentity.MetaKeys.LastOk));
        Assert.Equal(lastError, now.Meta(SyncIdentity.MetaKeys.LastError));
        if (duringPublicCheck)
            Assert.Equal(1, now.Rig.Probe.Calls);
        await AssertLockFree(now);
    }

    // ---- network failures of the cycle ----

    [GitFact]
    public async Task AFetchTheRemoteRefusesForCredentials_IsNeedsAuth_ExitSeven()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Rig.Fault = c => c.IsFetch
            ? FaultingGitProcess.Failure(SyncGit.FailureKind.Auth, "fatal: Authentication failed")
            : null;

        var result = await now.Now();

        AssertRefused(result, 7, "needs-auth", now: now);
        Assert.StartsWith("fetch ", result.RefusalText, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task AMissingRemote_IsUnreachable_ExitOne()
    {
        using var now = new NowRig();
        await now.InitAsync();
        Assert.Equal(0, (await now.Now()).ExitCode); // there is a clone, so the outage is met at the fetch
        now.MoveRemoteAway();

        var result = await now.Now();

        AssertRefused(result, 1, "unreachable", now: now);
        Assert.StartsWith("fetch ", result.RefusalText, StringComparison.Ordinal);
    }

    // ---- the public check ----

    [GitFact]
    public async Task APublicGitHubRepository_IsRefusedBeforeAnyCycle()
    {
        using var now = new NowRig();
        now.SeedJoinedIdentity(GitHubRemote);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(GitHubRemote);
        GitSyncPaths.For(now.DbPath, GitHubRemote, false).EnsureCreated();
        now.Rig.Probe = new StubProbe(() => 200);

        var result = await now.Now();

        AssertRefused(
            result, 8, "public-repo",
            "this repository is public: memories must not be synced to a public repository. Make it private, or use another one");
        Assert.NotEmpty(now.Rig.Recorder.Calls);
        Assert.All(now.Rig.Recorder.Calls, c => Assert.True(c.Command.IsVersion, string.Join(' ', c.Argv)));
        Assert.DoesNotContain(now.Rig.Reported, l => l.StartsWith("syncing with", StringComparison.Ordinal));
        await AssertLockFree(now);
    }

    // ---- the embedder ----

    [GitFact]
    public async Task AnEmbedderFactoryThatThrows_IsFailed_AndNothingRuns()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Insert("e3be-0001", "Remember the embedder test " + Marker + ".");
        var lastOk = now.Meta(SyncIdentity.MetaKeys.LastOk);
        var env = now.Env() with { Embedder = () => throw new InvalidOperationException("no endpoint") };

        var result = await new SyncNowService(env).RunAsync();

        AssertRefused(result, 1, "failed", "the embedder could not be created: no endpoint", now);
        Assert.Equal(0, EntryRows(now, "e3be-0001")); // an eligible id: a scan would have stamped it
        Assert.Equal(lastOk, now.Meta(SyncIdentity.MetaKeys.LastOk));
        Assert.Null(now.Meta(SyncIdentity.MetaKeys.LastError));
        await AssertLockFree(now);
    }

    // ---- an unexpected error ----

    [GitFact]
    public async Task AnUnexpectedMultiLineError_IsFailed_WithItsTextOnOneLine()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var env = now.Env();
        env = env with { Setup = env.Setup with { Report = _ => throw new IOException("first line\nsecond line\r\nthird") } };

        var result = await new SyncNowService(env).RunAsync();

        AssertRefused(
            result, 1, "failed", "checking whether the repository is public: first line second line third", now);
        await AssertLockFree(now);
    }
}

using System.Data;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), D1, D2 and D5: the endings of a <see cref="GitSyncRunner"/> run over a real bare
/// remote.
/// </summary>
public sealed class GitSyncRunnerEndingTests
{
    [GitFact]
    public async Task AOneShotRun_EndsDone_RunsTheHookOnItsConnection_AndClosesIt()
    {
        using var now = new NowRig();
        await now.InitAsync();

        MsSqliteConnection? captured = null;
        var open = false;
        SyncStatusSource? source = null;
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        var result = await runner.RunAsync(GitSyncRunKind.Manual, default, (c, s) =>
        {
            captured = c;
            open = c.State == ConnectionState.Open;
            source = s;
        });

        Assert.True(result.Ending.IsDone);
        Assert.IsType<CycleOutcome.Done>(result.Cycle);
        Assert.Null(result.Stop);
        Assert.Null(result.RetryNotBefore);
        Assert.True(FSharpOption<string>.get_IsNone(SyncRunner.lineOf(result.Ending)));
        Assert.True(open);
        Assert.NotNull(source);
        Assert.Equal(now.Remote.Url, source!.Remote);
        Assert.NotNull(captured);
        Assert.Equal(ConnectionState.Closed, captured!.State);
        using var handle = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero);
        Assert.NotNull(handle);
    }

    private static void AssertEnding(GitSyncRunResult r, string state, string? line)
    {
        // exactly one of Stop and Cycle (no row here is a paused timer run, which has neither)
        Assert.True((r.Stop is null) != (r.Cycle is null), "exactly one of Stop and Cycle");
        Assert.Equal(state, SyncRunner.stateName(r.Ending));
        var actual = SyncRunner.lineOf(r.Ending);
        if (line is null)
            Assert.True(FSharpOption<string>.get_IsNone(actual));
        else
            Assert.Equal(line, actual.Value);
    }

    private static Task<GitSyncRunResult> Run(GitSyncRunner runner, CancellationToken ct = default) =>
        runner.RunAsync(GitSyncRunKind.Manual, ct);

    // a row that reached the cycle: the raw outcome and no stop
    private static void AssertCycleRow(GitSyncRunResult r)
    {
        Assert.Null(r.Stop);
        Assert.Null(r.StopText);
        Assert.NotNull(r.Cycle);
    }

    // a preflight row: a stop and no cycle outcome
    private static void AssertStopRow(GitSyncRunResult r)
    {
        Assert.NotNull(r.Stop);
        Assert.NotNull(r.StopText);
        Assert.Null(r.Cycle);
    }

    [GitTheory]
    [InlineData("Auth")]
    [InlineData("Network")]
    [InlineData("TimedOut")]
    [InlineData("NoGit")]
    [InlineData("Cancelled")]
    [InlineData("RemoteNotFound")]
    [InlineData("RemoteBranchMissing")]
    [InlineData("NotARepository")]
    [InlineData("OutputTooLarge")]
    [InlineData("GitTooOld")]
    [InlineData("Other")]
    [InlineData("NonFastForward")]
    [InlineData("Unexpected")]
    [InlineData("NotReady")]
    [InlineData("Store")]
    [InlineData("Apply")]
    [InlineData("CloneUnusable")]
    [InlineData("Busy")]
    [InlineData("Clone")]
    [InlineData("Write")]
    [InlineData("Stage")]
    [InlineData("StagedSet")]
    [InlineData("Commit")]
    [InlineData("Finalize")]
    [InlineData("Meta")]
    [InlineData("Ref")]
    public async Task EveryFailedKind_GivesItsEnding_AndASanitisedLine(string kind)
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        runner.RunCycle = _ => Task.FromResult<CycleOutcome>(
            new CycleOutcome.Failed("fetch", kind, "bad\u001b[31m\nnext\u2028line\u202E!", SyncPush.Published.No));

        var result = await Run(runner);

        AssertCycleRow(result);
        var state = kind switch
        {
            "Auth" => "needs-auth",
            "Network" or "TimedOut" => "skipped",
            "NoGit" => "no-git",
            "Cancelled" => "cancelled",
            _ => "failed",
        };
        Assert.Equal(state, SyncRunner.stateName(result.Ending));
        if (kind == "Cancelled")
        {
            Assert.True(FSharpOption<string>.get_IsNone(SyncRunner.lineOf(result.Ending)));
            return;
        }
        var prefix = kind is "Network" or "TimedOut" ? "offline: " : "";
        var expected = prefix + $"fetch {kind}: " + GitSyncStatusReader.Sanitise("bad\u001b[31m\nnext\u2028line\u202E!");
        var line = SyncRunner.lineOf(result.Ending).Value;
        Assert.Equal(expected, line);
        Assert.DoesNotContain('\u001b', line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\u2028', line);
        Assert.DoesNotContain('\u202E', line);
        Assert.DoesNotContain(line, c => char.IsControl(c));
        if (state == "failed")
        {
            var failed = Assert.IsType<SyncRunner.RunEnding.Failed>(result.Ending);
            Assert.Equal("fetch", failed.step);
            Assert.Equal(kind, failed.kind);
        }
    }

    [GitTheory]
    [InlineData("done")]
    [InlineData("not-joined")]
    [InlineData("format-too-new")]
    [InlineData("refused")]
    [InlineData("busy")]
    [InlineData("cancelled")]
    public async Task TheOtherCycleOutcomes_GiveTheirEndings(string row)
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        var (outcome, state, line) = row switch
        {
            "done" => (RunnerOutcomes.ZeroDone(), "done", (string?)null),
            "not-joined" => ((CycleOutcome)new CycleOutcome.NotJoined(), "not-joined",
                SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined)),
            "format-too-new" => (new CycleOutcome.Refused(SyncCycle.newerFormatReason(4), "fetch"), "format-too-new",
                SyncCycle.newerFormatReason(4)),
            "refused" => (new CycleOutcome.Refused("no manifest", "fetch"), "refused", "no manifest"),
            "busy" => (new CycleOutcome.Busy(), "busy", GitSyncRunner.BusyText),
            "cancelled" => (new CycleOutcome.Cancelled(), "cancelled", null),
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };
        runner.RunCycle = _ => Task.FromResult(outcome);

        var result = await Run(runner);

        AssertEnding(result, state, line);
        AssertCycleRow(result);
        Assert.Same(outcome, result.Cycle);
    }

    [GitFact]
    public async Task APathWithNoGit_IsNoGit()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Rig.PathVariable = "";
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        var result = await Run(runner);

        AssertEnding(result, "no-git", "git was not found on the PATH: install git 2.28 or newer");
        AssertStopRow(result);
    }

    // this row waits the real three-second preflight lock wait (GitSyncRunner.PreflightLockWait); accepted
    [GitFact]
    public async Task AHeldLock_IsBusy()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var held = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero);
        Assert.NotNull(held);
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        runner.RunCycle = _ => throw new InvalidOperationException("the cycle must not run");

        var result = await Run(runner);

        AssertEnding(result, "busy", GitSyncRunner.BusyText);
        AssertStopRow(result);
    }

    [GitFact]
    public async Task ANeverJoinedDatabase_IsNotJoined()
    {
        using var now = new NowRig();
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(now.Remote.Url);
        SyncDb.CreateMigrated(now.DbPath);
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        var result = await Run(runner);

        AssertEnding(result, "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined));
        AssertStopRow(result);
    }

    [GitFact]
    public async Task ALegacyDatabase_IsFailedAtPreflight()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using (var conn = SyncDb.OpenMigrated(now.DbPath))
            SyncDb.Exec(conn, "DELETE FROM _meta WHERE key = $k", ("$k", MigrationRunner.MigrationCompleteMarkerKey));
        File.WriteAllText(now.DbPath + LegacyDatabaseProbe.BackupSuffix, "backup");
        Assert.Equal(LegacyDatabaseProbe.RefusalText, LegacyDatabaseProbe.Check(now.DbPath));
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        var result = await Run(runner);

        AssertEnding(result, "failed", "preflight Preflight: " + LegacyDatabaseProbe.RefusalText);
        AssertStopRow(result);
        var failed = Assert.IsType<SyncRunner.RunEnding.Failed>(result.Ending);
        Assert.Equal("preflight", failed.step);
        Assert.Equal("Preflight", failed.kind);
    }

    [GitFact]
    public async Task ACancelledToken_IsCancelled_AndRecordsNothing()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var before = (now.Meta(SyncIdentity.MetaKeys.LastOk), now.Meta(SyncIdentity.MetaKeys.LastError));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        var result = await Run(runner, cts.Token);

        Assert.True(result.Ending.IsCancelled);
        Assert.Equal(SyncSetup.Refusal.Cancelled, result.Stop);
        Assert.Equal(GitSyncRunner.CancelText, result.StopText);
        AssertStopRow(result);
        Assert.Equal(before, (now.Meta(SyncIdentity.MetaKeys.LastOk), now.Meta(SyncIdentity.MetaKeys.LastError)));
    }

    [GitFact]
    public async Task ATokenCancelledInTheCycle_IsCancelled_AndRecordsNothing()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var before = (now.Meta(SyncIdentity.MetaKeys.LastOk), now.Meta(SyncIdentity.MetaKeys.LastError));
        using var cts = new CancellationTokenSource();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        runner.RunCycle = token =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("the linked token was not cancelled");
        };

        var result = await Run(runner, cts.Token);

        AssertEnding(result, "cancelled", null);
        Assert.Equal(SyncSetup.Refusal.Cancelled, result.Stop);
        Assert.Equal(GitSyncRunner.CancelText, result.StopText);
        AssertStopRow(result);
        Assert.Equal(before, (now.Meta(SyncIdentity.MetaKeys.LastOk), now.Meta(SyncIdentity.MetaKeys.LastError)));
    }

    // ---- stored endings and the public check, long-lived runners (D3) ----

    private const string GitHubRemote = "git@github.com:o/r.git";

    private const string PublicText =
        "this repository is public: memories must not be synced to a public repository. Make it private, or use another one";

    /// <summary>A joined machine on a github.com remote (no network), as <c>SyncNowServiceTests</c>' public-repository case.</summary>
    private static void GitHubJoined(NowRig now, Func<int?> status)
    {
        now.SeedJoinedIdentity(GitHubRemote);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(GitHubRemote);
        GitSyncPaths.For(now.DbPath, GitHubRemote, false).EnsureCreated();
        now.Rig.Probe = new StubProbe(status);
    }

    [GitFact]
    public async Task NoGit_IsStored_AndASecondRunCallsNoGit()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Rig.PathVariable = "";
        using var runner = now.Runner();
        const string line = "git was not found on the PATH: install git 2.28 or newer";

        AssertEnding(await Run(runner), "no-git", line);
        var calls = now.Rig.Recorder.Calls.Count;
        // a runner that did not store the ending would now stop at "looking for the database" (not-joined)
        File.Delete(now.DbPath);

        AssertEnding(await Run(runner), "no-git", line);
        Assert.Equal(calls, now.Rig.Recorder.Calls.Count);
        Assert.False(File.Exists(now.DbPath));
    }

    [GitFact]
    public async Task ACycleFailedOfKindNoGit_IsStored()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner();
        var cycles = 0;
        runner.RunCycle = _ =>
        {
            cycles++;
            return Task.FromResult<CycleOutcome>(
                new CycleOutcome.Failed("fetch", "NoGit", "git could not be started", SyncPush.Published.No));
        };

        AssertEnding(await Run(runner), "no-git", "fetch NoGit: git could not be started");
        AssertEnding(await Run(runner), "no-git", "fetch NoGit: git could not be started");
        Assert.Equal(1, cycles);
    }

    [GitFact]
    public async Task APublicRepository_IsStored_AndTheProbeIsAskedOnce()
    {
        using var now = new NowRig();
        GitHubJoined(now, () => 200);
        using var runner = now.Runner();

        AssertEnding(await Run(runner), "public-repo", PublicText);
        Assert.False(runner.ConnectionOpen);
        var calls = now.Rig.Recorder.Calls.Count;

        AssertEnding(await Run(runner), "public-repo", PublicText);
        Assert.Equal(1, now.Rig.Probe.Calls);
        Assert.Equal(calls, now.Rig.Recorder.Calls.Count);
        Assert.False(runner.ConnectionOpen);
    }

    [GitFact]
    public async Task AOneShotRun_CancelledDuringAPublicVerdict_IsCancelled_AsSyncNowAlwaysWas()
    {
        // sync now looked at the token before it looked at a public verdict; only the long-lived runner keeps the verdict first
        using var now = new NowRig();
        using var cts = new CancellationTokenSource();
        GitHubJoined(now, () =>
        {
            cts.Cancel();
            return 200;
        });
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        var result = await Run(runner, cts.Token);

        Assert.True(result.Ending.IsCancelled, SyncRunner.stateName(result.Ending));
        Assert.Equal(SyncSetup.Refusal.Cancelled, result.Stop);
        Assert.Equal(GitSyncRunner.CancelText, result.StopText);
        Assert.False(runner.ConnectionOpen);
    }

    [GitFact]
    public async Task APublicVerdict_FollowedByACancel_IsStillStored()
    {
        using var now = new NowRig();
        using var cts = new CancellationTokenSource();
        GitHubJoined(now, () =>
        {
            cts.Cancel();
            return 200;
        });
        using var runner = now.Runner();

        AssertEnding(await Run(runner, cts.Token), "public-repo", PublicText);

        AssertEnding(await Run(runner), "public-repo", PublicText);
        Assert.Equal(1, now.Rig.Probe.Calls);
        Assert.False(runner.ConnectionOpen);
    }

    [GitFact]
    public async Task AnUnknownVerdict_IsKept_AcrossASetupThatStoppedAfterIt()
    {
        using var now = new NowRig();
        GitHubJoined(now, () => null);
        var creations = 0;
        var env = now.Env() with
        {
            Embedder = () => ++creations == 1 ? throw new InvalidOperationException("no endpoint") : new FakeEmbedder(),
        };
        using var runner = now.Runner(env: env);
        runner.RunCycle = _ => Task.FromResult(RunnerOutcomes.ZeroDone());

        var first = await Run(runner);
        Assert.Equal("preflight", Assert.IsType<SyncRunner.RunEnding.Failed>(first.Ending).step);
        AssertEnding(await Run(runner), "done", null);

        Assert.Equal(1, now.Rig.Probe.Calls);
        Assert.Equal(1, now.Rig.Reported.Count(l => l == SyncPublic.unknownNotice("no answer from GitHub")));
    }

    [GitFact]
    public async Task APrivateVerdict_IsKept_AcrossASetupThatStoppedAfterIt()
    {
        using var now = new NowRig();
        GitHubJoined(now, () => 404);
        var creations = 0;
        var env = now.Env() with
        {
            Embedder = () => ++creations == 1 ? throw new InvalidOperationException("no endpoint") : new FakeEmbedder(),
        };
        using var runner = now.Runner(env: env);
        runner.RunCycle = _ => Task.FromResult(RunnerOutcomes.ZeroDone());

        var first = await Run(runner);
        Assert.Equal("preflight", Assert.IsType<SyncRunner.RunEnding.Failed>(first.Ending).step);
        AssertEnding(await Run(runner), "done", null);

        Assert.Equal(1, now.Rig.Probe.Calls);
        Assert.DoesNotContain(now.Rig.Reported, l => l.Contains("public", StringComparison.OrdinalIgnoreCase));
    }

    [GitFact]
    public async Task ConnectionOpen_IsTrueOnlyDuringAOneShotRun()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        Assert.False(runner.ConnectionOpen);
        var during = false;
        runner.RunCycle = _ =>
        {
            during = runner.ConnectionOpen;
            return Task.FromResult(RunnerOutcomes.ZeroDone());
        };

        await Run(runner);

        Assert.True(during);
        Assert.False(runner.ConnectionOpen);
    }
}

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
        Assert.Equal(state, SyncRunner.stateName(r.Ending));
        var actual = SyncRunner.lineOf(r.Ending);
        if (line is null)
            Assert.True(FSharpOption<string>.get_IsNone(actual));
        else
            Assert.Equal(line, actual.Value);
    }

    private static Task<GitSyncRunResult> Run(GitSyncRunner runner, CancellationToken ct = default) =>
        runner.RunAsync(GitSyncRunKind.Manual, ct);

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

    [GitFact]
    public async Task TheOtherCycleOutcomes_GiveTheirEndings()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        runner.RunCycle = _ => Task.FromResult(RunnerOutcomes.ZeroDone());
        AssertEnding(await Run(runner), "done", null);

        runner.RunCycle = _ => Task.FromResult<CycleOutcome>(new CycleOutcome.NotJoined());
        AssertEnding(await Run(runner), "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined));

        runner.RunCycle = _ => Task.FromResult<CycleOutcome>(new CycleOutcome.Refused(SyncCycle.newerFormatReason(4), "fetch"));
        AssertEnding(await Run(runner), "format-too-new", SyncCycle.newerFormatReason(4));

        runner.RunCycle = _ => Task.FromResult<CycleOutcome>(new CycleOutcome.Refused("no manifest", "fetch"));
        AssertEnding(await Run(runner), "refused", "no manifest");

        runner.RunCycle = _ => Task.FromResult<CycleOutcome>(new CycleOutcome.Busy());
        AssertEnding(await Run(runner), "busy", GitSyncRunner.BusyText);

        runner.RunCycle = _ => Task.FromResult<CycleOutcome>(new CycleOutcome.Cancelled());
        AssertEnding(await Run(runner), "cancelled", null);
    }

    [GitFact]
    public async Task APathWithNoGit_IsNoGit()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Rig.PathVariable = "";
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        AssertEnding(await Run(runner), "no-git", "git was not found on the PATH: install git 2.28 or newer");
    }

    [GitFact]
    public async Task AHeldLock_IsBusy()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var held = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero);
        Assert.NotNull(held);
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        runner.RunCycle = _ => throw new InvalidOperationException("the cycle must not run");

        AssertEnding(await Run(runner), "busy", GitSyncRunner.BusyText);
    }

    [GitFact]
    public async Task ANeverJoinedDatabase_IsNotJoined()
    {
        using var now = new NowRig();
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(now.Remote.Url);
        SyncDb.CreateMigrated(now.DbPath);
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);

        AssertEnding(await Run(runner), "not-joined", SyncIdentity.reasonText(SyncIdentity.NotJoinedReason.NeverJoined));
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
        Assert.Equal(before, (now.Meta(SyncIdentity.MetaKeys.LastOk), now.Meta(SyncIdentity.MetaKeys.LastError)));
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

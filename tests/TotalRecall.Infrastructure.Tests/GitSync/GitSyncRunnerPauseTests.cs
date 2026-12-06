using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), D3 and D6: a <see cref="GitSyncRunKind.Timer"/> run inside the ten-minute pause
/// after a network failure (read from the stored last error) is skipped before any read-write open, lock or git, and every
/// long-lived timer run that reached the cycle or stopped in the setup sets <see cref="GitSyncRunResult.RetryNotBefore"/> from
/// the stored line; a one-shot or manual run reads nothing more and leaves it null.
/// </summary>
public sealed class GitSyncRunnerPauseTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    // InitAsync runs git itself (its version check included), so the runner's calls are counted from after it.
    private static int Versions(NowRig now, int before) =>
        now.Rig.Recorder.Calls.Skip(before).Count(c => c.Command.IsVersion);

    [GitFact]
    public async Task ATimerRunInsideAPause_BeforeTheSetup_IsSkipped_AndOpensNothing()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var t = now.Rig.Now;
        now.StoreLastError(t - 2 * Minute, "fetch", "Network", "could not resolve host");
        var calls = now.Rig.Recorder.Calls.Count;
        var walBefore = File.Exists(now.DbPath + "-wal");
        var shmBefore = File.Exists(now.DbPath + "-shm");
        using var runner = now.Runner();

        var result = await runner.RunAsync(GitSyncRunKind.Timer, default);

        // no read-write open: a side file that was absent before is still absent
        if (!walBefore)
            Assert.False(File.Exists(now.DbPath + "-wal"));
        if (!shmBefore)
            Assert.False(File.Exists(now.DbPath + "-shm"));
        var skipped = Assert.IsType<SyncRunner.RunEnding.Skipped>(result.Ending);
        Assert.Equal(SyncRunner.pausedLine(t + 8 * Minute), skipped.line);
        Assert.Equal("offline: waiting until 2026-11-16T10:38:00Z after a network failure", skipped.line);
        Assert.Null(result.Stop);
        Assert.Null(result.StopText);
        Assert.Null(result.Cycle);
        Assert.Equal(t + 8 * Minute, result.RetryNotBefore);
        Assert.Equal(calls, now.Rig.Recorder.Calls.Count);
        Assert.False(runner.ConnectionOpen);
        using var held = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero);
        Assert.NotNull(held);
    }

    [GitFact]
    public async Task AManualRun_NeverPauses()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var t = now.Rig.Now;
        now.StoreLastError(t - 2 * Minute, "fetch", "Network", "could not resolve host");
        using var runner = now.Runner();

        var result = await runner.RunAsync(GitSyncRunKind.Manual, default);

        Assert.True(result.Ending.IsDone, SyncRunner.stateName(result.Ending));
    }

    [GitFact]
    public async Task ATimerRunInsideAPause_AfterTheSetupIsCached_ReadsTheRunnersConnection()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var t = now.Rig.Now;
        using var runner = now.Runner();

        var first = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(first.Ending.IsDone, SyncRunner.stateName(first.Ending));
        Assert.True(runner.ConnectionOpen);

        now.StoreLastError(t - Minute, "fetch", "TimedOut", "x");
        var calls = now.Rig.Recorder.Calls.Count;
        var second = await runner.RunAsync(GitSyncRunKind.Timer, default);

        var skipped = Assert.IsType<SyncRunner.RunEnding.Skipped>(second.Ending);
        Assert.Equal(SyncRunner.pausedLine(t + 9 * Minute), skipped.line);
        Assert.Null(second.Stop);
        Assert.Null(second.Cycle);
        Assert.Equal(t + 9 * Minute, second.RetryNotBefore);
        Assert.Equal(calls, now.Rig.Recorder.Calls.Count);
        Assert.True(runner.ConnectionOpen);
    }

    [GitFact]
    public async Task AnAuthError_DoesNotPause()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.StoreLastError(now.Rig.Now - Minute, "clone", "Auth", "authentication failed");
        using var runner = now.Runner();

        var result = await runner.RunAsync(GitSyncRunKind.Timer, default);

        Assert.True(result.Ending.IsDone, SyncRunner.stateName(result.Ending));
    }

    [GitFact]
    public async Task APauseThatHasJustEnded_RunsTheWholeSetup()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var t = now.Rig.Now;
        now.StoreLastError(t - (TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(0.5)), "fetch", "Network", "down");
        var calls = now.Rig.Recorder.Calls.Count;
        using var runner = now.Runner();

        var result = await runner.RunAsync(GitSyncRunKind.Timer, default);

        Assert.True(result.Ending.IsDone, SyncRunner.stateName(result.Ending));
        Assert.Equal(1, Versions(now, calls));
    }

    [GitFact]
    public async Task AMalformedStoredLine_DoesNotPause()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.StoreRawLastError("garbage Network: x");
        using var runner = now.Runner();

        var result = await runner.RunAsync(GitSyncRunKind.Timer, default);

        Assert.True(result.Ending.IsDone, SyncRunner.stateName(result.Ending));
    }

    [GitFact]
    public async Task AfterANetworkFailure_RetryNotBefore_IsTenMinutesAfterIt()
    {
        var network = await FailOnce("Network");
        Assert.True(network.Ending.IsSkipped, SyncRunner.stateName(network.Ending));
        Assert.IsType<CycleOutcome.Failed>(network.Cycle);
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 10, 40, 0, TimeSpan.Zero), network.RetryNotBefore);

        var auth = await FailOnce("Auth");
        Assert.True(auth.Ending.IsNeedsAuth, SyncRunner.stateName(auth.Ending));
        Assert.Null(auth.RetryNotBefore);
    }

    [GitTheory]
    [InlineData(GitSyncRunnerLifetime.OneShot, GitSyncRunKind.Manual)]
    [InlineData(GitSyncRunnerLifetime.OneShot, GitSyncRunKind.Timer)]
    [InlineData(GitSyncRunnerLifetime.LongLived, GitSyncRunKind.Manual)]
    public async Task OnlyALongLivedTimerRun_ReadsTheRetryTime(GitSyncRunnerLifetime lifetime, GitSyncRunKind kind)
    {
        var errors = new StringWriter();
        var network = await FailOnce("Network", lifetime, kind, errors);

        Assert.True(network.Ending.IsSkipped, SyncRunner.stateName(network.Ending));
        Assert.Null(network.RetryNotBefore);
        Assert.Equal("", errors.ToString());
    }

    [GitFact]
    public async Task AOneShotRun_DoesNotReadTheLastError_AfterItsCycle()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var errors = new StringWriter();
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot, errors: errors);
        runner.RunCycle = _ =>
        {
            // a read of the last error after the cycle would now throw (integer overflow) and be logged
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={now.DbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "DROP TABLE _meta; CREATE VIEW _meta AS SELECT key AS key, abs(-9223372036854775808) AS value FROM (SELECT '"
                    + SyncIdentity.MetaKeys.LastError + "' AS key)";
                cmd.ExecuteNonQuery();
            }
            return Task.FromResult<CycleOutcome>(new CycleOutcome.Failed("fetch", "Network", "down", SyncPush.Published.No));
        };

        var result = await runner.RunAsync(GitSyncRunKind.Manual, default);

        Assert.True(result.Ending.IsSkipped, SyncRunner.stateName(result.Ending));
        Assert.Null(result.RetryNotBefore);
        Assert.DoesNotContain("reading the last error", errors.ToString());
        Assert.Equal("", errors.ToString());
    }

    // a run (a long-lived timer run unless told) whose cycle stores a last error of this kind at the rig's time, then fails with it
    private static async Task<GitSyncRunResult> FailOnce(
        string kind,
        GitSyncRunnerLifetime lifetime = GitSyncRunnerLifetime.LongLived,
        GitSyncRunKind runKind = GitSyncRunKind.Timer,
        TextWriter? errors = null)
    {
        using var now = new NowRig();
        await now.InitAsync();
        var t = now.Rig.Now;
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 10, 30, 0, TimeSpan.Zero), t);
        using var runner = now.Runner(lifetime, errors: errors);
        runner.RunCycle = _ =>
        {
            now.StoreLastError(t, "fetch", kind, "down");
            return Task.FromResult<CycleOutcome>(new CycleOutcome.Failed("fetch", kind, "down", SyncPush.Published.No));
        };
        return await runner.RunAsync(runKind, default);
    }

    [GitFact]
    public async Task NoDatabase_IsNotPaused_AndIsNotJoined()
    {
        using var now = new NowRig();
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(now.Remote.Url);
        using var runner = now.Runner();

        var result = await runner.RunAsync(GitSyncRunKind.Timer, default);

        Assert.IsType<SyncRunner.RunEnding.NotJoined>(result.Ending);
        Assert.Null(result.RetryNotBefore);
        Assert.False(File.Exists(now.DbPath), "a database file was created");
    }
}

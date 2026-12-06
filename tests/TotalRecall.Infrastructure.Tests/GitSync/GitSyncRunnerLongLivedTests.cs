using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), D2 to D4: a long-lived <see cref="GitSyncRunner"/> keeps a setup that reached the
/// end, retries one that stopped, serialises runs with its gate and waits for the sync lock only in the cycle.
/// </summary>
public sealed class GitSyncRunnerLongLivedTests
{
    // InitAsync runs git itself (its version check included), so the runner's calls are counted from after it.
    private static int Versions(NowRig now, int before) =>
        now.Rig.Recorder.Calls.Skip(before).Count(c => c.Command.IsVersion);

    [GitFact]
    public async Task ALongLivedRunner_KeepsItsSetup_AndTheSecondRunGoesStraightToTheCycle()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var calls = now.Rig.Recorder.Calls.Count;
        var reported = now.Rig.Reported.Count;
        var creations = 0;
        var env = now.Env() with { Embedder = () => { creations++; return new FakeEmbedder(); } };
        using var runner = now.Runner(env: env);

        var first = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(first.Ending.IsDone, SyncRunner.stateName(first.Ending));
        Assert.True(runner.ConnectionOpen);

        var second = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(second.Ending.IsDone, SyncRunner.stateName(second.Ending));
        Assert.True(runner.ConnectionOpen);

        Assert.Equal(1, Versions(now, calls));
        Assert.Equal(1, creations);
        Assert.Equal(1, now.Rig.Reported.Skip(reported).Count(l => l.StartsWith("syncing with", StringComparison.Ordinal)));
    }

    [GitFact]
    public async Task ASetupThatStops_IsRetriedWhole_ByTheNextRun()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var calls = now.Rig.Recorder.Calls.Count;
        var creations = 0;
        var env = now.Env() with
        {
            Embedder = () => ++creations == 1 ? throw new InvalidOperationException("no endpoint") : new FakeEmbedder(),
        };
        using var runner = now.Runner(env: env);

        var first = await runner.RunAsync(GitSyncRunKind.Manual, default);
        var failed = Assert.IsType<SyncRunner.RunEnding.Failed>(first.Ending);
        Assert.Equal("preflight", failed.step);
        Assert.Equal("preflight Preflight: the embedder could not be created: no endpoint", failed.line);
        Assert.False(runner.ConnectionOpen);

        var second = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(second.Ending.IsDone, SyncRunner.stateName(second.Ending));
        Assert.Equal(2, Versions(now, calls));
    }

    [GitFact]
    public async Task TryRunAsync_WhileARunHoldsTheGate_IsNull_AndTheRunFinishes()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunCycle = async _ =>
        {
            started.SetResult();
            await release.Task.ConfigureAwait(false);
            return RunnerOutcomes.ZeroDone();
        };

        var run = runner.RunAsync(GitSyncRunKind.Manual, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await runner.TryRunAsync(GitSyncRunKind.Timer, default));

        release.SetResult();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Ending.IsDone, SyncRunner.stateName(result.Ending));
    }

    [GitFact]
    public async Task ACachedRunner_FacingAHeldLock_EndsBusy_AfterTheCycleLockWait()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner(lockWait: TimeSpan.FromSeconds(1));

        var first = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(first.Ending.IsDone, SyncRunner.stateName(first.Ending));

        GitSyncRunResult second;
        using (var held = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero))
        {
            Assert.NotNull(held);
            second = await runner.RunAsync(GitSyncRunKind.Manual, default);
        }
        var busy = Assert.IsType<SyncRunner.RunEnding.Busy>(second.Ending);
        Assert.Equal(GitSyncRunner.BusyText, busy.line);
        Assert.IsType<CycleOutcome.Busy>(second.Cycle);

        var third = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(third.Ending.IsDone, SyncRunner.stateName(third.Ending));
    }
}

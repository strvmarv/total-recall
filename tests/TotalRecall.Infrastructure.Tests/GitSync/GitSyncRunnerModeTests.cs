using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>#183, D2 and D3: the runner's mode, its <see cref="GitSyncRunner.Pacing"/> and its progress object.</summary>
public sealed class GitSyncRunnerModeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static void AssertDone(GitSyncRunResult? result) =>
        Assert.True(result!.Ending.IsDone, SyncRunner.stateName(result.Ending));

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A runner whose cycles are not run: the options each one was given are collected.</summary>
    private static GitSyncRunner Capturing(NowRig now, List<CycleRunOptions> seen, GitSyncRunnerLifetime lifetime)
    {
        var runner = now.Runner(lifetime);
        runner.RunCycleWith = (_, options) =>
        {
            seen.Add(options);
            return Task.FromResult(RunnerOutcomes.ZeroDone());
        };
        return runner;
    }

    [GitTheory]
    [InlineData(GitSyncRunnerLifetime.OneShot)]
    [InlineData(GitSyncRunnerLifetime.LongLived)]
    public async Task PullOnlyMode_PassesPushAllowedFalse_FullPassesTrue(GitSyncRunnerLifetime lifetime)
    {
        using var now = new NowRig();
        await now.InitAsync();
        var seen = new List<CycleRunOptions>();
        using var runner = Capturing(now, seen, lifetime);
        runner.RunCycle = _ => throw new InvalidOperationException("RunCycleWith takes precedence");

        AssertDone(await runner.RunAsync(GitSyncRunKind.Manual, default));
        AssertDone(await runner.RunAsync(GitSyncRunKind.Manual, default, mode: GitSyncRunMode.PullOnly));
        AssertDone(await runner.TryRunAsync(GitSyncRunKind.Timer, GitSyncRunMode.PullOnly, default));
        AssertDone(await runner.TryRunAsync(GitSyncRunKind.Timer, GitSyncRunMode.Full, default));

        Assert.Equal([true, false, false, true], seen.Select(o => o.PushAllowed));
        Assert.All(seen, o => Assert.NotNull(o.Pacing));
    }

    [GitFact]
    public async Task PullOnlyMode_ARealRunDoesNotPush()
    {
        using var now = new NowRig();
        await now.InitAsync();
        now.Insert("a1b2c3d4", "My own text.");
        using var runner = now.Runner();

        var pulled = await runner.RunAsync(GitSyncRunKind.Manual, default, mode: GitSyncRunMode.PullOnly);
        var full = await runner.RunAsync(GitSyncRunKind.Manual, default);

        Assert.Equal("pull-only", Assert.IsType<CycleOutcome.Done>(pulled.Cycle).Summary.PushSkipped);
        Assert.Null(Assert.IsType<CycleOutcome.Done>(full.Cycle).Summary.PushSkipped);
    }

    [GitFact]
    public async Task TryRunAsync_TwoArgument_StillImplementsTheInterface_AndRunsFull()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var seen = new List<CycleRunOptions>();
        using var runner = Capturing(now, seen, GitSyncRunnerLifetime.LongLived);
        IGitSyncRunner scheduled = runner;

        AssertDone(await scheduled.TryRunAsync(GitSyncRunKind.Timer, default));

        Assert.True(Assert.Single(seen).PushAllowed);
    }

    [GitFact]
    public async Task Pacing_Null_NeverWaits()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var seen = new List<CycleRunOptions>();
        using var runner = Capturing(now, seen, GitSyncRunnerLifetime.LongLived);
        Assert.Null(runner.Pacing);
        AssertDone(await runner.RunAsync(GitSyncRunKind.Manual, default));
        var pacing = Assert.Single(seen).Pacing!;

        Assert.True(pacing(default).IsCompletedSuccessfully);

        // the one delegate reads the property at each call: set, then cleared
        var held = Signal();
        runner.Pacing = _ => held.Task;
        Assert.Same(held.Task, pacing(default));
        runner.Pacing = null;
        Assert.True(pacing(default).IsCompletedSuccessfully);
    }

    [GitFact]
    public async Task PacingSetAfterATimerRunStarted_HoldsThatRunAtItsNextEntry()
    {
        using var source = new NowRig();
        await source.InitAsync();
        source.Insert("a1b2c3d4", "Use bun.");
        Assert.Equal(0, (await source.Now()).ExitCode);
        using var now = new NowRig(source.Remote) { Seed = 2 };
        await now.JoinAsync();
        using var runner = now.Runner();
        var held = Signal();
        var release = Signal();
        now.Rig.Before = command =>
        {
            // the run is under way (it is talking to the remote) and no entry has been applied yet
            if (command.IsLsRemote || command.IsFetch)
            {
                runner.Pacing = async ct =>
                {
                    held.TrySetResult();
                    await release.Task.WaitAsync(ct);
                };
            }
        };

        var run = runner.TryRunAsync(GitSyncRunKind.Timer, default);
        try
        {
            await Task.WhenAny(held.Task, run).WaitAsync(Wait);
            Assert.True(held.Task.IsCompleted, "the run ended without being held");
            Assert.False(run.IsCompleted);
            Assert.False(now.Has("a1b2c3d4"));
            Assert.Equal(SyncPhase.Apply, runner.Progress.Snapshot().Phase);
        }
        finally
        {
            release.TrySetResult();
        }

        AssertDone(await run.WaitAsync(Wait));
        Assert.True(now.Has("a1b2c3d4"));
        Assert.Equal(SyncPhase.Idle, runner.Progress.Snapshot().Phase);
    }

    [GitFact]
    public async Task Progress_ReadableBeforeTheFirstRun_AndIdleAfterACancelledOne()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner();
        var progress = runner.Progress;
        Assert.Equal(SyncPhase.Idle, progress.Snapshot().Phase);
        using var cancel = new CancellationTokenSource();
        SyncPhase? during = null;
        now.Rig.Before = command =>
        {
            if (command.IsLsRemote)
            {
                during = progress.Snapshot().Phase;
                cancel.Cancel();
            }
        };

        var result = await runner.RunAsync(GitSyncRunKind.Manual, cancel.Token);

        Assert.True(result.Ending.IsCancelled, SyncRunner.stateName(result.Ending));
        Assert.NotNull(during);
        Assert.NotEqual(SyncPhase.Idle, during);
        Assert.Same(progress, runner.Progress);
        Assert.Equal(SyncPhase.Idle, progress.Snapshot().Phase);
    }

    [Theory]
    [InlineData(GitSyncRunnerLifetime.OneShot, "[total-recall] sync: applying entries 1/2")]
    [InlineData(GitSyncRunnerLifetime.LongLived, "applying entries 1/2")]
    public void Progress_ReportLines_OneShotHasTheTotalRecallSyncPrefix_LongLivedLeavesItToTheReportAction(
        GitSyncRunnerLifetime lifetime, string expected)
    {
        using var rig = new SetupRig();
        var clock = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var lines = new List<string>();
        var env = new ReviewEnvironment(
            rig.Env() with { Clock = () => clock, Report = lines.Add },
            () => throw new InvalidOperationException("no run"), 0, 500);
        using var runner = new GitSyncRunner(env, new GitSyncRunnerOptions(lifetime, TimeSpan.FromSeconds(1), "test sync"));

        runner.Progress.Begin();
        runner.Progress.Enter(SyncPhase.Apply, "applying entries");
        clock += TimeSpan.FromSeconds(3);
        runner.Progress.Counted(1, 2);

        Assert.Equal([expected], lines);
    }
}

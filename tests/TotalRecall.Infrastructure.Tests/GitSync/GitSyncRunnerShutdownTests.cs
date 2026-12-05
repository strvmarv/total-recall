using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), D10 (runner side): a long-lived <see cref="GitSyncRunner"/>'s <c>Dispose</c>
/// cancels its lifetime and, with the gate free, closes its connection and its owned probe; with a run still holding the
/// gate it closes nothing and writes one line. After <c>Dispose</c> every run is the cancelled result.
/// </summary>
public sealed class GitSyncRunnerShutdownTests
{
    private sealed class SpyDisposable : IDisposable
    {
        private int _disposed;

        public int Disposed => Volatile.Read(ref _disposed);

        public void Dispose() => Interlocked.Increment(ref _disposed);
    }

    [GitFact]
    public async Task Dispose_WithTheGateFree_ClosesTheConnection_AndTheOwnedProbe()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var errors = new StringWriter();
        var probe = new SpyDisposable();
        var runner = now.Runner(errors: errors, probe: probe);

        var result = await runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.True(result.Ending.IsDone, SyncRunner.stateName(result.Ending));
        Assert.True(runner.ConnectionOpen);

        runner.Dispose();

        Assert.False(runner.ConnectionOpen);
        Assert.Equal(1, probe.Disposed);
        Assert.Equal("", errors.ToString());

        runner.Dispose();

        Assert.Equal(1, probe.Disposed);
        Assert.False(runner.ConnectionOpen);
        Assert.Equal("", errors.ToString());
    }

    [GitFact]
    public async Task Dispose_WhileARunIgnoresItsToken_WritesOneLine_AndLeavesTheConnectionOpen()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var errors = new StringWriter();
        var probe = new SpyDisposable();
        var runner = now.Runner(errors: errors, probe: probe);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunCycle = async _ =>
        {
            started.SetResult();
            await release.Task.ConfigureAwait(false); // ignores the token
            return RunnerOutcomes.ZeroDone();
        };

        var run = runner.RunAsync(GitSyncRunKind.Timer, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        runner.Dispose();

        Assert.True(runner.ConnectionOpen);
        Assert.Equal(GitSyncRunner.StillRunningText + Environment.NewLine, errors.ToString());
        Assert.Equal(0, probe.Disposed);

        release.SetResult();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        var state = SyncRunner.stateName(result.Ending);
        Assert.True(state is "cancelled" or "done", state);

        runner.Dispose();

        Assert.False(runner.ConnectionOpen);
        Assert.Equal(1, probe.Disposed);
        Assert.Equal(GitSyncRunner.StillRunningText + Environment.NewLine, errors.ToString());
    }

    [GitFact]
    public async Task ARunWaitingOnTheGate_IsCancelledByDispose_EvenWhenTheLiveRunIgnoresItsToken()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var errors = new StringWriter();
        var runner = now.Runner(errors: errors);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunCycle = async _ =>
        {
            started.SetResult();
            await release.Task.ConfigureAwait(false); // ignores the token
            return RunnerOutcomes.ZeroDone();
        };

        var live = runner.RunAsync(GitSyncRunKind.Timer, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var queued = runner.RunAsync(GitSyncRunKind.Manual, default);
        Assert.False(queued.IsCompleted);

        runner.Dispose();

        var cancelled = await queued.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(cancelled.Ending.IsCancelled, SyncRunner.stateName(cancelled.Ending));
        Assert.Equal(GitSyncRunner.CancelText, cancelled.StopText);
        Assert.False(live.IsCompleted);

        release.SetResult();
        await live.WaitAsync(TimeSpan.FromSeconds(30));
        runner.Dispose();
        Assert.False(runner.ConnectionOpen);
        Assert.Equal(GitSyncRunner.StillRunningText + Environment.NewLine, errors.ToString());
    }

    [GitFact]
    public async Task ARunAfterDispose_IsCancelled()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var errors = new StringWriter();
        var runner = now.Runner(errors: errors);
        var calls = now.Rig.Recorder.Calls.Count;

        runner.Dispose();

        var manual = await runner.RunAsync(GitSyncRunKind.Manual, default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(manual.Ending.IsCancelled, SyncRunner.stateName(manual.Ending));
        Assert.Equal(GitSyncRunner.CancelText, manual.StopText);

        var timer = await runner.TryRunAsync(GitSyncRunKind.Timer, default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(timer);
        Assert.True(timer.Ending.IsCancelled, SyncRunner.stateName(timer.Ending));
        Assert.Equal(GitSyncRunner.CancelText, timer.StopText);

        Assert.Equal(calls, now.Rig.Recorder.Calls.Count);
        Assert.False(runner.ConnectionOpen);
        Assert.Equal("", errors.ToString());
    }
}

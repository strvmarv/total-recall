using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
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
        try
        {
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
        finally
        {
            // a failed assertion above must not leave the run pending
            await ReleaseAndDisposeAsync(release, runner, run);
        }
    }

    // releases a held run, waits for it (at most 30 s) and disposes the runner; Dispose is idempotent
    private static async Task ReleaseAndDisposeAsync(TaskCompletionSource release, GitSyncRunner runner, params Task[] runs)
    {
        release.TrySetResult();
        try
        {
            await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception)
        {
            // the test already failed or reported the run's result
        }
        runner.Dispose();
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
        Task<GitSyncRunResult>? queued = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            queued = runner.RunAsync(GitSyncRunKind.Manual, default);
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
        finally
        {
            // a failed assertion above must not leave either run pending
            await ReleaseAndDisposeAsync(release, runner, queued is null ? [live] : [live, queued]);
        }
    }

    /// <summary>Signals its first <c>Embed</c>, then blocks until released (at most 30 s).</summary>
    private sealed class BlockOnFirstEmbed : IEmbedder
    {
        private readonly FakeEmbedder _inner = new();
        private int _calls;

        public TaskCompletionSource FirstEmbed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();

        public EmbedderDescriptor Descriptor => _inner.Descriptor;

        public float[] Embed(string text)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstEmbed.TrySetResult();
                Release.Wait(TimeSpan.FromSeconds(30));
            }
            return _inner.Embed(text);
        }
    }

    [GitFact]
    public async Task DisposingTheRun_DuringAPull_CancelsIt_RecordsNothing_AndTheRunnerClosesItsConnection()
    {
        using var a = new NowRig();
        using var b = new NowRig(a.Remote) { Seed = 9 };
        await a.InitAsync();
        a.Insert("5c4e0002", "Remember the shutdown test.");
        Assert.Equal(0, (await a.Now()).ExitCode);
        await b.JoinAsync();
        var lastOk = b.Meta(SyncIdentity.MetaKeys.LastOk);
        var lastError = b.Meta(SyncIdentity.MetaKeys.LastError);
        var blocking = new BlockOnFirstEmbed();
        var runner = b.Runner(env: b.Env(blocking));
        var clock = new StepClock(b.Rig.Now) { OnAdvance = t => b.Rig.Now = t };
        var errors = new StringWriter();
        var scheduler = new GitSyncScheduler(runner, 300, () => clock.Now, clock.Delay, errors);

        var run = scheduler.Start();
        Assert.NotNull(run);
        run.Token.Register(() => blocking.Release.Set());
        await blocking.FirstEmbed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await Task.Run(run.Dispose);
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(lastOk, b.Meta(SyncIdentity.MetaKeys.LastOk));
        Assert.Equal(lastError, b.Meta(SyncIdentity.MetaKeys.LastError));
        Assert.True(run.Completion.IsCompleted);
        Assert.Equal([GitSyncScheduler.ShutdownWait], clock.ShutdownDelays);

        scheduler.Dispose();

        Assert.False(runner.ConnectionOpen);
        Assert.Equal("", errors.ToString());
    }

    [GitFact]
    public async Task DisposingDuringARunThatIgnoresItsToken_LeavesTheConnectionOpen_WithOneLine()
    {
        using var now = new NowRig();
        await now.InitAsync();
        var runnerErrors = new StringWriter();
        var runner = now.Runner(errors: runnerErrors);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunCycle = async _ =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false); // ignores the token
            return RunnerOutcomes.ZeroDone();
        };
        var clock = new StepClock(now.Rig.Now) { ShutdownImmediately = true };
        var errors = new StringWriter();
        var scheduler = new GitSyncScheduler(runner, 300, () => clock.Now, clock.Delay, errors);

        var run = scheduler.Start();
        Assert.NotNull(run);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        run.Dispose();
        scheduler.Dispose();

        Assert.True(runner.ConnectionOpen);
        Assert.Equal(GitSyncRunner.StillRunningText + Environment.NewLine, runnerErrors.ToString());
        Assert.Equal([GitSyncScheduler.ShutdownWait], clock.ShutdownDelays);

        release.SetResult();
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        runner.Dispose();

        Assert.False(runner.ConnectionOpen);
        Assert.Equal(GitSyncRunner.StillRunningText + Environment.NewLine, runnerErrors.ToString());
        Assert.Equal("", errors.ToString());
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

using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>#184: a run of the <see cref="GitSyncRunner"/> can be joined, followed by one pending cycle, and retired.</summary>
public sealed class GitSyncRunnerJoinTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A joined machine whose cycles are counted and, while <see cref="Hold"/> is set, held.</summary>
    private sealed class Rig : IDisposable
    {
        private int _cycles;

        public NowRig Now { get; } = new();
        public GitSyncRunner Runner { get; private set; } = null!;
        public IGitSessionRunner Session => Runner;
        public int Cycles => Volatile.Read(ref _cycles);
        public TaskCompletionSource Held { get; private set; } = Signal();
        private TaskCompletionSource? _release;

        /// <summary>The next cycles throw.</summary>
        public volatile bool Throws;

        /// <summary>For each cycle, whether it may remove a duplicate's record (#424).</summary>
        public System.Collections.Concurrent.ConcurrentQueue<bool> Removes { get; } = new();

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            await rig.Now.InitAsync();
            rig.Runner = rig.Now.Runner();
            rig.Runner.RunCycle = rig.CycleAsync;
            rig.Runner.RunCycleWith = (ct, run) =>
            {
                rig.Removes.Enqueue(run.RemoveDuplicates);
                return rig.Runner.RunCycle!(ct);
            };
            return rig;
        }

        public void Hold()
        {
            Held = Signal();
            _release = Signal();
        }

        public void Release()
        {
            var release = _release;
            _release = null;
            release?.TrySetResult();
        }

        private async Task<CycleOutcome> CycleAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _cycles);
            var release = _release;
            var throws = Throws;
            Held.TrySetResult();
            if (release is not null)
                await release.Task.WaitAsync(ct);
            return throws ? throw new InvalidOperationException("broken cycle") : RunnerOutcomes.ZeroDone();
        }

        public void Dispose()
        {
            Release();
            Runner.Dispose();
            Now.Dispose();
        }
    }

    [GitTheory]
    [InlineData("session")]
    [InlineData("timer")]
    [InlineData("manual")]
    public async Task StartOrJoin_while_a_run_is_under_way_returns_its_task(string starter)
    {
        using var rig = await Rig.CreateAsync();
        rig.Hold();
        Task first = starter switch
        {
            "session" => rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _),
            "timer" => (Task)rig.Runner.TryRunAsync(GitSyncRunKind.Timer, default),
            _ => rig.Runner.RunAsync(GitSyncRunKind.Manual, default),
        };
        await rig.Held.Task.WaitAsync(Wait);

        var one = rig.Session.StartOrJoin(GitSyncRunMode.Full, out var joined);
        var two = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out var again);

        Assert.True(joined);
        Assert.True(again);
        Assert.Same(one, two);
        Assert.False(one.IsCompleted);
        rig.Release();
        Assert.True((await one.WaitAsync(Wait)).Ending.IsDone);
        await first.WaitAsync(Wait);
        Assert.Equal(1, rig.Cycles);
    }

    [GitFact]
    public async Task RunAfter_shares_one_pending_cycle()
    {
        using var rig = await Rig.CreateAsync();
        rig.Hold();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await rig.Held.Task.WaitAsync(Wait);

        var one = rig.Session.RunAfter(first, onlyIfDone: true);
        var two = rig.Session.RunAfter(first, onlyIfDone: false);

        Assert.Same(one, two);
        Assert.False(one.IsCompleted);
        rig.Release();
        Assert.True((await one.WaitAsync(Wait))!.Ending.IsDone);
        await rig.Runner.Idle.WaitAsync(Wait);
        Assert.Equal(2, rig.Cycles);
    }

    [GitFact]
    public async Task RunAfter_a_started_pending_cycle_is_not_shared()
    {
        using var rig = await Rig.CreateAsync();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await first.WaitAsync(Wait);
        rig.Hold();
        var one = rig.Session.RunAfter(first, onlyIfDone: false);
        await rig.Held.Task.WaitAsync(Wait);
        var joined = rig.Session.StartOrJoin(GitSyncRunMode.Full, out var wasJoined);

        var two = rig.Session.RunAfter(joined, onlyIfDone: false);

        Assert.True(wasJoined);
        Assert.NotSame(one, two);
        rig.Release();
        await one.WaitAsync(Wait);
        await two.WaitAsync(Wait);
        Assert.Equal(3, rig.Cycles);
    }

    [GitFact]
    public async Task RunAfter_conditional_runs_when_previous_is_done()
    {
        using var rig = await Rig.CreateAsync();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);

        var next = await rig.Session.RunAfter(first, onlyIfDone: true).WaitAsync(Wait);

        Assert.True(next!.Ending.IsDone);
        Assert.Equal(2, rig.Cycles);
    }

    [GitFact]
    public async Task RunAfter_conditional_is_dropped_when_previous_failed()
    {
        using var rig = await Rig.CreateAsync();
        rig.Throws = true;
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);

        var next = await rig.Session.RunAfter(first, onlyIfDone: true).WaitAsync(Wait);

        Assert.Null(next);
        await rig.Runner.Idle.WaitAsync(Wait);
        Assert.Equal(1, rig.Cycles);
        // the gate is free again
        Assert.NotNull(await rig.Runner.TryRunAsync(GitSyncRunKind.Manual, default).WaitAsync(Wait));
    }

    [GitFact]
    public async Task RunAfter_conditional_waits_for_a_sharers_previous_run_that_has_not_ended()
    {
        using var rig = await Rig.CreateAsync();
        var first = new TaskCompletionSource<GitSyncRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = new TaskCompletionSource<GitSyncRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = Signal();
        rig.Runner.PendingWaits = () => waits.TrySetResult();
        var pending = rig.Session.RunAfter(first.Task, onlyIfDone: true);
        Assert.Same(pending, rig.Session.RunAfter(later.Task, onlyIfDone: true));

        first.SetResult(FakeRunner.Result(SyncRunner.endingOf(
            SyncRunner.RunFacts.NewStopped(SyncSetup.Refusal.Failed, "broken"))));
        await Task.WhenAny(waits.Task, pending).WaitAsync(Wait);

        Assert.False(pending.IsCompleted);
        Assert.Equal(0, rig.Cycles);
        later.SetResult(FakeRunner.Result(SyncRunner.endingOf(SyncRunner.RunFacts.CycleDone)));
        Assert.True((await pending.WaitAsync(Wait))!.Ending.IsDone);
        Assert.Equal(1, rig.Cycles);
    }

    [GitFact]
    public async Task RunAfter_shared_with_an_unconditional_caller_runs()
    {
        using var rig = await Rig.CreateAsync();
        rig.Throws = true;
        rig.Hold();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await rig.Held.Task.WaitAsync(Wait);
        var one = rig.Session.RunAfter(first, onlyIfDone: true);
        var two = rig.Session.RunAfter(first, onlyIfDone: false);

        rig.Release();

        Assert.NotNull(await two.WaitAsync(Wait));
        Assert.Same(one, two);
        Assert.Equal(2, rig.Cycles);
    }

    // ---- which cycles may remove a duplicate's record (#424) ----

    [GitFact]
    public async Task A_follow_up_that_keeps_duplicates_removes_nothing()
    {
        using var rig = await Rig.CreateAsync();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);

        await rig.Session.RunAfter(first, onlyIfDone: true, removeDuplicates: false).WaitAsync(Wait);

        Assert.False(rig.Removes.Last());
        Assert.Equal(2, rig.Cycles);
    }

    [GitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shared_pending_cycle_removes_when_any_sharer_asks_for_it(bool keepingFirst)
    {
        using var rig = await Rig.CreateAsync();
        rig.Hold();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await rig.Held.Task.WaitAsync(Wait);

        Task<GitSyncRunResult?> Keeping() => rig.Session.RunAfter(first, onlyIfDone: true, removeDuplicates: false);
        Task<GitSyncRunResult?> Removing() => rig.Session.RunAfter(first, onlyIfDone: false);
        var one = keepingFirst ? Keeping() : Removing();
        var two = keepingFirst ? Removing() : Keeping();
        rig.Release();
        await one.WaitAsync(Wait);

        Assert.Same(one, two);
        Assert.Equal([false, true], rig.Removes); // the pull-only run, then the shared cycle
    }

    [GitFact]
    public async Task A_caller_after_a_follow_up_started_gets_a_cycle_that_removes()
    {
        using var rig = await Rig.CreateAsync();
        var first = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await first.WaitAsync(Wait);
        rig.Hold();
        var followUp = rig.Session.RunAfter(first, onlyIfDone: true, removeDuplicates: false);
        await rig.Held.Task.WaitAsync(Wait);

        // a session end joins the follow-up, which removes nothing, and so asks for a cycle of its own
        var joined = rig.Session.StartOrJoin(GitSyncRunMode.Full, out var wasJoined);
        var own = rig.Session.RunAfter(joined, onlyIfDone: false);
        rig.Release();
        await followUp.WaitAsync(Wait);
        await own.WaitAsync(Wait);

        Assert.True(wasJoined);
        Assert.Equal([false, false, true], rig.Removes);
    }

    [GitFact]
    public async Task A_manual_or_timer_run_beside_a_keeping_follow_up_removes()
    {
        using var rig = await Rig.CreateAsync();
        var waits = new TaskCompletionSource<GitSyncRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUp = rig.Session.RunAfter(waits.Task, onlyIfDone: true, removeDuplicates: false);

        await rig.Runner.RunAsync(GitSyncRunKind.Manual, default).WaitAsync(Wait);
        await rig.Runner.TryRunAsync(GitSyncRunKind.Timer, default).WaitAsync(Wait);
        waits.SetResult(FakeRunner.Result(SyncRunner.endingOf(SyncRunner.RunFacts.CycleDone)));
        await followUp.WaitAsync(Wait);

        Assert.Equal([true, true, false], rig.Removes);
    }

    [GitFact]
    public async Task A_dropped_follow_up_leaves_nothing_behind_for_the_next_one()
    {
        using var rig = await Rig.CreateAsync();
        var failed = Task.FromResult(FakeRunner.Result(SyncRunner.endingOf(
            SyncRunner.RunFacts.NewStopped(SyncSetup.Refusal.Failed, "broken"))));
        var done = Task.FromResult(FakeRunner.Result(SyncRunner.endingOf(SyncRunner.RunFacts.CycleDone)));

        Assert.Null(await rig.Session.RunAfter(failed, onlyIfDone: true, removeDuplicates: false).WaitAsync(Wait));
        await rig.Session.RunAfter(done, onlyIfDone: false).WaitAsync(Wait);
        Assert.Null(await rig.Session.RunAfter(failed, onlyIfDone: true).WaitAsync(Wait));
        await rig.Session.RunAfter(done, onlyIfDone: true, removeDuplicates: false).WaitAsync(Wait);

        Assert.Equal([true, false], rig.Removes);
    }

    [GitFact]
    public async Task Cancel_drops_a_follow_up_that_would_remove()
    {
        using var rig = await Rig.CreateAsync();
        rig.Hold();
        var run = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await rig.Held.Task.WaitAsync(Wait);
        var keeping = rig.Session.RunAfter(run, onlyIfDone: true, removeDuplicates: false);
        var removing = rig.Session.RunAfter(run, onlyIfDone: false);

        rig.Runner.Cancel();

        Assert.Null(await keeping.WaitAsync(Wait));
        Assert.Null(await removing.WaitAsync(Wait));
        await rig.Runner.Idle.WaitAsync(Wait);
        Assert.Equal([false], rig.Removes);
    }

    [GitFact]
    public async Task A_session_start_pulls_and_its_follow_up_removes_nothing()
    {
        using var rig = await Rig.CreateAsync();
        using var session = new GitSessionSync(
            rig.Runner, TotalRecall.Core.Config.GitSyncSettings.defaults, new NoSessionReader(),
            () => DateTimeOffset.UtcNow, Task.Delay, TextWriter.Null);

        using (var start = await session.StartAsync(default))
            Assert.Equal("done", start.Outcome.State);
        await rig.Runner.Idle.WaitAsync(Wait);

        Assert.Equal([false, false], rig.Removes);
    }

    private sealed class NoSessionReader : ISessionSyncReader
    {
        public string? LastErrorLine() => null;

        public SessionSyncReport Read() => throw new NotSupportedException();

        public SyncReport.Block ReadBlock() => throw new NotSupportedException();

        public void ClearArrivals(string readValue) => throw new NotSupportedException();
    }

    [GitFact]
    public async Task Cancel_cancels_the_running_cycle_refuses_new_ones_and_completes_Idle()
    {
        using var rig = await Rig.CreateAsync();
        rig.Hold();
        var run = rig.Session.StartOrJoin(GitSyncRunMode.Full, out _);
        await rig.Held.Task.WaitAsync(Wait);
        var pending = rig.Session.RunAfter(run, onlyIfDone: false);
        var queued = rig.Runner.RunAsync(GitSyncRunKind.Manual, default);
        var idle = rig.Runner.Idle;
        Assert.False(idle.IsCompleted);

        rig.Runner.Cancel();

        Assert.True((await run.WaitAsync(Wait)).Ending.IsCancelled);
        Assert.Null(await pending.WaitAsync(Wait));
        Assert.True((await queued.WaitAsync(Wait)).Ending.IsCancelled);
        await idle.WaitAsync(Wait);

        Assert.True((await rig.Session.StartOrJoin(GitSyncRunMode.Full, out var joined).WaitAsync(Wait)).Ending.IsCancelled);
        Assert.False(joined);
        Assert.Null(await rig.Session.RunAfter(run, onlyIfDone: false).WaitAsync(Wait));
        Assert.True((await rig.Runner.TryRunAsync(GitSyncRunKind.Timer, default).WaitAsync(Wait))!.Ending.IsCancelled);
        Assert.True((await rig.Runner.RunAsync(GitSyncRunKind.Manual, default).WaitAsync(Wait)).Ending.IsCancelled);
        Assert.True(rig.Runner.Idle.IsCompleted);
        Assert.Equal(1, rig.Cycles);
    }

    [GitFact]
    public async Task Idle_completes_after_a_cycle_that_throws()
    {
        using var rig = await Rig.CreateAsync();
        Assert.True(rig.Runner.Idle.IsCompleted);
        rig.Throws = true;
        rig.Hold();
        var run = rig.Session.StartOrJoin(GitSyncRunMode.Full, out _);
        var idle = rig.Runner.Idle;
        Assert.False(idle.IsCompleted);

        rig.Release();

        await idle.WaitAsync(Wait);
        Assert.True(run.IsCompletedSuccessfully);
        Assert.Equal("failed", SyncRunner.stateName((await run).Ending));
    }

    [GitFact]
    public async Task StartOrJoin_never_returns_a_completed_run()
    {
        using var rig = await Rig.CreateAsync();
        rig.Now.StoreLastError(rig.Now.Rig.Now, "fetch", "Network", "down");
        Task<GitSyncRunResult>? run = null;
        var joined = true;
        var completed = true;
        rig.Runner.RunCompleted = () =>
        {
            // the paused run's task is complete and the gate is not yet released
            rig.Runner.RunCompleted = null;
            run = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out joined);
            completed = run.IsCompleted;
        };

        var paused = await rig.Runner.TryRunAsync(GitSyncRunKind.Timer, default);

        Assert.NotNull(paused!.RetryNotBefore);
        Assert.False(joined);
        Assert.False(completed);
        Assert.True((await run!.WaitAsync(Wait)).Ending.IsDone);
        Assert.Equal(1, rig.Cycles);
    }

    [GitFact]
    public async Task StartOrJoin_behind_a_queued_run_returns_its_own_run()
    {
        using var rig = await Rig.CreateAsync();
        Task<GitSyncRunResult>? own = null;
        var joined = true;
        rig.Runner.GateTaken = () =>
        {
            // the gate is held, nothing is published yet
            rig.Runner.GateTaken = null;
            own = rig.Session.StartOrJoin(GitSyncRunMode.PullOnly, out joined);
        };

        var first = await rig.Runner.RunAsync(GitSyncRunKind.Manual, default).WaitAsync(Wait);

        Assert.False(joined);
        Assert.True(first.Ending.IsDone);
        Assert.True((await own!.WaitAsync(Wait)).Ending.IsDone);
        await rig.Runner.Idle.WaitAsync(Wait);
        Assert.Equal(2, rig.Cycles);
    }

    [GitFact]
    public async Task StartOrJoin_returns_before_the_cycle_body_runs()
    {
        using var rig = await Rig.CreateAsync();
        // the setup is cached, so nothing before the cycle body makes the run yield
        Assert.True((await rig.Runner.RunAsync(GitSyncRunKind.Manual, default).WaitAsync(Wait)).Ending.IsDone);
        using var returned = new ManualResetEventSlim();
        var sawReturn = false;
        rig.Runner.RunCycle = _ =>
        {
            sawReturn = returned.Wait(Wait);
            return Task.FromResult(RunnerOutcomes.ZeroDone());
        };

        var run = rig.Session.StartOrJoin(GitSyncRunMode.Full, out _);
        returned.Set();

        await run.WaitAsync(Wait);
        Assert.True(sawReturn);
    }
}

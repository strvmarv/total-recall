using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;
using RunEnding = TotalRecall.Core.SyncRunner.RunEnding;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), D10: the timer. The first run comes one interval after start, a tick that finds
/// the gate held is skipped, every ending but done and cancelled writes one line to the error writer (never to standard
/// output), public-repo and no-git end the loop, and the next wait is the interval or until <c>RetryNotBefore</c> when
/// later. In the process-environment collection because some tests swap <see cref="Console.Out"/>.
/// </summary>
[Collection("process-environment")]
public sealed class GitSyncSchedulerTests
{
    private const int Interval = 300;
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static GitSyncScheduler Scheduler(FakeRunner runner, StepClock clock, TextWriter errors, int interval = Interval) =>
        new(runner, interval, () => clock.Now, clock.Delay, errors);

    private static Func<GitSyncRunResult?> Returns(RunEnding e, DateTimeOffset? retry = null) =>
        () => FakeRunner.Result(e, retry);

    [Fact]
    public async Task TheFirstRun_ComesAfterExactlyOneInterval_AndNoneAtStart()
    {
        var runner = new FakeRunner(Returns(RunEnding.Done));
        var clock = new StepClock(T0) { ParkAfter = 1 };
        var callsAtFirstDelay = -1;
        clock.BeforeDelay = (i, _) => { if (i == 0) callsAtFirstDelay = runner.Calls; };
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        using var run = scheduler.Start();

        Assert.NotNull(run);
        await clock.Parked.Task.WaitAsync(Guard);
        Assert.Equal(0, callsAtFirstDelay);
        Assert.Equal(TimeSpan.FromSeconds(Interval), clock.Delays[0]);
        Assert.Equal(1, runner.Calls);
        Assert.Equal([GitSyncRunKind.Timer], runner.Kinds);
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public void IntervalZero_GivesANullStart()
    {
        var runner = new FakeRunner();
        var clock = new StepClock(T0);
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors, interval: 0);

        Assert.Null(scheduler.Start());
        Assert.Empty(clock.Delays);
        Assert.Equal(0, runner.Calls);
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public async Task ASecondStart_IsNull()
    {
        var runner = new FakeRunner();
        var clock = new StepClock(T0) { ParkAfter = 0 };
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        using var run = scheduler.Start();
        Assert.NotNull(run);
        await clock.Parked.Task.WaitAsync(Guard);

        Assert.Null(scheduler.Start());
        Assert.Single(clock.Delays);
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public void AStartAfterDispose_IsNull_AndTheRunnerIsNeverCalled()
    {
        var runner = new FakeRunner();
        var clock = new StepClock(T0);
        var errors = new StringWriter();
        var scheduler = Scheduler(runner, clock, errors);

        scheduler.Dispose();

        Assert.Null(scheduler.Start());
        Assert.Empty(clock.Delays);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(1, runner.Disposed);
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public async Task AGateHeldTick_IsSkipped_AndTheNextWaitIsOneInterval()
    {
        var runner = new FakeRunner(() => null, Returns(RunEnding.Done));
        var clock = new StepClock(T0) { ParkAfter = 2 };
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        using var run = scheduler.Start();
        await clock.Parked.Task.WaitAsync(Guard);

        var interval = TimeSpan.FromSeconds(Interval);
        Assert.Equal([interval, interval, interval], clock.Delays);
        Assert.Equal(2, runner.Calls);
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public async Task APausedResult_WritesItsOneLine()
    {
        var until = T0 + TimeSpan.FromMinutes(13);
        var runner = new FakeRunner(Returns(RunEnding.NewSkipped(SyncRunner.pausedLine(until)), until));
        var clock = new StepClock(T0) { ParkAfter = 1 };
        DateTimeOffset? tickAt = null;
        clock.BeforeDelay = (i, _) => { if (i == 1) tickAt = clock.Now; };
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        using var run = scheduler.Start();
        await clock.Parked.Task.WaitAsync(Guard);

        Assert.Equal(T0 + TimeSpan.FromMinutes(5), tickAt);
        Assert.Equal(
            "[total-recall] git sync: skipped: offline: waiting until 2026-12-05T10:13:00Z after a network failure" + Environment.NewLine,
            errors.ToString());
        Assert.Equal(TimeSpan.FromMinutes(8), clock.Delays[1]);
    }

    [Theory]
    [InlineData("public-repo", "p")]
    [InlineData("no-git", "n")]
    public async Task PublicRepoAndNoGit_EndTheLoop_WithOneLine(string state, string line)
    {
        var ending = state == "public-repo" ? RunEnding.NewPublicRepo(line) : RunEnding.NewNoGit(line);
        var runner = new FakeRunner(Returns(ending), Returns(RunEnding.Done));
        var clock = new StepClock(T0);
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        var run = scheduler.Start();

        Assert.NotNull(run);
        await run.Completion.WaitAsync(Guard);
        Assert.Equal(
            $"[total-recall] git sync: {state}: {line}; the timer is stopped for this process" + Environment.NewLine,
            errors.ToString());
        Assert.Equal(1, runner.Calls);
        Assert.Single(clock.Delays);
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(2, 5)]
    public async Task ARetryNotBefore_TenMinutesOut_MakesTheNextWaitTenMinutes_AndAnEarlierOneDoesNotShortenTheInterval(
        int retryMinutes, int expectedMinutes)
    {
        var tick = T0 + TimeSpan.FromSeconds(Interval);
        var runner = new FakeRunner(Returns(RunEnding.NewSkipped("s"), tick + TimeSpan.FromMinutes(retryMinutes)));
        var clock = new StepClock(T0) { ParkAfter = 1 };
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        using var run = scheduler.Start();
        await clock.Parked.Task.WaitAsync(Guard);

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), clock.Delays[1]);
        Assert.Equal("[total-recall] git sync: skipped: s" + Environment.NewLine, errors.ToString());
    }

    // Shutdown waits on this after Dispose (#226): a tick still running can be inside the embedder.
    [Fact]
    public async Task Completion_IsTheStartedLoop_AndCompleteWhenNoneWasStarted()
    {
        var runner = new FakeRunner();
        var clock = new StepClock(T0) { ParkAfter = 0 };
        var scheduler = Scheduler(runner, clock, new StringWriter());
        Assert.True(scheduler.Completion.IsCompleted);

        using var run = scheduler.Start();
        await clock.Parked.Task.WaitAsync(Guard);
        Assert.Same(run!.Completion, scheduler.Completion);
        Assert.False(scheduler.Completion.IsCompleted);

        scheduler.Dispose();
        await scheduler.Completion.WaitAsync(Guard);
    }

    [Fact]
    public async Task DisposingTheScheduler_WithoutTheRun_EndsTheLoop_AndDisposesTheRunner()
    {
        var runner = new FakeRunner();
        var clock = new StepClock(T0) { ParkAfter = 0 };
        var errors = new StringWriter();
        var scheduler = Scheduler(runner, clock, errors);

        var run = scheduler.Start();
        Assert.NotNull(run);
        await clock.Parked.Task.WaitAsync(Guard);

        scheduler.Dispose();

        await run.Completion.WaitAsync(Guard);
        Assert.Equal(1, runner.Disposed);
        Assert.Equal(0, runner.Calls);
        Assert.Empty(clock.ShutdownDelays);

        scheduler.Dispose();

        Assert.Equal(1, runner.Disposed);
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public async Task AThrowingTick_IsLogged_AndTheLoopGoesOn()
    {
        var runner = new FakeRunner(() => throw new InvalidOperationException("boom"), Returns(RunEnding.Done));
        var clock = new StepClock(T0) { ParkAfter = 2 };
        var errors = new StringWriter();
        using var scheduler = Scheduler(runner, clock, errors);

        using var run = scheduler.Start();
        await clock.Parked.Task.WaitAsync(Guard);

        Assert.Equal(2, runner.Calls);
        Assert.Contains("boom", errors.ToString());
        Assert.Contains("[total-recall] git sync timer tick", errors.ToString());
        var interval = TimeSpan.FromSeconds(Interval);
        Assert.Equal([interval, interval, interval], clock.Delays);
    }

    [Fact]
    public async Task EveryEnding_WritesAtMostOneLine_AndNothingOnStandardOutput()
    {
        var stdout = Console.Out;
        var swapped = new StringWriter();
        Console.SetOut(swapped);
        try
        {
            var runner = new FakeRunner(
                Returns(RunEnding.Done),
                Returns(RunEnding.Cancelled),
                Returns(RunEnding.NewNotJoined("n")),
                Returns(RunEnding.NewFormatTooNew("f")),
                Returns(RunEnding.NewNeedsAuth("a")),
                Returns(RunEnding.NewSkipped("s")),
                Returns(RunEnding.NewBusy("b")),
                Returns(RunEnding.NewFailed("push", "Other", "push Other: m")),
                Returns(RunEnding.NewRefused("r")),
                () => throw new InvalidOperationException("boom"),
                Returns(RunEnding.NewPublicRepo("p")));
            var clock = new StepClock(T0);
            var errors = new StringWriter();
            using var scheduler = Scheduler(runner, clock, errors);

            var run = scheduler.Start();
            Assert.NotNull(run);
            await run.Completion.WaitAsync(Guard);

            var text = errors.ToString();
            var lines = text.Split(Environment.NewLine);
            string[] expected =
            [
                "[total-recall] git sync: not-joined: n",
                "[total-recall] git sync: format-too-new: f",
                "[total-recall] git sync: needs-auth: a",
                "[total-recall] git sync: skipped: s",
                "[total-recall] git sync: busy: b",
                "[total-recall] git sync: failed: push Other: m",
                "[total-recall] git sync: refused: r",
                "[total-recall] git sync: public-repo: p; the timer is stopped for this process",
            ];
            foreach (var line in expected)
                Assert.Single(lines, l => l == line);
            Assert.DoesNotContain(lines, l => l.StartsWith("[total-recall] git sync: done", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.StartsWith("[total-recall] git sync: cancelled", StringComparison.Ordinal));
            Assert.Equal(8, lines.Count(l => l.StartsWith("[total-recall] git sync: ", StringComparison.Ordinal)));
            Assert.Contains("boom", text);
            Assert.Equal(11, runner.Calls);
            Assert.Equal("", swapped.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
        }
    }

    [GitFact]
    public async Task TwoMachines_AMemoryStoredOnAReachesB_AtBsFirstTick()
    {
        var stdout = Console.Out;
        var swapped = new StringWriter();
        Console.SetOut(swapped);
        try
        {
            using var a = new NowRig();
            using var b = new NowRig(a.Remote) { Seed = 9 };
            await a.InitAsync();
            a.Insert("5c4e0001", "Remember the timer test.");
            Assert.Equal(0, (await a.Now()).ExitCode);
            await b.JoinAsync();
            using var runner = b.Runner();
            var clock = new StepClock(b.Rig.Now) { ParkAfter = 1, OnAdvance = t => b.Rig.Now = t };
            var errors = new StringWriter();
            using var scheduler = new GitSyncScheduler(runner, Interval, () => clock.Now, clock.Delay, errors);

            using var run = scheduler.Start();
            Assert.NotNull(run);
            await clock.Parked.Task.WaitAsync(Guard);

            Assert.True(b.Has("5c4e0001"));
            Assert.Equal("", errors.ToString());
            Assert.Equal("", swapped.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
        }
    }

    [GitFact]
    public async Task AStoredNetworkError_PausesBsFirstTick_WithNoGitCommand_AndTheTickAfterRunsTheWholeSetup()
    {
        using var a = new NowRig();
        using var b = new NowRig(a.Remote) { Seed = 9 };
        await a.InitAsync();
        await b.JoinAsync();
        var t = b.Rig.Now;
        b.StoreLastError(t + TimeSpan.FromMinutes(5) - TimeSpan.FromMinutes(2), "fetch", "Network", "down");
        using var runner = b.Runner();
        var clock = new StepClock(t) { ParkAfter = 2, OnAdvance = now => b.Rig.Now = now };
        int? callsAfterTick = null;
        bool? lockFree = null;
        bool? openAfterTick = null;
        string? errorsAfterTick = null;
        var errors = new StringWriter();
        clock.BeforeDelay = (i, _) =>
        {
            if (i != 1) return;
            callsAfterTick = b.Rig.Recorder.Calls.Count;
            using (var handle = SyncLock.TryAcquireAsync(b.LockPath, TimeSpan.Zero).GetAwaiter().GetResult())
                lockFree = handle is not null;
            openAfterTick = runner.ConnectionOpen;
            errorsAfterTick = errors.ToString();
        };
        using var scheduler = new GitSyncScheduler(runner, Interval, () => clock.Now, clock.Delay, errors);
        var callsBefore = b.Rig.Recorder.Calls.Count;

        using var run = scheduler.Start();
        Assert.NotNull(run);
        await clock.Parked.Task.WaitAsync(Guard);

        Assert.Equal(callsBefore, callsAfterTick);
        Assert.True(lockFree);
        Assert.False(openAfterTick);
        Assert.Equal(
            "[total-recall] git sync: skipped: " + SyncRunner.pausedLine(t + TimeSpan.FromMinutes(13)) + Environment.NewLine,
            errorsAfterTick);
        Assert.Equal(TimeSpan.FromMinutes(8), clock.Delays[1]);
        Assert.True(b.Rig.Recorder.Calls.Count > callsBefore);
        Assert.True(runner.ConnectionOpen);
    }

    [GitFact]
    public async Task Completion_waits_for_a_session_run_with_interval_zero()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunCycle = async ct =>
        {
            await release.Task.WaitAsync(ct);
            return RunnerOutcomes.ZeroDone();
        };
        using var scheduler = new GitSyncScheduler(runner, 0);
        Assert.Null(scheduler.Start());
        Assert.True(scheduler.Completion.IsCompleted);

        var run = ((IGitSessionRunner)runner).StartOrJoin(GitSyncRunMode.PullOnly, out _);
        var completion = scheduler.Completion;
        Assert.False(completion.IsCompleted);
        release.SetResult();

        await completion.WaitAsync(Guard);
        Assert.True(run.IsCompletedSuccessfully);
    }

    private sealed class DisposableSession : IGitSessionSync, IDisposable
    {
        public int Disposals { get; private set; }

        public void Dispose() => Disposals++;

        public Task<ISessionSyncStart> StartAsync(CancellationToken ct, Action<string>? progress = null) =>
            throw new NotSupportedException();

        public Task<SessionSyncOutcome> EndAsync(bool waitAllowed, CancellationToken ct) => throw new NotSupportedException();

        public SessionSyncReport ReadReport() => throw new NotSupportedException();

        public TotalRecall.Core.SyncReport.Block ReadBlock() => throw new NotSupportedException();

        public void ClearArrivals(string? readValue) => throw new NotSupportedException();
    }

    [Fact]
    public void Dispose_Twice_DisposesTheSessionOnce()
    {
        var session = new DisposableSession();
        var scheduler = new GitSyncScheduler(new FakeRunner(), 0, session: session);
        Assert.Same(session, scheduler.Session);

        scheduler.Dispose();
        scheduler.Dispose();

        Assert.Equal(1, session.Disposals);
    }

    private sealed class NoReview : IGitReview
    {
        public ReviewListing List() => new([], null);

        public Task<ReviewOutcome> AnswerAsync(ReviewAnswer answer, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Review_IsTheOneGiven_AndNullByDefault()
    {
        var review = new NoReview();
        using var with = new GitSyncScheduler(new FakeRunner(), 0, review: review);
        using var without = new GitSyncScheduler(new FakeRunner(), 0);

        Assert.Same(review, with.Review);
        Assert.Null(without.Review);
    }
}

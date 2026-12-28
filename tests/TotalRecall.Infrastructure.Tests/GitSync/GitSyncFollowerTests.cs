using Xunit;
using System.Collections.Concurrent;
using System.Threading.Channels;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>The config follower of the git sync timer (#354). No git, no real time: each check is stepped by hand.</summary>
public sealed class GitSyncFollowerTests : IDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly TempConfig _file = new();
    private readonly CheckClock _clock = new();
    private readonly StringWriter _errors = new();
    private GitSyncPlan _next = null!;
    private Exception? _loadError;
    private Action? _duringLoad;
    private int _loads;

    public void Dispose() => _file.Dispose();

    private GitSyncFollower Follower(GitSyncPlan initial)
    {
        _file.Write("start");
        _next = initial;
        return new GitSyncFollower(
            initial,
            new ConfigFileWatch(_file.Path),
            () =>
            {
                _loads++;
                _duringLoad?.Invoke();
                return _loadError is null ? _next : throw _loadError;
            },
            _clock.Delay,
            _errors);
    }

    private static SyncReport.Block Block() => SyncReport.unreadable(null, null, "test");

    private static GitSyncPlan Git(string key, FakeScheduler scheduler) =>
        new(key, "git", () => scheduler, Block, null);

    private static GitSyncPlan Local(string key) => new(key, "sqlite", null, null, null);

    private static GitSyncPlan Failed(string key, string problem = "no remote") =>
        new(key, "sqlite (git failed)", null, null, problem);

    /// <summary>Writes the file and runs the two checks that make the follower take it.</summary>
    private async Task Change(string text)
    {
        _file.Write(text);
        await _clock.Tick();
        await _clock.Tick();
    }

    private string[] Lines() => _errors.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task UnchangedKey_KeepsTheScheduler()
    {
        var first = new FakeScheduler();
        var second = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Git("a", second);

        await Change("x");

        Assert.Equal(1, _loads);
        Assert.Equal(1, first.Started);
        Assert.False(first.Cancelled);
        Assert.Equal(0, first.Disposed);
        Assert.Equal(0, second.Started);
    }

    [Fact]
    public async Task NewKey_RetiresOldAndStartsNew()
    {
        var first = new FakeScheduler();
        var second = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Git("b", second);

        await Change("x");

        Assert.True(first.Cancelled);
        Assert.Equal(1, second.Started);
        Assert.False(second.Cancelled);
        Assert.Equal("git", follower.StorageName);
        Assert.NotNull(follower.Status);
    }

    [Fact]
    public async Task LocalPlan_StopsAndNamesSqlite()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Local("local");

        await Change("x");

        Assert.True(first.Cancelled);
        Assert.Equal("sqlite", follower.Current.Storage);
        Assert.Null(follower.Current.Sync);
        Assert.Equal("", _errors.ToString());
    }

    [Fact]
    public async Task BadConfig_KeepsRunning_OneLinePerContent()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _loadError = new InvalidDataException("secret text of the file");

        await Change("bad");
        await Change("bad");
        Assert.Equal(["[total-recall] config.toml could not be applied: InvalidDataException"], Lines());
        await Change("worse");

        Assert.Equal(2, Lines().Length);
        Assert.False(first.Cancelled);
        Assert.Equal("git", follower.StorageName);
    }

    [Fact]
    public async Task StoppedScheduler_ReplacedOnRewrite()
    {
        var first = new FakeScheduler();
        var second = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        first.Stop();
        _next = Git("a", second);

        await Change("x");

        Assert.Equal(1, first.Disposed);
        Assert.Equal(1, second.Started);
    }

    [Fact]
    public async Task GitFailed_RetriedOnRewrite()
    {
        using var follower = Follower(Failed("a"));
        using var run = follower.Start();

        await Change("x");
        Assert.Equal(["[total-recall] git storage failed, falling back to sqlite: no remote"], Lines());

        var scheduler = new FakeScheduler();
        _next = Git("a", scheduler);
        await Change("x");

        Assert.Equal(1, scheduler.Started);
        Assert.Equal("git", follower.StorageName);
    }

    [Fact]
    public async Task Retire_DisposesOnlyAfterRunEnds()
    {
        var first = new FakeScheduler { EndsOnCancel = false };
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Local("local");

        await Change("x");
        Assert.True(first.Cancelled);
        Assert.Equal(0, first.Disposed);

        first.Stop();
        await first.DisposedTask.WaitAsync(Guard);
        Assert.Equal(1, first.Disposed);
    }

    [Fact]
    public void Cancel_CancelsTheTimerAndEveryRunOfTheScheduler_WithoutDisposingIt()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();

        ((IGitSyncScheduler)follower).Cancel();

        Assert.True(first.Cancelled);
        Assert.Equal(1, first.CancelCalls);
        Assert.Equal(0, first.Disposed);
    }

    [Fact]
    public async Task Dispose_WaitsForRetiredRun()
    {
        var first = new FakeScheduler { EndsOnCancel = false };
        var second = new FakeScheduler();
        var follower = Follower(Git("a", first));
        var run = follower.Start();
        _next = Git("b", second);
        await Change("x");

        follower.Dispose();

        Assert.True(second.Cancelled);
        Assert.Equal(1, second.Disposed);
        // long enough for the check loop to have ended: only the retired run is still waited for
        await Assert.ThrowsAsync<TimeoutException>(
            () => follower.Completion.WaitAsync(TimeSpan.FromMilliseconds(200)));
        first.Stop();
        await follower.Completion.WaitAsync(Guard);
        await run!.Completion.WaitAsync(Guard);
        Assert.Equal(1, first.Disposed);
    }

    [Fact]
    public async Task DisposingTheRun_CancelsTheSchedulers_AndWaits()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        var run = follower.Start();
        await _clock.Arrived();

        run!.Dispose();

        Assert.True(first.Cancelled);
        await run.Completion.WaitAsync(Guard);
        Assert.Equal([GitSyncScheduler.ShutdownWait], _clock.ShutdownDelays);
    }

    [Fact]
    public async Task TwoQuickChanges_OneLiveScheduler()
    {
        var first = new FakeScheduler();
        var skipped = new FakeScheduler();
        var last = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();

        _next = Git("b", skipped);
        _file.Write("b");
        await _clock.Tick();
        _next = Git("c", last);
        await Change("c");

        Assert.Equal(0, skipped.Started);
        Assert.True(first.Cancelled);
        Assert.Equal(1, last.Started);
        Assert.False(last.Cancelled);
    }

    [Fact]
    public async Task UnreadableFile_KeepsRunning_OneLine()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _file.MakeUnreadable();

        await _clock.Tick();
        await _clock.Tick();
        await _clock.Tick();

        Assert.StartsWith("[total-recall] config.toml could not be applied: ", Assert.Single(Lines()));
        Assert.Equal(0, _loads);
        Assert.False(first.Cancelled);
    }

    [Fact]
    public async Task UnchangedFileAfterStart_NoRecheck()
    {
        using var follower = Follower(Failed("a"));
        using var run = follower.Start();

        await _clock.Tick();
        await _clock.Tick();
        await _clock.Tick();

        Assert.Equal(0, _loads);
        Assert.All(_clock.Delays, d => Assert.Equal(GitSyncFollower.CheckInterval, d));
    }

    [Fact]
    public async Task GitTurnsIntoGitFailed_StopsTheTimer()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Failed("b", "bad remote");

        await Change("x");

        Assert.True(first.Cancelled);
        Assert.Equal(1, first.Disposed);
        Assert.Equal("sqlite (git failed)", follower.StorageName);
        Assert.Null(follower.Status);
        Assert.Equal(["[total-recall] git storage failed, falling back to sqlite: bad remote"], Lines());
    }

    [Fact]
    public async Task CreateSchedulerThrows_NamesGitFailed()
    {
        var first = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = new GitSyncPlan("b", "git", () => throw new IOException("boom"), Block, null);

        await Change("x");

        Assert.True(first.Cancelled);
        Assert.Equal("sqlite (git failed)", follower.StorageName);
        Assert.Null(follower.Status);
        Assert.Equal(["[total-recall] git storage failed, falling back to sqlite: IOException"], Lines());
    }

    [Fact]
    public async Task DisposeDuringSwap_LeavesNoLiveTimer()
    {
        var first = new FakeScheduler();
        var second = new FakeScheduler();
        var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = new GitSyncPlan("b", "git", () => { follower.Dispose(); return second; }, Block, null);

        _file.Write("x");
        await _clock.Tick();
        await _clock.Release();
        await run!.Completion.WaitAsync(Guard);

        Assert.Equal(0, second.Started);
        Assert.Equal(1, second.Disposed);
        Assert.Equal(1, first.Disposed);
        Assert.True(first.Cancelled);
    }

    [Fact]
    public async Task DisposeFromAnotherThreadDuringSwap_LeavesNoLiveTimer()
    {
        var first = new FakeScheduler();
        var second = new FakeScheduler();
        var follower = Follower(Git("a", first));
        using var run = follower.Start();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _next = new GitSyncPlan("b", "git", () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(Guard));
            return second;
        }, Block, null);

        _file.Write("x");
        await _clock.Tick();
        await _clock.Release();
        await entered.Task.WaitAsync(Guard);
        var dispose = Task.Run(follower.Dispose);
        // Dispose waits for the swap
        await Assert.ThrowsAsync<TimeoutException>(() => dispose.WaitAsync(TimeSpan.FromMilliseconds(200)));
        release.Set();
        await dispose.WaitAsync(Guard);
        await run!.Completion.WaitAsync(Guard);

        Assert.True(second.Cancelled);
        Assert.Equal(1, second.Disposed);
        Assert.True(first.Cancelled);
        Assert.Equal(1, first.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteStartingDuringTheLoad_IsNotApplied(bool loadFails)
    {
        var first = new FakeScheduler();
        var second = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Git("b", second);
        _loadError = loadFails ? new InvalidDataException("half") : null;
        _duringLoad = () => _file.Write("x, and more");

        await Change("x");

        Assert.Equal(1, _loads);
        Assert.False(first.Cancelled);
        Assert.Equal(0, second.Started);
        Assert.Empty(Lines());

        _duringLoad = null;
        _loadError = null;
        await _clock.Tick();
        await _clock.Tick();

        Assert.Equal(2, _loads);
        Assert.Equal(1, second.Started);
    }

    [Fact]
    public async Task IntervalZero_NotTreatedAsStopped()
    {
        var first = new FakeScheduler { NoRun = true };
        var second = new FakeScheduler();
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        _next = Git("a", second);

        await Change("x");

        Assert.Equal(0, first.Disposed);
        Assert.Equal(0, second.Started);
    }

    [GitFact]
    public async Task A_config_change_during_a_held_session_run_cancels_it_and_closes_the_connection()
    {
        using var now = new NowRig();
        await now.InitAsync();
        using var runner = now.Runner();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cycles = 0;
        runner.RunCycle = async ct =>
        {
            Interlocked.Increment(ref cycles);
            held.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return RunnerOutcomes.ZeroDone();
        };
        var scheduler = new SignallingScheduler(new GitSyncScheduler(runner, 0));
        using var follower = Follower(new GitSyncPlan("a", "git", () => scheduler, Block, null));
        using var run = follower.Start();
        IGitSessionRunner session = runner;
        var pull = session.StartOrJoin(GitSyncRunMode.PullOnly, out _);
        await held.Task.WaitAsync(Guard);
        var followUp = session.RunAfter(pull, onlyIfDone: false);
        Assert.True(runner.ConnectionOpen);
        _next = Local("local");

        await Change("x");
        await scheduler.DisposedTask.WaitAsync(Guard);

        Assert.True((await pull.WaitAsync(Guard)).Ending.IsCancelled);
        Assert.Null(await followUp.WaitAsync(Guard));
        Assert.False(runner.ConnectionOpen);
        Assert.Equal(1, Volatile.Read(ref cycles));
        Assert.True((await session.StartOrJoin(GitSyncRunMode.Full, out _).WaitAsync(Guard)).Ending.IsCancelled);
        Assert.Equal(1, Volatile.Read(ref cycles));
    }

    [Fact]
    public async Task Review_IsTheCurrentSchedulers_AndNullWithoutOne()
    {
        var review = new FakeReview();
        var first = new FakeScheduler { Review = review };
        using var follower = Follower(Git("a", first));
        using var run = follower.Start();
        Assert.Same(review, ((IGitSyncScheduler)follower).Review);

        _next = Local("local");
        await Change("x");

        Assert.Null(((IGitSyncScheduler)follower).Review);
    }

    [Fact]
    public async Task Problem_FollowsThePublishedPlan()
    {
        using var follower = Follower(Failed("a", "no remote"));
        using var run = follower.Start();
        Assert.Equal("no remote", follower.Problem);

        _next = Git("b", new FakeScheduler());
        await Change("x");
        Assert.Null(follower.Problem);

        _next = Failed("c", "bad branch");
        await Change("y");
        Assert.Equal("bad branch", follower.Problem);
    }

    private sealed class FakeReview : IGitReview
    {
        public ReviewListing List() => new([], null);

        public Task<ReviewOutcome> AnswerAsync(ReviewAnswer answer, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A real scheduler, with a signal for its disposal.</summary>
    private sealed class SignallingScheduler(GitSyncScheduler inner) : IGitSyncScheduler
    {
        private readonly TaskCompletionSource _disposedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DisposedTask => _disposedSignal.Task;

        public Task Completion => inner.Completion;

        public GitSyncSchedulerRun? Start() => inner.Start();

        public void Cancel() => inner.Cancel();

        public void Dispose()
        {
            inner.Dispose();
            _disposedSignal.TrySetResult();
        }
    }

    /// <summary>A check delay the test releases one at a time; the shutdown wait (no token) never ends on its own.</summary>
    private sealed class CheckClock
    {
        private readonly Channel<TaskCompletionSource> _waiting = Channel.CreateUnbounded<TaskCompletionSource>();
        private TaskCompletionSource? _current;

        public ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public List<TimeSpan> ShutdownDelays { get; } = [];

        public Task Delay(TimeSpan t, CancellationToken c)
        {
            if (!c.CanBeCanceled)
            {
                ShutdownDelays.Add(t);
                return new TaskCompletionSource().Task;
            }

            Delays.Enqueue(t);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            c.Register(() => tcs.TrySetCanceled(c));
            _waiting.Writer.TryWrite(tcs);
            return tcs.Task;
        }

        /// <summary>Waits until the loop is in its delay.</summary>
        public async Task Arrived() => _current ??= await _waiting.Reader.ReadAsync().AsTask().WaitAsync(Guard);

        /// <summary>Lets one check run, without waiting for it to end.</summary>
        public async Task Release()
        {
            await Arrived();
            var current = _current!;
            _current = null;
            current.TrySetResult();
        }

        /// <summary>Runs one check and waits until the loop is back in its delay.</summary>
        public async Task Tick()
        {
            await Release();
            await Arrived();
        }
    }

    private sealed class FakeScheduler : IGitSyncScheduler
    {
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private GitSyncSchedulerRun? _run;

        /// <summary>False: the run stays busy after a cancel until <see cref="Stop"/>.</summary>
        public bool EndsOnCancel { get; init; } = true;

        /// <summary>Interval 0: <see cref="Start"/> gives no run.</summary>
        public bool NoRun { get; init; }

        public int Started { get; private set; }

        public int Disposed { get; private set; }

        public Task DisposedTask => _disposedSignal.Task;

        public IGitReview? Review { get; init; }

        public bool Cancelled => _run?.Token.IsCancellationRequested ?? false;

        public Task Completion => _run?.Completion ?? Task.CompletedTask;

        public GitSyncSchedulerRun? Start()
        {
            Started++;
            if (NoRun)
                return null;
            var cts = new CancellationTokenSource();
            if (EndsOnCancel)
                cts.Token.Register(() => _end.TrySetResult());
            return _run = new GitSyncSchedulerRun(_end.Task, cts, (_, _) => Task.CompletedTask);
        }

        public int CancelCalls { get; private set; }

        public void Cancel() => CancelCalls++;

        public void Stop() => _end.TrySetResult();

        public void Dispose()
        {
            Disposed++;
            _run?.Cancel();
            _disposedSignal.TrySetResult();
        }
    }
}

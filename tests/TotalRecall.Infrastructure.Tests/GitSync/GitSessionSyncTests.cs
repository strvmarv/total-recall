using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;
using static TotalRecall.Core.SyncEta;
using GitConfig = TotalRecall.Core.Config.GitSyncConfig;
using SessionStart = TotalRecall.Core.Config.GitSessionStart;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// #184: the session coordinator. The runner, the reader, the clock and the delay are fakes, so no test waits real time:
/// a poll delay completes at once and moves the clock, the hold's long delay ends only when the test ends it.
/// </summary>
public sealed class GitSessionSyncTests
{
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private const string NetworkError = "2026-12-26T11:55:00.000Z fetch Network: no route to host";

    private static GitSyncRunResult Result(SyncRunner.RunEnding ending, CycleOutcome? cycle = null) =>
        new(ending, null, null, cycle, null);

    private static GitSyncRunResult Done() => Result(SyncRunner.RunEnding.Done, RunnerOutcomes.ZeroDone());

    private static GitSyncRunResult Failed() =>
        Result(SyncRunner.RunEnding.NewFailed("apply", "Sqlite", "apply Sqlite: disk full"));

    private static GitSyncRunResult Paused() => Result(SyncRunner.RunEnding.NewSkipped("offline: waiting"));

    private static TaskCompletionSource<GitSyncRunResult> Pending() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Runner : IGitSessionRunner
    {
        /// <summary>What the next StartOrJoin calls return; the last one repeats.</summary>
        public Queue<(Task<GitSyncRunResult> Run, bool Joined)> Next { get; } = new();
        public List<GitSyncRunMode> Starts { get; } = [];
        public List<bool> Afters { get; } = [];
        public List<bool> Removals { get; } = [];
        public ApplyPacing? Held { get; private set; }
        public int Holds { get; private set; }
        public SyncProgressSnapshot Snapshot { get; set; } = new(SyncPhase.Idle, 0, 0, 0, DateTimeOffset.MinValue);
        public Func<SyncProgressSnapshot>? ReadSnapshot { get; set; }
        public Exception? Throws { get; set; }

        /// <summary>Completes when the cycle behind a run has started.</summary>
        public TaskCompletionSource CycleRan { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes with what RunAfter's task gives.</summary>
        public TaskCompletionSource<bool> AfterEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<GitSyncRunResult> CycleResult { get; set; } = Task.FromResult(Done());

        public TaskCompletionSource SecondStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>RunAfter gives null, as a retired runner does.</summary>
        public bool DropsCycles { get; set; }

        public void Returns(Task<GitSyncRunResult> run, bool joined = false) => Next.Enqueue((run, joined));

        public Task<GitSyncRunResult> StartOrJoin(GitSyncRunMode mode, out bool joined)
        {
            if (Throws is not null)
                throw Throws;
            Starts.Add(mode);
            if (Starts.Count == 2)
                SecondStart.TrySetResult();
            var next = Next.Count > 1 ? Next.Dequeue() : Next.Peek();
            joined = next.Joined;
            return next.Run;
        }

        public async Task<GitSyncRunResult?> RunAfter(Task<GitSyncRunResult> previous, bool onlyIfDone, bool removeDuplicates)
        {
            Afters.Add(onlyIfDone);
            Removals.Add(removeDuplicates);
            if (DropsCycles)
                return null;
            var before = await previous;
            if (onlyIfDone && !before.Ending.IsDone)
            {
                AfterEnded.TrySetResult(false);
                return null;
            }

            CycleRan.TrySetResult();
            var result = await CycleResult;
            AfterEnded.TrySetResult(true);
            return result;
        }

        public SyncProgressSnapshot Progress() => ReadSnapshot?.Invoke() ?? Snapshot;

        public void Hold(ApplyPacing? pacing)
        {
            Held = pacing;
            if (pacing is not null)
                Holds++;
        }
    }

    private sealed class Reader : ISessionSyncReader, IDisposable
    {
        public string? Line { get; set; }
        public List<string> Cleared { get; } = [];
        public bool Disposed { get; private set; }

        public SessionSyncReport Report { get; } = new(
            SyncReport.unreadable(FSharpOption<string>.None, FSharpOption<string>.None, "none"), [], "raw", SyncArrivals.empty);

        public string? LastErrorLine() => Line;

        public SessionSyncReport Read() => Report;

        public SyncReport.Block ReadBlock() => Report.Block;

        public void ClearArrivals(string readValue) => Cleared.Add(readValue);

        public void Dispose() => Disposed = true;
    }

    private sealed class Rig
    {
        public DateTimeOffset Now = T0;
        public Runner Runner { get; } = new();
        public Reader Reader { get; } = new();
        public StringWriter Errors { get; } = new();
        public List<TimeSpan> Polls { get; } = [];
        public List<TimeSpan> HoldDelays { get; } = [];
        private readonly TaskCompletionSource _holdElapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Called after each poll delay moved the clock.</summary>
        public Action<TimeSpan>? OnPoll { get; set; }

        public GitSessionSync Sync(SessionStart? mode = null, bool sessionEnd = true)
        {
            var d = TotalRecall.Core.Config.GitSyncSettings.defaults;
            var settings = new GitConfig(
                d.Remote, d.Branch, d.IntervalSeconds, mode ?? SessionStart.Blocking, d.SessionStartSoftSeconds,
                d.SessionStartMaxSeconds, d.SessionStartStallSeconds, sessionEnd, d.SessionEndSeconds,
                d.DeleteGuardPercent, d.Warnings, d.RemoteRejected);
            return new GitSessionSync(Runner, settings, Reader, () => Now, Delay, Errors);
        }

        public void ExpireHold() => _holdElapsed.TrySetResult();

        private Task Delay(TimeSpan span, CancellationToken ct)
        {
            if (span > TimeSpan.FromSeconds(1))
            {
                HoldDelays.Add(span);
                return _holdElapsed.Task.WaitAsync(ct);
            }

            Polls.Add(span);
            Now += span;
            OnPoll?.Invoke(Now - T0);
            return Task.CompletedTask;
        }
    }

    // ---- start: the wait budget ----

    [Fact]
    public async Task A_hung_run_ends_the_wait_at_the_stall_limit()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.InRange(start.Outcome.Seconds, 8, 9);
        Assert.Null(start.Outcome.Reason);
        Assert.Null(start.Outcome.EtaSeconds);
        Assert.Equal([GitSyncRunMode.PullOnly], rig.Runner.Starts);
        Assert.All(rig.Polls, p => Assert.True(p <= TimeSpan.FromMilliseconds(250)));
    }

    [Fact]
    public async Task A_progressing_run_ends_the_wait_at_the_ceiling_with_continuing_and_the_entries_left()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(
            SyncPhase.Apply, 3, 10, 0, rig.Now, SyncStep.ApplyEntries);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.InRange(start.Outcome.Seconds, 20, 21);
        Assert.Null(start.Outcome.Reason);
        Assert.Null(start.Outcome.EtaSeconds);
        Assert.Equal(7, start.Outcome.Remaining);
        Assert.Null(start.Outcome.Applied);
        Assert.True(start.WaitedPastSoft);
    }

    [Fact]
    public async Task An_apply_with_nothing_counted_yet_reports_no_entries_left()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(SyncPhase.Apply, 0, 0, 0, rig.Now);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.Null(start.Outcome.Remaining);
    }

    [Fact]
    public async Task Entries_still_being_read_are_not_reported_as_entries_left()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(SyncPhase.Apply, 3, 10, 0, rig.Now);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.Null(start.Outcome.Remaining);
    }

    // ---- start: the early hand-over ----

    // 3 of 10 in the first 10 seconds: 23.3 seconds are left at the soft limit
    [Theory]
    [InlineData(SyncPhase.Apply, SyncStep.ApplyEntries, "many changes", 7L)]
    [InlineData(SyncPhase.Fetch, SyncStep.Download, "slow connection", null)]
    public async Task A_step_that_cannot_end_in_time_is_handed_over_at_the_soft_limit(
        SyncPhase phase, SyncStep step, string reason, long? remaining)
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(phase, 3, 10, 0, rig.Now, step, 0, T0);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.Equal(10, start.Outcome.Seconds);
        Assert.Equal(reason, start.Outcome.Reason);
        Assert.Equal(24, start.Outcome.EtaSeconds);
        Assert.Equal(remaining, start.Outcome.Remaining);
        Assert.True(start.WaitedPastSoft);
        Assert.Equal(1, rig.Runner.Holds);
    }

    [Theory]
    // 5 seconds left at the soft limit: ends within the ceiling
    [InlineData(SyncPhase.Apply, SyncStep.ApplyEntries, 200, 300)]
    // no projection
    [InlineData(SyncPhase.Check, SyncStep.Uncounted, 0, 0)]
    // counts of a step that is not projected
    [InlineData(SyncPhase.Apply, SyncStep.Uncounted, 3, 10)]
    public async Task A_wait_with_no_reason_to_hand_over_goes_on_past_the_soft_limit(
        SyncPhase phase, SyncStep step, long done, long total)
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(phase, done, total, 0, rig.Now, step, 0, T0);
        rig.OnPoll = elapsed =>
        {
            if (elapsed >= TimeSpan.FromSeconds(12))
                run.TrySetResult(Done());
        };

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("done", start.Outcome.State);
        Assert.Equal(12, start.Outcome.Seconds);
        Assert.Null(start.Outcome.EtaSeconds);
    }

    // ---- start: the progress messages ----

    [Theory]
    [InlineData(1.5, new int[0])]
    [InlineData(7.0, new[] { 2, 4, 6 })]
    public async Task A_message_goes_out_every_two_seconds_of_the_wait(double endsAfter, int[] at)
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(
            SyncPhase.Fetch, 3, 10, 2048, rig.Now, SyncStep.Download, 0, T0);
        rig.OnPoll = elapsed =>
        {
            if (elapsed >= TimeSpan.FromSeconds(endsAfter))
                run.TrySetResult(Done());
        };
        var messages = new List<(DateTimeOffset At, string Text)>();

        using var start = await rig.Sync().StartAsync(default, text => messages.Add((rig.Now, text)));

        Assert.Equal("done", start.Outcome.State);
        Assert.Equal(
            at.Select(s => (T0.AddSeconds(s), SyncEta.message(
                SyncActivity.Fetching, SyncStep.Download, 3, 10, 2048, SyncEta.secondsLeft(3, 10, 0, TimeSpan.FromSeconds(s))))),
            messages);
    }

    [Theory]
    [InlineData(SyncPhase.Idle, SyncActivity.Starting)]
    [InlineData(SyncPhase.Lock, SyncActivity.Waiting)]
    [InlineData(SyncPhase.Check, SyncActivity.Checking)]
    [InlineData(SyncPhase.Fetch, SyncActivity.Fetching)]
    [InlineData(SyncPhase.Apply, SyncActivity.Applying)]
    [InlineData(SyncPhase.Send, SyncActivity.Sending)]
    public async Task A_message_says_what_the_phase_does(SyncPhase phase, SyncActivity activity)
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(phase, 0, 0, 0, rig.Now);
        rig.OnPoll = elapsed =>
        {
            if (elapsed >= TimeSpan.FromSeconds(3))
                run.TrySetResult(Done());
        };
        var messages = new List<string>();

        using var start = await rig.Sync().StartAsync(default, messages.Add);

        Assert.Equal([SyncEta.message(activity, SyncStep.Uncounted, 0, 0, 0, null)], messages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_that_does_not_wait_sends_no_message(bool off)
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        var messages = new List<string>();

        using var start = await rig.Sync(off ? SessionStart.Off : SessionStart.Background)
            .StartAsync(default, messages.Add);

        Assert.Empty(messages);
    }

    [Fact]
    public async Task A_throwing_progress_action_changes_nothing()
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(SyncPhase.Fetch, 0, 0, 0, rig.Now);
        rig.OnPoll = elapsed =>
        {
            if (elapsed >= TimeSpan.FromSeconds(7))
                run.TrySetResult(Done());
        };
        var calls = 0;

        using var start = await rig.Sync().StartAsync(default, _ =>
        {
            calls++;
            throw new InvalidOperationException("closed");
        });

        Assert.Equal(new SessionSyncOutcome("done", null, 7, 0, null, null), start.Outcome);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task A_lock_wait_does_not_stall_and_ends_busy_when_the_run_says_so()
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task);
        rig.Runner.Snapshot = new SyncProgressSnapshot(SyncPhase.Lock, 0, 0, 0, T0);
        rig.OnPoll = elapsed =>
        {
            if (elapsed >= TimeSpan.FromSeconds(12))
                run.TrySetResult(Result(SyncRunner.RunEnding.NewBusy("another process holds the lock")));
        };

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("busy", start.Outcome.State);
        Assert.Equal("another process holds the lock", start.Outcome.Reason);
        Assert.InRange(start.Outcome.Seconds, 12, 13);
        Assert.Null(start.Outcome.Remaining);
    }

    [Fact]
    public async Task A_wait_of_ten_seconds_is_past_the_soft_limit_and_a_shorter_one_is_not()
    {
        foreach (var (seconds, past) in new[] { (10.0, true), (9.0, false) })
        {
            var rig = new Rig();
            var run = Pending();
            rig.Runner.Returns(run.Task);
            rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(SyncPhase.Fetch, 0, 0, 0, rig.Now);
            rig.OnPoll = elapsed =>
            {
                if (elapsed >= TimeSpan.FromSeconds(seconds))
                    run.TrySetResult(Done());
            };

            using var start = await rig.Sync().StartAsync(default);

            Assert.Equal("done", start.Outcome.State);
            Assert.Equal(past, start.WaitedPastSoft);
            Assert.Equal(0, start.Outcome.Applied);
        }
    }

    // ---- start: the hand-over ----

    [Fact]
    public async Task A_handed_over_pull_is_held_until_the_start_is_disposed()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);

        var start = await rig.Sync().StartAsync(default);
        var held = rig.Runner.Held!(default);

        Assert.False(held.IsCompleted);
        Assert.Equal([TimeSpan.FromSeconds(120)], rig.HoldDelays);
        start.Dispose();
        await held.WaitAsync(Safety);
        Assert.Null(rig.Runner.Held);
    }

    [Fact]
    public async Task The_hold_ends_after_120_seconds_and_later_entries_do_not_wait()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        using var start = await rig.Sync().StartAsync(default);
        var pacing = rig.Runner.Held!;
        var held = pacing(default);
        Assert.False(held.IsCompleted);

        rig.ExpireHold();
        await held.WaitAsync(Safety);

        Assert.True(pacing(default).IsCompletedSuccessfully);
        Assert.Single(rig.HoldDelays);
    }

    [Fact]
    public async Task The_hold_ends_at_once_when_the_request_token_is_cancelled()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        using var cts = new CancellationTokenSource();
        using var start = await rig.Sync().StartAsync(cts.Token);
        var held = rig.Runner.Held!(default);

        cts.Cancel();

        await held.WaitAsync(Safety);
    }

    [Fact]
    public async Task The_hold_ends_for_a_run_whose_own_token_is_cancelled()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        using var start = await rig.Sync().StartAsync(default);
        using var run = new CancellationTokenSource();
        var held = rig.Runner.Held!(run.Token);

        run.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(Safety));
    }

    [Fact]
    public async Task No_follow_up_is_asked_for_before_the_start_is_disposed_and_one_after_a_done_pull()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Done()));

        var start = await rig.Sync().StartAsync(default);
        Assert.Empty(rig.Runner.Afters);
        start.Dispose();
        start.Dispose();

        Assert.Equal([true], rig.Runner.Afters);
        Assert.True(rig.Runner.CycleRan.Task.IsCompleted);
        Assert.Equal(0, rig.Runner.Holds);
    }

    [Fact]
    public async Task No_follow_up_cycle_runs_after_a_failed_pull()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Failed()));

        var start = await rig.Sync().StartAsync(default);
        start.Dispose();

        Assert.False(await rig.Runner.AfterEnded.Task.WaitAsync(Safety));
        Assert.Equal("failed", start.Outcome.State);
        Assert.Equal("apply Sqlite: disk full", start.Outcome.Reason);
        Assert.Null(start.Outcome.Applied);
    }

    [Fact]
    public async Task Mode_off_runs_nothing_and_still_reports_the_prior_error()
    {
        var rig = new Rig();
        rig.Reader.Line = NetworkError;

        var start = await rig.Sync(SessionStart.Off).StartAsync(default);
        start.Dispose();

        Assert.Equal("off", start.Outcome.State);
        Assert.Equal(NetworkError, start.Outcome.PriorError);
        Assert.False(start.WaitedPastSoft);
        Assert.Empty(rig.Runner.Starts);
        Assert.Empty(rig.Runner.Afters);
    }

    [Fact]
    public async Task Background_mode_hands_over_without_waiting()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);

        using var start = await rig.Sync(SessionStart.Background).StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.Null(start.Outcome.Reason);
        Assert.Null(start.Outcome.EtaSeconds);
        Assert.Empty(rig.Polls);
        Assert.Equal(1, rig.Runner.Holds);
    }

    [Fact]
    public async Task A_recent_network_error_does_not_wait()
    {
        var rig = new Rig();
        rig.Reader.Line = NetworkError;
        rig.Runner.Returns(Pending().Task);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.Empty(rig.Polls);
    }

    [Fact]
    public async Task A_run_that_has_already_ended_is_reported_in_background_mode()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Result(SyncRunner.RunEnding.NewNotJoined("never joined"))));

        using var start = await rig.Sync(SessionStart.Background).StartAsync(default);

        Assert.Equal("not-joined", start.Outcome.State);
        Assert.Equal("never joined", start.Outcome.Reason);
        Assert.Equal(0, rig.Runner.Holds);
    }

    [Fact]
    public async Task A_joined_run_that_ends_paused_starts_a_pull()
    {
        var rig = new Rig();
        var timer = Pending();
        var pull = Pending();
        rig.Runner.Returns(timer.Task, joined: true);
        rig.Runner.Returns(pull.Task);
        rig.OnPoll = elapsed =>
        {
            timer.TrySetResult(Paused());
            if (elapsed >= TimeSpan.FromSeconds(1))
                pull.TrySetResult(Done());
        };

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("done", start.Outcome.State);
        Assert.Equal([GitSyncRunMode.PullOnly, GitSyncRunMode.PullOnly], rig.Runner.Starts);
    }

    [Fact]
    public async Task A_completed_paused_joined_run_starts_a_pull_after_a_network_error()
    {
        var rig = new Rig();
        rig.Reader.Line = NetworkError;
        rig.Runner.Returns(Task.FromResult(Paused()), joined: true);
        rig.Runner.Returns(Pending().Task);

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("continuing", start.Outcome.State);
        Assert.Equal(2, rig.Runner.Starts.Count);
    }

    [Fact]
    public async Task A_handed_over_joined_run_that_ends_paused_is_followed_by_a_held_pull_and_its_follow_up()
    {
        var rig = new Rig();
        var timer = Pending();
        var pull = Pending();
        rig.Runner.Returns(timer.Task, joined: true);
        rig.Runner.Returns(pull.Task);

        var start = await rig.Sync(SessionStart.Background).StartAsync(default);
        Assert.Equal("continuing", start.Outcome.State);
        Assert.Single(rig.Runner.Starts);

        timer.SetResult(Paused());
        await rig.Runner.SecondStart.Task.WaitAsync(Safety);

        Assert.Equal([GitSyncRunMode.PullOnly, GitSyncRunMode.PullOnly], rig.Runner.Starts);
        Assert.NotNull(rig.Runner.Held);
        start.Dispose();
        Assert.Null(rig.Runner.Held);
        Assert.False(rig.Runner.CycleRan.Task.IsCompleted);
        pull.SetResult(Done());
        Assert.True(await rig.Runner.AfterEnded.Task.WaitAsync(Safety));
    }

    [Fact]
    public async Task A_cancel_of_the_request_during_the_start_wait_throws_and_holds_nothing()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task);
        using var cts = new CancellationTokenSource();
        rig.OnPoll = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Sync().StartAsync(cts.Token));

        Assert.Equal(0, rig.Runner.Holds);
        Assert.Empty(rig.Runner.Afters);
    }

    [Fact]
    public async Task A_cancel_of_the_request_during_the_end_wait_throws_and_the_cycle_stays_requested()
    {
        var rig = new Rig();
        rig.Runner.Returns(Pending().Task, joined: true);
        using var cts = new CancellationTokenSource();
        rig.OnPoll = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Sync().EndAsync(waitAllowed: true, cts.Token));

        Assert.Equal([false], rig.Runner.Afters);
    }

    [Fact]
    public async Task End_whose_cycle_never_started_is_skipped()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Done()), joined: true);
        rig.Runner.DropsCycles = true;

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("skipped", outcome.State);
        Assert.Equal("the sync settings changed", outcome.Reason);
    }

    [Fact]
    public async Task A_cancelled_run_is_skipped_because_the_settings_changed()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Result(SyncRunner.RunEnding.Cancelled)));

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("skipped", start.Outcome.State);
        Assert.Equal("the sync settings changed", start.Outcome.Reason);
    }

    [Fact]
    public async Task A_throwing_runner_gives_failed_and_the_call_succeeds()
    {
        var rig = new Rig();
        rig.Runner.Throws = new InvalidOperationException("no runner");

        var start = await rig.Sync().StartAsync(default);
        start.Dispose();

        Assert.Equal("failed", start.Outcome.State);
        Assert.Equal("no runner", start.Outcome.Reason);
        Assert.Empty(rig.Runner.Afters);
        Assert.Contains("InvalidOperationException: no runner", rig.Errors.ToString());
    }

    [Fact]
    public async Task The_prior_error_is_the_one_read_before_the_run()
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task);
        rig.Reader.Line = "2026-12-26T09:00:00.000Z push Failed: rejected\u0007";
        rig.OnPoll = _ =>
        {
            rig.Reader.Line = null;
            run.TrySetResult(Done());
        };

        using var start = await rig.Sync().StartAsync(default);

        Assert.Equal("2026-12-26T09:00:00.000Z push Failed: rejected", start.Outcome.PriorError);
    }

    [Fact]
    public async Task A_second_start_during_a_run_reports_that_runs_ending_or_continuing()
    {
        var rig = new Rig();
        var run = Pending();
        rig.Runner.Returns(run.Task, joined: true);
        var sync = rig.Sync();

        using (var handedOver = await sync.StartAsync(default))
            Assert.Equal("continuing", handedOver.Outcome.State);

        rig.OnPoll = _ => run.TrySetResult(Done());
        using var joined = await sync.StartAsync(default);

        Assert.Equal("done", joined.Outcome.State);
    }

    // ---- end ----

    [Fact]
    public async Task End_awaits_a_held_run_and_then_runs_one_full_cycle()
    {
        var rig = new Rig();
        // continuations run inline: the cycle behind the held run has ended before the poll loop reads the fake clock again
        var held = new TaskCompletionSource<GitSyncRunResult>();
        rig.Runner.Returns(held.Task, joined: true);
        rig.OnPoll = _ => held.TrySetResult(Done());

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("done", outcome.State);
        Assert.Equal([GitSyncRunMode.Full], rig.Runner.Starts);
        Assert.Equal([false], rig.Runner.Afters);
    }

    [Fact]
    public async Task End_uses_its_own_run_when_none_was_under_way()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Done()));

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("done", outcome.State);
        Assert.Equal(0, outcome.Applied);
        Assert.Empty(rig.Runner.Afters);
    }

    [Fact]
    public async Task End_returns_after_its_limit_with_continuing_and_the_cycle_still_runs()
    {
        var rig = new Rig();
        var held = Pending();
        rig.Runner.Returns(held.Task, joined: true);
        rig.Runner.ReadSnapshot = () => new SyncProgressSnapshot(SyncPhase.Fetch, 0, 0, 0, rig.Now);

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("continuing", outcome.State);
        Assert.InRange(outcome.Seconds, 8, 9);
        Assert.False(rig.Runner.CycleRan.Task.IsCompleted);
        held.SetResult(Done());
        await rig.Runner.CycleRan.Task.WaitAsync(Safety);
    }

    [Fact]
    public async Task End_that_may_not_wait_returns_at_once_and_the_cycle_still_runs()
    {
        var rig = new Rig();
        var held = Pending();
        rig.Runner.Returns(held.Task, joined: true);

        var outcome = await rig.Sync().EndAsync(waitAllowed: false, default);

        Assert.Equal("continuing", outcome.State);
        Assert.Empty(rig.Polls);
        held.SetResult(Failed());
        await rig.Runner.CycleRan.Task.WaitAsync(Safety);
    }

    [Fact]
    public async Task End_after_a_recent_network_error_returns_at_once_and_the_cycle_still_runs()
    {
        var rig = new Rig();
        rig.Reader.Line = NetworkError;
        var held = Pending();
        rig.Runner.Returns(held.Task, joined: true);

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("continuing", outcome.State);
        Assert.Equal(NetworkError, outcome.PriorError);
        Assert.Empty(rig.Polls);
        held.SetResult(Done());
        await rig.Runner.CycleRan.Task.WaitAsync(Safety);
    }

    [Fact]
    public async Task End_with_session_end_off_runs_nothing()
    {
        var rig = new Rig();
        rig.Reader.Line = NetworkError;

        var outcome = await rig.Sync(sessionEnd: false).EndAsync(waitAllowed: true, default);

        Assert.Equal("off", outcome.State);
        Assert.Equal(NetworkError, outcome.PriorError);
        Assert.Empty(rig.Runner.Starts);
    }

    [Fact]
    public async Task End_whose_cycle_is_dropped_by_a_retired_runner_is_skipped()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Done()), joined: true);
        rig.Runner.CycleResult = Task.FromResult(Result(SyncRunner.RunEnding.Cancelled));

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("skipped", outcome.State);
        Assert.Equal("the sync settings changed", outcome.Reason);
    }

    [Fact]
    public async Task End_with_a_throwing_runner_is_failed()
    {
        var rig = new Rig();
        rig.Runner.Throws = new InvalidOperationException("no runner");

        var outcome = await rig.Sync().EndAsync(waitAllowed: true, default);

        Assert.Equal("failed", outcome.State);
    }

    // ---- report ----

    [Fact]
    public void The_report_is_the_readers_and_only_a_read_value_is_cleared()
    {
        var rig = new Rig();
        var sync = rig.Sync();

        Assert.Same(rig.Reader.Report, sync.ReadReport());
        sync.ClearArrivals(null);
        sync.ClearArrivals("raw");

        Assert.Equal(["raw"], rig.Reader.Cleared);
    }

    [Fact]
    public void Dispose_disposes_the_reader()
    {
        var rig = new Rig();

        rig.Sync().Dispose();

        Assert.True(rig.Reader.Disposed);
    }

    // ---- duplicate records (#424) ----

    [Fact]
    public async Task The_follow_up_after_a_start_keeps_duplicates_and_a_session_end_removes_them()
    {
        var rig = new Rig();
        rig.Runner.Returns(Task.FromResult(Done()));
        rig.Runner.Returns(Task.FromResult(Done()), joined: true);
        var sync = rig.Sync();

        (await sync.StartAsync(default)).Dispose();
        await sync.EndAsync(true, default);

        Assert.Equal([false, true], rig.Runner.Removals);
    }
}

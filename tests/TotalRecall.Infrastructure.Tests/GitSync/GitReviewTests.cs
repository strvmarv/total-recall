using System.Text.RegularExpressions;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The review seam of the <c>sync_review</c> tool (#185): <see cref="GitReview"/> runs one <see cref="ReviewService"/>
/// answer under the sync runner's gate. No git: the gate is held by a work of the test's own.
/// </summary>
public sealed class GitReviewTests : IDisposable
{
    private const string Id = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly ApplyRig _rig = new();
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var d in _owned)
            d.Dispose();
        _rig.Dispose();
        MsSqliteConnection.ClearAllPools();
    }

    private ReviewEnvironment Env(ApplyRig? rig = null, IEmbedder? embedder = null)
    {
        var r = rig ?? _rig;
        return ReviewServices.Env(r.Scan.DbPath, () => r.Now, embedder);
    }

    private (GitSyncRunner Runner, GitReview Review) Seam(ReviewEnvironment env, int stallSeconds = 30)
    {
        var runner = new GitSyncRunner(env, new GitSyncRunnerOptions(
            GitSyncRunnerLifetime.LongLived, TimeSpan.Zero, "test", Errors: TextWriter.Null));
        _owned.Add(runner);
        return (runner, new GitReview(runner, env, stallSeconds));
    }

    /// <summary>Holds the runner's gate until <paramref name="release"/> completes.</summary>
    private static Task<(ExclusiveState State, bool Value)> Hold(GitSyncRunner runner, TaskCompletionSource release) =>
        runner.TryExclusiveAsync(
            TimeSpan.Zero,
            async ct =>
            {
                await release.Task.WaitAsync(ct);
                return true;
            },
            default);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ReviewAnswer Answer(
        ReviewAction action, string? hash = null, string? kind = null, int? loser = null, string? text = null) =>
        new(action, Id, hash, kind, loser, text);

    // ---- arranging one item ---------------------------------------------------------------------------------------

    /// <summary>One item of the kind the action answers; the answer to give it.</summary>
    private static ReviewAnswer Arrange(ApplyRig r, ReviewAction action)
    {
        switch (action)
        {
            case ReviewAction.Accept:
            case ReviewAction.Restore:
                r.RemoteHold(Id);
                return Answer(action);
            case ReviewAction.Approve:
            case ReviewAction.Decline:
                Assert.IsType<EntryResult.Carried>(r.Apply(ApplyRig.Rec(Id, "Pin this.", sticky: true, writtenBy: "machine-a")));
                return Answer(action, SyncPin.shownHash("Pin this.", null, null), kind: "new-pin");
            default:
                Conflict(r);
                var hash = SyncConflict.shownHash(
                    FSharpOption<string>.Some("A local edit."), ListModule.OfSeq(new[] { "Their edit." }));
                return Answer(
                    action, hash, loser: action == ReviewAction.Swap ? 1 : null,
                    text: action == ReviewAction.Merge ? "Both edits." : null);
        }
    }

    /// <summary>A synced memory edited here (later than any record stamp, so it wins), then the other machine's edit pulled.</summary>
    private static void Conflict(ApplyRig r)
    {
        Assert.IsType<EntryResult.Carried>(r.Apply(ApplyRig.Rec(Id, "Use bun, not npm.", writtenBy: ApplyRig.OtherMachine)));
        r.Now = 1_800_000_000_000L;
        r.Scan.Store.Update(r.Entry(Id)!.Tier, ContentType.Memory, Id, new UpdateEntryOpts { Content = "A local edit." });
        r.RunScan();
        Assert.IsType<EntryResult.Carried>(
            r.Apply(ApplyRig.Rec(Id, "Their edit.", minute: 20, writtenBy: ApplyRig.OtherMachine)));
        Assert.NotNull(GitSyncReviews.ReadConflictItem(r.Scan.Connection, Id));
    }

    // the store stamps entries with the wall clock: the two rigs differ only there
    private static string Dump(ApplyRig r) => Regex.Replace(r.Full(), @"(?<!\d)1\d{12}(?!\d)", "T");

    private static Task<SetupResult> Direct(ReviewService service, ReviewAnswer a) => a.Action switch
    {
        ReviewAction.Accept => service.AcceptAsync(a.Id, a.RecordHash),
        ReviewAction.Restore => service.RestoreAsync(a.Id, a.RecordHash),
        ReviewAction.Approve => service.ApproveAsync(a.Id, a.Kind!, a.RecordHash),
        ReviewAction.Decline => service.DeclineAsync(a.Id, a.Kind!, a.RecordHash),
        ReviewAction.Keep => service.KeepAsync(a.Id, a.RecordHash),
        ReviewAction.Swap => service.SwapAsync(a.Id, a.RecordHash, a.Loser),
        _ => service.MergeAsync(a.Id, a.RecordHash, a.Text),
    };

    // ---- the answers ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ReviewAction.Accept)]
    [InlineData(ReviewAction.Restore)]
    [InlineData(ReviewAction.Approve)]
    [InlineData(ReviewAction.Decline)]
    [InlineData(ReviewAction.Keep)]
    [InlineData(ReviewAction.Swap)]
    [InlineData(ReviewAction.Merge)]
    public async Task Each_action_reaches_the_service(ReviewAction action)
    {
        using var other = new ApplyRig();
        var answer = Arrange(_rig, action);
        Arrange(other, action);
        Assert.Equal(Dump(other), Dump(_rig));

        using var service = new ReviewService(Env(other));
        var expected = await Direct(service, answer);
        var (_, review) = Seam(Env());
        var outcome = await review.AnswerAsync(answer, default);

        Assert.Equal(0, expected.ExitCode);
        Assert.Null(outcome.Refusal);
        Assert.Null(outcome.Message);
        Assert.Equal(expected.Lines, outcome.Lines);
        Assert.Equal(expected.Notes, outcome.Notes);
        Assert.Equal(Dump(other), Dump(_rig));
        MsSqliteConnection.ClearAllPools();
    }

    [Fact]
    public void List_GivesTheServicesItems()
    {
        _rig.RemoteHold(Id);
        var (_, review) = Seam(Env());
        using var service = new ReviewService(Env());

        var listing = review.List();

        Assert.Null(listing.Failed);
        Assert.Equal(service.List().Items, listing.Items);
    }

    [Fact]
    public async Task Stale_hash_is_refused_as_stale_item()
    {
        Arrange(_rig, ReviewAction.Keep);
        var (_, review) = Seam(Env());

        var outcome = await review.AnswerAsync(Answer(ReviewAction.Keep, "0000"), default);

        Assert.Equal(SyncSetup.refusalName(SyncSetup.Refusal.StaleItem), outcome.Refusal);
        Assert.Contains("now:", outcome.Message);
        Assert.Empty(outcome.Lines);
    }

    [Theory]
    [InlineData(ReviewAction.Accept)]
    [InlineData(ReviewAction.Restore)]
    public async Task Remote_held_delete_needs_no_hash_for_accept_or_restore(ReviewAction action)
    {
        _rig.RemoteHold(Id);
        var (_, review) = Seam(Env());

        var outcome = await review.AnswerAsync(Answer(action), default);

        Assert.Null(outcome.Refusal);
        Assert.Null(GitSyncReviews.ReadHeldItem(_rig.Scan.Connection, Id));
    }

    [Fact]
    public async Task Accept_after_a_local_edit_is_edited_locally()
    {
        _rig.RemoteHold(Id);
        _rig.Scan.Store.Update(Tier.Warm, ContentType.Memory, Id, new UpdateEntryOpts { Content = "A local edit." });
        var (_, review) = Seam(Env());

        var outcome = await review.AnswerAsync(Answer(ReviewAction.Accept), default);

        Assert.Equal(SyncSetup.refusalName(SyncSetup.Refusal.EditedLocally), outcome.Refusal);
        Assert.NotNull(_rig.Entry(Id));
    }

    // ---- the gate -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Busy_gate_refuses_with_retry_text()
    {
        _rig.RemoteHold(Id);
        var (runner, review) = Seam(Env(), stallSeconds: 0);
        var release = Signal();
        var held = Hold(runner, release);

        var outcome = await review.AnswerAsync(Answer(ReviewAction.Accept), default).WaitAsync(Guard);

        Assert.Equal(GitReview.Busy, outcome.Refusal);
        Assert.Equal(GitReview.BusyText, outcome.Message);
        Assert.NotNull(_rig.Entry(Id));
        release.SetResult();
        Assert.Equal(ExclusiveState.Ran, (await held.WaitAsync(Guard)).State);
    }

    [Fact]
    public async Task Answer_runs_when_the_run_ends_within_the_wait()
    {
        _rig.RemoteHold(Id);
        var (runner, review) = Seam(Env());
        var release = Signal();
        var held = Hold(runner, release);

        var answer = review.AnswerAsync(Answer(ReviewAction.Accept), default);
        Assert.False(answer.IsCompleted);
        release.SetResult();

        Assert.Null((await answer.WaitAsync(Guard)).Refusal);
        Assert.Null(_rig.Entry(Id));
        await held;
    }

    [Theory]
    [InlineData(3600, 10)]
    [InlineData(8, 8)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    public void WaitFor_caps_at_ten_seconds(int stall, int expected) =>
        Assert.Equal(TimeSpan.FromSeconds(expected), GitReview.WaitFor(stall));

    // ---- retirement -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Retire_during_the_lock_wait_answers_retired()
    {
        _rig.RemoteHold(Id);
        var env = Env();
        var paths = GitSyncPaths.ForDatabase(env.Setup.DatabasePath, env.Setup.CaseInsensitive);
        paths.EnsureCreated();
        using var held = await SyncLock.TryAcquireAsync(paths.LockPath, TimeSpan.Zero);
        Assert.NotNull(held);
        var (runner, review) = Seam(env);

        // returns at the lock wait's first delay
        var answer = review.AnswerAsync(Answer(ReviewAction.Accept), default);
        Assert.False(answer.IsCompleted);
        runner.Cancel();
        var outcome = await answer.WaitAsync(Guard);

        Assert.Equal(GitReview.Retired, outcome.Refusal);
        Assert.NotNull(_rig.Entry(Id));
    }

    [Fact]
    public async Task Cancelled_runner_answers_retired()
    {
        _rig.RemoteHold(Id);
        var (runner, review) = Seam(Env());
        runner.Cancel();

        var outcome = await review.AnswerAsync(Answer(ReviewAction.Accept), default);

        Assert.Equal(GitReview.Retired, outcome.Refusal);
        Assert.NotNull(_rig.Entry(Id));
    }

    [Fact]
    public async Task Cancel_while_waiting_for_the_gate_answers_retired()
    {
        _rig.RemoteHold(Id);
        var (runner, review) = Seam(Env());
        var release = Signal();
        var held = Hold(runner, release);

        var answer = review.AnswerAsync(Answer(ReviewAction.Accept), default);
        runner.Cancel();

        Assert.Equal(GitReview.Retired, (await answer.WaitAsync(Guard)).Refusal);
        await held.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_cancel_by_the_caller_is_not_an_outcome()
    {
        _rig.RemoteHold(Id);
        var (runner, review) = Seam(Env());
        var release = Signal();
        var held = Hold(runner, release);
        using var cts = new CancellationTokenSource();

        var answer = review.AnswerAsync(Answer(ReviewAction.Accept), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer.WaitAsync(Guard));
        release.SetResult();
        await held.WaitAsync(Guard);
        await runner.Idle.WaitAsync(Guard);
    }

    [Fact]
    public async Task Idle_waits_for_an_answer_inside_the_embedder()
    {
        var answer = Arrange(_rig, ReviewAction.Merge);
        var embedder = new GatedEmbedder();
        var (runner, review) = Seam(Env(embedder: embedder));

        var running = Task.Run(() => review.AnswerAsync(answer, default));
        try
        {
            await embedder.Entered.Task.WaitAsync(Guard);
            runner.Cancel();
            var idle = runner.Idle;
            Assert.False(idle.IsCompleted);
            embedder.Release.Set();

            var outcome = await running.WaitAsync(Guard);
            Assert.True(outcome.Refusal is null or GitReview.Retired, outcome.Refusal);
            await idle.WaitAsync(Guard);
        }
        finally
        {
            embedder.Release.Set();
        }
    }

    [Fact]
    public async Task A_cancel_by_the_caller_during_the_answer_is_not_retired()
    {
        var answer = Arrange(_rig, ReviewAction.Merge);
        var embedder = new GatedEmbedder();
        var (_, review) = Seam(Env(embedder: embedder));
        using var cts = new CancellationTokenSource();

        var running = Task.Run(() => review.AnswerAsync(answer, cts.Token));
        try
        {
            await embedder.Entered.Task.WaitAsync(Guard);
            cts.Cancel();
            embedder.Release.Set();

            try
            {
                Assert.NotEqual(GitReview.Retired, (await running.WaitAsync(Guard)).Refusal);
            }
            catch (OperationCanceledException)
            {
                // the cancel was seen inside the answer
            }
        }
        finally
        {
            embedder.Release.Set();
        }
    }

    private sealed class GatedEmbedder : IEmbedder
    {
        private readonly CountingEmbedder _inner = new();

        public TaskCompletionSource Entered { get; } = Signal();

        public ManualResetEventSlim Release { get; } = new();

        public EmbedderDescriptor Descriptor => _inner.Descriptor;

        public float[] Embed(string text)
        {
            Entered.TrySetResult();
            if (!Release.Wait(Guard))
                throw new TimeoutException("the test did not release the embedder");
            return _inner.Embed(text);
        }
    }
}

using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using static TotalRecall.Infrastructure.Tests.GitSync.ApplyRig;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>#183: the apply waits on <see cref="GitSyncApplier.Pacing"/> once at the top of every entry.</summary>
[Collection("process-environment")] // some tests redirect standard error
public sealed class GitSyncApplierPacingTests : IDisposable
{
    private const string A = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string B = "3f9c2a7e-0000-4000-8000-0000000000b2";
    private const string C = "3f9c2a7e-0000-4000-8000-0000000000c3";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly PullRig _rig = new();
    private readonly GitSyncApplier _applier;
    private readonly List<string> _entries = [];
    private readonly List<string> _transactions = [];
    private long _now = 1_780_000_000_000L;

    public GitSyncApplierPacingTests()
    {
        _applier = new GitSyncApplier(_rig.Client, _rig.Store, new CountingEmbedder(), new ApplyOptions(0), () => _now);
        _applier.BeforeEntry = _entries.Add;
        _applier.BeforeTransaction = _transactions.Add;
        _rig.Join();
        _rig.PutManifest();
        _rig.Commit("manifest");
        _rig.Clone();
    }

    public void Dispose() => _rig.Dispose();

    private void PushRecords(params string[] ids)
    {
        foreach (var id in ids)
            _rig.PutRecord(Rec(id, "Text of " + id + ".", minute: 10));
        _rig.Commit("records");
    }

    private async Task<FetchResult> Fetch() =>
        await _rig.Fetcher().FetchAsync() switch
        {
            FetchOutcome.Fetched f => f.Result,
            FetchOutcome.NothingNew n => n.Result,
            var other => throw new Xunit.Sdk.XunitException("the fetch did not succeed: " + other),
        };

    private ScanSummary Scan() => Assert.IsType<ScanOutcome.Done>(new GitSyncScanner(_rig.Connection, () => _now).Scan()).Summary;

    private async Task<ApplySummary> Summary(Task<ApplyOutcome> apply) =>
        Assert.IsType<ApplyOutcome.Done>(await apply.WaitAsync(Limit)).Summary;

    private bool Has(string id) =>
        new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Any(t => _rig.Store.Get(t, ContentType.Memory, id) is not null);

    private string? Last => _rig.Store.GetMeta(SyncIdentity.MetaKeys.LastSha);

    private static TaskCompletionSource Source() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A delegate that signals <paramref name="held"/> and then waits for <paramref name="release"/>, ignoring its token.</summary>
    private static ApplyPacing Hold(TaskCompletionSource held, TaskCompletionSource release) => _ =>
    {
        held.TrySetResult();
        return release.Task;
    };

    private static async Task<string> CaptureError(Func<Task> action)
    {
        var original = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            await action();
        }
        finally
        {
            Console.SetError(original);
        }
        return captured.ToString();
    }

    private static int Occurrences(string text, string part) => text.Split(part).Length - 1;

    [GitFact]
    public async Task Pacing_Null_ApplyIsUnchanged()
    {
        PushRecords(A, B);
        Assert.Null(_applier.Pacing);

        var summary = await Summary(_applier.ApplyAsync(await Fetch(), Scan()));

        Assert.Equal(2, summary.Inserted);
        Assert.True(summary.Complete);
        Assert.Equal(summary.Head, Last);
    }

    [GitFact]
    public async Task Pacing_Holds_NoEntryTouched_UntilReleased_ThenPassFinishes()
    {
        PushRecords(A, B);
        var held = Source();
        var release = Source();
        _applier.Pacing = Hold(held, release);
        var fetched = await Fetch();

        var apply = _applier.ApplyAsync(fetched, Scan());
        await held.Task.WaitAsync(Limit);
        await Task.Delay(200);

        Assert.False(apply.IsCompleted);
        Assert.Empty(_entries);
        Assert.Empty(_transactions);
        Assert.False(Has(A) || Has(B));

        release.SetResult();
        var summary = await Summary(apply);

        Assert.Equal(2, summary.Inserted);
        Assert.True(summary.Complete);
        Assert.Equal([A, B], _transactions);
    }

    [GitFact]
    public async Task Pacing_HeldThenTokenCancelled_EndsCancelled_RecordsNothingFurther()
    {
        PushRecords(A, B);
        var held = Source();
        using var cancel = new CancellationTokenSource();
        _applier.Pacing = ct =>
        {
            held.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };
        var fetched = await Fetch();

        var apply = _applier.ApplyAsync(fetched, Scan(), cancel.Token);
        await held.Task.WaitAsync(Limit);
        cancel.Cancel();
        var summary = await Summary(apply);

        Assert.False(summary.Complete);
        Assert.Empty(_entries);
        Assert.False(Has(A) || Has(B));
        Assert.Null(Last);
    }

    [GitFact]
    public async Task Pacing_NeverCompletes_AndTheRunTokenIsCancelled_DoesNotHang()
    {
        PushRecords(A);
        var held = Source();
        using var cancel = new CancellationTokenSource();
        _applier.Pacing = Hold(held, Source()); // never released, and deaf to the token
        var fetched = await Fetch();

        var apply = _applier.ApplyAsync(fetched, Scan(), cancel.Token);
        await held.Task.WaitAsync(Limit);
        cancel.Cancel();
        var outcome = await apply.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(Assert.IsType<ApplyOutcome.Done>(outcome).Summary.Complete);
        Assert.Empty(_entries);
    }

    [GitFact]
    public async Task Pacing_CancelsTheRunAndCompletes_AppliesNothing()
    {
        PushRecords(A, B);
        using var cancel = new CancellationTokenSource();
        _applier.Pacing = _ =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        };

        var summary = await Summary(_applier.ApplyAsync(await Fetch(), Scan(), cancel.Token));

        Assert.False(summary.Complete);
        Assert.Empty(_entries);
        Assert.False(Has(A) || Has(B));
        Assert.Null(Last);
    }

    [GitFact]
    public async Task HeldThenCancelled_ThroughTheCycle_EndsCancelled_RecordsNoLastOkOrLastError()
    {
        using var rig = new CycleRig();
        rig.Push.Seed(Rec("a1b2c3d4", "Use bun."));
        Assert.IsType<CycleOutcome.Done>(await rig.Run());
        rig.AddRecordOnRemote(Rec("c3d4e5f6", "Their text."));
        rig.Pull.Store.SetMeta(SyncIdentity.MetaKeys.LastError, "an old error");
        var lastOk = rig.LastOk;
        rig.Now += TimeSpan.FromMinutes(5);
        var held = Source();
        var release = Source();
        using var cancel = new CancellationTokenSource();

        var run = rig.Cycle().RunAsync(cancel.Token, new CycleRunOptions(Pacing: Hold(held, release)));
        await held.Task.WaitAsync(Limit);
        cancel.Cancel();

        Assert.IsType<CycleOutcome.Cancelled>(await run.WaitAsync(Limit));
        Assert.Equal(lastOk, rig.LastOk);
        Assert.Equal("an old error", rig.LastError);
    }

    [GitFact]
    public async Task Pacing_ThrowsOtherException_IsLoggedOncePerPass_AndPassContinues()
    {
        const string marker = "the hold broke 7c1f";
        PushRecords(A, B, C);
        var calls = 0;
        _applier.Pacing = async _ =>
        {
            calls++;
            if (calls > 1)
                await Task.Yield(); // the first call throws at once, the later ones fault their task
            throw new InvalidOperationException(marker);
        };
        var fetched = await Fetch();
        ApplySummary summary = null!;

        var error = await CaptureError(async () => summary = await Summary(_applier.ApplyAsync(fetched, Scan())));

        Assert.Equal(3, summary.Inserted);
        Assert.True(summary.Complete);
        Assert.Equal(3, calls);
        Assert.Equal(1, Occurrences(error, marker));
        Assert.Contains("[total-recall]", error);
    }

    [GitFact]
    public async Task Pacing_ThrowsOperationCanceled_WithTokenNotCancelled_IsLoggedAndPassContinues()
    {
        const string marker = "not the run 93ab";
        PushRecords(A, B);
        _applier.Pacing = _ => throw new OperationCanceledException(marker);
        var fetched = await Fetch();
        ApplySummary summary = null!;

        var error = await CaptureError(async () => summary = await Summary(_applier.ApplyAsync(fetched, Scan())));

        Assert.Equal(2, summary.Inserted);
        Assert.True(summary.Complete);
        Assert.Equal(1, Occurrences(error, marker));
    }

    [GitFact]
    public async Task Pacing_IsCalledForEveryIteration_IncludingOneWithoutATransaction()
    {
        _rig.PutText(SyncValidation.recordPath(B), "{ not a record");
        PushRecords(A); // B is accepted by the listing and invalid as a record: its iteration opens no transaction
        var calls = 0;
        _applier.Pacing = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };

        var summary = await Summary(_applier.ApplyAsync(await Fetch(), Scan()));

        Assert.Equal(2, calls);
        Assert.Equal([A], _transactions);
        Assert.Single(summary.Rejected);
    }
}

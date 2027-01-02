using System.Text.RegularExpressions;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;
using static TotalRecall.Infrastructure.Tests.GitSync.ApplyRig;

namespace TotalRecall.Infrastructure.Tests.GitSync;

internal sealed partial class CycleRig
{
    /// <summary>Like <see cref="Cycle"/>, with a progress object.</summary>
    public GitSyncCycle CycleWithProgress(SyncProgress progress, CycleSettings? settings = null)
    {
        var cycle = new GitSyncCycle(
            Pull.Client, Pull.Guard, Pull.Store, Push.Embedder, Pull.Paths, settings ?? Settings(), () => Now, () => Push.Now, progress);
        cycle.OnStep = Steps.Add;
        cycle.ConfigureApplier = ConfigureApplier;
        return cycle;
    }
}

/// <summary>#183: the run options of a cycle (pull only) and the progress it reports.</summary>
[Collection("process-environment")]
public sealed class GitSyncCyclePullOnlyTests : IDisposable
{
    private const string A = "a1b2c3d4";
    private const string B = "b2c3d4e5";
    private const string C = "c3d4e5f6";

    private static readonly CycleRunOptions PullOnly = new(PushAllowed: false);

    private readonly CycleRig _rig = new();
    private DateTimeOffset _clock = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public void Dispose() => _rig.Dispose();

    private static CycleSummary Done(CycleOutcome outcome) => Assert.IsType<CycleOutcome.Done>(outcome).Summary;

    private bool StoreHas(string id) =>
        _rig.Pull.Store.Get(Tier.Warm, ContentType.Memory, id) is not null
        || _rig.Pull.Store.Get(Tier.Hot, ContentType.Memory, id) is not null
        || _rig.Pull.Store.Get(Tier.Cold, ContentType.Memory, id) is not null;

    private Task<CycleOutcome> RunPullOnly(CancellationToken ct = default) => _rig.Cycle().RunAsync(ct, PullOnly);

    /// <summary>A clock that moves on at every reading.</summary>
    private DateTimeOffset Tick() => _clock += TimeSpan.FromSeconds(5);

    // ---- pull only ----

    [GitFact]
    public async Task PullOnly_AppliesRemoteChanges_PushesNothing_PushSkippedIsPullOnly_RemoteUnchanged()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        _rig.AddRecordOnRemote(Rec(C, "Their text."));
        _rig.Push.AddMemory(Tier.Warm, B, "My own text.");
        var head = _rig.Push.Remote_Head();
        var pushes = _rig.PushCalls();

        var summary = Done(await RunPullOnly());

        Assert.True(StoreHas(C));
        Assert.True(summary.Apply!.Complete);
        Assert.Equal("pull-only", summary.PushSkipped);
        Assert.Null(summary.Push);
        Assert.Equal(pushes, _rig.PushCalls());
        Assert.Equal(head, _rig.Push.Remote_Head());
    }

    [GitFact]
    public async Task FullCycleAfterPullOnly_PushesTheLocalChange()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        _rig.Push.AddMemory(Tier.Warm, B, "My own text.");
        Done(await RunPullOnly());
        Assert.Equal(0, _rig.PushCalls());

        var summary = Done(await _rig.Run());

        Assert.Null(summary.PushSkipped);
        Assert.Equal(1, _rig.PushCalls());
        Assert.Contains("My own text.", _rig.Push.RemoteFile(SyncValidation.recordPath(B)));
    }

    [GitFact]
    public async Task PullOnly_Incomplete_StillReportsPullOnly()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        _rig.AddRecordOnRemote(Rec(C, "Their text."));
        _rig.ConfigureApplier = a => a.BeforeTransaction = id =>
        {
            if (id == C)
                _rig.Push.AddMemory(Tier.Warm, C, "My own text.");
        };

        var summary = Done(await RunPullOnly());

        Assert.False(summary.Apply!.Complete);
        Assert.Equal("pull-only", summary.PushSkipped);
    }

    [GitFact]
    public async Task PullOnly_RecordsLastOk_AsADoneCycleDoes()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        _rig.Pull.Store.SetMeta(SyncIdentity.MetaKeys.LastError, "an old error");

        Done(await RunPullOnly());

        Assert.Equal(SyncCycle.okValue(_rig.Now), _rig.LastOk);
        Assert.Null(_rig.LastError);
    }

    [GitFact]
    public async Task Default_RunAsync_IsUnchanged()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        _rig.Push.AddMemory(Tier.Warm, B, "My own text.");

        var summary = Done(await _rig.Run());

        Assert.Null(summary.PushSkipped);
        Assert.NotNull(summary.Push);
        Assert.Equal(1, _rig.PushCalls());
    }

    [GitFact]
    public async Task PullOnly_RetriedAfterADamagedClone_StillPushesNothing()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        _rig.Push.AddMemory(Tier.Warm, B, "My own text.");
        var head = _rig.Push.Remote_Head();
        var pushes = _rig.PushCalls();
        // the clone looks sound until the fetch: it is moved aside there, and the run starts again from the scan
        _rig.FaultOnce(c => c.IsLsRemote, FaultingGitProcess.Failure(SyncGit.FailureKind.NotARepository, "fatal: not a git repository"));
        var progress = new SyncProgress(Tick);
        var atScan = new List<SyncPhase>();
        var cycle = _rig.CycleWithProgress(progress);
        cycle.OnStep = step =>
        {
            if (step == "scan")
                atScan.Add(progress.Snapshot().Phase);
        };

        var summary = Done(await cycle.RunAsync(default, PullOnly));

        Assert.NotNull(summary.SidelinedClone);
        Assert.Equal([SyncPhase.Check, SyncPhase.Check], atScan);
        Assert.Equal("pull-only", summary.PushSkipped);
        Assert.Null(summary.Push);
        Assert.Equal(pushes, _rig.PushCalls());
        Assert.Equal(head, _rig.Push.Remote_Head());
    }

    // ---- progress ----

    [GitFact]
    public async Task Progress_PhasesFollowTheSteps()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        var progress = new SyncProgress(Tick);
        var seen = new List<(string Where, SyncPhase Phase)>();
        void See(string where) => seen.Add((where, progress.Snapshot().Phase));
        _rig.Pull.Fault = c =>
        {
            if (c.IsFetch)
                See("fetching");
            return null;
        };
        _rig.ConfigureApplier = a => a.BeforeEntry = _ => See("applying");
        var cycle = _rig.CycleWithProgress(progress);
        cycle.OnStep = See;

        Done(await cycle.RunAsync());

        Assert.Contains(("lock", SyncPhase.Lock), seen);
        Assert.Contains(("identity", SyncPhase.Check), seen);
        Assert.Contains(("scan", SyncPhase.Check), seen);
        Assert.Contains(("fetching", SyncPhase.Fetch), seen);
        Assert.Contains(("applying", SyncPhase.Apply), seen);
        Assert.Equal(SyncPhase.Idle, progress.Snapshot().Phase);

        // and after a cancelled run
        using var cancel = new CancellationTokenSource();
        var cancelled = _rig.CycleWithProgress(progress);
        cancelled.OnStep = step =>
        {
            if (step == "fetch")
                cancel.Cancel();
        };

        Assert.IsType<CycleOutcome.Cancelled>(await cancelled.RunAsync(cancel.Token));
        Assert.Equal(SyncPhase.Idle, progress.Snapshot().Phase);
    }

    [GitFact]
    public async Task Progress_ReadsCheck_WhenADamagedCloneFoundByTheFetchIsReplaced()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        var faulted = false;
        var probed = false;
        _rig.Pull.Fault = c =>
        {
            if (c.IsLsRemote && !faulted)
            {
                faulted = true;
                return FaultingGitProcess.Failure(SyncGit.FailureKind.Other, "remote: internal server error");
            }
            if (c.IsRevParse && faulted && !probed)
            {
                probed = true;
                return new GitResult(1, [], "", null, TimeSpan.Zero); // the probe finds no commit: damage
            }
            return null;
        };
        var progress = new SyncProgress(Tick);
        SyncPhase? atTheMove = null;
        var cycle = _rig.CycleWithProgress(progress);
        cycle.MoveDirectory = (from, to) =>
        {
            atTheMove = progress.Snapshot().Phase;
            Directory.Move(from, to);
        };

        Done(await cycle.RunAsync());

        Assert.Equal(SyncPhase.Check, atTheMove);
    }

    /// <summary>Runs one cycle and returns the phases read once the pusher's push callback has run.</summary>
    private async Task<List<SyncPhase>> PhasesAtTheNetworkPush()
    {
        var progress = new SyncProgress(Tick);
        var seen = new List<SyncPhase>();
        var cycle = _rig.CycleWithProgress(progress);
        cycle.ConfigurePusher = pusher =>
        {
            var sending = pusher.Sending;
            pusher.Sending = () =>
            {
                sending?.Invoke();
                seen.Add(progress.Snapshot().Phase);
            };
        };
        Done(await cycle.RunAsync());
        return seen;
    }

    [GitFact]
    public async Task Progress_IsSend_AtTheNetworkPush()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        _rig.Push.AddMemory(Tier.Warm, B, "My own text.");

        Assert.Equal([SyncPhase.Send], await PhasesAtTheNetworkPush());
        Assert.Equal(1, _rig.PushCalls());
    }

    [GitFact]
    public async Task Progress_IsNeverSend_WithNothingToPush()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));

        Assert.Empty(await PhasesAtTheNetworkPush());
        Assert.Equal(0, _rig.PushCalls());
    }

    [GitFact]
    public async Task Progress_ReadsLock_WhileAnotherHandleHoldsTheLockFile()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        var progress = new SyncProgress(Tick);
        var atLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SyncPhase? atIdentity = null;
        var cycle = _rig.CycleWithProgress(progress, _rig.Settings(lockWait: TimeSpan.FromSeconds(60)));
        cycle.OnStep = step =>
        {
            if (step == "lock")
                atLock.TrySetResult();
            else if (step == "identity")
                atIdentity = progress.Snapshot().Phase;
        };

        Task<CycleOutcome> run;
        using (await _rig.HoldLock())
        {
            run = Task.Run(() => cycle.RunAsync());
            await atLock.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(300);
            Assert.False(run.IsCompleted);
            Assert.Equal(SyncPhase.Lock, progress.Snapshot().Phase);
        }

        Done(await run);
        Assert.Equal(SyncPhase.Check, atIdentity);
    }

    /// <summary>Puts a few hundred new files on the remote, enough for git to report its stages.</summary>
    private void AddManyObjectsOnRemote()
    {
        for (var i = 0; i < 300; i++)
            _rig.Pull.PutText($"extra/file-{i}.txt", $"file number {i}\n");
        _rig.Pull.Commit("many objects");
        _rig.Pull.Source.PushTo(_rig.Push.Remote.Path);
    }

    [GitFact]
    public async Task FetchProgress_Callback_ReceivesGitStderr_AndFeedsTheProgress()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        AddManyObjectsOnRemote();
        var progress = new SyncProgress(Tick);
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        var started = progress.Snapshot().LastProgressAt;
        var segments = new List<string>();
        var fetcher = new GitSyncFetcher(_rig.Pull.Client, _rig.Pull.Guard, _rig.Pull.Store, "main", segment =>
        {
            segments.Add(segment);
            progress.FetchLine(segment);
        });

        Assert.IsType<FetchOutcome.Fetched>(await fetcher.FetchAsync());

        var snapshot = progress.Snapshot();
        Assert.NotEmpty(segments);
        Assert.True(snapshot.Total > 0, "no counted line: " + string.Join(" | ", segments));
        Assert.Equal(snapshot.Total, snapshot.Done);
        Assert.True(snapshot.LastProgressAt > started);
        // git prints a size only after its throughput timer fires
        if (segments.Any(s => Regex.IsMatch(s, @"\), [\d.]+ (bytes|KiB|MiB)")))
            Assert.True(snapshot.BytesReceived > 0);
    }

    [GitFact]
    public async Task TheCycle_GivesGitsFetchOutput_ToItsProgress()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        AddManyObjectsOnRemote();
        var progress = new SyncProgress(Tick);
        SyncProgressSnapshot? afterFetch = null;
        var cycle = _rig.CycleWithProgress(progress);
        cycle.OnStep = step =>
        {
            if (step == "apply") // the step is named before the progress enters the apply
                afterFetch = progress.Snapshot();
        };

        Done(await cycle.RunAsync());

        Assert.Equal(SyncPhase.Fetch, afterFetch!.Value.Phase);
        Assert.True(afterFetch.Value.Total > 0);
        Assert.Equal(afterFetch.Value.Total, afterFetch.Value.Done);
    }

    [GitFact]
    public async Task NothingNew_RunsNoFetchCommand_AndPrintsNoProgress()
    {
        _rig.Push.Seed(Rec(A, "Use bun."));
        Done(await _rig.Run());
        var fetches = _rig.Pull.Count(c => c.IsFetch);
        var lines = new List<string>();

        var summary = Done(await _rig.CycleWithProgress(new SyncProgress(Tick, lines.Add)).RunAsync());

        Assert.True(summary.Fetch!.NothingNew);
        Assert.Equal(fetches, _rig.Pull.Count(c => c.IsFetch));
        Assert.Empty(lines);
    }
}

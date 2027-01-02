using TotalRecall.Infrastructure.GitSync;
using static TotalRecall.Core.SyncEta;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

public sealed class SyncProgressTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private DateTimeOffset _now = Start;
    private readonly List<(TimeSpan At, string Line)> _lines = [];

    private SyncProgress New() => new(() => _now, line => _lines.Add((_now - Start, line)));

    private void Advance(TimeSpan by) => _now += by;

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void Begin_Enter_Counted_Snapshot_ReportsPhaseCountsAndTime()
    {
        var progress = New();
        Assert.Equal(SyncPhase.Idle, progress.Snapshot().Phase);

        progress.Begin();
        Advance(Second);
        progress.Enter(SyncPhase.Apply, "applying entries");
        Advance(Second);
        progress.Counted(3, 10);

        Assert.Equal(
            new SyncProgressSnapshot(SyncPhase.Apply, 3, 10, 0, Start + Second + Second, FirstDone: 3, FirstAt: Start + Second + Second),
            progress.Snapshot());
    }

    [Fact]
    public void Enter_ResetsCounters_AndCountsAsProgress()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        progress.Counted(5, 9);
        progress.Bytes(100);
        Advance(Second);
        Assert.Equal(Start, progress.Snapshot().LastProgressAt);

        progress.Enter(SyncPhase.Apply, "reading records");

        Assert.Equal(new SyncProgressSnapshot(SyncPhase.Apply, 0, 0, 0, Start + Second), progress.Snapshot());
    }

    [Fact]
    public void End_ReturnsToIdle()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Apply, "applying entries");
        progress.Counted(2, 4);
        Advance(Second);

        progress.End();

        Assert.Equal(new SyncProgressSnapshot(SyncPhase.Idle, 0, 0, 0, Start + Second), progress.Snapshot());
    }

    [Fact]
    public void Lines_AreRateBounded_FirstOnlyAfterOneInterval_NoClosingLine()
    {
        var progress = New();
        var tick = TimeSpan.FromMilliseconds(100);
        progress.Begin();

        // A stage of 1 s prints nothing.
        progress.Enter(SyncPhase.Apply, "reading records");
        for (var i = 1; i <= 10; i++)
        {
            Advance(tick);
            progress.Counted(i, 10);
        }

        // A stage of 7 s prints at 2, 4 and 6 s after it began, and nothing when it ends.
        var began = _now - Start;
        progress.Enter(SyncPhase.Apply, "applying entries");
        for (var i = 1; i <= 70; i++)
        {
            Advance(tick);
            progress.Counted(i, 70);
        }
        progress.End();

        Assert.Equal(
            [
                (began + TimeSpan.FromSeconds(2), "applying entries 20/70"),
                (began + TimeSpan.FromSeconds(4), "applying entries 40/70"),
                (began + TimeSpan.FromSeconds(6), "applying entries 60/70"),
            ],
            _lines);
    }

    [Fact]
    public void Lines_OfTheFetchStage_CarryTheReceivedSize_AndStayOneStageAcrossGitStages()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        Advance(Second);
        progress.FetchLine("Receiving objects:  45% (9/20), 1.20 MiB | 3.40 MiB/s");
        Advance(Second);
        progress.FetchLine("Resolving deltas:  50% (3/6)");

        Assert.Equal(["fetching 3/6, 1.2 MiB"], _lines.Select(l => l.Line));
    }

    [Fact]
    public void Lines_WithoutATotal_AreNotPrinted()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        Advance(TimeSpan.FromSeconds(5));

        progress.FetchLine("remote: Enumerating objects: 181, done.");

        Assert.Empty(_lines);
    }

    [Fact]
    public void Report_ThatThrows_IsSwallowed()
    {
        var calls = 0;
        var progress = new SyncProgress(() => _now, _ => { calls++; throw new InvalidOperationException("boom"); });
        progress.Begin();
        progress.Enter(SyncPhase.Apply, "applying entries");
        Advance(TimeSpan.FromSeconds(2));

        progress.Counted(1, 2);

        Assert.Equal(1, calls);
        Assert.Equal(1, progress.Snapshot().Done);
    }

    [Fact]
    public void FetchLine_FeedsCountsAndBytes()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        Advance(Second);

        progress.FetchLine("Receiving objects:  45% (9/20), 1.20 MiB | 3.40 MiB/s");

        var snapshot = progress.Snapshot();
        Assert.Equal(9, snapshot.Done);
        Assert.Equal(20, snapshot.Total);
        Assert.Equal(1_258_291, snapshot.BytesReceived);
        Assert.Equal(Start + Second, snapshot.LastProgressAt);
    }

    [Theory]
    [InlineData("fatal: the remote end hung up unexpectedly")]
    [InlineData("Receiving objects: abc%")]
    [InlineData("")]
    [InlineData(null)]
    public void FetchLine_Garbage_StillAdvancesLastProgressAt_AndNeverThrows(string? segment)
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        progress.Counted(4, 8);
        Advance(Second);

        progress.FetchLine(segment!);

        Assert.Equal(
            new SyncProgressSnapshot(SyncPhase.Fetch, 4, 8, 0, Start + Second, FirstDone: 4, FirstAt: Start),
            progress.Snapshot());
    }

    [Theory]
    [InlineData(SyncPhase.Idle)]
    [InlineData(SyncPhase.Lock)]
    [InlineData(SyncPhase.Check)]
    [InlineData(SyncPhase.Apply)]
    public void FetchLine_OutsideTheFetch_ChangesNothing(SyncPhase phase)
    {
        var progress = New();
        progress.Begin();
        progress.Enter(phase, "another stage");
        progress.Counted(4, 8);
        var before = progress.Snapshot();
        Advance(TimeSpan.FromSeconds(5));
        _lines.Clear();

        progress.FetchLine("Receiving objects:  45% (9/20), 1.20 MiB | 3.40 MiB/s");

        Assert.Equal(before, progress.Snapshot());
        Assert.Empty(_lines);
    }

    // ---- the counted step ----

    [Fact]
    public void Counted_KeepsTheStepsFirstReport()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Apply, "applying entries", SyncStep.ApplyEntries);

        progress.Counted(1, 10);
        Advance(TimeSpan.FromSeconds(3));
        progress.Counted(4, 10);

        var snapshot = progress.Snapshot();
        Assert.Equal(SyncStep.ApplyEntries, snapshot.Step);
        Assert.Equal(4, snapshot.Done);
        Assert.Equal(1, snapshot.FirstDone);
        Assert.Equal(Start, snapshot.FirstAt);
    }

    [Theory]
    [InlineData("Receiving objects:  45% (81/180), 512.00 KiB | 1.20 MiB/s", 81)]
    [InlineData("Unpacking objects:  10% (3/30)", 3)]
    public void FetchLine_OfADownloadStage_IsTheDownloadStep(string segment, long first)
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");

        progress.FetchLine(segment);

        var snapshot = progress.Snapshot();
        Assert.Equal(SyncStep.Download, snapshot.Step);
        Assert.Equal(first, snapshot.FirstDone);
        Assert.Equal(Start, snapshot.FirstAt);
    }

    [Fact]
    public void FetchLine_ANewGitStage_StartsItsCountsAgain_AndKeepsTheBytes()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        progress.FetchLine("Receiving objects:  45% (81/180), 512.00 KiB | 1.20 MiB/s");
        Advance(Second);

        progress.FetchLine("Resolving deltas:  1% (1/90)");

        Assert.Equal(
            new SyncProgressSnapshot(
                SyncPhase.Fetch, 1, 90, 512 * 1024, Start + Second, SyncStep.Uncounted, FirstDone: 1, FirstAt: Start + Second),
            progress.Snapshot());
    }

    [Fact]
    public void FetchLine_ANewGitStageWithoutCounts_LeavesNoCounts()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        progress.FetchLine("remote: Compressing objects:  50% (2/4)");

        progress.FetchLine("Receiving objects:   0%, 10 bytes");

        Assert.Equal(
            new SyncProgressSnapshot(SyncPhase.Fetch, 0, 0, 10, Start, SyncStep.Download),
            progress.Snapshot());
    }

    [Fact]
    public void FetchLine_ThatIsNotProgress_ChangesNeitherCountsNorFirstReport()
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Fetch, "fetching");
        progress.FetchLine("Receiving objects:  45% (81/180)");
        var before = progress.Snapshot();
        Advance(Second);

        progress.FetchLine("fatal: the remote end hung up unexpectedly");

        Assert.Equal(before with { LastProgressAt = Start + Second }, progress.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnterAndBegin_ClearTheStep(bool begin)
    {
        var progress = New();
        progress.Begin();
        progress.Enter(SyncPhase.Apply, "applying entries", SyncStep.ApplyEntries);
        progress.Counted(2, 4);

        if (begin)
            progress.Begin();
        else
            progress.Enter(SyncPhase.Send, "sending changes");

        var snapshot = progress.Snapshot();
        Assert.Equal(SyncStep.Uncounted, snapshot.Step);
        Assert.Equal(0, snapshot.FirstDone);
        Assert.Null(snapshot.FirstAt);
    }

    [Fact]
    public async Task Snapshot_UnderConcurrentWriters_IsNeverTorn()
    {
        var progress = new SyncProgress(() => DateTimeOffset.UtcNow);
        progress.Begin();
        progress.Enter(SyncPhase.Apply, "applying entries");
        using var stop = new CancellationTokenSource();

        // Done equals Total in every write, so a snapshot mixing two writes shows Done above Total.
        using var writing = new CountdownEvent(2);
        Task Writer(long size) => Task.Run(() =>
        {
            progress.Counted(size, size);
            writing.Signal();
            while (!stop.IsCancellationRequested)
            {
                progress.Counted(size, size);
                progress.Enter(SyncPhase.Apply, "applying entries");
            }
        });
        var writers = new[] { Writer(1), Writer(1000) };

        try
        {
            Assert.True(writing.Wait(TimeSpan.FromSeconds(30)), "the writers did not start");
            var counted = 0;
            for (var i = 0; i < 200_000; i++)
            {
                var s = progress.Snapshot();
                Assert.True(s.Total == 0 || s.Done <= s.Total, $"torn: {s.Done}/{s.Total}");
                if (s.Total > 0)
                    counted++;
            }

            Assert.True(counted > 0, "no snapshot saw a count");
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(writers);
        }
    }
}

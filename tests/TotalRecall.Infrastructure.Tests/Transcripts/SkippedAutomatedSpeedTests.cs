using System;
using System.Diagnostics;
using System.Threading;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using Xunit.Abstractions;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// The cost of skipping automated sessions (skip-automated spec, test 9): a backfill over 1,000 automated session files
/// records them all, and the next one reads none of them (the head and record counters stay at zero) and finishes within
/// a generous bound; one skipped session that is still being written (its file changed) is read whole and also stays
/// within a generous bound. A shared CI runner is about 2.5 times slower than a laptop and noisy, so a round that misses
/// a bound is measured again (at most three rounds); every round is reported. The limit of the unchanged pass is a
/// backstop for a gross slowdown, far above the time it takes, because a busy machine missed a tighter one (#216); that
/// no file is read is what the counters check.
/// </summary>
public sealed class SkippedAutomatedSpeedTests : IDisposable
{
    private const int Files = 1000;
    private const int Rounds = 3;
    private static readonly TimeSpan UnchangedPassBound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LiveReadBound = TimeSpan.FromMilliseconds(500);

    private readonly ITestOutputHelper _output;
    private readonly IngestHarness _h = new();

    public SkippedAutomatedSpeedTests(ITestOutputHelper output) => _output = output;

    public void Dispose() => _h.Dispose();

    private TranscriptBackfill Backfill(ITranscriptAdapter adapter) =>
        new(_h.Db.Store, adapter, resolver: null, userHome: _h.UserHome, skipAutomated: true);

    [Fact]
    public void ABackfillOver1000SkippedFiles_ReadsNone_AndStaysWithinTheBound()
    {
        for (var i = 0; i < Files; i++)
            _h.Home.Place("automated-sdk", _h.Cwd, $"sdk-speed-{i:D4}");

        var first = Backfill(_h.Adapter()).Run(CancellationToken.None);
        Assert.Equal(Files, first.Seen);
        Assert.Equal(Files, first.SkippedAutomated);
        Assert.Equal(0, first.New);
        Assert.Equal(Files, _h.Db.Store.CountSkippedAutomated());
        Assert.Equal(0, _h.Db.Scalar("SELECT count(*) FROM tx_session"));

        var withinBound = false;
        for (var round = 1; round <= Rounds && !withinBound; round++)
        {
            var adapter = _h.Adapter();
            var sw = Stopwatch.StartNew();
            var again = Backfill(adapter).Run(CancellationToken.None);
            sw.Stop();

            Assert.Equal(Files, again.Seen);
            Assert.Equal(Files, again.SkippedAutomated);
            Assert.Equal(0, adapter.ReadHeadCalls);
            Assert.Equal(0, adapter.ReadRecordsCalls);
            withinBound = sw.Elapsed < UnchangedPassBound;
            _output.WriteLine(
                $"round {round}: a backfill over {Files} skipped, unchanged files took {sw.Elapsed.TotalMilliseconds:F1} ms " +
                $"(bound {UnchangedPassBound.TotalMilliseconds:F0} ms)");
        }
        Assert.True(withinBound, $"no round of the unchanged pass stayed under {UnchangedPassBound.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void ASkippedSessionStillBeingWritten_IsReadWhole_WithinTheBound()
    {
        var s = _h.Home.Place("automated-sdk", _h.Cwd, "sdk-live");
        var ingester = new TranscriptIngester(_h.Db.Store, _h.Adapter(), new ProjectResolver(), _h.UserHome, skipAutomated: true);
        Assert.Equal(SessionIngestStatus.SkippedAutomated,
            ingester.IngestSession(IngestHarness.Stat(s), CancellationToken.None).Status);

        var withinBound = false;
        for (var round = 1; round <= Rounds && !withinBound; round++)
        {
            // The session grows (it is still being written), so the skip record no longer matches the file.
            _h.Home.AppendExchange(s, $"Scripted follow-up {round}.", $"Scripted answer {round}.", 100 + 10 * round);
            var adapter = _h.Adapter();
            var live = new TranscriptIngester(_h.Db.Store, adapter, new ProjectResolver(), _h.UserHome, skipAutomated: true);

            var sw = Stopwatch.StartNew();
            var result = live.IngestSession(IngestHarness.Stat(s), CancellationToken.None);
            sw.Stop();

            Assert.Equal(SessionIngestStatus.SkippedAutomated, result.Status);
            Assert.Equal(1, adapter.ReadRecordsCalls);
            Assert.Equal([0L], adapter.ReadOffsets); // read whole: there is no stored position to resume from
            withinBound = sw.Elapsed < LiveReadBound;
            _output.WriteLine(
                $"round {round}: reading the skipped live file whole took {sw.Elapsed.TotalMilliseconds:F1} ms " +
                $"(bound {LiveReadBound.TotalMilliseconds:F0} ms)");
        }
        Assert.True(withinBound, $"no round of the live read stayed under {LiveReadBound.TotalMilliseconds:F0} ms");
        Assert.Equal(0, _h.Db.Scalar("SELECT count(*) FROM tx_session"));
        Assert.Equal(1, _h.Db.Store.CountSkippedAutomated());
    }
}

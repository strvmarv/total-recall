using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

public sealed class LeaseReleaseRetryTests
{
    private static readonly TimeSpan Five = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Thirty = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);

    private static async Task<List<TimeSpan>> Run(Func<int, bool> attempt)
    {
        var waits = new List<TimeSpan>();
        var calls = 0;
        await LeaseReleaseRetry.RunAsync(
            () => attempt(++calls),
            wait => { waits.Add(wait); return Task.CompletedTask; });
        return waits;
    }

    [Fact]
    public async Task RetriesAThrowingReleaseUntilItWorks()
    {
        var waits = await Run(n => n <= 4 ? throw new SqliteException("database is locked", 5) : true);
        Assert.Equal(new[] { Five, Thirty, TwoMinutes, TwoMinutes, TwoMinutes }, waits);
    }

    [Fact]
    public async Task StopsOnceTenMinutesHavePassed()
    {
        // 5 s + 30 s + five waits of 2 min are 10 min 35 s: the lease is stale by then
        var waits = await Run(_ => false);
        Assert.Equal(7, waits.Count);
    }

    [Fact]
    public void Attempt_ReleasesOnlyItsOwnRun_AndStopsWithoutAnArchive()
    {
        using var db = new TranscriptTestDb();
        var mine = new EmbedLeaseHolder("m", 1, "mine");
        var other = new EmbedLeaseHolder("m", 2, "other");
        var location = new TranscriptLocation(db.Path, IsMainDatabase: false);
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.True(db.Store.TryAcquireEmbedLease(other, now, (_, _) => true));
        Assert.True(LeaseReleaseRetry.Attempt(location, mine));
        Assert.StartsWith("m:2:other:", db.Text("SELECT value FROM tx_state WHERE key = 'embed.lease'"));

        Assert.True(LeaseReleaseRetry.Attempt(location, other));
        Assert.Equal(0, db.Scalar("SELECT count(*) FROM tx_state WHERE key = 'embed.lease'"));

        Assert.True(LeaseReleaseRetry.Attempt(new TranscriptLocation(db.Path + ".none", IsMainDatabase: false), mine));
        Assert.False(System.IO.File.Exists(db.Path + ".none"));
    }
}

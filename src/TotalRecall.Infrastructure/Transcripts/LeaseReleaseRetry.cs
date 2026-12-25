using System;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Diagnostics;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// Releases an embed lease later, after the release at the end of a run failed (another writer held the database). A
/// stranded lease would refuse every run for ten minutes while this process lives. Tries after 5 s, after 30 s more, then
/// every 2 min, until one works or the lease would be stale anyway. It only touches SQLite, so shutdown does not wait for
/// it: after a process exit its lease is taken over at once.
/// </summary>
internal static class LeaseReleaseRetry
{
    private static readonly TimeSpan[] FirstWaits = { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30) };
    private static readonly TimeSpan LaterWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);

    /// <summary>The release-failed hook of a server run: retries in the background and returns at once.</summary>
    public static Action<EmbedLeaseHolder> InBackground(TranscriptLocation location, TimeProvider time) =>
        holder => _ = Task.Run(() => RunAsync(() => Attempt(location, holder), wait => Task.Delay(wait, time)));

    /// <summary>
    /// Waits and calls <paramref name="attempt"/> until it returns true (nothing is left to do) or ten minutes of waits
    /// have passed. A throwing attempt is logged and tried again. Never throws for a failed attempt.
    /// </summary>
    internal static async Task RunAsync(Func<bool> attempt, Func<TimeSpan, Task> delay)
    {
        var waited = TimeSpan.Zero;
        for (var i = 0; waited < GiveUpAfter; i++)
        {
            var wait = i < FirstWaits.Length ? FirstWaits[i] : LaterWait;
            await delay(wait).ConfigureAwait(false);
            waited += wait;
            try
            {
                if (attempt()) return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExceptionLogger.LogChain("[total-recall] transcripts: retrying the lease release", ex);
            }
        }
    }

    /// <summary>
    /// One try, on its own connection, which creates and migrates nothing. True when there is nothing left to do: the
    /// release ran (it deletes only this run's lease), or there is no archive this engine may write to. False when the
    /// archive could not be opened.
    /// </summary>
    internal static bool Attempt(TranscriptLocation location, EmbedLeaseHolder holder)
    {
        var open = TranscriptStore.Open(location, create: false);
        using var store = open.Store;
        if (open.Status == TranscriptOpenStatus.Failed) return false;
        store?.ReleaseEmbedLease(holder);
        return true;
    }
}

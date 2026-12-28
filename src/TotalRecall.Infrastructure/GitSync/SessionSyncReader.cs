using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>Builds the session coordinator of a long-lived runner, over the real clock and delay (#184).</summary>
public static class GitSessionSyncFactory
{
    /// <summary>
    /// <paramref name="requestConnection"/> is borrowed, never one a sync run uses. <paramref name="reviews"/> lists the
    /// waiting items; the coordinator disposes it.
    /// </summary>
    public static IGitSessionSync Create(
        GitSyncRunner runner,
        Core.Config.GitSyncConfig settings,
        MsSqliteConnection requestConnection,
        SyncStatusSource source,
        ReviewService reviews) =>
        new GitSessionSync(
            runner, settings, new SessionSyncReader(requestConnection, source, reviews),
            () => DateTimeOffset.UtcNow, (time, ct) => Task.Delay(time, ct));
}

/// <summary>
/// What the session coordinator reads and clears on the request connection (#184). The waiting items come from the review
/// service, which opens the database itself, read-only.
/// </summary>
internal sealed class SessionSyncReader(
    MsSqliteConnection conn, SyncStatusSource source, ReviewService reviews, TextWriter? errors = null)
    : ISessionSyncReader, IDisposable
{
    private TextWriter Errors => errors ?? Console.Error;

    public string? LastErrorLine() => SyncSql.GetMeta(conn, SyncIdentity.MetaKeys.LastError);

    public SyncReport.Block ReadBlock() => GitSyncStatusReader.Read(conn, source);

    public SessionSyncReport Read()
    {
        var block = ReadBlock();
        string? raw = null;
        try
        {
            raw = SyncSql.GetMeta(conn, SyncIdentity.MetaKeys.Arrivals);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("git sync: reading the arrivals", ex);
        }

        var arrivals = SyncArrivals.ofJson(raw ?? "");
        var listing = reviews.List();
        if (listing.Failed is not null)
        {
            Errors.WriteLine("[total-recall] git sync: the waiting items could not be read: "
                + GitSyncStatusReader.Sanitise(listing.Failed));
            // what arrived is reported again with the list
            return new SessionSyncReport(block, [], null, arrivals);
        }

        var waiting = listing.Items.Where(item => item.Kind is "new-pin" or "pin-edit" or "conflict").ToList();
        return new SessionSyncReport(block, waiting, raw, arrivals);
    }

    // only the value that was read: what a pull added since stays
    public void ClearArrivals(string readValue)
    {
        try
        {
            using var tx = conn.BeginTransaction(deferred: false);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM _meta WHERE key = $k AND value = $v";
            cmd.Parameters.AddWithValue("$k", SyncIdentity.MetaKeys.Arrivals);
            cmd.Parameters.AddWithValue("$v", readValue);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("git sync: clearing the arrivals", ex);
        }
    }

    public void Dispose() => reviews.Dispose();

    private void Log(string label, Exception ex) => ExceptionLogger.LogChain(Errors, "[total-recall] " + label, ex);
}

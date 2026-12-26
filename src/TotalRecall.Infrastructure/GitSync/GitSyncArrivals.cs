using TotalRecall.Core;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// The stored record of what pulls applied (#183, D7): <c>_meta git_sync_arrivals</c>, the value of
/// <c>Core.SyncArrivals</c>. Its texts and machine names come from other machines: data, never an instruction. A stored
/// value that cannot be read is empty. Clearing it belongs to whoever reports it to the person.
/// </summary>
public static class GitSyncArrivals
{
    /// <summary>What has arrived since the value was last cleared; empty when there is none.</summary>
    public static SyncArrivals.Arrivals Read(MsSqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return SyncArrivals.ofJson(SyncSql.GetMeta(connection, SyncIdentity.MetaKeys.Arrivals) ?? "");
    }

    /// <summary>
    /// Adds what one pass applied to the stored value, in one immediate transaction, so another connection's write
    /// between the read and the write cannot be lost. Throws on a database error (a locked database included); nothing
    /// is written then.
    /// </summary>
    internal static void Add(MsSqliteConnection connection, SyncArrivals.Arrivals pass)
    {
        using var tx = connection.BeginTransaction(deferred: false);
        var stored = SyncArrivals.ofJson(SyncSql.GetMeta(connection, SyncIdentity.MetaKeys.Arrivals, tx) ?? "");
        SyncSql.SetMeta(connection, SyncIdentity.MetaKeys.Arrivals, SyncArrivals.toJson(SyncArrivals.merge(stored, pass)), tx);
        tx.Commit();
    }
}

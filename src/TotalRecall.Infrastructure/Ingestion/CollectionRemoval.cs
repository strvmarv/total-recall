// The last step of every command that removes a knowledge collection: kb_remove, kb_refresh and the CLI's
// `kb remove` and `kb refresh`. A docs import can be adding files while one of them runs.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;

namespace TotalRecall.Infrastructure.Ingestion;

public static class CollectionRemoval
{
    /// <summary>Whether the row belongs under the collection (or other entry) with this id; the row itself does not.</summary>
    public static bool IsMember(Entry e, string collectionId)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(collectionId);
        return e.Id != collectionId
            && ((FSharpOption<string>.get_IsSome(e.ParentId) && e.ParentId.Value == collectionId)
                || (FSharpOption<string>.get_IsSome(e.CollectionId) && e.CollectionId.Value == collectionId));
    }

    /// <summary>
    /// Deletes the row <paramref name="id"/> and, with <paramref name="withMembers"/>, the members it still has:
    /// those stored since the caller listed them. On a SQLite store all of it is one transaction that holds the write
    /// lock, so a file is stored either before it, and goes too, or after it, and finds its collection gone. In cortex
    /// mode the deletes are queued in that transaction. Returns how many members it deleted.
    /// </summary>
    public static int Finish(IStore store, IVectorSearch vectors, string id, bool withMembers) =>
        Finish(store, vectors, id, withMembers, beforeStep: null);

    /// <param name="beforeStep">Test seam, handed to the transaction.</param>
    internal static int Finish(
        IStore store, IVectorSearch vectors, string id, bool withMembers, Action<string>? beforeStep)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(vectors);
        ArgumentNullException.ThrowIfNull(id);

        if (store is SqliteStore sqlite)
            return InOneTransaction(sqlite, queueDeletes: false, id, withMembers, beforeStep);
        // The queue is in the local store's database, so the transaction writes its rows itself.
        if (store is RoutingStore routing && routing.TryGetLocal(out var local, out _))
            return InOneTransaction(local, queueDeletes: true, id, withMembers, beforeStep);
        return RowByRow(store, vectors, id, withMembers);
    }

    private static int InOneTransaction(
        SqliteStore store, bool queueDeletes, string id, bool withMembers, Action<string>? beforeStep)
    {
        using var tx = store.BeginImmediateTransaction();
        tx.BeforeStep = beforeStep;

        var members = withMembers ? MemberIds(tx, id) : new List<string>();
        var doomed = new List<string>(members);
        if (tx.Get(Tier.Cold, ContentType.Knowledge, id) is not null)
            doomed.Add(id);

        foreach (var row in doomed)
        {
            tx.Delete(Tier.Cold, ContentType.Knowledge, row);
            if (queueDeletes)
                tx.EnqueueSync("memory", "delete", row, SyncPayload.Delete(row));
        }

        tx.Commit();
        return members.Count;
    }

    // The rule of IsMember, asked inside the transaction.
    private static List<string> MemberIds(SqliteStoreTransaction tx, string id)
    {
        using var cmd = tx.Connection.CreateCommand();
        cmd.Transaction = tx.Transaction;
        cmd.CommandText =
            $"SELECT id FROM {MigrationRunner.TableName(Tier.Cold, ContentType.Knowledge)} "
            + "WHERE id <> $id AND (parent_id = $id OR collection_id = $id)";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private static int RowByRow(IStore store, IVectorSearch vectors, string id, bool withMembers)
    {
        var members = 0;
        if (withMembers)
        {
            foreach (var e in store.List(Tier.Cold, ContentType.Knowledge, null)
                .Where(e => IsMember(e, id)).ToList())
            {
                // A row the caller has already deleted is not counted again.
                if (store.Get(Tier.Cold, ContentType.Knowledge, e.Id) is null) continue;
                Delete(e.Id);
                members++;
            }
        }
        Delete(id);
        return members;

        void Delete(string row)
        {
            var rowid = store.GetInternalKey(Tier.Cold, ContentType.Knowledge, row);
            if (rowid is not null)
                vectors.DeleteEmbedding(Tier.Cold, ContentType.Knowledge, rowid.Value);
            store.Delete(Tier.Cold, ContentType.Knowledge, row);
        }
    }
}

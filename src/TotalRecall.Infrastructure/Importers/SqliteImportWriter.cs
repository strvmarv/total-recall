using System;
using System.Collections.Generic;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;

namespace TotalRecall.Infrastructure.Importers;

/// <summary>
/// Stores a batch in one transaction that takes the write lock when it begins:
/// rows, vectors, sync queue rows and the <c>import_log</c> row are all there
/// afterwards or none is, also when the process is killed. A busy database
/// fails the batch with nothing stored.
/// </summary>
/// <param name="queue">
/// Given in cortex mode: every inserted row is then queued. The queue rows are
/// written on the transaction's own connection, which is the queue's database.
/// </param>
public sealed class SqliteImportWriter(SqliteStore store, SyncQueue? queue = null) : IImportWriter
{
    private readonly SqliteStore _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Set while the knowledge step runs: false means the docs lock is no longer ours.</summary>
    public Func<SqliteStoreTransaction, bool>? HoldsLock { get; set; }

    /// <summary>Test seam, handed to each transaction.</summary>
    internal Action<string>? BeforeStep { get; set; }

    public ImportWriteResult Write(ImportBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        foreach (var row in batch.Rows)
        {
            if (row.Opts.Id is null)
                throw new ArgumentException("Every imported row must carry an id", nameof(batch));
        }

        using var tx = _store.BeginImmediateTransaction();
        tx.BeforeStep = BeforeStep;

        // All three are asked inside the write lock, so the answers still hold at the commit.
        if (HoldsLock is { } holds && !holds(tx))
            throw new ImportStoppedException(ImportStopReason.LockLost);
        var log = batch.Log;
        if (log is not null && tx.IsImported(log.ContentHash))
            return ImportWriteResult.AlreadyImported;
        if (batch.RequiredCollectionId is { } collection
            && tx.Get(Tier.Cold, ContentType.Knowledge, collection) is null)
            throw new ImportStoppedException(ImportStopReason.CollectionGone);

        var inserted = new List<ImportRow>();
        foreach (var row in batch.Rows)
        {
            var id = row.Opts.Id!;
            if (row.CompleteExisting
                && ImportRows.Find(t => tx.Get(t, row.Type, id), row.Tier) is { } existing)
            {
                // An entry edited since has another text than the vector was made from.
                if (existing.Entry.Content == row.Opts.Content && !tx.HasEmbedding(existing.Tier, row.Type, id))
                    tx.ReplaceEmbedding(existing.Tier, row.Type, id, row.Embedding);
                if (log is not null) log = ImportRows.InTier(log, id, existing.Tier);
                continue;
            }

            tx.Insert(row.Tier, row.Type, _store.WithScope(row.Opts), row.Embedding);
            inserted.Add(row);
        }

        if (queue is not null)
        {
            foreach (var row in inserted)
            {
                var id = row.Opts.Id!;
                var entry = tx.Get(row.Tier, row.Type, id)!;
                tx.EnqueueSync("memory", "upsert", id, SyncPayload.Upsert(entry, row.Type, row.Tier));
            }
        }

        if (log is not null)
        {
            tx.LogImport(
                log.SourceTool, log.SourcePath, log.ContentHash, log.TargetEntryId, log.Tier, log.Type);
        }
        tx.Commit();
        return ImportWriteResult.Stored;
    }
}

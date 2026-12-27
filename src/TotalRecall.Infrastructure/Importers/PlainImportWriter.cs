using System;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;

namespace TotalRecall.Infrastructure.Importers;

/// <summary>
/// The writer for stores that cannot share one transaction: one statement
/// after another, the log row last, so an interrupted import is looked at
/// again by the next run. It checks neither the docs lock nor the collection.
/// </summary>
public sealed class PlainImportWriter(IStore store, IVectorSearch vectors, IImportLog? importLog = null)
    : IImportWriter
{
    private readonly IStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IVectorSearch _vectors = vectors ?? throw new ArgumentNullException(nameof(vectors));

    public ImportWriteResult Write(ImportBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var log = batch.Log;
        // Refused before the rows go in, not after.
        if (log is not null && importLog is null)
            throw new InvalidOperationException("This import writer has no import log");

        foreach (var row in batch.Rows)
        {
            var (id, tier) = Store(row);
            _vectors.InsertEmbedding(tier, row.Type, id, row.Embedding);
            if (log is not null) log = ImportRows.InTier(log, id, tier);
        }

        if (log is not null)
        {
            importLog!.LogImport(
                log.SourceTool, log.SourcePath, log.ContentHash, log.TargetEntryId, log.Tier, log.Type);
        }
        return ImportWriteResult.Stored;
    }

    private (string Id, Tier Tier) Store(ImportRow row)
    {
        if (!row.CompleteExisting)
            return (_store.Insert(row.Tier, row.Type, row.Opts), row.Tier);

        var id = row.Opts.Id
            ?? throw new ArgumentException("A row to complete must carry an id");
        if (Find(row, id) is { } existing) return (id, existing.Tier);

        try
        {
            _store.Insert(row.Tier, row.Type, row.Opts);
        }
        catch (Exception ex) when (ex is not ImportStoppedException)
        {
            // Two importers racing: the entry may exist now. A failure of
            // this lookup must not replace the original insert failure.
            (Tier Tier, Entry Entry)? found = null;
            try { found = Find(row, id); }
            catch (Exception) { /* keep the original failure */ }
            if (found is null) throw;
            return (id, found.Value.Tier);
        }
        return (id, row.Tier);
    }

    private (Tier Tier, Entry Entry)? Find(ImportRow row, string id) =>
        ImportRows.Find(tier => _store.Get(tier, row.Type, id), row.Tier);
}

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
            var (id, tier, sameContent) = Store(row);
            // An entry edited since has another text than the vector was made from.
            if (sameContent) _vectors.InsertEmbedding(tier, row.Type, id, row.Embedding);
            if (log is not null) log = ImportRows.InTier(log, id, tier);
        }

        if (log is not null)
        {
            importLog!.LogImport(
                log.SourceTool, log.SourcePath, log.ContentHash, log.TargetEntryId, log.Tier, log.Type);
        }
        return ImportWriteResult.Stored;
    }

    private (string Id, Tier Tier, bool SameContent) Store(ImportRow row)
    {
        if (!row.CompleteExisting)
            return (_store.Insert(row.Tier, row.Type, row.Opts), row.Tier, true);

        var id = row.Opts.Id
            ?? throw new ArgumentException("A row to complete must carry an id");
        if (Find(row, id) is { } existing) return Found(row, id, existing);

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
            return Found(row, id, found.Value);
        }
        return (id, row.Tier, true);
    }

    private static (string Id, Tier Tier, bool SameContent) Found(
        ImportRow row, string id, (Tier Tier, Entry Entry) found) =>
        (id, found.Tier, found.Entry.Content == row.Opts.Content);

    private (Tier Tier, Entry Entry)? Find(ImportRow row, string id) =>
        ImportRows.Find(tier => _store.Get(tier, row.Type, id), row.Tier);
}

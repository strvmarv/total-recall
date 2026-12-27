using System;
using System.Collections.Generic;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Infrastructure.Importers;

/// <summary>
/// One entry to store, with the vector already computed, so that no writer
/// has to embed while it holds a lock.
/// </summary>
/// <param name="CompleteExisting">
/// The id is derived from the content, so an entry that already has it (in any
/// tier) is completed, not duplicated.
/// </param>
public sealed record ImportRow(
    Tier Tier,
    ContentType Type,
    InsertEntryOpts Opts,
    ReadOnlyMemory<float> Embedding,
    bool CompleteExisting = false);

/// <summary>The <c>import_log</c> row of an imported source.</summary>
public sealed record ImportLogRow(
    string SourceTool,
    string SourcePath,
    string ContentHash,
    string TargetEntryId,
    Tier Tier,
    ContentType Type);

/// <summary>What is stored together for one imported unit.</summary>
/// <param name="RequiredCollectionId">
/// A cold knowledge row that must still exist when the batch is stored.
/// </param>
public sealed record ImportBatch(
    IReadOnlyList<ImportRow> Rows,
    ImportLogRow? Log = null,
    string? RequiredCollectionId = null);

public enum ImportWriteResult
{
    Stored,
    AlreadyImported,
}

/// <summary>
/// Stores an <see cref="ImportBatch"/>. Throws
/// <see cref="ImportStoppedException"/> (<see cref="ImportStopReason.LockLost"/>
/// or <see cref="ImportStopReason.CollectionGone"/>) when the whole import has
/// to end.
/// </summary>
public interface IImportWriter
{
    ImportWriteResult Write(ImportBatch batch);
}

/// <summary>What both writers do with a row whose id is derived from its content.</summary>
internal static class ImportRows
{
    /// <summary>The entry with this id in the target tier, else in Hot, Warm or Cold.</summary>
    public static (Tier Tier, Entry Entry)? Find(Func<Tier, Entry?> get, Tier target)
    {
        if (get(target) is { } own) return (target, own);
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
        {
            if (!tier.Equals(target) && get(tier) is { } entry) return (tier, entry);
        }
        return null;
    }

    /// <summary>The log row, naming the tier the row it targets is really in.</summary>
    public static ImportLogRow InTier(ImportLogRow log, string id, Tier tier) =>
        log.TargetEntryId == id ? log with { Tier = tier } : log;
}

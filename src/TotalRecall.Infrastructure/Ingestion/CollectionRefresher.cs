// Re-ingests a knowledge collection from its source, for the kb_refresh tool and `total-recall kb refresh`.
// The new copy is stored beside the old one and the old one is removed only when the new one is whole, so a
// refresh that fails leaves the knowledge base as it was (#306).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Infrastructure.Ingestion;

/// <summary>
/// <paramref name="Error"/> is null when the collection was replaced; otherwise it says why the old one was kept.
/// </summary>
public sealed record CollectionRefreshResult(int Files, int Chunks, string? Error = null);

public static class CollectionRefresher
{
    /// <summary>
    /// Replace <paramref name="collectionId"/> with a fresh ingest of <paramref name="sourcePath"/>. An exception
    /// from the ingest (a failing embedder) passes through with the old collection untouched.
    /// </summary>
    public static CollectionRefreshResult Refresh(
        IStore store, IVectorSearch vectorSearch, IFileIngester ingester,
        string collectionId, string sourcePath, string? scope)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(vectorSearch);
        ArgumentNullException.ThrowIfNull(ingester);
        ArgumentNullException.ThrowIfNull(collectionId);
        ArgumentNullException.ThrowIfNull(sourcePath);

        CollectionRefreshResult result;
        if (Directory.Exists(sourcePath))
        {
            var ingest = ingester.IngestDirectory(sourcePath, null, scope);
            string? reason = null;
            if (ingest.Errors.Count > 0)
                reason = "not every file could be ingested: " + string.Join("; ", ingest.Errors);
            else if (ingest.DocumentCount == 0 && Members(store, collectionId).Count > 0)
                reason = $"the source folder holds no files: {sourcePath}";

            if (reason is not null)
            {
                Delete(store, vectorSearch, ingest.CollectionId);
                return new CollectionRefreshResult(0, 0, reason);
            }
            result = new CollectionRefreshResult(ingest.DocumentCount, ingest.TotalChunks);
        }
        else if (File.Exists(sourcePath))
        {
            try
            {
                var ingest = ingester.IngestFile(sourcePath, null, scope);
                result = new CollectionRefreshResult(1, ingest.ChunkCount);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A source that cannot be read is named, as a folder's files are. An embedder failure passes
                // through to the caller's own error handling.
                return new CollectionRefreshResult(0, 0, $"{sourcePath}: {ex.Message}");
            }
        }
        else
        {
            return new CollectionRefreshResult(0, 0, $"Source path does not exist: {sourcePath}");
        }

        Delete(store, vectorSearch, collectionId);
        return result;
    }

    // The rows under a collection: those whose parent or collection it is, not the collection's own row.
    private static List<Entry> Members(IStore store, string collectionId) =>
        store.List(Tier.Cold, ContentType.Knowledge, null)
            .Where(e => e.Id != collectionId
                && ((FSharpOption<string>.get_IsSome(e.ParentId) && e.ParentId.Value == collectionId)
                    || (FSharpOption<string>.get_IsSome(e.CollectionId) && e.CollectionId.Value == collectionId)))
            .ToList();

    private static void Delete(IStore store, IVectorSearch vectorSearch, string collectionId)
    {
        foreach (var id in Members(store, collectionId).Select(e => e.Id).Append(collectionId))
        {
            var rowid = store.GetInternalKey(Tier.Cold, ContentType.Knowledge, id);
            if (rowid is not null)
                vectorSearch.DeleteEmbedding(Tier.Cold, ContentType.Knowledge, rowid.Value);
            store.Delete(Tier.Cold, ContentType.Knowledge, id);
        }
    }
}

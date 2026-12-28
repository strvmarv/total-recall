using System;
using System.Collections.Generic;
using System.Text;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;

namespace TotalRecall.Infrastructure.Ingestion;

/// <summary>
/// Options for <see cref="HierarchicalIndex.CreateCollection"/>.
/// </summary>
public sealed record CreateCollectionOpts(string Name, string SourcePath, string? Scope = null);

/// <summary>
/// A single chunk to be added under a document. <c>HeadingPath</c>,
/// <c>Name</c>, and <c>Kind</c> are persisted in the chunk row's metadata
/// JSON; pass <c>null</c> for any field that does not apply.
/// </summary>
public sealed record ChunkInput(
    string Content,
    IReadOnlyList<string>? HeadingPath = null,
    string? Name = null,
    string? Kind = null);

/// <summary>
/// Options for <see cref="HierarchicalIndex.AddDocumentToCollection"/>.
/// </summary>
public sealed record AddDocumentOpts(
    string CollectionId,
    string SourcePath,
    IReadOnlyList<ChunkInput> Chunks,
    string? Scope = null);

/// <summary>
/// A document and its chunks with their embeddings, computed before anything is written.
/// </summary>
public sealed record PreparedDocument(
    string Content,
    float[] Embedding,
    IReadOnlyList<float[]> ChunkEmbeddings);

/// <summary>
/// Resolved collection entry with the collection name extracted from
/// metadata. Returned by <see cref="HierarchicalIndex.GetCollection"/> and
/// <see cref="HierarchicalIndex.ListCollections"/> so consumers don't have to
/// re-parse the JSON.
/// </summary>
public sealed record CollectionEntry(Entry Entry, string Name);

/// <summary>
/// Builds collection -> document -> chunk trees in the cold/knowledge tier.
/// The tree relationship uses <c>parent_id</c> (chunk -> document) and <c>collection_id</c>
/// (chunk/document -> collection); the metadata JSON carries a
/// <c>type</c> discriminator (<c>collection</c> | <c>document</c> | <c>chunk</c>).
///
/// All operations write to <c>cold_knowledge</c> exclusively. Every write embeds first and inserts
/// after, so a failing embedder leaves no partial collection or document behind (#306). A collection
/// or a document is handed to the <see cref="IImportWriter"/> as one batch, so a writer with
/// transactions also leaves none behind when the process is killed.
/// </summary>
public sealed class HierarchicalIndex
{
    private readonly IStore _store;
    private readonly IEmbedder _embedder;
    private readonly IImportWriter _writer;

    public HierarchicalIndex(
        IStore store,
        IEmbedder embedder,
        IVectorSearch vectorSearch,
        IImportWriter? writer = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(vectorSearch);
        _store = store;
        _embedder = embedder;
        _writer = writer ?? new PlainImportWriter(store, vectorSearch);
    }

    // --- writes -----------------------------------------------------------

    /// <summary>
    /// Insert a new collection row in <c>cold_knowledge</c>. Content is
    /// <c>"Collection: {name}"</c> and metadata carries
    /// <c>{ type: "collection", name, source_path }</c>. Returns the new id.
    /// </summary>
    public string CreateCollection(CreateCollectionOpts opts)
    {
        ArgumentNullException.ThrowIfNull(opts);
        var content = $"Collection: {opts.Name}";
        var metadataJson = EncodeCollectionMetadata(opts.Name, opts.SourcePath);
        var embedding = _embedder.Embed(content);

        var row = Row(
            new InsertEntryOpts(
                Content: content,
                Source: opts.SourcePath,
                MetadataJson: metadataJson,
                EntryType: EntryType.Ingested,
                Scope: opts.Scope),
            embedding);

        _writer.Write(new ImportBatch(new[] { row }));

        return row.Opts.Id!;
    }

    /// <summary>
    /// Embed a document and its chunks without writing anything. The document content is the first 500
    /// chars of all chunks joined with <c>\n\n</c>.
    /// </summary>
    public PreparedDocument PrepareDocument(IReadOnlyList<ChunkInput> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        var joined = string.Join("\n\n", AsContents(chunks));
        var docContent = joined.Length > 500
            ? joined.Substring(0, 500)
            : joined;

        var docEmbedding = _embedder.Embed(docContent);
        var chunkEmbeddings = new float[chunks.Count][];
        for (var i = 0; i < chunks.Count; i++)
            chunkEmbeddings[i] = _embedder.Embed(chunks[i].Content);

        return new PreparedDocument(docContent, docEmbedding, chunkEmbeddings);
    }

    /// <summary>
    /// Insert a new document row plus one chunk row per chunk. Returns the document id.
    /// </summary>
    public string AddDocumentToCollection(AddDocumentOpts opts)
    {
        ArgumentNullException.ThrowIfNull(opts);
        return AddDocumentToCollection(opts, PrepareDocument(opts.Chunks));
    }

    /// <summary>
    /// The same, with the embeddings already made by <see cref="PrepareDocument"/> over
    /// <see cref="AddDocumentOpts.Chunks"/>.
    /// </summary>
    public string AddDocumentToCollection(AddDocumentOpts opts, PreparedDocument prepared)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(prepared);

        var rows = DocumentRows(opts, prepared);
        _writer.Write(new ImportBatch(rows));
        return rows[0].Opts.Id!;
    }

    /// <summary>
    /// The same as one import: the document, its chunks and <paramref name="log"/> are stored
    /// together, and only while the collection still exists. Returns null when the content is
    /// already logged; <see cref="ImportStoppedException"/> ends the whole import.
    /// </summary>
    public string? ImportDocument(AddDocumentOpts opts, PreparedDocument prepared, ImportLogRow log)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(log);

        var rows = DocumentRows(opts, prepared);
        var result = _writer.Write(new ImportBatch(rows, log, RequiredCollectionId: opts.CollectionId));
        return result == ImportWriteResult.AlreadyImported ? null : rows[0].Opts.Id;
    }

    /// <summary>The document's row first, then one per chunk, each with the id it will have.</summary>
    private static List<ImportRow> DocumentRows(AddDocumentOpts opts, PreparedDocument prepared)
    {
        var document = Row(
            new InsertEntryOpts(
                Content: prepared.Content,
                Source: opts.SourcePath,
                CollectionId: opts.CollectionId,
                MetadataJson: EncodeDocumentMetadata(opts.SourcePath, opts.Chunks.Count),
                EntryType: EntryType.Ingested,
                Scope: opts.Scope),
            prepared.Embedding);

        var rows = new List<ImportRow> { document };
        for (var i = 0; i < opts.Chunks.Count; i++)
        {
            var chunk = opts.Chunks[i];
            rows.Add(Row(
                new InsertEntryOpts(
                    Content: chunk.Content,
                    Source: opts.SourcePath,
                    ParentId: document.Opts.Id,
                    CollectionId: opts.CollectionId,
                    MetadataJson: EncodeChunkMetadata(chunk.HeadingPath, chunk.Name, chunk.Kind),
                    EntryType: EntryType.Ingested,
                    Scope: opts.Scope),
                prepared.ChunkEmbeddings[i]));
        }
        return rows;
    }

    private static ImportRow Row(InsertEntryOpts opts, float[] embedding) =>
        new(Tier.Cold, ContentType.Knowledge, opts with { Id = Guid.NewGuid().ToString() }, embedding);

    private static IEnumerable<string> AsContents(IReadOnlyList<ChunkInput> chunks)
    {
        for (var i = 0; i < chunks.Count; i++)
            yield return chunks[i].Content;
    }

    // --- reads ------------------------------------------------------------

    /// <summary>
    /// Fetch a collection row by id. Returns <c>null</c> if the row does not
    /// exist OR if its metadata <c>type</c> is not <c>"collection"</c> — the
    /// id space is shared across collections, documents, and chunks.
    /// </summary>
    public CollectionEntry? GetCollection(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var entry = _store.Get(Tier.Cold, ContentType.Knowledge, id);
        if (entry is null) return null;
        var name = ExtractCollectionName(entry.MetadataJson);
        return name is null ? null : new CollectionEntry(entry, name);
    }

    /// <summary>
    /// List all rows in <c>cold_knowledge</c> whose metadata <c>type</c> is
    /// <c>"collection"</c>. Delegates to <see cref="IStore.ListByMetadata"/>
    /// so the query is backend-agnostic.
    /// </summary>
    public IReadOnlyList<CollectionEntry> ListCollections()
    {
        var entries = _store.ListByMetadata(
            Tier.Cold,
            ContentType.Knowledge,
            new Dictionary<string, string> { ["type"] = "collection" });
        var results = new List<CollectionEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var name = ExtractCollectionName(entry.MetadataJson) ?? "";
            results.Add(new CollectionEntry(entry, name));
        }
        return results;
    }

    /// <summary>
    /// Return all rows whose <c>parent_id</c> equals <paramref name="docId"/>.
    /// In practice these are all chunk rows because chunks are the only level
    /// of the cold_knowledge tree that uses <c>parent_id</c>.
    /// </summary>
    public IReadOnlyList<Entry> GetDocumentChunks(string docId)
    {
        ArgumentNullException.ThrowIfNull(docId);
        return _store.List(
            Tier.Cold,
            ContentType.Knowledge,
            new ListEntriesOpts { ParentId = docId });
    }

    // --- metadata JSON encoding ------------------------------------------
    //
    // Hand-rolled to match the project pattern (see Telemetry/JsonStringWriter
    // and Storage/TagsJson). Three small fixed shapes; no reflection,
    // AOT-clean by construction.

    internal static string EncodeCollectionMetadata(string name, string sourcePath)
    {
        var sb = new StringBuilder();
        sb.Append("{\"type\":\"collection\",\"name\":");
        JsonStringWriter.AppendEscaped(sb, name);
        sb.Append(",\"source_path\":");
        JsonStringWriter.AppendEscaped(sb, sourcePath);
        sb.Append('}');
        return sb.ToString();
    }

    internal static string EncodeDocumentMetadata(string sourcePath, int chunkCount)
    {
        var sb = new StringBuilder();
        sb.Append("{\"type\":\"document\",\"source_path\":");
        JsonStringWriter.AppendEscaped(sb, sourcePath);
        sb.Append(",\"chunk_count\":");
        sb.Append(chunkCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append('}');
        return sb.ToString();
    }

    internal static string EncodeChunkMetadata(
        IReadOnlyList<string>? headingPath,
        string? name,
        string? kind)
    {
        // Match TS object literal: keys present in source order, undefined
        // values omitted entirely (TS JSON.stringify drops undefined).
        var sb = new StringBuilder();
        sb.Append("{\"type\":\"chunk\"");
        if (headingPath is not null)
        {
            sb.Append(",\"heading_path\":");
            sb.Append(JsonStringWriter.EncodeStringArray(headingPath));
        }
        if (name is not null)
        {
            sb.Append(",\"name\":");
            JsonStringWriter.AppendEscaped(sb, name);
        }
        if (kind is not null)
        {
            sb.Append(",\"kind\":");
            JsonStringWriter.AppendEscaped(sb, kind);
        }
        sb.Append('}');
        return sb.ToString();
    }

    // --- metadata JSON decoding (collection name extraction) -------------
    //
    // For GetCollection / ListCollections we only need two things from the
    // metadata JSON: the type discriminator and (if it's a collection) the
    // name. A tiny scanner over the well-known shape avoids pulling in
    // System.Text.Json and any associated reflection/source-gen plumbing.

    /// <summary>
    /// Returns the <c>name</c> field of a collection metadata JSON, or
    /// <c>null</c> if the metadata's <c>type</c> is not <c>"collection"</c>
    /// or the <c>name</c> field is missing.
    /// </summary>
    internal static string? ExtractCollectionName(string metadataJson)
    {
        if (string.IsNullOrEmpty(metadataJson)) return null;

        // We don't need a full JSON parser — just a string-literal extractor
        // for two known keys. The values were written by EncodeCollectionMetadata
        // and so honour standard JSON escapes.
        var type = ExtractStringField(metadataJson, "type");
        if (type != "collection") return null;
        return ExtractStringField(metadataJson, "name");
    }

    private static string? ExtractStringField(string json, string key)
    {
        // Locate the literal "{key}":" sequence. We don't tolerate keys that
        // appear inside other string values; the metadata shapes we read here
        // never contain a "name" or "type" substring inside a value because
        // EncodeCollectionMetadata only writes the name and source_path
        // fields, and the keys are unique.
        var needle = "\"" + key + "\":";
        var idx = json.IndexOf(needle, StringComparison.Ordinal);
        if (idx < 0) return null;
        var i = idx + needle.Length;
        while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
        if (i >= json.Length || json[i] != '"') return null;
        i++; // consume opening quote
        var sb = new StringBuilder();
        while (i < json.Length)
        {
            var c = json[i];
            if (c == '"') return sb.ToString();
            if (c == '\\' && i + 1 < json.Length)
            {
                var esc = json[i + 1];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 5 >= json.Length) return null;
                        var hex = json.Substring(i + 2, 4);
                        if (!int.TryParse(
                                hex,
                                System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out var code))
                            return null;
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default: return null;
                }
                i += 2;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return null;
    }
}

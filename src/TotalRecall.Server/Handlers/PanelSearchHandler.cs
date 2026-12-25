// src/TotalRecall.Server/Handlers/PanelSearchHandler.cs
//
// Handler for `panel_search`, the desktop panel's search (#280). It runs the
// same hybrid search as memory_search over one content type and only reads: the
// handler has no retrieval log and no sync queue, so it cannot record, and it
// asks HybridSearch not to touch what it finds. In cortex mode knowledge comes
// from the remote knowledge base, as in kb_search.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Sync;

namespace TotalRecall.Server.Handlers;

/// <summary>
/// MCP handler for the <c>panel_search</c> tool: a search of memories or
/// knowledge that leaves no trace.
/// </summary>
public sealed class PanelSearchHandler : IToolHandler
{
    private const int MaxResults = 10;
    private const int PreviewMaxChars = 500;
    private const int RemoteContentMaxChars = 20000;

    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "query": {"type":"string","description":"Search query"},
            "kind":  {"type":"string","enum":["memory","knowledge"],"description":"What to search"}
          },
          "required": ["query","kind"]
        }
        """).RootElement.Clone();

    private readonly IEmbedder _embedder;
    private readonly IHybridSearch _hybridSearch;
    private readonly IRemoteBackend? _remote;
    private readonly string? _scopeDefault;

    public PanelSearchHandler(
        IEmbedder embedder,
        IHybridSearch hybridSearch,
        IRemoteBackend? remote = null,
        string? scopeDefault = null)
    {
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        _hybridSearch = hybridSearch ?? throw new ArgumentNullException(nameof(hybridSearch));
        _remote = remote;
        _scopeDefault = scopeDefault;
    }

    public string Name => "panel_search";

    public string Description => "Search for the desktop panel: reads memories or knowledge without recording a retrieval or counting an access";

    public JsonElement InputSchema => _inputSchema;

    public async Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        if (!arguments.HasValue || arguments.Value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("panel_search arguments must be a JSON object", nameof(arguments));

        var args = arguments.Value;
        var query = ReadString(args, "query");
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query must be a non-empty string");
        var type = ReadString(args, "kind") switch
        {
            "memory" => ContentType.Memory,
            "knowledge" => ContentType.Knowledge,
            _ => throw new ArgumentException("kind must be memory or knowledge"),
        };
        IReadOnlyList<string>? scopes = _scopeDefault is not null ? new[] { _scopeDefault } : null;

        ct.ThrowIfCancellationRequested();

        PanelSearchResultDto[] rows;
        if (type.IsKnowledge && _remote is not null)
        {
            try
            {
                var remote = await _remote.SearchKnowledgeAsync(query, MaxResults, scopes, ct).ConfigureAwait(false);
                rows = remote.Take(MaxResults).Select(ToRow).ToArray();
            }
            catch (CortexUnreachableException)
            {
                return Answer("Cortex is unreachable. Knowledge base search unavailable in offline mode.", isError: true);
            }
        }
        else
        {
            var vector = _embedder.EmbedQuery(query);
            ct.ThrowIfCancellationRequested();
            var tiers = EntryMapping.AllTablePairs.Where(p => p.Type.Equals(type)).ToList();
            var opts = new HybridSearchOpts(TopK: MaxResults, Scopes: scopes, Touch: false);
            rows = _hybridSearch.Search(tiers, query, vector, opts).Select(ToRow).ToArray();
        }

        var json = JsonSerializer.Serialize(new PanelSearchResponseDto(rows), JsonContext.Default.PanelSearchResponseDto);
        return Answer(json, isError: false);
    }

    private static PanelSearchResultDto ToRow(SearchResult r) => new(
        Id: r.Entry.Id,
        ContentType: EntryMapping.ContentTypeName(r.ContentType),
        Tier: EntryMapping.TierName(r.Tier),
        Project: EntryMapping.OptString(r.Entry.Project),
        Source: EntryMapping.OptString(r.Entry.Source),
        Score: r.Score,
        Preview: Preview(r.Entry.Content));

    private static PanelSearchResultDto ToRow(SyncSearchResult r)
    {
        // The remote may send no content; the deserializer then leaves it null.
        var content = r.Content ?? "";
        var cut = content.Length > RemoteContentMaxChars;
        if (cut)
        {
            // Never split a surrogate pair.
            var length = char.IsHighSurrogate(content[RemoteContentMaxChars - 1]) ? RemoteContentMaxChars - 1 : RemoteContentMaxChars;
            content = content[..length];
        }
        return new(
            Id: r.Id,
            ContentType: "knowledge",
            Tier: "cold",
            Project: null,
            Source: r.Source,
            Score: r.Score,
            Preview: Preview(content),
            Remote: true,
            Content: content,
            Cut: cut ? true : null);
    }

    // One less than the limit: a cut preview gets an ellipsis.
    private static string Preview(string content) => PreviewText.Collapse(content, PreviewMaxChars - 1);

    private static string? ReadString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static ToolCallResult Answer(string text, bool isError) => new()
    {
        Content = new[] { new ToolContent { Type = "text", Text = text } },
        IsError = isError,
    };
}

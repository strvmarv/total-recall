// src/TotalRecall.Server/Handlers/KbRefreshHandler.cs
//
// Plan 6 Task 6.0b — ports `kb refresh` (Cli/Commands/Kb/RefreshCommand.cs)
// to MCP.
//
// Looks up the collection root and hands its metadata.source_path to CollectionRefresher, which replaces the
// collection only when the new copy is whole. A kept collection is answered as an error result that says why;
// a missing collection or source_path throws.

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Server.Handlers;

public sealed class KbRefreshHandler : IToolHandler
{
    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "collection": {"type":"string","description":"Collection id to refresh"}
          },
          "required": ["collection"]
        }
        """).RootElement.Clone();

    private readonly IStore _store;
    private readonly IVectorSearch _vec;
    private readonly IFileIngester _ingester;

    public KbRefreshHandler(IStore store, IVectorSearch vec, IFileIngester ingester)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _vec = vec ?? throw new ArgumentNullException(nameof(vec));
        _ingester = ingester ?? throw new ArgumentNullException(nameof(ingester));
    }

    public string Name => "kb_refresh";
    public string Description => "Re-ingest a knowledge base collection from its source path";
    public JsonElement InputSchema => _inputSchema;

    public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        if (!arguments.HasValue || arguments.Value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("kb_refresh requires arguments object");

        var args = arguments.Value;
        if (!args.TryGetProperty("collection", out var cEl) || cEl.ValueKind != JsonValueKind.String)
            throw new ArgumentException("collection is required");
        var collectionId = cEl.GetString();
        if (string.IsNullOrEmpty(collectionId))
            throw new ArgumentException("collection must be a non-empty string");

        ct.ThrowIfCancellationRequested();

        var entry = _store.Get(Tier.Cold, ContentType.Knowledge, collectionId);
        if (entry is null)
            throw new ArgumentException($"Collection not found: {collectionId}");

        var sourcePath = MetadataHelpers.ExtractString(entry.MetadataJson, "source_path");
        if (string.IsNullOrEmpty(sourcePath))
            throw new InvalidOperationException(
                "Collection has no source_path in metadata; cannot refresh");

        // Blank means the default scope.
        var scope = string.IsNullOrWhiteSpace(entry.Scope) ? null : entry.Scope;

        var refresh = CollectionRefresher.Refresh(_store, _vec, _ingester, collectionId, sourcePath, scope);
        if (refresh.Error is not null)
        {
            return Task.FromResult(new ToolCallResult
            {
                Content = new[]
                {
                    new ToolContent { Type = "text", Text = $"The collection was left as it was: {refresh.Error}" },
                },
                IsError = true,
            });
        }

        var dto = new KbRefreshResultDto(
            CollectionId: collectionId,
            Files: refresh.Files,
            Chunks: refresh.Chunks,
            Refreshed: true);
        var jsonText = JsonSerializer.Serialize(dto, JsonContext.Default.KbRefreshResultDto);

        return Task.FromResult(new ToolCallResult
        {
            Content = new[] { new ToolContent { Type = "text", Text = jsonText } },
            IsError = false,
        });
    }
}

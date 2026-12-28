// src/TotalRecall.Server/Handlers/ImportHostHandler.cs
//
// Plan 6 Task 6.0d — ports `total-recall import-host` to MCP. Iterates
// the injected set of IImporter implementations, runs detect/scan/import,
// and returns a per-source summary list. Mirrors the CLI --json shape
// from ImportHostCommand (but source-gen-serialized rather than
// hand-rolled so the Server stays AOT-clean through JsonContext).
//
// Args:
//   source  (string, optional) — restrict to a single importer by Name.
//   dry_run (bool,   optional, default false) — if true, run Detect+Scan
//           only, skip ImportMemories/ImportKnowledge.
//
// In production each call opens a HostImportSession: the real importers
// over a connection and an embedder of their own, and the docs lock. The
// test seam takes a pre-built IReadOnlyList<IImporter> so unit tests do
// not need to touch ONNX/Sqlite.

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;

namespace TotalRecall.Server.Handlers;

/// <summary>Test seam for <see cref="ImportHostHandler"/>.</summary>
public delegate IReadOnlyList<IImporter> ImporterSetProvider();

public sealed class ImportHostHandler : IToolHandler
{
    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "source":  {"type":"string","description":"Restrict to a single importer by name"},
            "dry_run": {"type":"boolean","description":"Detect+scan only; skip import"}
          }
        }
        """).RootElement.Clone();

    private readonly Func<HostImportSession> _open;

    /// <summary>The production handler.</summary>
    /// <param name="embedding">The server's embedder settings; null reads them from the config at each call.</param>
    /// <param name="queueForCortex">Whether this server's background import queues what it stores.</param>
    public ImportHostHandler(Core.Config.EmbeddingConfig? embedding = null, bool queueForCortex = false)
    {
        _open = () => HostImportSession.Open(
            ConfigLoader.GetDbPath(),
            EmbedderFactory.CreateFromConfig(embedding ?? new ConfigLoader().LoadEffectiveConfig().Embedding),
            queueForCortex);
    }

    /// <summary>Test/composition seam: importers of the caller's own, imported without the docs lock.</summary>
    public ImportHostHandler(ImporterSetProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _open = () => new HostImportSession(provider());
    }

    /// <summary>Test seam for the docs lock.</summary>
    internal ImportHostHandler(Func<HostImportSession> open)
    {
        _open = open;
    }

    public string Name => "import_host";
    public string Description => "Detect and import memories/knowledge from installed host tools";
    public JsonElement InputSchema => _inputSchema;

    public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        string? source = null;
        bool dryRun = false;

        if (arguments.HasValue && arguments.Value.ValueKind == JsonValueKind.Object)
        {
            var args = arguments.Value;
            if (args.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.String)
            {
                var s = sEl.GetString();
                if (!string.IsNullOrEmpty(s)) source = s;
            }
            if (args.TryGetProperty("dry_run", out var drEl))
            {
                if (drEl.ValueKind != JsonValueKind.True && drEl.ValueKind != JsonValueKind.False)
                    throw new ArgumentException("dry_run must be a boolean");
                dryRun = drEl.GetBoolean();
            }
        }

        ct.ThrowIfCancellationRequested();

        using var session = _open();
        var picked = new List<(IImporter Importer, bool Detected, ImportResult Memories)>(session.Importers.Count);

        // Every tool's memories before any knowledge: see HostImportSession.
        foreach (var importer in session.Importers)
        {
            if (source is not null && !string.Equals(importer.Name, source, StringComparison.Ordinal))
                continue;

            bool detected = importer.Detect();
            var memories = ImportResult.Empty;
            if (detected)
            {
                _ = importer.Scan(); // for parity with CLI; result currently unused here
                if (!dryRun) memories = importer.ImportMemories();
            }
            picked.Add((importer, detected, memories));
        }

        var results = new List<ImportHostSourceDto>(picked.Count);
        foreach (var (importer, detected, mem) in picked)
        {
            var know = (detected && !dryRun ? session.ImportKnowledge(importer) : null) ?? ImportResult.Empty;
            var errors = new List<string>(mem.Errors.Count + know.Errors.Count);
            errors.AddRange(mem.Errors);
            errors.AddRange(know.Errors);

            results.Add(new ImportHostSourceDto(
                Source: importer.Name,
                Detected: detected,
                MemoriesImported: mem.Imported,
                KnowledgeImported: know.Imported,
                Skipped: mem.Skipped + know.Skipped,
                Errors: errors.ToArray()));
        }

        var dto = new ImportHostResultDto(
            Results: results.ToArray(),
            Count: results.Count,
            KnowledgeSkipped: session.KnowledgeSkipped ? HostImportSession.KnowledgeSkippedNote : null);
        var jsonText = JsonSerializer.Serialize(dto, JsonContext.Default.ImportHostResultDto);
        return Task.FromResult(new ToolCallResult
        {
            Content = new[] { new ToolContent { Type = "text", Text = jsonText } },
            IsError = false,
        });
    }
}

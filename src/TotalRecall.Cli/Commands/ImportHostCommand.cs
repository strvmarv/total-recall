// src/TotalRecall.Cli/Commands/ImportHostCommand.cs
//
// Plan 5 Task 5.9 — `total-recall import-host [--source N] [--json]`.
// Iterates all 7 Infrastructure IImporter implementations, detects + scans + imports
// memories/knowledge from each.
//
// Default output: Spectre table summarizing per-tool detection, scan
// counts, and import/skip/error tallies. --json emits a structured
// response shape matching the TS import_host tool.
//
// Test seam: public ctor takes IEnumerable<IImporter> + TextWriter, so
// tests can inject fake importers without instantiating real
// infrastructure (ONNX model, Sqlite, etc.).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using Spectre.Console;
using TotalRecall.Cli.Internal;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;

namespace TotalRecall.Cli.Commands;

public sealed class ImportHostCommand : ICliCommand
{
    // Canonical list of importer names, in display order. Kept in sync
    // with the 7 concrete IImporter implementations under
    // src/TotalRecall.Infrastructure/Importers/.
    private static readonly string[] ValidSources =
    {
        "claude-code",
        "copilot-cli",
        "cursor",
        "cline",
        "opencode",
        "hermes",
        "project-docs",
    };

    private readonly Func<HostImportSession> _open;
    private readonly TextWriter? _out;

    public ImportHostCommand()
    {
        _open = OpenConfigured;
    }

    private static HostImportSession OpenConfigured()
    {
        var cfg = new ConfigLoader().LoadEffectiveConfig();
        var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
        // Queued by the configured mode on purpose, even without usable Cortex credentials: the rows wait for the next
        // server that opens in cortex mode.
        var mode = Core.SyncSetup.effectiveMode(
            storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
        return HostImportSession.Open(
            ConfigLoader.GetDbPath(), EmbedderFactory.CreateFromConfig(cfg.Embedding), queueForCortex: mode == "cortex");
    }

    /// <summary>Test/composition seam: importers of the caller's own, imported without the docs lock.</summary>
    public ImportHostCommand(IEnumerable<IImporter> importers, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(importers);
        var list = new List<IImporter>(importers);
        _open = () => new HostImportSession(list);
        _out = output ?? throw new ArgumentNullException(nameof(output));
    }

    /// <summary>Test seam for the docs lock.</summary>
    internal ImportHostCommand(Func<HostImportSession> open, TextWriter output)
    {
        _open = open;
        _out = output;
    }

    public string Name => "import-host";
    public string? Group => null;
    public string Description => "Detect and import memories/knowledge from installed host tools";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        string? source = null;
        bool emitJson = false;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--source":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("import-host: --source requires a value");
                        return 2;
                    }
                    source = args[++i];
                    break;
                case "--json":
                    emitJson = true;
                    break;
                default:
                    Console.Error.WriteLine($"import-host: unknown argument '{a}'");
                    PrintUsage(Console.Error);
                    return 2;
            }
        }

        if (source is not null && Array.IndexOf(ValidSources, source) < 0)
        {
            Console.Error.WriteLine($"import-host: unknown --source '{source}'");
            Console.Error.WriteLine("  valid sources: " + string.Join(", ", ValidSources));
            return 2;
        }

        HostImportSession session;
        try
        {
            session = _open();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"import-host: failed to initialize: {ex.Message}");
            return 1;
        }

        try
        {
            var results = new List<PerToolResult>();
            // Every tool's memories before any knowledge: see HostImportSession.
            var pending = new List<(int Index, IImporter Importer)>();
            foreach (var importer in session.Importers)
            {
                if (source is not null &&
                    !string.Equals(importer.Name, source, StringComparison.Ordinal))
                {
                    continue;
                }

                bool detected;
                try
                {
                    detected = importer.Detect();
                }
                catch (Exception ex)
                {
                    results.Add(new PerToolResult(
                        Tool: importer.Name,
                        Detected: false,
                        Scan: null,
                        Memories: null,
                        Knowledge: null,
                        ToolError: ex.Message));
                    continue;
                }

                if (!detected)
                {
                    results.Add(new PerToolResult(
                        Tool: importer.Name,
                        Detected: false,
                        Scan: null,
                        Memories: null,
                        Knowledge: null,
                        ToolError: null));
                    continue;
                }

                ImporterScanResult? scan = null;
                ImportResult? mem = null;
                string? toolErr = null;
                try
                {
                    scan = importer.Scan();
                    mem = importer.ImportMemories();
                    pending.Add((results.Count, importer));
                }
                catch (Exception ex)
                {
                    toolErr = ex.Message;
                }

                results.Add(new PerToolResult(
                    Tool: importer.Name,
                    Detected: true,
                    Scan: scan,
                    Memories: mem,
                    Knowledge: null,
                    ToolError: toolErr));
            }

            foreach (var (index, importer) in pending)
            {
                try
                {
                    results[index] = results[index] with { Knowledge = session.ImportKnowledge(importer) };
                }
                catch (Exception ex)
                {
                    results[index] = results[index] with { ToolError = ex.Message };
                }
            }

            var skipped = session.KnowledgeSkipped ? HostImportSession.KnowledgeSkippedNote : null;
            if (emitJson)
            {
                var json = SerializeJson(results, skipped);
                if (_out is not null) _out.WriteLine(json);
                else Console.Out.WriteLine(json);
                return 0;
            }

            Render(results);
            if (skipped is not null) (_out ?? Console.Out).WriteLine(skipped);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"import-host: failed: {ex.Message}");
            return 1;
        }
        finally
        {
            session.Dispose();
        }
    }

    internal sealed record PerToolResult(
        string Tool,
        bool Detected,
        ImporterScanResult? Scan,
        ImportResult? Memories,
        ImportResult? Knowledge,
        string? ToolError);

    private void Render(IReadOnlyList<PerToolResult> results)
    {
        var table = new Table().Title("[bold]host importers[/]");
        table.AddColumn("Tool");
        table.AddColumn("Detected");
        table.AddColumn(new TableColumn("Mem Files").RightAligned());
        table.AddColumn(new TableColumn("KB Files").RightAligned());
        table.AddColumn("Imported (M/K)");
        table.AddColumn("Skipped (M/K)");
        table.AddColumn(new TableColumn("Errors").RightAligned());

        foreach (var r in results)
        {
            var detected = r.Detected ? "yes" : "no";
            var memFiles = r.Scan?.MemoryFiles.ToString(CultureInfo.InvariantCulture) ?? "-";
            var kbFiles = r.Scan?.KnowledgeFiles.ToString(CultureInfo.InvariantCulture) ?? "-";
            var importedPair = r.Detected
                ? $"{(r.Memories?.Imported ?? 0)}/{(r.Knowledge?.Imported ?? 0)}"
                : "-";
            var skippedPair = r.Detected
                ? $"{(r.Memories?.Skipped ?? 0)}/{(r.Knowledge?.Skipped ?? 0)}"
                : "-";
            var errCount = ((r.Memories?.Errors.Count ?? 0) + (r.Knowledge?.Errors.Count ?? 0))
                .ToString(CultureInfo.InvariantCulture);

            table.AddRow(
                Markup.Escape(r.Tool),
                detected,
                memFiles,
                kbFiles,
                importedPair,
                skippedPair,
                errCount);
        }

        AnsiConsole.Write(table);
    }

    // ---------- JSON emission (hand-rolled, AOT-safe) ----------

    internal static string SerializeJson(IReadOnlyList<PerToolResult> results, string? knowledgeSkipped)
    {
        var sb = new StringBuilder();
        sb.Append("{\"results\":[");
        for (int i = 0; i < results.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var r = results[i];
            sb.Append('{');
            AppendString(sb, "tool"); sb.Append(':'); AppendString(sb, r.Tool); sb.Append(',');
            AppendString(sb, "detected"); sb.Append(':'); sb.Append(r.Detected ? "true" : "false");

            sb.Append(',');
            AppendString(sb, "scan"); sb.Append(':');
            if (r.Scan is null) sb.Append("null");
            else
            {
                sb.Append('{');
                AppendIntField(sb, "memory_files", r.Scan.MemoryFiles); sb.Append(',');
                AppendIntField(sb, "knowledge_files", r.Scan.KnowledgeFiles); sb.Append(',');
                AppendIntField(sb, "session_files", r.Scan.SessionFiles);
                sb.Append('}');
            }

            sb.Append(',');
            AppendString(sb, "memories_result"); sb.Append(':');
            AppendImportResult(sb, r.Memories);

            sb.Append(',');
            AppendString(sb, "knowledge_result"); sb.Append(':');
            AppendImportResult(sb, r.Knowledge);

            if (r.ToolError is not null)
            {
                sb.Append(',');
                AppendString(sb, "error"); sb.Append(':'); AppendString(sb, r.ToolError);
            }

            sb.Append('}');
        }
        sb.Append(']');
        if (knowledgeSkipped is not null)
        {
            sb.Append(',');
            AppendString(sb, "knowledgeSkipped"); sb.Append(':'); AppendString(sb, knowledgeSkipped);
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static void AppendImportResult(StringBuilder sb, ImportResult? r)
    {
        if (r is null) { sb.Append("null"); return; }
        sb.Append('{');
        AppendIntField(sb, "imported", r.Imported); sb.Append(',');
        AppendIntField(sb, "skipped", r.Skipped); sb.Append(',');
        AppendString(sb, "errors"); sb.Append(":[");
        for (int j = 0; j < r.Errors.Count; j++)
        {
            if (j > 0) sb.Append(',');
            AppendString(sb, r.Errors[j]);
        }
        sb.Append(']');
        sb.Append('}');
    }

    private static void AppendIntField(StringBuilder sb, string name, int value)
    {
        AppendString(sb, name);
        sb.Append(':');
        sb.Append(value.ToString(CultureInfo.InvariantCulture));
    }

    private static void AppendString(StringBuilder sb, string s) =>
        TotalRecall.Infrastructure.Json.JsonWriter.AppendString(sb, s);

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("Usage: total-recall import-host [--source <name>] [--json]");
        w.WriteLine("  valid sources: " + string.Join(", ", ValidSources));
    }
}

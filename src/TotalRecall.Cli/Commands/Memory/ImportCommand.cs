// src/TotalRecall.Cli/Commands/Memory/ImportCommand.cs
//
// Plan 5 Task 5.6 — `total-recall memory import <path> [--dry-run]`.
// Reads an export envelope, dedupes by existing id and by existing content (across all 6
// tables AND within the current batch), skips malformed entries, then
// re-embeds and inserts survivors. An entry whose tier is missing or
// invalid falls back to warm (the default ingress tier; hot is earned or
// explicit), and an invalid content_type falls back to memory.
// The file is read twice, one entry at a time (#258): once to check all of it,
// once to import. Contents are compared by hash, never held.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Cli.Internal;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Cli.Commands.Memory;

public sealed class ImportCommand : ICliCommand
{
    private readonly IStore? _store;
    private readonly IVectorSearch? _vec;
    private readonly IEmbedder? _embedder;
    private readonly TextWriter? _out;

    public ImportCommand() { }

    // Test/composition seam.
    public ImportCommand(IStore store, IVectorSearch vec, IEmbedder embedder, TextWriter output)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _vec = vec ?? throw new ArgumentNullException(nameof(vec));
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        _out = output ?? throw new ArgumentNullException(nameof(output));
    }

    public string Name => "import";
    public string? Group => "memory";
    public string Description => "Import memory/knowledge entries from a JSON file";

    public string? Usage => ImportUsage;

    private const string ImportUsage = "Usage: total-recall memory import <path> [--dry-run]";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        string? path = null;
        bool dryRun = false;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (a.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"memory import: unknown argument '{a}'");
                        PrintUsage(Console.Error);
                        return 2;
                    }
                    if (path is not null)
                    {
                        Console.Error.WriteLine($"memory import: unexpected positional '{a}'");
                        PrintUsage(Console.Error);
                        return 2;
                    }
                    path = a;
                    break;
            }
        }

        if (string.IsNullOrEmpty(path))
        {
            Console.Error.WriteLine("memory import: <path> is required");
            PrintUsage(Console.Error);
            return 2;
        }

        // Pass 1: read and decode the whole file, so a fault anywhere in it is found before anything
        // is written. Nothing is kept.
        EnvelopeReader? opened = null;
        try
        {
            opened = EnvelopeReader.Open(path);
            foreach (var element in opened.ReadEntries())
                MapEntry(element);
        }
        catch (Exception ex)
        {
            opened?.Dispose();
            Console.Error.WriteLine(ex switch
            {
                JsonException or InvalidOperationException => $"memory import: Invalid JSON in export file: {ex.Message}",
                InvalidDataException => $"memory import: {ex.Message}",
                _ => $"memory import: Failed to read file: {ex.Message}",
            });
            return 1;
        }

        using var reader = opened;
        IStore store;
        IVectorSearch vec;
        IEmbedder? embedder;
        MemoryComponents? owned = null;
        try
        {
            if (_store is not null)
            {
                store = _store;
                vec = _vec!;
                embedder = _embedder;
            }
            else if (dryRun)
            {
                // Dry-run still needs a store to read existing ids/contents
                // for dedup. Open a connection but skip the embedder cost.
                owned = MemoryComponents.OpenProduction();
                store = owned.Store;
                vec = owned.Vec;
                embedder = null;
            }
            else
            {
                owned = MemoryComponents.OpenProduction();
                store = owned.Store;
                vec = owned.Vec;
                embedder = owned.Embedder;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"memory import: failed to initialize: {ex.Message}");
            return 1;
        }

        try
        {
            // Build dedup sets from existing store contents: ids, and a hash of each content.
            var existingIds = new HashSet<string>(StringComparer.Ordinal);
            var seenContents = new HashSet<string>(StringComparer.Ordinal);
            // One view of all the tables: a running server may move a row between tiers meanwhile. The
            // snapshot is closed before the first write.
            using (store.BeginReadSnapshot())
            {
                foreach (var pair in TierNames.AllTablePairs)
                {
                    foreach (var e in store.Enumerate(pair.Tier, pair.Type))
                    {
                        existingIds.Add(e.Id);
                        seenContents.Add(HashContent(e.Content));
                    }
                }
            }

            int imported = 0;
            int skipped = 0;

            // Pass 2: one entry at a time.
            foreach (var element in reader.ReadEntries())
            {
                // Skip: malformed, then a known id, then content already seen.
                if (MapEntry(element) is not { } entry
                    || (entry.Id is not null && existingIds.Contains(entry.Id))
                    || !seenContents.Add(HashContent(entry.Opts.Content)))
                {
                    skipped++;
                    continue;
                }

                if (dryRun)
                {
                    imported++;
                    continue;
                }

                var embedding = embedder!.Embed(entry.Opts.Content);
                var newId = store.Insert(entry.Tier, entry.Type, entry.Opts);
                // Pinned entries (legacy tier=="pinned" OR current sticky flag)
                // become sticky-hot (tier merged in v2).
                if (entry.Sticky) store.SetSticky(entry.Type, newId, true);
                // TODO: atomicity gap (carry-forward #2).
                vec.InsertEmbedding(entry.Tier, entry.Type, newId, embedding);
                imported++;
            }

            var msg = dryRun
                ? $"DRY RUN: would import {imported}, skip {skipped}"
                : $"imported {imported}, skipped {skipped}";
            if (_out is not null) _out.WriteLine(msg);
            else Console.Out.WriteLine(msg);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"memory import: failed: {ex.Message}");
            return 1;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private sealed record ImportEntry(string? Id, Tier Tier, ContentType Type, bool Sticky, InsertEntryOpts Opts);

    private static string HashContent(string content)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    // Null for a malformed entry. Both passes use it, so pass 1 decodes every string pass 2 reads.
    private static ImportEntry? MapEntry(JsonElement entryElem)
    {
        if (entryElem.ValueKind != JsonValueKind.Object) return null;

        // content must be a non-empty string.
        var content = ReadOptionalString(entryElem, "content");
        if (string.IsNullOrEmpty(content)) return null;

        // Resolve tier / content_type. A missing or unrecognised tier falls back
        // to warm (the default ingress tier), not hot.
        Tier tier = Tier.Warm;
        bool makeSticky = false;
        if (ReadOptionalString(entryElem, "tier") is { } tierStr)
        {
            // Tier model v2 (Task 9): "pinned" is retired (ParseTier
            // → null). Preserve legacy pinned exports by importing
            // into HOT with sticky=1 (decay_score defaults to 1.0),
            // so old pins survive an export/import round-trip.
            if (tierStr == "pinned")
            {
                tier = Tier.Hot;
                makeSticky = true;
            }
            else
            {
                var parsed = TierNames.ParseTier(tierStr);
                if (parsed is not null) tier = parsed;
            }
        }

        // Tier model v2 (Task 9): a CURRENT (v2) export carries tier
        // "hot" plus an explicit `sticky` flag. Honor it so current
        // pins survive the round-trip (the legacy tier=="pinned"
        // bridge above covers old exports).
        if (entryElem.TryGetProperty("sticky", out var stickyEl)
            && stickyEl.ValueKind == JsonValueKind.True)
        {
            tier = Tier.Hot;
            makeSticky = true;
        }
        ContentType ctype = ContentType.Memory;
        if (ReadOptionalString(entryElem, "content_type") is { } ctStr)
        {
            var parsed = TierNames.ParseContentType(ctStr);
            if (parsed is not null) ctype = parsed;
        }

        var opts = new InsertEntryOpts(
            Content: content,
            Summary: ReadOptionalString(entryElem, "summary"),
            Source: ReadOptionalString(entryElem, "source"),
            SourceTool: SourceToolParser.Parse(ReadOptionalString(entryElem, "source_tool")),
            Project: ReadOptionalString(entryElem, "project"),
            Tags: ReadStringArray(entryElem, "tags"),
            ParentId: ReadOptionalString(entryElem, "parent_id"),
            CollectionId: ReadOptionalString(entryElem, "collection_id"),
            MetadataJson: ReadMetadataJson(entryElem),
            EntryType: EntryType.Imported);

        return new ImportEntry(ReadOptionalString(entryElem, "id"), tier, ctype, makeSticky, opts);
    }

    private static string? ReadOptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return null;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    private static IReadOnlyList<string>? ReadStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var t in el.EnumerateArray())
        {
            if (t.ValueKind == JsonValueKind.String)
            {
                var s = t.GetString();
                if (s is not null) list.Add(s);
            }
        }
        return list;
    }

    private static string? ReadMetadataJson(JsonElement obj)
    {
        if (!obj.TryGetProperty("metadata", out var el)) return null;
        if (el.ValueKind == JsonValueKind.Null || el.ValueKind == JsonValueKind.Undefined) return null;
        // Preserve the raw JSON text so metadata round-trips unchanged.
        return el.GetRawText();
    }

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine(ImportUsage);
    }
}

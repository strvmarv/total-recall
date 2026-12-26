// The export envelope, written one entry at a time (#258). Hand-rolled, AOT-safe.

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Cli.Commands.Memory;

/// <summary>
/// Writes <c>{version, exported_at, entries}</c>: <see cref="Start"/>, one <see cref="Write"/> per entry,
/// then <see cref="End"/>. Only the entry being written is held in memory.
/// </summary>
internal sealed class EnvelopeWriter(TextWriter output, bool pretty)
{
    private readonly string _nl = pretty ? "\n" : "";
    private readonly string _ind1 = pretty ? "  " : "";
    private readonly string _ind2 = pretty ? "    " : "";

    /// <summary>Entries written so far.</summary>
    public int Count { get; private set; }

    public void Start(long exportedAtMs)
    {
        var kvSep = pretty ? ": " : ":";
        var sep = "," + _nl;

        var sb = new StringBuilder();
        sb.Append('{').Append(_nl);
        sb.Append(_ind1); AppendString(sb, "version"); sb.Append(kvSep); sb.Append('1'); sb.Append(sep);
        sb.Append(_ind1); AppendString(sb, "exported_at"); sb.Append(kvSep);
        sb.Append(exportedAtMs.ToString(CultureInfo.InvariantCulture));
        sb.Append(sep);
        sb.Append(_ind1); AppendString(sb, "entries"); sb.Append(kvSep); sb.Append('[');
        output.Write(sb);
    }

    public void Write(Tier tier, ContentType type, Entry entry, bool sticky)
    {
        var sb = new StringBuilder();
        if (Count > 0) sb.Append(',');
        sb.Append(_nl);
        AppendEntry(sb, tier, type, entry, sticky, pretty, _ind2);
        output.Write(sb);
        Count++;
    }

    public void End()
    {
        if (Count > 0) output.Write(_nl + _ind1);
        output.Write("]" + _nl + "}");
    }

    private static void AppendEntry(
        StringBuilder sb, Tier tier, ContentType type, Entry e, bool sticky, bool pretty, string indent)
    {
        var nl = pretty ? "\n" : "";
        var kvSep = pretty ? ": " : ":";
        var sep = pretty ? "," + nl : ",";
        var ind = pretty ? indent + "  " : "";

        sb.Append(indent); sb.Append('{').Append(nl);

        sb.Append(ind); AppendString(sb, "id"); sb.Append(kvSep); AppendString(sb, e.Id); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "content"); sb.Append(kvSep); AppendString(sb, e.Content); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "summary"); sb.Append(kvSep); AppendNullableString(sb, OptString(e.Summary)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "source"); sb.Append(kvSep); AppendNullableString(sb, OptString(e.Source)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "source_tool"); sb.Append(kvSep); AppendNullableString(sb, SourceToolNameOrNull(e.SourceTool)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "project"); sb.Append(kvSep); AppendNullableString(sb, OptString(e.Project)); sb.Append(sep);

        sb.Append(ind); AppendString(sb, "tags"); sb.Append(kvSep); sb.Append('[');
        var tagArr = ListModule.ToArray(e.Tags);
        for (int i = 0; i < tagArr.Length; i++)
        {
            if (i > 0) sb.Append(pretty ? ", " : ",");
            AppendString(sb, tagArr[i]);
        }
        sb.Append(']'); sb.Append(sep);

        sb.Append(ind); AppendString(sb, "created_at"); sb.Append(kvSep); sb.Append(e.CreatedAt.ToString(CultureInfo.InvariantCulture)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "updated_at"); sb.Append(kvSep); sb.Append(e.UpdatedAt.ToString(CultureInfo.InvariantCulture)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "last_accessed_at"); sb.Append(kvSep); sb.Append(e.LastAccessedAt.ToString(CultureInfo.InvariantCulture)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "access_count"); sb.Append(kvSep); sb.Append(e.AccessCount.ToString(CultureInfo.InvariantCulture)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "decay_score"); sb.Append(kvSep); sb.Append(e.DecayScore.ToString("R", CultureInfo.InvariantCulture)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "parent_id"); sb.Append(kvSep); AppendNullableString(sb, OptString(e.ParentId)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "collection_id"); sb.Append(kvSep); AppendNullableString(sb, OptString(e.CollectionId)); sb.Append(sep);

        sb.Append(ind); AppendString(sb, "metadata"); sb.Append(kvSep);
        AppendRawMetadata(sb, e.MetadataJson);
        sb.Append(sep);

        sb.Append(ind); AppendString(sb, "tier"); sb.Append(kvSep); AppendString(sb, TierNames.TierName(tier)); sb.Append(sep);
        sb.Append(ind); AppendString(sb, "content_type"); sb.Append(kvSep); AppendString(sb, TierNames.ContentTypeName(type)); sb.Append(sep);
        // Tier model v2 (Task 9): carries a v2 pin (sticky-hot) across round-trip.
        sb.Append(ind); AppendString(sb, "sticky"); sb.Append(kvSep); sb.Append(sticky ? "true" : "false");

        sb.Append(nl); sb.Append(indent); sb.Append('}');
    }

    // Embed the metadata JSON verbatim. The db stores it as a JSON string;
    // emit raw. Fall back to {} if empty or malformed (validated via
    // JsonDocument.Parse — AOT-safe, no source-gen).
    private static void AppendRawMetadata(StringBuilder sb, string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            sb.Append("{}");
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            sb.Append(metadataJson);
        }
        catch
        {
            sb.Append("{}");
        }
    }

    private static string? OptString(FSharpOption<string> opt) =>
        FSharpOption<string>.get_IsSome(opt) ? opt.Value : null;

    private static string? SourceToolNameOrNull(FSharpOption<SourceTool> opt)
    {
        if (!FSharpOption<SourceTool>.get_IsSome(opt)) return null;
        var t = opt.Value;
        return t.IsClaudeCode ? "claude-code"
             : t.IsCopilotCli ? "copilot-cli"
             : t.IsOpencode ? "opencode"
             : t.IsCursor ? "cursor"
             : t.IsCline ? "cline"
             : t.IsHermes ? "hermes"
             : "manual";
    }

    private static void AppendNullableString(StringBuilder sb, string? value)
    {
        if (value is null) sb.Append("null");
        else AppendString(sb, value);
    }

    private static void AppendString(StringBuilder sb, string s) =>
        TotalRecall.Infrastructure.Json.JsonWriter.AppendString(sb, s);
}

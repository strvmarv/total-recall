using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// Turns one parsed pi session entry into zero or more <see cref="TranscriptRecord"/>s (pi spec section 2). Texts are
/// returned raw: redaction, folding, cutting and the stub wrapper belong to the exchange builder. pi user text carries no
/// host tags, so nothing is cleaned.
/// </summary>
internal static class PiRecordMapper
{
    private const string BlockSeparator = "\n\n";

    // The arguments a tool stub shows, in order; after them the first string argument.
    private static readonly string[] DetailOrder =
    {
        "command", "path", "file_path", "pattern", "url", "query", "description", "question",
    };

    private static readonly IReadOnlyList<TranscriptRecord> None = Array.Empty<TranscriptRecord>();

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> for a line that is not a readable entry (not an object, a
    /// <c>type</c> that is absent or not a string, a <c>message</c> entry whose <c>message</c> is not an object) and for
    /// a string it reads that cannot be decoded (a lone surrogate escape); the adapter counts such a line as skipped.
    /// </summary>
    public static IReadOnlyList<TranscriptRecord> Map(JsonElement root, long start, long end)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The entry is not a JSON object.");
        if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("The entry has no string 'type'.");
        var type = typeElement.GetString();

        JsonElement message = default;
        if (type == "message"
            && (!root.TryGetProperty("message", out message) || message.ValueKind != JsonValueKind.Object))
            throw new InvalidOperationException("The entry's 'message' is not an object.");

        // Every other type (custom_message, session, usage, model_change, unknown, ...) is routine, not a bad line.
        if (type is not ("message" or "compaction" or "branch_summary")) return None;

        var output = new List<TranscriptRecord>(2);
        var map = new Emitter(root, start, end, output);
        switch (type)
        {
            case "message":
                MapMessage(message, map);
                break;
            case "compaction":
                map.Add(RecordKind.CompactionBoundary, null, null);
                AddSummary(root, map);
                break;
            case "branch_summary":
                AddSummary(root, map);
                break;
        }
        return output;
    }

    private static void MapMessage(JsonElement message, Emitter map)
    {
        if (!message.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String) return;
        switch (role.GetString())
        {
            case "user":
                if (message.TryGetProperty("content", out var userContent)
                    && JoinText(userContent) is { } userText && !string.IsNullOrWhiteSpace(userText))
                    map.Add(RecordKind.UserText, userText, null);
                break;
            case "assistant":
                MapAssistant(message, map);
                break;
            case "toolResult":
                if (message.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True
                    && message.TryGetProperty("content", out var c)
                    && JoinText(c) is { } errorText && !string.IsNullOrWhiteSpace(errorText))
                    map.Add(RecordKind.ToolError, errorText, null);
                break;
            case "bashExecution":
                map.Add(RecordKind.ToolStub, StringField(message, "command"), "bash");
                break;
        }
    }

    private static void MapAssistant(JsonElement message, Emitter map)
    {
        if (!message.TryGetProperty("content", out var content)) return;

        // The text comes first, then the stubs in order (pi spec section 2).
        var text = JoinText(content);
        if (!string.IsNullOrWhiteSpace(text)) map.Add(RecordKind.AssistantText, text, null);
        if (content.ValueKind != JsonValueKind.Array) return;

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var blockType)
                || !Is(blockType, "toolCall"))
                continue;
            if (StringField(block, "name") is not { } name) continue;
            var detail = block.TryGetProperty("arguments", out var arguments) ? ToolDetail(arguments) : null;
            map.Add(RecordKind.ToolStub, detail, name);
        }
    }

    private static void AddSummary(JsonElement root, Emitter map)
    {
        if (StringField(root, "summary") is { } summary && !string.IsNullOrWhiteSpace(summary))
            map.Add(RecordKind.CompactionSummary, summary, null);
    }

    /// <summary>The stub's detail: the first listed argument that is a non-empty string, else the first such argument.</summary>
    private static string? ToolDetail(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in DetailOrder)
        {
            if (StringField(arguments, name) is { } value) return value;
        }
        foreach (var property in arguments.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } value)
                return value;
        }
        return null;
    }

    /// <summary>
    /// A content string as it is; an array as its non-blank <c>text</c> blocks joined with a blank line (image and
    /// thinking blocks are not read); anything else empty.
    /// </summary>
    private static string JoinText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString()!;
        if (content.ValueKind != JsonValueKind.Array) return "";

        StringBuilder? sb = null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("type", out var type) || !Is(type, "text")
                || !block.TryGetProperty("text", out var textElement) || textElement.ValueKind != JsonValueKind.String)
                continue;
            var text = textElement.GetString()!;
            if (string.IsNullOrWhiteSpace(text)) continue;
            sb ??= new StringBuilder();
            if (sb.Length > 0) sb.Append(BlockSeparator);
            sb.Append(text);
        }
        return sb?.ToString() ?? "";
    }

    private static string? StringField(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s
            : null;

    /// <summary>True for a string element equal to <paramref name="value"/>; false for any other kind (ValueEquals throws on those).</summary>
    private static bool Is(JsonElement element, string value) =>
        element.ValueKind == JsonValueKind.String && element.ValueEquals(value);

    /// <summary>Adds records with the line's offsets and the entry's ISO timestamp, read once on the first record.</summary>
    private sealed class Emitter
    {
        private readonly JsonElement _root;
        private readonly long _start;
        private readonly long _end;
        private readonly List<TranscriptRecord> _output;
        private DateTimeOffset? _ts;
        private bool _tsRead;

        public Emitter(JsonElement root, long start, long end, List<TranscriptRecord> output)
        {
            _root = root;
            _start = start;
            _end = end;
            _output = output;
        }

        public void Add(RecordKind kind, string? text, string? toolName)
        {
            if (!_tsRead)
            {
                _tsRead = true;
                if (_root.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.String
                    && TranscriptTime.TryParse(t.GetString(), out var parsed))
                    _ts = parsed;
            }
            _output.Add(new TranscriptRecord(kind, _start, _end, _ts, text, toolName));
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using static TotalRecall.Infrastructure.Transcripts.TranscriptFileIo;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// The byte-exact line reading every JSONL adapter shares: line starts, and each complete line turned into records by
/// the host's mapper. A source of size 0 is answered without opening it (see <see cref="IsEmpty"/>).
/// </summary>
internal static class TranscriptLineRecords
{
    public const int MaxJsonDepth = 64;

    public static readonly JsonDocumentOptions LineOptions = new() { MaxDepth = MaxJsonDepth };

    /// <summary>A host's mapping of one parsed line; throws <see cref="InvalidOperationException"/> for a line that is not a record.</summary>
    public delegate IReadOnlyList<TranscriptRecord> LineMapper(JsonElement root, long start, long end);

    /// <summary>
    /// A source of size 0 has no complete line, so it is answered without opening it. This is what keeps a FIFO or a
    /// device node named like a session file from hanging the backup: .NET cannot tell the file type, but such a
    /// file always stats with size 0, and opening one without a writer blocks in open(2). An empty regular file gives
    /// the same answers as before.
    /// </summary>
    public static bool IsEmpty(SessionSource source) => source.Size <= 0;

    public static bool IsLineStart(SessionSource source, long offset)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (offset == 0) return true;
        if (offset < 0 || IsEmpty(source)) return false;
        try
        {
            using var fs = OpenRead(source.Path);
            if (offset > fs.Length) return false;
            fs.Seek(offset - 1, SeekOrigin.Begin);
            return fs.ReadByte() == 0x0A;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public static IEnumerable<TranscriptRecord> Read(
        SessionSource source, long startOffset, int maxLineBytes, ReadStats stats, LineMapper map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(map);
        return ReadCore(source, startOffset, maxLineBytes, stats, map, ct);
    }

    private static IEnumerable<TranscriptRecord> ReadCore(
        SessionSource source, long startOffset, int maxLineBytes, ReadStats stats, LineMapper map, CancellationToken ct)
    {
        if (IsEmpty(source)) yield break;
        using var fs = OpenRead(source.Path);
        foreach (var line in JsonlLineReader.Read(fs, startOffset, maxLineBytes, ct))
        {
            if (line.TooLong)
            {
                stats.SkippedLines++;
                continue;
            }
            if (IsBlank(line.Bytes.Span)) continue;       // not a record and not a bad line: not counted

            var records = ParseLine(line, map);
            if (records is null)
            {
                stats.SkippedLines++;
                continue;
            }
            foreach (var record in records) yield return record;
        }
    }

    /// <summary>The records of one line, or null when the line cannot be read (it is then counted by the caller).</summary>
    private static IReadOnlyList<TranscriptRecord>? ParseLine(JsonlLine line, LineMapper map)
    {
        try
        {
            using var doc = JsonDocument.Parse(line.Bytes, LineOptions);
            return map(doc.RootElement, line.Start, line.End);
        }
        catch (JsonException) { return null; }               // not JSON, invalid UTF-8, nested deeper than the limit
        catch (InvalidOperationException) { return null; }   // not a record, or a string that does not decode
    }
}

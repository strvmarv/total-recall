using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>The fields of a chunk's header line, as <see cref="TranscriptChunker.Header(string, string, string, string, string, string, int, int)"/> writes them.</summary>
internal sealed record ChunkHeader(string Host, string Session, string ProjectKey, string Date, string Kind, string Type, int Start, int End);

/// <summary>
/// The one parser of the chunk text <see cref="TranscriptChunker"/> writes (retention spec section 4 "the layout",
/// section 5 "the header replacement"). A chunk is a header line, a blank line and a body of paragraphs separated by
/// exactly one blank line (<c>"\n\n"</c>). Structural text (the header, the separators, the labels <c>User: </c>,
/// <c>Assistant: </c> and <c>User (continued): </c>, a stub's brackets and <c>: </c>, an error's <c>[error: </c> and its
/// closing <c>]</c>) is never a span; every other byte belongs to exactly one span, the pieces ingestion redacted:
/// <list type="bullet">
/// <item>a labelled paragraph's text after its label, joined (with the blank lines) with every unlabelled paragraph that
/// follows it up to the next structural one; an unlabelled paragraph with no labelled one before it starts such a run;</item>
/// <item>a stub, a single line <c>[&lt;name&gt;: &lt;detail&gt;]</c> or <c>[&lt;name&gt;]</c>: the name and the detail
/// (split at the first <c>": "</c>) are two spans;</item>
/// <item>an error, a paragraph that starts with <c>[error: </c>: the text after the prefix up to its closing <c>]</c>, the
/// first <c>]</c> that ends a paragraph and is followed by the end of the part or by a structural paragraph (paragraphs
/// inside the error are not classified); with no such <c>]</c> the error runs to the end of the part. <c>[error]</c>
/// holds no span.</item>
/// </list>
/// Error text that itself holds a <c>]</c> ending a paragraph followed by a structural-looking paragraph is split there
/// (plan contradiction 13); every byte is still in some span.
/// </summary>
internal static class ChunkLayout
{
    private const string Separator = TranscriptChunker.Separator;
    private const string SessionWord = " session ";
    private const string ProjectField = " | project ";
    private const string FieldSeparator = " | ";
    private const string ExchangesWord = "exchanges ";
    private const string ErrorPrefix = "[error: ";
    private const string BareError = "[error]";

    private static readonly string[] Labels = { "User: ", "Assistant: ", TranscriptChunker.ContinuedLabel };

    private enum Kind { Labelled, Unlabelled, Stub, Error }

    private readonly record struct Paragraph(int Start, int End);

    // ------------------------------------------------------------------
    // The header
    // ------------------------------------------------------------------

    /// <summary>
    /// Parses <c>&lt;host&gt; session &lt;id&gt; | project &lt;key&gt; | &lt;date&gt; | &lt;kind&gt; | &lt;type&gt; | exchanges &lt;a&gt;-&lt;b&gt;</c>:
    /// the prefix runs to the first <c>" | project "</c>, the last four <c>" | "</c>-separated fields are a date
    /// (<c>yyyy-MM-dd</c> or <c>unknown</c>), <c>interactive|automated</c>, <c>dialogue|compaction-summary</c> and
    /// <c>exchanges &lt;a&gt;-&lt;b&gt;</c>; the key is everything between (it may hold <c>" | "</c>).
    /// </summary>
    public static bool TryParseHeader(string firstLine, out ChunkHeader header)
    {
        header = null!;
        if (string.IsNullOrEmpty(firstLine) || firstLine.Contains('\n') || firstLine.Contains('\r')) return false;

        var project = firstLine.IndexOf(ProjectField, StringComparison.Ordinal);
        if (project < 0) return false;
        var prefix = firstLine.AsSpan(0, project);
        var session = prefix.IndexOf(SessionWord, StringComparison.Ordinal);
        if (session <= 0) return false;
        var host = prefix[..session];
        var id = prefix[(session + SessionWord.Length)..];
        if (host.Contains(' ') || id.Length == 0) return false;

        var rest = firstLine[(project + ProjectField.Length)..];
        var fields = new string[4];
        var end = rest.Length;
        for (var f = 3; f >= 0; f--)
        {
            var sep = LastSeparator(rest, end);
            if (sep < 0) return false;
            fields[f] = rest[(sep + FieldSeparator.Length)..end];
            end = sep;
        }

        var key = rest[..end];
        var (date, kind, type, exchanges) = (fields[0], fields[1], fields[2], fields[3]);
        if (!(date == "unknown" || IsDate(date))) return false;
        if (kind is not ("interactive" or "automated")) return false;
        if (type is not (TranscriptChunker.DialogueType or "compaction-summary")) return false;
        if (!TryParseExchanges(exchanges, out var start, out var last)) return false;

        header = new ChunkHeader(host.ToString(), id.ToString(), key, date, kind, type, start, last);
        return true;
    }

    // The start of the last " | " that ends at or before end, else -1.
    private static int LastSeparator(string s, int end)
    {
        for (var i = end - FieldSeparator.Length; i >= 0; i--)
        {
            if (string.CompareOrdinal(s, i, FieldSeparator, 0, FieldSeparator.Length) == 0) return i;
        }

        return -1;
    }

    private static bool IsDate(string s)
    {
        if (s.Length != 10 || s[4] != '-' || s[7] != '-') return false;
        for (var i = 0; i < s.Length; i++)
        {
            if (i is 4 or 7) continue;
            if (s[i] is < '0' or > '9') return false;
        }

        return true;
    }

    private static bool TryParseExchanges(string s, out int start, out int end)
    {
        start = end = 0;
        if (!s.StartsWith(ExchangesWord, StringComparison.Ordinal)) return false;
        var range = s.AsSpan(ExchangesWord.Length);
        var dash = range.IndexOf('-');
        return dash > 0 && TryParseNumber(range[..dash], out start) && TryParseNumber(range[(dash + 1)..], out end);
    }

    // Canonical as the chunker writes it: 1 to 9 ASCII digits, no leading zero (other than "0" itself).
    private static bool TryParseNumber(ReadOnlySpan<char> s, out int value)
    {
        value = 0;
        if (s.Length is 0 or > 9 || (s.Length > 1 && s[0] == '0')) return false;
        foreach (var c in s)
        {
            if (c is < '0' or > '9') return false;
        }

        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    // ------------------------------------------------------------------
    // The body
    // ------------------------------------------------------------------

    /// <summary>The spans of <paramref name="content"/> in order (empty ones left out); null when it does not parse.</summary>
    public static IReadOnlyList<string>? Spans(string content)
    {
        var ranges = SpanRanges(content);
        if (ranges is null) return null;
        var list = new List<string>(ranges.Count);
        foreach (var (start, end) in ranges) list.Add(content[start..end]);
        return list;
    }

    /// <summary>
    /// <paramref name="content"/> with every span replaced by <paramref name="redact"/> of it and every structural byte
    /// kept; false (and <paramref name="result"/> = <paramref name="content"/>) when the content does not parse.
    /// </summary>
    public static bool TryRedact(string content, Func<string, string> redact, out string result)
    {
        ArgumentNullException.ThrowIfNull(redact);
        result = content;
        var ranges = SpanRanges(content);
        if (ranges is null) return false;

        var sb = new StringBuilder(content.Length);
        var pos = 0;
        foreach (var (start, end) in ranges)
        {
            sb.Append(content, pos, start - pos);
            sb.Append(redact(content[start..end]));
            pos = end;
        }

        sb.Append(content, pos, content.Length - pos);
        result = sb.ToString();
        return true;
    }

    /// <summary>
    /// <paramref name="content"/> with its header line re-rendered for <paramref name="newKey"/> and the rest unchanged;
    /// false (and <paramref name="result"/> = <paramref name="content"/>) when the content does not parse.
    /// </summary>
    public static bool TryReplaceProject(string content, string newKey, out string result)
    {
        ArgumentNullException.ThrowIfNull(newKey);
        result = content;
        // A key that holds a line break (a folder name can) cannot be written into a one-line header: leave the chunk as it is.
        if (newKey.Contains('\n') || newKey.Contains('\r')) return false;
        if (!TryBody(content, out var bodyStart, out var header)) return false;

        var line = TranscriptChunker.Header(header.Host, header.Session, newKey, header.Date, header.Kind, header.Type,
            header.Start, header.End);
        result = line + content[(bodyStart - Separator.Length)..];
        return true;
    }

    // The header and where the body starts (after the header line and its blank line).
    private static bool TryBody(string? content, out int bodyStart, out ChunkHeader header)
    {
        bodyStart = 0;
        header = null!;
        if (string.IsNullOrEmpty(content)) return false;
        var nl = content.IndexOf('\n');
        if (nl < 0 || nl + 1 >= content.Length || content[nl + 1] != '\n') return false;
        if (!TryParseHeader(content[..nl], out header)) return false;
        bodyStart = nl + Separator.Length;
        return true;
    }

    private static List<(int Start, int End)>? SpanRanges(string content)
    {
        if (!TryBody(content, out var bodyStart, out _)) return null;

        var paragraphs = new List<Paragraph>();
        if (bodyStart < content.Length)
        {
            var start = bodyStart;
            while (true)
            {
                var sep = content.IndexOf(Separator, start, StringComparison.Ordinal);
                if (sep < 0)
                {
                    paragraphs.Add(new Paragraph(start, content.Length));
                    break;
                }

                paragraphs.Add(new Paragraph(start, sep));
                start = sep + Separator.Length;
            }
        }

        var kinds = new Kind[paragraphs.Count];
        for (var k = 0; k < paragraphs.Count; k++) kinds[k] = Classify(content, paragraphs[k]);

        var spans = new List<(int, int)>();
        void Add(int start, int end)
        {
            if (end > start) spans.Add((start, end));
        }

        var i = 0;
        while (i < paragraphs.Count)
        {
            var p = paragraphs[i];
            switch (kinds[i])
            {
                case Kind.Labelled:
                case Kind.Unlabelled:
                {
                    var from = p.Start + (kinds[i] == Kind.Labelled ? LabelLength(content, p) : 0);
                    var j = i + 1;
                    while (j < paragraphs.Count && kinds[j] == Kind.Unlabelled) j++;
                    Add(from, paragraphs[j - 1].End);
                    i = j;
                    break;
                }

                case Kind.Stub:
                {
                    var innerStart = p.Start + 1;
                    var innerEnd = p.End - 1;
                    var colon = content.IndexOf(": ", innerStart, innerEnd - innerStart, StringComparison.Ordinal);
                    if (colon < 0)
                    {
                        Add(innerStart, innerEnd);
                    }
                    else
                    {
                        Add(innerStart, colon);
                        Add(colon + 2, innerEnd);
                    }

                    i++;
                    break;
                }

                case Kind.Error:
                {
                    if (p.End - p.Start == BareError.Length
                        && string.CompareOrdinal(content, p.Start, BareError, 0, BareError.Length) == 0)
                    {
                        i++;
                        break;
                    }

                    var textStart = p.Start + ErrorPrefix.Length;
                    var close = -1;
                    for (var k = i; k < paragraphs.Count; k++)
                    {
                        var q = paragraphs[k];
                        var last = q.End - 1;
                        if (last < textStart || content[last] != ']') continue;
                        if (k + 1 == paragraphs.Count || kinds[k + 1] != Kind.Unlabelled)
                        {
                            close = k;
                            break;
                        }
                    }

                    if (close < 0)
                    {
                        Add(textStart, content.Length);
                        i = paragraphs.Count;
                    }
                    else
                    {
                        Add(textStart, paragraphs[close].End - 1);
                        i = close + 1;
                    }

                    break;
                }
            }
        }

        return spans;
    }

    private static Kind Classify(string content, Paragraph p)
    {
        if (LabelLength(content, p) > 0) return Kind.Labelled;
        var length = p.End - p.Start;
        if (StartsWith(content, p, ErrorPrefix)
            || (length == BareError.Length && string.CompareOrdinal(content, p.Start, BareError, 0, length) == 0))
            return Kind.Error;
        if (length >= 2 && content[p.Start] == '[' && content[p.End - 1] == ']'
            && content.IndexOf('\n', p.Start, length) < 0)
            return Kind.Stub;
        return Kind.Unlabelled;
    }

    private static int LabelLength(string content, Paragraph p)
    {
        foreach (var label in Labels)
        {
            if (StartsWith(content, p, label)) return label.Length;
        }

        return 0;
    }

    private static bool StartsWith(string content, Paragraph p, string prefix) =>
        p.End - p.Start >= prefix.Length && string.CompareOrdinal(content, p.Start, prefix, 0, prefix.Length) == 0;
}

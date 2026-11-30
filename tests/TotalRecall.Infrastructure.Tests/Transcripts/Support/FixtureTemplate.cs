using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TotalRecall.TestSupport.Transcripts;

/// <summary>
/// Renders the placeholders of the synthetic transcript fixtures: <c>{{SECRET:name}}</c> (a <see cref="FakeSecrets"/>
/// value), <c>{{T+n}}</c> (the base time plus n seconds, ISO with milliseconds), <c>{{PADTO:n}}</c> (padding so the next
/// text starts at decoded offset n of the open JSON string) and any named value (<c>{{CWD}}</c>, <c>{{ID}}</c>,
/// <c>{{PARENT}}</c>, ...). Every substituted value is JSON-escaped, so a fake secret is never a literal in a committed
/// file. Uses only public API so that it also compiles in the Server and CLI tests.
/// </summary>
public sealed class FixtureTemplate(FakeSecrets secrets, DateTimeOffset baseTime)
{
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary><c>tests/fixtures/transcripts/&lt;name&gt;</c>, found by walking up from the test output directory.</summary>
    public static string FindFixturesDir(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "fixtures", "transcripts", name);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "tests/fixtures/transcripts/" + name + " was not found walking up from " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// The bytes of fixture text with every placeholder substituted (UTF-8, no BOM, every line ends in LF). A trailing CR
    /// on a line is dropped, so a checkout with CRLF line ends renders the same bytes as one with LF; blank lines are
    /// dropped. A placeholder that is neither built in nor in <paramref name="values"/> throws <see cref="FormatException"/>.
    /// </summary>
    public byte[] RenderText(string raw, IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder(raw.Length + 256);
        foreach (var rawLine in raw.Split('\n'))
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0) continue;
            sb.Append(RenderLine(line, values)).Append('\n');
        }
        return Utf8.GetBytes(sb.ToString());
    }

    /// <summary>The base time plus <paramref name="seconds"/>, in the fixtures' timestamp format.</summary>
    public string Stamp(int seconds) =>
        baseTime.AddSeconds(seconds).UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>A JSON string literal, quotes included.</summary>
    public static string Json(string value) => "\"" + Escaped(value) + "\"";

    private static string Escaped(string value) =>
        JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();

    private string RenderLine(string line, IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder(line.Length + 64);
        var pos = 0;
        while (pos < line.Length)
        {
            var open = line.IndexOf("{{", pos, StringComparison.Ordinal);
            if (open < 0) { sb.Append(line, pos, line.Length - pos); break; }
            var close = line.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0) throw new FormatException("unterminated placeholder in a fixture line");
            sb.Append(line, pos, open - pos);
            var name = line.Substring(open + 2, close - open - 2);
            sb.Append(Substitute(name, sb, values));
            pos = close + 2;
        }
        return sb.ToString();
    }

    private string Substitute(string name, StringBuilder before, IReadOnlyDictionary<string, string> values)
    {
        if (name.StartsWith("SECRET:", StringComparison.Ordinal)) return Escaped(secrets.Get(name["SECRET:".Length..]));
        if (name.StartsWith("T+", StringComparison.Ordinal))
            return Stamp(int.Parse(name.AsSpan(2), CultureInfo.InvariantCulture));
        if (name.StartsWith("PADTO:", StringComparison.Ordinal))
        {
            var target = int.Parse(name.AsSpan("PADTO:".Length), CultureInfo.InvariantCulture);
            var pad = target - DecodedLengthInOpenString(before);
            if (pad < 1) throw new FormatException($"{{{{{name}}}}}: the text before it is already {target - pad} characters");
            return new string('x', pad - 1) + " ";
        }
        if (values.TryGetValue(name, out var value)) return Escaped(value);
        throw new FormatException("unknown fixture placeholder: {{" + name + "}}");
    }

    /// <summary>The number of characters of the JSON string literal that is still open at the end of <paramref name="text"/>, as decoded.</summary>
    private static int DecodedLengthInOpenString(StringBuilder text)
    {
        var inString = false;
        var decoded = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!inString)
            {
                if (c == '"') { inString = true; decoded = 0; }
                continue;
            }
            if (c == '"') { inString = false; continue; }
            if (c == '\\')
            {
                i += i + 1 < text.Length && text[i + 1] == 'u' ? 5 : 1;
                decoded++;
                continue;
            }
            decoded++;
        }
        if (!inString) throw new FormatException("{{PADTO:n}} must sit inside a JSON string");
        return decoded;
    }
}

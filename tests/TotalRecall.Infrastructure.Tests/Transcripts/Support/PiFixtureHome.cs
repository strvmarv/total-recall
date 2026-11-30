using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TotalRecall.TestSupport.Transcripts;

/// <summary>
/// A temporary pi agent directory built from the synthetic fixtures under <c>tests/fixtures/transcripts/pi</c>.
/// <see cref="Root"/> stands for <c>PI_CODING_AGENT_DIR</c>: sessions are placed nested under <see cref="SessionsDir"/>
/// (<c>&lt;Root&gt;/sessions/--&lt;encoded cwd&gt;--/&lt;timestamp&gt;_&lt;id&gt;.jsonl</c>) or flat under
/// <see cref="FlatDir"/> (what pi writes into <c>PI_CODING_AGENT_SESSION_DIR</c>). Fixtures use the placeholders of
/// <see cref="FixtureTemplate"/> plus <c>{{CWD}}</c>, <c>{{ID}}</c> and <c>{{PARENT}}</c> (the parent session's path;
/// a fixture that names a parent cannot be rendered without one). Uses only public API so that it also compiles in the
/// Server and CLI tests.
/// </summary>
public sealed class PiFixtureHome : IDisposable
{
    private const string FileTimeFormat = "yyyy-MM-dd'T'HH-mm-ss-fff'Z'";

    /// <summary>Seconds after <see cref="BaseTime"/> of every fixture's header, and so of its file name.</summary>
    public const int HeaderSeconds = 1000;

    private static readonly UTF8Encoding Utf8 = FixtureTemplate.Utf8;

    private readonly FixtureTemplate _template;

    public string Root { get; }
    public string SessionsDir { get; }
    public string FlatDir { get; }
    public FakeSecrets Secrets { get; }

    /// <summary>Fixed and well in the past: 2026-01-01T00:00:00Z.</summary>
    public DateTimeOffset BaseTime { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public PiFixtureHome(int seed = 1)
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tr-pi-home-" + Guid.NewGuid().ToString("N"));
        SessionsDir = System.IO.Path.Combine(Root, "sessions");
        FlatDir = System.IO.Path.Combine(Root, "flat");
        Directory.CreateDirectory(SessionsDir);
        Directory.CreateDirectory(FlatDir);
        Secrets = new FakeSecrets(seed);
        _template = new FixtureTemplate(Secrets, BaseTime);
    }

    /// <summary>The committed pi fixtures, found by walking up from the test output directory.</summary>
    public static string FixturesDir => FixtureTemplate.FindFixturesDir("pi");

    /// <summary>pi's folder name for a working directory: <c>--</c>, the path without its leading separator and with every <c>/</c>, <c>\</c> and <c>:</c> made <c>-</c>, then <c>--</c>.</summary>
    public static string EncodeDir(string cwd)
    {
        var start = cwd.Length > 0 && cwd[0] is '/' or '\\' ? 1 : 0;
        var sb = new StringBuilder(cwd.Length + 4).Append("--");
        for (var i = start; i < cwd.Length; i++)
            sb.Append(cwd[i] is '/' or '\\' or ':' ? '-' : cwd[i]);
        return sb.Append("--").ToString();
    }

    /// <summary>pi's session file name: <c>&lt;yyyy-MM-ddTHH-mm-ss-fffZ&gt;_&lt;id&gt;.jsonl</c>.</summary>
    public static string FileName(DateTimeOffset createdAt, string id) =>
        createdAt.UtcDateTime.ToString(FileTimeFormat, CultureInfo.InvariantCulture) + "_" + id + ".jsonl";

    /// <summary>
    /// Renders a fixture and writes it as <c>&lt;SessionsDir&gt;/&lt;EncodeDir(cwd)&gt;/&lt;FileName&gt;</c>, or
    /// <c>&lt;FlatDir&gt;/&lt;FileName&gt;</c> when <paramref name="flat"/>; the file name's time is the header's.
    /// </summary>
    public PlacedSession Place(string fixture, string cwd, string? id = null, string? parentPath = null, bool flat = false)
    {
        id ??= Guid.NewGuid().ToString();
        var dir = flat ? FlatDir : System.IO.Path.Combine(SessionsDir, EncodeDir(cwd));
        var content = Render(fixture, cwd, id, parentPath);
        Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, FileName(BaseTime.AddSeconds(HeaderSeconds), id));
        var session = new PlacedSession(id, path, cwd);
        Write(session, content);
        return session;
    }

    /// <summary>The bytes of a fixture with every placeholder substituted (UTF-8, no BOM, every line ends in LF).</summary>
    public byte[] Render(string fixture, string cwd, string id, string? parentPath)
    {
        var values = new Dictionary<string, string> { ["CWD"] = cwd, ["ID"] = id };
        if (parentPath is not null) values["PARENT"] = parentPath;
        return _template.RenderText(File.ReadAllText(System.IO.Path.Combine(FixturesDir, fixture + ".jsonl"), Utf8), values);
    }

    public void Write(PlacedSession s, byte[] content) => File.WriteAllBytes(s.Path, content);

    /// <summary>Appends one complete line (a trailing LF is added).</summary>
    public void AppendLine(PlacedSession s, string jsonLine) => AppendBytes(s, Utf8.GetBytes(jsonLine + "\n"));

    /// <summary>Appends text with no trailing newline: an entry still being written.</summary>
    public void AppendPartial(PlacedSession s, string text) => AppendBytes(s, Utf8.GetBytes(text));

    /// <summary>
    /// Appends a user and an assistant <c>message</c> entry, one second apart, starting <paramref name="secondsAfterBase"/>
    /// after <see cref="BaseTime"/>; the user entry's <c>parentId</c> is the file's last complete entry.
    /// </summary>
    public void AppendExchange(PlacedSession s, string userText, string assistantText, int secondsAfterBase)
    {
        var userId = NewEntryId();
        AppendLine(s, MessageEntry(userId, LastEntryId(s), secondsAfterBase,
            "{\"role\":\"user\",\"content\":" + FixtureTemplate.Json(userText) + ",\"timestamp\":" + Millis(secondsAfterBase) + "}"));
        AppendLine(s, MessageEntry(NewEntryId(), userId, secondsAfterBase + 1,
            "{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":" + FixtureTemplate.Json(assistantText) + "}]," +
            "\"api\":\"fixture-api\",\"provider\":\"fixture\",\"model\":\"fixture-model\",\"stopReason\":\"stop\"," +
            "\"timestamp\":" + Millis(secondsAfterBase + 1) + "}"));
    }

    /// <summary>Appends a <c>compaction</c> entry (retain-none: <c>firstKeptEntryId</c> is its own id).</summary>
    public void AppendCompaction(PlacedSession s, string summary, int secondsAfterBase)
    {
        var id = NewEntryId();
        AppendLine(s, "{\"type\":\"compaction\",\"id\":\"" + id + "\",\"parentId\":" + JsonOrNull(LastEntryId(s)) +
                      ",\"timestamp\":\"" + _template.Stamp(secondsAfterBase) + "\",\"summary\":" + FixtureTemplate.Json(summary) +
                      ",\"firstKeptEntryId\":\"" + id + "\",\"tokensBefore\":1000}");
    }

    public void Delete(PlacedSession s) => File.Delete(s.Path);

    public void SetMtime(PlacedSession s, DateTimeOffset t) => File.SetLastWriteTimeUtc(s.Path, t.UtcDateTime);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void AppendBytes(PlacedSession s, byte[] bytes)
    {
        using var fs = new FileStream(s.Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        fs.Write(bytes, 0, bytes.Length);
    }

    private string MessageEntry(string id, string? parentId, int seconds, string message) =>
        "{\"type\":\"message\",\"id\":\"" + id + "\",\"parentId\":" + JsonOrNull(parentId) +
        ",\"timestamp\":\"" + _template.Stamp(seconds) + "\",\"message\":" + message + "}";

    private string Millis(int seconds) =>
        BaseTime.AddSeconds(seconds).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    private static string JsonOrNull(string? value) => value is null ? "null" : FixtureTemplate.Json(value);

    /// <summary>pi's entry ids are usually eight hex characters.</summary>
    private static string NewEntryId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>The <c>id</c> of the last complete line that is a tree entry (the header and broken lines are passed over).</summary>
    private static string? LastEntryId(PlacedSession s)
    {
        var text = File.ReadAllText(s.Path, Utf8);
        var end = text.LastIndexOf('\n');
        if (end < 0) return null;
        var lines = text[..end].Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(lines[i]);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "session")
                    return null;
                if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) return id.GetString();
            }
            catch (JsonException) { }
        }
        return null;
    }
}

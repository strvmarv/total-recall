using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TotalRecall.TestSupport.Transcripts;

/// <summary>One session file placed in a <see cref="ClaudeFixtureHome"/> or a <see cref="PiFixtureHome"/>.</summary>
public sealed record PlacedSession(string Id, string Path, string Cwd);

/// <summary>
/// A temporary Claude Code <c>projects/</c> tree built from the synthetic fixtures under
/// <c>tests/fixtures/transcripts/claude-code</c>. Fixtures hold placeholders (<c>{{SECRET:name}}</c>, <c>{{CWD}}</c>,
/// <c>{{ID}}</c>, <c>{{T+n}}</c>, <c>{{PADTO:n}}</c>) that are substituted after JSON-escaping the value (see
/// <see cref="FixtureTemplate"/>), so a fake secret is never a literal in any committed file. Uses only public API so
/// that it also compiles in the CLI tests.
/// </summary>
public sealed class ClaudeFixtureHome : IDisposable
{
    private static readonly UTF8Encoding Utf8 = FixtureTemplate.Utf8;

    private readonly FixtureTemplate _template;

    public string Root { get; }
    public string ProjectsDir { get; }
    public FakeSecrets Secrets { get; }

    /// <summary>Fixed and well in the past: 2026-01-01T00:00:00Z.</summary>
    public DateTimeOffset BaseTime { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public ClaudeFixtureHome(int seed = 1)
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tr-claude-home-" + Guid.NewGuid().ToString("N"));
        ProjectsDir = System.IO.Path.Combine(Root, "projects");
        Directory.CreateDirectory(ProjectsDir);
        Secrets = new FakeSecrets(seed);
        _template = new FixtureTemplate(Secrets, BaseTime);
    }

    /// <summary>The committed fixtures, found by walking up from the test output directory.</summary>
    public static string FixturesDir => FixtureTemplate.FindFixturesDir("claude-code");

    /// <summary>The hand-written query-set sessions and <c>queries.json</c> of the archive search (found the same way).</summary>
    public static string SearchFixturesDir => FixtureTemplate.FindFixturesDir("search");

    /// <summary>Claude Code's directory name for a working directory: every non-alphanumeric character becomes <c>-</c>.</summary>
    public static string EncodeDir(string cwd)
    {
        var sb = new StringBuilder(cwd.Length);
        foreach (var c in cwd)
            sb.Append(c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') ? c : '-');
        return sb.ToString();
    }

    /// <summary>Renders a fixture and writes it as <c>projects/&lt;encoded cwd&gt;/&lt;id&gt;.jsonl</c>.</summary>
    public PlacedSession Place(string fixture, string cwd, string? id = null)
    {
        id ??= Guid.NewGuid().ToString();
        var dir = System.IO.Path.Combine(ProjectsDir, EncodeDir(cwd));
        Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, id + ".jsonl");
        var session = new PlacedSession(id, path, cwd);
        Write(session, Render(fixture, cwd, id));
        return session;
    }

    /// <summary>The bytes of a fixture with every placeholder substituted (UTF-8, no BOM, every line ends in LF).</summary>
    public byte[] Render(string fixture, string cwd, string id) =>
        RenderText(File.ReadAllText(System.IO.Path.Combine(FixturesDir, fixture + ".jsonl"), Utf8), cwd, id);

    /// <summary>
    /// The bytes of fixture text with every placeholder substituted. A trailing CR on a line is dropped, so a checkout
    /// with CRLF line ends renders the same bytes as one with LF.
    /// </summary>
    public byte[] RenderText(string raw, string cwd, string id) =>
        _template.RenderText(raw, new Dictionary<string, string> { ["CWD"] = cwd, ["ID"] = id });

    public void Write(PlacedSession s, byte[] content) => File.WriteAllBytes(s.Path, content);

    /// <summary>Appends one complete line (a trailing LF is added).</summary>
    public void AppendLine(PlacedSession s, string jsonLine) =>
        AppendBytes(s, Utf8.GetBytes(jsonLine + "\n"));

    /// <summary>Appends text with no trailing newline: a record still being written.</summary>
    public void AppendPartial(PlacedSession s, string text) => AppendBytes(s, Utf8.GetBytes(text));

    /// <summary>Appends a user record and an assistant record, one second apart, starting <paramref name="secondsAfterBase"/> after <see cref="BaseTime"/>.</summary>
    public void AppendExchange(PlacedSession s, string userText, string assistantText, int secondsAfterBase)
    {
        AppendLine(s, ExchangeRecord("user", userText, secondsAfterBase, s));
        AppendLine(s, ExchangeRecord("assistant", assistantText, secondsAfterBase + 1, s));
    }

    /// <summary>Rewrites the session's file from another fixture (same id and working directory).</summary>
    public void Replace(PlacedSession s, string fixture) => Write(s, Render(fixture, s.Cwd, s.Id));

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

    private string ExchangeRecord(string role, string text, int seconds, PlacedSession s)
    {
        var content = role == "user"
            ? Json(text)
            : "[{\"type\":\"text\",\"text\":" + Json(text) + "}]";
        return "{\"parentUuid\":null,\"isSidechain\":false,\"type\":\"" + role + "\"," +
               "\"message\":{\"role\":\"" + role + "\",\"content\":" + content + "}," +
               (role == "user" ? "\"origin\":{\"kind\":\"human\"}," : "") +
               "\"uuid\":\"" + Guid.NewGuid() + "\",\"timestamp\":\"" + _template.Stamp(seconds) + "\"," +
               "\"userType\":\"external\",\"entrypoint\":\"cli\",\"cwd\":" + Json(s.Cwd) +
               ",\"sessionId\":" + Json(s.Id) + ",\"version\":\"2.1.0\",\"gitBranch\":\"main\"}";
    }

    private static string Json(string value) => FixtureTemplate.Json(value);
}

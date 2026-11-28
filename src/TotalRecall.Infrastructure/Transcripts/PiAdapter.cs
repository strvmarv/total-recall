using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using static TotalRecall.Infrastructure.Transcripts.TranscriptFileIo;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// pi's session files (sub-spec section 1): <c>&lt;root&gt;/--&lt;encoded cwd&gt;--/&lt;timestamp&gt;_&lt;id&gt;.jsonl</c>
/// (nested, depth 2) or <c>&lt;root&gt;/&lt;timestamp&gt;_&lt;id&gt;.jsonl</c> (flat, depth 1, what pi writes into
/// <c>PI_CODING_AGENT_SESSION_DIR</c>). The first line is a version 3 <c>session</c> header; <see cref="PiRecordMapper"/>
/// turns each line into records.
/// </summary>
public sealed class PiAdapter : ITranscriptAdapter
{
    public const string HostName = "pi";

    private const string Extension = ".jsonl";

    /// <summary><c>YYYY-MM-DDTHH-MM-SS-mmmZ</c>.</summary>
    private const int StampLength = 24;

    private const int HeaderVersion = 3;

    private readonly int _maxLineBytes;

    public PiAdapter()
        : this(ResolveRoot(
            Environment.GetEnvironmentVariable("PI_CODING_AGENT_SESSION_DIR"),
            Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
    {
    }

    private PiAdapter((string Root, int Depth) resolved) : this(resolved.Root, resolved.Depth)
    {
    }

    public PiAdapter(string root, int sessionPathDepth) : this(root, sessionPathDepth, ClaudeCodeAdapter.MaxLineBytes)
    {
    }

    internal PiAdapter(string root, int sessionPathDepth, int maxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(root);   // may be empty: not detected
        if (sessionPathDepth is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(sessionPathDepth));
        Root = root;
        SessionPathDepth = sessionPathDepth;
        _maxLineBytes = maxLineBytes;
    }

    public string Host => HostName;

    public string Root { get; }

    public int SessionPathDepth { get; }

    /// <summary>pi's <c>--&lt;path&gt;--</c> folder name does not decode safely, so a head with no cwd has no project.</summary>
    public bool UsesProjectFolderFallback => false;

    public bool IsValidSessionId(string id) => TranscriptSessionId.IsValid(id);

    public bool IsSessionFileName(string fileName, string id) =>
        TryParseFileName(fileName, out var parsed) && string.Equals(parsed, id, StringComparison.Ordinal);

    /// <summary>A child names a parent and carries no history copied from it (a fork or clone does).</summary>
    public bool? IsChild(SessionHead head)
    {
        ArgumentNullException.ThrowIfNull(head);
        return head.ParentSession is not null && !head.CopiedHistory;
    }

    /// <summary>
    /// pi's rule: <c>PI_CODING_AGENT_SESSION_DIR</c> (flat, depth 1), else <c>PI_CODING_AGENT_DIR/sessions</c>, else
    /// <c>&lt;userProfile&gt;/.pi/agent/sessions</c> (nested, depth 2). Only the empty string counts as unset (a value of
    /// spaces is a relative path); <c>~</c> and <c>~/&lt;rest&gt;</c> are expanded against <paramref name="userProfile"/>.
    /// A result that is not absolute, or <c>~</c> with no profile, gives an empty root: nothing is detected. A relative
    /// session directory does not fall back to the agent directory.
    /// </summary>
    public static (string Root, int Depth) ResolveRoot(string? sessionDirEnv, string? agentDirEnv, string userProfile)
    {
        if (!string.IsNullOrEmpty(sessionDirEnv))
            return Absolute(Expand(sessionDirEnv, userProfile)) is { } dir ? (dir, 1) : ("", 2);
        if (!string.IsNullOrEmpty(agentDirEnv))
            return Absolute(Expand(agentDirEnv, userProfile)) is { } agent ? (Path.Combine(agent, "sessions"), 2) : ("", 2);
        return Absolute(userProfile) is { } home ? (Path.Combine(home, ".pi", "agent", "sessions"), 2) : ("", 2);
    }

    private static string? Expand(string value, string? userProfile)
    {
        if (value == "~") return userProfile;
        if (value.StartsWith("~/", StringComparison.Ordinal))
            return string.IsNullOrEmpty(userProfile) ? null : Path.Combine(userProfile, value[2..]);
        return value;
    }

    private static string? Absolute(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) ? path : null;

    /// <summary>
    /// <c>&lt;YYYY-MM-DDTHH-MM-SS-mmmZ&gt;_&lt;id&gt;.jsonl</c> with the id passing <see cref="TranscriptSessionId.IsValid"/>.
    /// Character checks, not a regex.
    /// </summary>
    internal static bool TryParseFileName(string fileName, out string id)
    {
        id = "";
        if (fileName is null || fileName.Length < StampLength + 1 + 1 + Extension.Length) return false;
        if (!fileName.EndsWith(Extension, StringComparison.Ordinal)) return false;
        for (var i = 0; i < StampLength; i++)
        {
            var c = fileName[i];
            var ok = i switch
            {
                4 or 7 or 13 or 16 or 19 => c == '-',
                10 => c == 'T',
                23 => c == 'Z',
                _ => c is >= '0' and <= '9',
            };
            if (!ok) return false;
        }
        if (fileName[StampLength] != '_') return false;
        var candidate = fileName[(StampLength + 1)..^Extension.Length];
        if (!TranscriptSessionId.IsValid(candidate)) return false;
        id = candidate;
        return true;
    }

    public bool Detect() => Root.Length > 0 && Directory.Exists(Root);

    public SessionEnumeration EnumerateSessions()
    {
        var sources = new List<SessionSource>();
        var skipped = 0;
        if (!Detect()) return new SessionEnumeration(sources, 0);

        // The root itself may be a symbolic link and is followed; what is beneath it is checked.
        var root = new DirectoryInfo(Root);
        if (SessionPathDepth == 1)
        {
            AddFiles(root, sources, ref skipped);
        }
        else
        {
            foreach (var projectDir in SafeList(() => root.EnumerateDirectories()))
            {
                if (IsLink(projectDir)) continue;
                AddFiles(projectDir, sources, ref skipped);
            }
        }

        sources.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new SessionEnumeration(sources, skipped);
    }

    private static void AddFiles(DirectoryInfo dir, List<SessionSource> sources, ref int skipped)
    {
        foreach (var file in SafeList(() => dir.EnumerateFiles()))
        {
            if (!file.Name.EndsWith(Extension, StringComparison.Ordinal)) continue;
            if (IsLink(file) || (file.Attributes & FileAttributes.Directory) != 0) continue;
            if (!TryParseFileName(file.Name, out var id))
            {
                skipped++;
                continue;
            }

            try
            {
                file.Refresh();
                if (!file.Exists) continue;
                var mtime = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                sources.Add(new SessionSource(id, file.FullName, file.Length, mtime));
            }
            catch (IOException) { }                 // gone between listing and stat
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Reads at most two complete lines: the header (fingerprint, cwd, time, parent) and, only to tell a fork or clone,
    /// the entry after it. A first line that is not a version 3 session header gives a head with no fingerprint.
    /// </summary>
    public SessionHead ReadHead(SessionSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var none = new SessionHead(null, null, null, null);
        if (TranscriptLineRecords.IsEmpty(source)) return none;
        try
        {
            using var fs = OpenRead(source.Path);
            using var lines = JsonlLineReader.Read(fs, 0, _maxLineBytes, CancellationToken.None).GetEnumerator();
            if (!lines.MoveNext() || lines.Current.TooLong) return none;
            var first = lines.Current;
            if (!TryReadHeader(first.Bytes, out var cwd, out var time, out var parent)) return none;

            var fingerprint = Convert.ToHexString(SHA256.HashData(first.Bytes.Span)).ToLowerInvariant();
            // A header without a parseable timestamp gives CopiedHistory false (an accepted limit: pi always writes one).
            var copied = time is { } headerTime
                         && lines.MoveNext()
                         && !lines.Current.TooLong
                         && EntryTime(lines.Current.Bytes) is { } entryTime
                         && entryTime < headerTime;
            return new SessionHead(cwd, null, time, fingerprint, parent, copied);
        }
        catch (FileNotFoundException) { return none; }
        catch (DirectoryNotFoundException) { return none; }
    }

    private static bool TryReadHeader(ReadOnlyMemory<byte> bytes, out string? cwd, out DateTimeOffset? time, out string? parent)
    {
        cwd = null;
        time = null;
        parent = null;
        if (bytes.IsEmpty) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes, TranscriptLineRecords.LineOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (StringProperty(root, "type") != "session") return false;
            if (!root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number
                || !v.TryGetInt32(out var version) || version != HeaderVersion) return false;

            var c = StringProperty(root, "cwd");
            cwd = string.IsNullOrWhiteSpace(c) ? null : c;
            if (TranscriptTime.TryParse(StringProperty(root, "timestamp"), out var ts)) time = ts;
            var p = StringProperty(root, "parentSession");
            parent = string.IsNullOrEmpty(p) ? null : p;
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }   // a string with a lone surrogate escape
        catch (ArgumentException) { return false; }
    }

    /// <summary>The <c>timestamp</c> of an entry line, or null when it is not an object with a parseable one.</summary>
    private static DateTimeOffset? EntryTime(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty) return null;
        try
        {
            using var doc = JsonDocument.Parse(bytes, TranscriptLineRecords.LineOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return TranscriptTime.TryParse(StringProperty(root, "timestamp"), out var ts) ? ts : null;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static string? StringProperty(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public bool IsLineStart(SessionSource source, long offset) => TranscriptLineRecords.IsLineStart(source, offset);

    public IEnumerable<TranscriptRecord> ReadRecords(SessionSource source, long startOffset, ReadStats stats, CancellationToken ct) =>
        TranscriptLineRecords.Read(source, startOffset, _maxLineBytes, stats, PiRecordMapper.Map, ct);
}

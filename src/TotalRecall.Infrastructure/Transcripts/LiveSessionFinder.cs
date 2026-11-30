using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// Finds the session a host process is running, from the marker its hook wrote (spec section 2): the
/// engine walks its own ancestor pids, nearest first, and reads <c>&lt;dataDir&gt;/live/&lt;host&gt;-&lt;pid&gt;.json</c>
/// for each pid and each adapter. A marker is trusted only after every check below passes; a refused or
/// unreadable one is skipped (the walk goes on) and logged once per file to stderr. The finder opens no
/// archive and reads nothing but the marker files and the path components below the transcript root.
/// </summary>
public sealed class LiveSessionFinder
{
    private const int MaxMarkerBytes = 16 * 1024;
    private static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(2);

    private readonly string _liveDir;
    private readonly CachedAncestry _ancestry;
    private readonly Func<int, DateTimeOffset?> _processStart;
    private readonly Action<string> _log;
    private readonly object _logGate = new();
    private readonly HashSet<string> _logged = new(StringComparer.Ordinal);

    public LiveSessionFinder(
        string dataDir,
        CachedAncestry ancestry,
        Func<int, DateTimeOffset?>? processStart = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(dataDir);
        _liveDir = Path.Combine(dataDir, "live");
        _ancestry = ancestry ?? throw new ArgumentNullException(nameof(ancestry));
        _processStart = processStart ?? DefaultProcessStart;
        _log = log ?? (line => Console.Error.WriteLine(line));   // stderr only: stdout is the MCP channel
    }

    /// <summary>
    /// The first accepted marker (nearest ancestor first), as <see cref="CurrentKind.Marker"/>; null when none. Its
    /// <see cref="CurrentSession.TranscriptPath"/> is the marker's path normalised with <see cref="Path.GetFullPath(string)"/>;
    /// <see cref="CurrentSession.Cwd"/> is the marker's text as written.
    /// </summary>
    public CurrentSession? Find(IReadOnlyList<ITranscriptAdapter> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        if (adapters.Count == 0) return null;
        foreach (var pid in _ancestry.Get())
        {
            foreach (var adapter in adapters)
            {
                var file = Path.Combine(_liveDir, adapter.Host + "-" + pid.ToString(CultureInfo.InvariantCulture) + ".json");
                CurrentSession? accepted;
                try { accepted = Check(file, pid, adapter, out var refusal) ?? LogRefusal(file, refusal); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    accepted = LogRefusal(file, "unreadable (" + ex.GetType().Name + ")");
                }
                if (accepted is not null) return accepted;
            }
        }
        return null;
    }

    private CurrentSession? LogRefusal(string file, string? reason)
    {
        if (reason is null) return null;   // no such file: not a refusal
        lock (_logGate)
        {
            if (!_logged.Add(file)) return null;
        }
        try { _log("[total-recall] transcripts live marker: ignoring " + file + ": " + reason); }
        catch { /* a log failure never fails a read */ }
        return null;
    }

    /// <summary>The marker's session, or null with <paramref name="refusal"/> set (null when the file does not exist).</summary>
    private CurrentSession? Check(string file, int pid, ITranscriptAdapter adapter, out string? refusal)
    {
        refusal = null;

        // The marker itself must be a plain file: a link at its name (which could point anywhere) is refused.
        var info = new FileInfo(file);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
        { refusal = "the marker file is a link"; return null; }

        byte[] bytes;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var buffer = new byte[MaxMarkerBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            if (read > MaxMarkerBytes) { refusal = "larger than 16 KiB"; return null; }
            bytes = buffer.AsSpan(0, read).ToArray();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes); }
        catch (JsonException) { refusal = "not valid JSON"; return null; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { refusal = "not a JSON object"; return null; }

            if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1)
            { refusal = "unknown version"; return null; }

            if (Str(root, "host") != adapter.Host) { refusal = "host does not match"; return null; }

            if (!root.TryGetProperty("host_pid", out var hp) || hp.ValueKind != JsonValueKind.Number || !hp.TryGetInt32(out var hostPid) || hostPid != pid)
            { refusal = "host_pid does not match the file name"; return null; }

            var id = Str(root, "session_id");
            if (id is null || !adapter.IsValidSessionId(id)) { refusal = "session_id is not a valid session id"; return null; }

            var cwd = Str(root, "cwd");
            if (cwd is null || !IsAbsolute(cwd)) { refusal = "cwd is not an absolute path"; return null; }

            var transcriptPath = Str(root, "transcript_path");
            if (transcriptPath is null || !IsAbsolute(transcriptPath)) { refusal = "transcript_path is not an absolute path"; return null; }

            var pathRefusal = CheckTranscriptPath(transcriptPath, id, adapter);
            if (pathRefusal is not null) { refusal = pathRefusal; return null; }

            var start = SafeProcessStart(pid);
            if (start is { } started)
            {
                var at = Str(root, "at");
                if (at is null || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var written))
                { refusal = "at is not a time"; return null; }
                if (written < started - StartSlack) { refusal = "written before the process it names started"; return null; }
            }

            // The checked path, normalised (doubled or mixed separators collapsed; it has no . or .. to resolve).
            return new CurrentSession(CurrentKind.Marker, adapter.Host, id, Path.GetFullPath(transcriptPath), cwd);
        }
    }

    /// <summary>
    /// The path rule: lexically clean (no <c>.</c> or <c>..</c> component), the root's components first, exactly the
    /// adapter's <see cref="ITranscriptAdapter.SessionPathDepth"/> components below it, the last a session file name of
    /// <paramref name="id"/> by the adapter's rule; every component below the root but the last an existing directory
    /// and the last an existing regular file, none a link. A clean path like that cannot leave the root.
    /// </summary>
    private static string? CheckTranscriptPath(string path, string id, ITranscriptAdapter adapter)
    {
        var parts = Components(path);
        if (parts is null) return "transcript_path has a . or .. component";
        var rootParts = Components(adapter.Root);
        if (rootParts is null || rootParts.Length == 0) return "the transcript root is unusable";
        var depth = adapter.SessionPathDepth;
        if (depth < 1) return "the transcript root is unusable";

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (parts.Length != rootParts.Length + depth) return "transcript_path is not " + PathShape(depth);
        for (var i = 0; i < rootParts.Length; i++)
            if (!string.Equals(parts[i], rootParts[i], comparison)) return "transcript_path is not under the transcript root";
        if (!adapter.IsSessionFileName(parts[^1], id)) return FileNameRefusal(adapter.Host);

        // The directories below the root, from the root down (none for depth 1).
        var dirs = new string[depth - 1];
        var at = path;
        for (var i = dirs.Length - 1; i >= 0; i--)
        {
            at = Path.GetDirectoryName(at)!;
            dirs[i] = at;
        }
        foreach (var d in dirs)
        {
            var dir = new DirectoryInfo(d);
            if (!dir.Exists) return "the project directory does not exist";
            if (IsLink(dir)) return "the project directory is a link";
        }

        var file = new FileInfo(path);
        if (!file.Exists) return "the session file does not exist";
        if (IsLink(file)) return "the session file is a link";
        return null;
    }

    /// <summary>Claude Code keeps the text its tests pin; other hosts name their files differently.</summary>
    private static string FileNameRefusal(string host) => host == ClaudeCodeAdapter.HostName
        ? "the file is not named <session_id>.jsonl"
        : "the file is not the session file of <session_id>";

    /// <summary>The refusal text's shape of a session path; depth 2 keeps the text the Claude Code tests pin.</summary>
    private static string PathShape(int depth) => depth switch
    {
        1 => "<root>/<session file>",
        2 => "<root>/<project>/<session>.jsonl",
        _ => "<root>/" + depth.ToString(CultureInfo.InvariantCulture) + " components",
    };

    /// <summary>The non-empty components of an absolute path, or null when one is <c>.</c> or <c>..</c>.</summary>
    private static string[]? Components(string path)
    {
        var parts = path.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
            if (p is "." or "..") return null;
        return parts;
    }

    private static bool IsAbsolute(string path) =>
        path.Length > 0 && path.Length <= 4096 && path.IndexOf('\0') < 0 && Path.IsPathFullyQualified(path);

    private static bool IsLink(FileSystemInfo info) => TranscriptFileIo.IsLink(info);

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private DateTimeOffset? SafeProcessStart(int pid)
    {
        try { return _processStart(pid); }
        catch { return null; }
    }

    private static DateTimeOffset? DefaultProcessStart(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return new DateTimeOffset(process.StartTime.ToUniversalTime());
        }
        catch
        {
            return null;
        }
    }
}

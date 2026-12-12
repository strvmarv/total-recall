// src/TotalRecall.Infrastructure/Usage/ClaudeCodeUsageImporter.cs
//
// Parses Claude Code transcript files into host-neutral UsageEvent
// records, one per assistant message. Files read, per project folder
// (~/.claude/projects/<encoded-cwd>/):
//
//   <session-uuid>.jsonl                     the session's transcript
//   <session-uuid>/subagents/**/*.jsonl      its subagents, at any depth;
//                                            they belong to the session;
//                                            linked folders below
//                                            subagents/ are not entered
//
// Claude Code writes several lines for one message, each with its usage,
// so lines are gathered by message.id (the line's uuid when there is
// none) and each token field is the largest value any of them carries.
// Only records with a message.usage object count. Malformed JSON lines
// are skipped silently to match Claude Code's own resilience policy
// (partial writes during a crash).
//
// The watermark selects files by modification time, not lines.
//
// Fidelity: Claude Code provides the full Anthropic usage object so
// every token field on UsageEvent is populated. ProjectRepo/Commit are
// left null. ProjectPath and ProjectBranch come from the records' own
// cwd/gitBranch, with the encoded folder name as the path's fallback.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TotalRecall.Infrastructure.Usage;

public sealed class ClaudeCodeUsageImporter : IMessageUsageImporter
{
    private const string HostConst = "claude-code";

    private readonly string _projectsDir;
    private readonly Func<long> _nowMs;

    public ClaudeCodeUsageImporter(string? projectsDir = null, Func<long>? nowMs = null)
    {
        _projectsDir = projectsDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude", "projects");
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public string HostName => HostConst;

    public bool Detect() => Directory.Exists(_projectsDir);

    public async IAsyncEnumerable<UsageEvent> ScanAsync(
        long sinceMs,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var scan = await ScanMessagesAsync(sinceMs, ct).ConfigureAwait(false);
        foreach (var message in scan.Messages)
            yield return message.Event;
    }

    public async Task<UsageScan> ScanMessagesAsync(long sinceMs, CancellationToken ct)
    {
        if (!Detect()) return new UsageScan([], sinceMs, []);

        // Read the clock before listing, so a file written during the scan
        // is opened again next time.
        var scanStartMs = _nowMs();

        var unlistable = new List<string>();
        var files = ListTranscripts(unlistable, ct);
        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));

        var unreadable = new List<string>(unlistable);
        var nextWatermarkMs = scanStartMs;
        var messages = new OrderedMessages();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            long? mtimeMs = null;
            try
            {
                mtimeMs = new DateTimeOffset(
                    File.GetLastWriteTimeUtc(file.Path), TimeSpan.Zero).ToUnixTimeMilliseconds();
                if (mtimeMs < sinceMs) continue;

                await ReadTranscriptAsync(file, messages, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(file.Path);
                nextWatermarkMs = Math.Min(nextWatermarkMs, mtimeMs ?? sinceMs);
            }
        }

        // Nobody saw the files under an unlistable folder, so their
        // modification times are unknown.
        if (unlistable.Count > 0) nextWatermarkMs = sinceMs;

        return new UsageScan(messages.ToList(), nextWatermarkMs, unreadable);
    }

    private readonly record struct Transcript(string Path, string SessionId, string FallbackCwd);

    private List<Transcript> ListTranscripts(List<string> unlistable, CancellationToken ct)
    {
        var files = new List<Transcript>();

        // A failure to list the root propagates: nothing can be scanned.
        foreach (var projectDir in Directory.GetDirectories(_projectsDir))
        {
            ct.ThrowIfCancellationRequested();
            var cwd = DecodeProjectDirName(Path.GetFileName(projectDir));

            foreach (var path in ListOrReport(projectDir, d => Directory.GetFiles(d, "*.jsonl"), unlistable))
                files.Add(new Transcript(path, Path.GetFileNameWithoutExtension(path), cwd));

            foreach (var sessionDir in ListOrReport(projectDir, Directory.GetDirectories, unlistable))
            {
                var sessionId = Path.GetFileName(sessionDir);
                var pending = new Stack<string>(
                    ListOrReport(sessionDir, d => Directory.GetDirectories(d, "subagents"), unlistable));
                while (pending.TryPop(out var dir))
                {
                    foreach (var path in ListOrReport(dir, d => Directory.GetFiles(d, "*.jsonl"), unlistable))
                        files.Add(new Transcript(path, sessionId, cwd));
                    foreach (var child in ListOrReport(dir, Directory.GetDirectories, unlistable))
                    {
                        // Links that point back up the tree make the walk endless.
                        if (new DirectoryInfo(child).LinkTarget is null) pending.Push(child);
                    }
                }
            }
        }

        return files;
    }

    private static string[] ListOrReport(
        string dir, Func<string, string[]> list, List<string> unlistable)
    {
        try
        {
            return list(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // One folder is listed for both files and folders; report it once.
            if (!unlistable.Contains(dir)) unlistable.Add(dir);
            return [];
        }
    }

    private static async Task ReadTranscriptAsync(
        Transcript file,
        OrderedMessages messages,
        CancellationToken ct)
    {
        int turnIndex = 0;

        // Authoritative project context comes from top-level cwd/gitBranch
        // fields carried on most record types in the transcript. The
        // decoded directory name is only a fallback for transcripts that
        // surface no cwd before the first assistant turn.
        string lastKnownCwd = file.FallbackCwd;
        string? lastKnownGitBranch = null;

        // Claude Code may be appending to the file while it is read.
        await using var stream = new FileStream(
            file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                // Update running project context from every record that
                // carries it, regardless of whether this record counts.
                var recCwd = GetStringOrNull(root, "cwd");
                if (!string.IsNullOrEmpty(recCwd)) lastKnownCwd = recCwd!;
                var recBranch = GetStringOrNull(root, "gitBranch");
                if (!string.IsNullOrEmpty(recBranch)) lastKnownGitBranch = recBranch;

                if (!root.TryGetProperty("message", out var msg)) continue;
                if (msg.ValueKind != JsonValueKind.Object) continue;
                if (!msg.TryGetProperty("usage", out var usage)) continue;
                if (usage.ValueKind != JsonValueKind.Object) continue;

                // Skip Claude Code "synthetic" marker records — these are
                // internal protocol events (compaction boundaries, session
                // metadata) that pollute usage aggregates with ghost buckets.
                var model = GetStringOrNull(msg, "model");
                if (model == "<synthetic>") continue;

                if (ParseTimestampMs(root) is not { } tsMs) continue;

                var lineId = GetStringOrNull(root, "uuid");
                var key = GetStringOrNull(msg, "id");
                if (string.IsNullOrEmpty(key)) key = lineId;
                if (string.IsNullOrEmpty(key)) continue;

                var read = new UsageEvent(
                    Host: HostConst,
                    HostEventId: key,
                    SessionId: file.SessionId,
                    TimestampMs: tsMs,
                    TurnIndex: turnIndex,
                    Model: model,
                    ProjectPath: lastKnownCwd,
                    ProjectRepo: null,
                    ProjectBranch: lastKnownGitBranch,
                    ProjectCommit: null,
                    InteractionId: null,
                    InputTokens: GetIntOrNull(usage, "input_tokens"),
                    CacheCreation5m: GetCacheCreation(usage, "ephemeral_5m_input_tokens"),
                    CacheCreation1h: GetCacheCreation(usage, "ephemeral_1h_input_tokens"),
                    CacheRead: GetIntOrNull(usage, "cache_read_input_tokens"),
                    OutputTokens: GetIntOrNull(usage, "output_tokens"),
                    ServiceTier: GetStringOrNull(usage, "service_tier"),
                    ServerToolUseJson: GetRawJsonOrNull(usage, "server_tool_use"),
                    HostRequestId: null);

                if (messages.Add(read, lineId)) turnIndex++;
            }
            catch (JsonException) { }
            catch (InvalidOperationException) { }   // a property name with a lone surrogate escape
        }
    }

    /// <summary>Lines gathered by message key, in the order first seen.</summary>
    private sealed class OrderedMessages
    {
        private readonly Dictionary<string, int> _indexByKey = new(StringComparer.Ordinal);
        private readonly List<(UsageEvent Event, List<string> LineIds)> _messages = [];

        /// <summary>True when the line starts a message not seen before.</summary>
        public bool Add(UsageEvent line, string? lineId)
        {
            var isNew = !_indexByKey.TryGetValue(line.HostEventId, out var index);
            if (isNew)
            {
                index = _messages.Count;
                _indexByKey.Add(line.HostEventId, index);
                _messages.Add((line, []));
            }

            var (first, lineIds) = _messages[index];
            if (!isNew)
            {
                _messages[index] = (first with
                {
                    InputTokens = Larger(first.InputTokens, line.InputTokens),
                    CacheCreation5m = Larger(first.CacheCreation5m, line.CacheCreation5m),
                    CacheCreation1h = Larger(first.CacheCreation1h, line.CacheCreation1h),
                    CacheRead = Larger(first.CacheRead, line.CacheRead),
                    OutputTokens = Larger(first.OutputTokens, line.OutputTokens),
                    ServiceTier = first.ServiceTier ?? line.ServiceTier,
                    ServerToolUseJson = first.ServerToolUseJson ?? line.ServerToolUseJson,
                }, lineIds);
            }

            if (!string.IsNullOrEmpty(lineId) && !lineIds.Contains(lineId)) lineIds.Add(lineId);
            return isNew;
        }

        public List<UsageMessage> ToList() =>
            _messages.Select(m => new UsageMessage(m.Event, m.LineIds)).ToList();

        private static int? Larger(int? a, int? b) =>
            a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    }

    // --- helpers ---------------------------------------------------------

    /// <summary>
    /// Claude Code encodes cwd paths into directory names by replacing
    /// forward-slashes with hyphens. A double-hyphen ("--") is the escape
    /// for a literal hyphen in the original path. Reverses that.
    /// </summary>
    /// <remarks>
    /// Edge case: a triple-hyphen sequence ("---") is ambiguous — both the
    /// real path "/-foo" and "-/foo" encode to "---foo", and this decoder
    /// resolves in favor of "-/foo" (sentinel replacement produces "-/").
    /// Practically irrelevant on real filesystems (no modern cwd starts
    /// with "/-..."), but documented here so any future debugging over
    /// oddly-named paths has a clear explanation.
    /// </remarks>
    internal static string DecodeProjectDirName(string encoded)
    {
        if (string.IsNullOrEmpty(encoded)) return encoded;

        // Walk the string replacing `--` with `\x01` (temporary sentinel),
        // then single `-` with `/`, then sentinel back to `-`.
        const char SENTINEL = '\x01';
        var step1 = encoded.Replace("--", SENTINEL.ToString());
        var step2 = step1.Replace('-', '/');
        var step3 = step2.Replace(SENTINEL, '-');
        return step3;
    }

    private static long? ParseTimestampMs(JsonElement root)
    {
        var s = GetStringOrNull(root, "timestamp");
        if (!string.IsNullOrEmpty(s)
            && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }
        return null;
    }

    private static int? GetIntOrNull(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v)) return null;
        // NOTE: TryGetInt32 returns false (→ null) for values exceeding
        // Int32.MaxValue (~2.15B). Realistic single-turn token counts are
        // far below this today. If cache_creation aggregates ever grow
        // past the limit, switch UsageEvent.*Tokens to long? and use
        // TryGetInt64 here. Silent-truncation is preferred over throwing
        // to keep the parser robust against unexpected schema changes.
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            _ => null,
        };
    }

    private static string? GetStringOrNull(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v)) return null;
        if (v.ValueKind != JsonValueKind.String) return null;
        // GetString throws on a lone surrogate escape; the line's tokens still count.
        try { return v.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>
    /// cache_creation lives in a nested object: usage.cache_creation.{ephemeral_5m,ephemeral_1h}_input_tokens.
    /// Returns null if the nested object is absent or the specific field is missing.
    /// </summary>
    private static int? GetCacheCreation(JsonElement usage, string fieldName)
    {
        if (!usage.TryGetProperty("cache_creation", out var cc)) return null;
        if (cc.ValueKind != JsonValueKind.Object) return null;
        return GetIntOrNull(cc, fieldName);
    }

    private static string? GetRawJsonOrNull(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Null || v.ValueKind == JsonValueKind.Undefined) return null;
        return v.GetRawText();
    }
}

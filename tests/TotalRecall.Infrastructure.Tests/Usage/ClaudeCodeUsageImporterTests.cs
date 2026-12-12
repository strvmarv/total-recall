using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Usage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Usage;

public sealed class ClaudeCodeUsageImporterTests : System.IDisposable
{
    private readonly string _projectsDir;

    public ClaudeCodeUsageImporterTests()
    {
        _projectsDir = Path.Combine(Path.GetTempPath(), "tr-cc-usage-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_projectsDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_projectsDir)) Directory.Delete(_projectsDir, recursive: true); } catch { }
    }

    private string CopyFixtureAsSession(string sessionId, string projectEncodedCwd)
    {
        var projectDir = Path.Combine(_projectsDir, projectEncodedCwd);
        Directory.CreateDirectory(projectDir);
        var fixture = Path.Combine(System.AppContext.BaseDirectory, "Usage", "Fixtures", "claude-code-sample.jsonl");
        var dest = Path.Combine(projectDir, sessionId + ".jsonl");
        File.Copy(fixture, dest, overwrite: true);
        return dest;
    }

    private static async Task<List<UsageEvent>> Drain(ClaudeCodeUsageImporter imp, long sinceMs)
    {
        var list = new List<UsageEvent>();
        await foreach (var e in imp.ScanAsync(sinceMs, CancellationToken.None))
            list.Add(e);
        return list;
    }

    [Fact]
    public void Detect_NoProjectsDir_ReturnsFalse()
    {
        var imp = new ClaudeCodeUsageImporter(projectsDir: "/nonexistent/path");
        Assert.False(imp.Detect());
    }

    [Fact]
    public void Detect_ExistingDir_ReturnsTrue()
    {
        var imp = new ClaudeCodeUsageImporter(_projectsDir);
        Assert.True(imp.Detect());
    }

    [Fact]
    public async Task ScanAsync_FixtureTranscript_YieldsTwoEvents()
    {
        CopyFixtureAsSession("abc-session", "-Users-test-project");
        var imp = new ClaudeCodeUsageImporter(_projectsDir);

        var events = await Drain(imp, sinceMs: 0);

        // Only rec-2 and rec-3 emit events:
        //  - rec-1 is a user message (no usage)
        //  - malformed line skipped
        //  - rec-4 has no usage
        //  - rec-5 has usage but model="<synthetic>" — filtered out
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task ScanAsync_FullUsageRecord_PopulatesAllFields()
    {
        CopyFixtureAsSession("abc-session", "-Users-test-project");
        var imp = new ClaudeCodeUsageImporter(_projectsDir);

        var events = await Drain(imp, sinceMs: 0);
        var rec2 = events.First(e => e.HostEventId == "rec-2");

        Assert.Equal("claude-code", rec2.Host);
        Assert.Equal("abc-session", rec2.SessionId);
        Assert.Equal("claude-opus-4.1", rec2.Model);
        Assert.Equal(100, rec2.InputTokens);
        Assert.Equal(300, rec2.CacheCreation5m);
        Assert.Equal(200, rec2.CacheCreation1h);
        Assert.Equal(200, rec2.CacheRead);
        Assert.Equal(50, rec2.OutputTokens);
        Assert.Equal("standard", rec2.ServiceTier);
        Assert.NotNull(rec2.ServerToolUseJson);
        Assert.Contains("web_search", rec2.ServerToolUseJson!);
        Assert.Null(rec2.ProjectRepo);   // Claude Code never populates this
        Assert.Equal("feature/x", rec2.ProjectBranch);   // taken from top-level gitBranch on the record
        Assert.Equal(0, rec2.TurnIndex);   // first assistant turn with usage → index 0

        var rec3 = events.First(e => e.HostEventId == "rec-3");
        Assert.Equal(1, rec3.TurnIndex);   // second assistant turn with usage → index 1
    }

    [Fact]
    public async Task ScanAsync_MinimalUsageRecord_LeavesCacheFieldsNull()
    {
        CopyFixtureAsSession("abc-session", "-Users-test-project");
        var imp = new ClaudeCodeUsageImporter(_projectsDir);

        var events = await Drain(imp, sinceMs: 0);
        var rec3 = events.First(e => e.HostEventId == "rec-3");

        Assert.Equal(75, rec3.InputTokens);
        Assert.Equal(20, rec3.OutputTokens);
        Assert.Null(rec3.CacheCreation5m);
        Assert.Null(rec3.CacheCreation1h);
        Assert.Null(rec3.CacheRead);
    }

    private const string DefaultTs = "2026-04-09T10:00:05.000Z";

    private static string Line(
        string? uuid, string? messageId, int output = 5, string? timestamp = DefaultTs)
    {
        var uuidJson = uuid is null ? "" : $"\"uuid\":\"{uuid}\",";
        var tsJson = timestamp is null ? "" : $"\"timestamp\":\"{timestamp}\",";
        var idJson = messageId is null ? "" : $"\"id\":\"{messageId}\",";
        return "{" + uuidJson + tsJson + "\"type\":\"assistant\",\"message\":{" + idJson
            + "\"model\":\"claude-opus-4.1\",\"usage\":{\"input_tokens\":10,\"output_tokens\":" + output + "}}}";
    }

    private string WriteTranscript(string relativePath, params string[] lines)
    {
        var path = Path.Combine(_projectsDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static void SetModified(string path, long ms) =>
        File.SetLastWriteTimeUtc(path, System.DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);

    private Task<UsageScan> Scan(long sinceMs = 0, System.Func<long>? nowMs = null) =>
        new ClaudeCodeUsageImporter(_projectsDir, nowMs).ScanMessagesAsync(sinceMs, CancellationToken.None);

    [Fact]
    public async Task ScanMessages_ManyLinesOfOneMessage_YieldOneWithTheLargestValues()
    {
        WriteTranscript("proj/S1.jsonl",
            Line("a", "msg_1", output: 2, timestamp: "2026-04-09T10:00:05.000Z"),
            Line("b", "msg_1", output: 40, timestamp: "2026-04-09T10:00:09.000Z"));

        var message = Assert.Single((await Scan()).Messages);

        Assert.Equal("msg_1", message.Event.HostEventId);
        Assert.Equal(40, message.Event.OutputTokens);
        Assert.Equal(new[] { "a", "b" }, message.LineIds);
        Assert.Equal(
            new System.DateTimeOffset(2026, 4, 9, 10, 0, 5, System.TimeSpan.Zero).ToUnixTimeMilliseconds(),
            message.Event.TimestampMs);
    }

    [Fact]
    public async Task ScanMessages_SubagentFiles_BelongToTheParentSession()
    {
        WriteTranscript("proj/S1/subagents/agent-x.jsonl", Line("a", "msg_x"));
        WriteTranscript("proj/S1/subagents/workflows/wf_1/agent-y.jsonl", Line("b", "msg_y"));

        var scan = await Scan();

        Assert.Equal(2, scan.Messages.Count);
        Assert.All(scan.Messages, m => Assert.Equal("S1", m.Event.SessionId));
    }

    [Fact]
    public async Task ScanMessages_MessageInSessionAndSubagentFile_IsOne()
    {
        WriteTranscript("proj/S1/subagents/agent-x.jsonl", Line("b", "msg_1", output: 2));
        WriteTranscript("proj/S1.jsonl", Line("a", "msg_1", output: 2478));

        var message = Assert.Single((await Scan()).Messages);

        Assert.Equal(2478, message.Event.OutputTokens);
        Assert.Equal(new[] { "a", "b" }, message.LineIds);
        Assert.Equal("S1", message.Event.SessionId);
    }

    [Fact]
    public async Task ScanMessages_KeyFallsBackToUuid()
    {
        WriteTranscript("proj/S1.jsonl",
            Line("no-id", messageId: null),
            Line("empty-id", messageId: ""),
            Line(uuid: null, messageId: null),
            Line("no-ts", "msg_no_ts", timestamp: null),
            Line("bad-ts", "msg_bad_ts", timestamp: "yesterday"));

        var scan = await Scan();

        Assert.Equal(new[] { "no-id", "empty-id" }, scan.Messages.Select(m => m.Event.HostEventId));
    }

    [Fact]
    public async Task ScanMessages_HalfWrittenLastLine_IsSkipped()
    {
        var whole = Line("a", "msg_1");
        var path = WriteTranscript("proj/S1.jsonl", whole);
        File.AppendAllText(path, Line("b", "msg_2")[..40]);

        var message = Assert.Single((await Scan()).Messages);

        Assert.Equal("msg_1", message.Event.HostEventId);
    }

    [Fact]
    public async Task ScanMessages_WatermarkSelectsFilesNotLines()
    {
        var since = new System.DateTimeOffset(2026, 5, 1, 0, 0, 0, System.TimeSpan.Zero).ToUnixTimeMilliseconds();
        var old = WriteTranscript("proj/A.jsonl", Line("a", "msg_a"));
        var fresh = WriteTranscript("proj/B.jsonl", Line("b", "msg_b"));   // timestamped before `since`
        SetModified(old, since - 1000);
        SetModified(fresh, since + 1000);

        var message = Assert.Single((await Scan(since)).Messages);

        Assert.Equal("msg_b", message.Event.HostEventId);
    }

    [Fact]
    public async Task ScanMessages_NextWatermark_IsTheScanStart()
    {
        WriteTranscript("proj/S1.jsonl", Line("a", "msg_1"));

        var scan = await Scan(nowMs: () => 5000);

        Assert.Equal(5000, scan.NextWatermarkMs);
        Assert.Empty(scan.UnreadableFiles);
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("locked/S2/subagents")]
    public async Task ScanMessages_UnlistableFolder_HoldsTheWatermarkAtSince(string relativeFolder)
    {
        if (System.OperatingSystem.IsWindows()) return;

        WriteTranscript("locked/S2/subagents/agent-x.jsonl", Line("x", "msg_hidden"));
        WriteTranscript("open/S1.jsonl", Line("a", "msg_1"));
        var folder = Path.Combine(_projectsDir, relativeFolder);
        var mode = File.GetUnixFileMode(folder);

        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            var scan = await Scan(sinceMs: 100, nowMs: () => 5000);

            Assert.Equal(new[] { folder }, scan.UnreadableFiles);
            Assert.Equal(100, scan.NextWatermarkMs);
            Assert.Equal("msg_1", Assert.Single(scan.Messages).Event.HostEventId);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    [Fact]
    public async Task ScanMessages_NonObjectLine_IsSkipped()
    {
        WriteTranscript("proj/S1.jsonl", "[1,2]", Line("a", "msg_1"));

        Assert.Single((await Scan()).Messages);
    }

    [Fact]
    public async Task ScanMessages_LoneSurrogateInAString_StillCountsTheLine()
    {
        var bad = Line("a", "msg_1", output: 7).Replace("{\"uuid\"", "{\"cwd\":\"\\ud800\",\"uuid\"");
        WriteTranscript("proj/S1.jsonl", bad, Line("b", "msg_2", output: 9));

        var scan = await Scan();

        Assert.Equal(new[] { "msg_1", "msg_2" }, scan.Messages.Select(m => m.Event.HostEventId));
        Assert.Equal(new int?[] { 7, 9 }, scan.Messages.Select(m => m.Event.OutputTokens));
    }

    [Fact]
    public async Task ScanMessages_LoneSurrogateInAPropertyName_SkipsOnlyThatLine()
    {
        var bad = Line("a", "msg_1").Replace("{\"uuid\"", "{\"\\ud800_long_property_name\":1,\"uuid\"");
        WriteTranscript("proj/S1.jsonl", bad, Line("b", "msg_2"));

        var message = Assert.Single((await Scan()).Messages);

        Assert.Equal("msg_2", message.Event.HostEventId);
    }

    [Fact]
    public async Task ScanMessages_LinkedFolderUnderSubagents_IsNotEntered()
    {
        if (System.OperatingSystem.IsWindows()) return;

        WriteTranscript("proj/S1/subagents/agent-x.jsonl", Line("a", "msg_1"));
        var outside = Path.GetDirectoryName(WriteTranscript("elsewhere/x/y/agent-z.jsonl", Line("z", "msg_linked")))!;
        var subagents = Path.Combine(_projectsDir, "proj", "S1", "subagents");
        Directory.CreateSymbolicLink(Path.Combine(subagents, "out"), outside);
        Directory.CreateSymbolicLink(Path.Combine(subagents, "self"), subagents);

        var scan = await Scan();

        Assert.Equal("msg_1", Assert.Single(scan.Messages).Event.HostEventId);
        Assert.Empty(scan.UnreadableFiles);
    }

    [Fact]
    public async Task ScanMessages_UnreadableFile_IsReportedAndHoldsTheWatermark()
    {
        var held = WriteTranscript("proj/A.jsonl", Line("a", "msg_a"));
        WriteTranscript("proj/B.jsonl", Line("b", "msg_b"));
        SetModified(held, 1000);

        using var handle = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var scan = await Scan(nowMs: () => 5000);

        Assert.Equal(new[] { held }, scan.UnreadableFiles);
        Assert.Equal(1000, scan.NextWatermarkMs);
        Assert.Equal("msg_b", Assert.Single(scan.Messages).Event.HostEventId);
    }

    [Fact]
    public async Task ScanAsync_EmptyDir_YieldsNothing()
    {
        var imp = new ClaudeCodeUsageImporter(_projectsDir);
        var events = await Drain(imp, sinceMs: 0);
        Assert.Empty(events);
    }

    [Fact]
    public async Task ScanAsync_ProjectPath_PrefersRecordCwdOverEncodedDirName()
    {
        // Bug 3 regression: the authoritative project path comes from the
        // top-level cwd field on records, NOT the reverse-mapped encoded
        // directory name (which corrupts real hyphens). Even if the encoded
        // dir name says "totally-different", the events should report
        // whatever cwd the records themselves carry.
        CopyFixtureAsSession("s1", "-Users-totally-different-path");
        var imp = new ClaudeCodeUsageImporter(_projectsDir);

        var events = await Drain(imp, sinceMs: 0);

        Assert.NotEmpty(events);
        // All emitted events must use the cwd carried by the records
        // (set on rec-1/rec-2 in the fixture), preserving real hyphens.
        foreach (var e in events)
            Assert.Equal("/Users/real/total-recall", e.ProjectPath);
    }

    [Fact]
    public async Task ScanAsync_ProjectPath_FallsBackToDecodedDirName_WhenNoCwdOnRecords()
    {
        // Fallback: if no record surfaces a cwd, the decoded dir name
        // is used. Write a minimal transcript here (single assistant
        // record with usage but no cwd/gitBranch top-level fields).
        var projectDir = Path.Combine(_projectsDir, "-Users-strvmarv-source-total--recall");
        Directory.CreateDirectory(projectDir);
        var jsonl = Path.Combine(projectDir, "fallback.jsonl");
        File.WriteAllText(jsonl,
            "{\"uuid\":\"r1\",\"timestamp\":\"2026-04-09T10:00:05.000Z\",\"sessionId\":\"s1\",\"type\":\"assistant\",\"message\":{\"role\":\"assistant\",\"model\":\"claude-opus-4.1\",\"usage\":{\"input_tokens\":10,\"output_tokens\":5}}}\n");

        var imp = new ClaudeCodeUsageImporter(_projectsDir);
        var events = await Drain(imp, sinceMs: 0);

        Assert.Single(events);
        // Decoded: "-Users-strvmarv-source-total--recall"
        //   single hyphens → slashes, "--" → "-"
        Assert.Equal("/Users/strvmarv/source/total-recall", events[0].ProjectPath);
    }

    [Fact]
    public async Task ScanAsync_SyntheticModelRecord_IsSkipped()
    {
        // Bug 2 regression: records with model="<synthetic>" are Claude Code
        // internal protocol markers and must not contribute to usage
        // aggregates, even though they carry a valid usage block.
        CopyFixtureAsSession("abc-session", "-Users-test-project");
        var imp = new ClaudeCodeUsageImporter(_projectsDir);

        var events = await Drain(imp, sinceMs: 0);

        Assert.DoesNotContain(events, e => e.Model == "<synthetic>");
        Assert.DoesNotContain(events, e => e.HostEventId == "rec-5");
    }
}

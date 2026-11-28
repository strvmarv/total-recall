using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

public sealed class PiRecordMapperTests
{
    private const string Iso = "2026-01-01T00:00:05.000Z";
    private const string Ts = "\"timestamp\":\"" + Iso + "\"";

    private static IReadOnlyList<TranscriptRecord> Map(string json, long start = 10, long end = 99)
    {
        using var doc = JsonDocument.Parse(json);
        return PiRecordMapper.Map(doc.RootElement, start, end);
    }

    private static string Message(string role, string body) =>
        "{\"type\":\"message\",\"id\":\"m1\",\"parentId\":null," + Ts + ",\"message\":{\"role\":\"" + role + "\"," + body + "}}";

    private static string User(string content) => Message("user", "\"content\":" + content);

    private static string Assistant(string blocks, string extra = "") =>
        Message("assistant", "\"content\":[" + blocks + "]" + extra);

    private static string ToolCall(string name, string arguments) =>
        "{\"type\":\"toolCall\",\"id\":\"c1\",\"name\":\"" + name + "\",\"arguments\":" + arguments + "}";

    private static string Text(string text) => "{\"type\":\"text\",\"text\":\"" + JsonEncodedText.Encode(text) + "\"}";

    private static string Entry(string type, string fields = "") =>
        "{\"type\":\"" + type + "\",\"id\":\"x1\",\"parentId\":null," + Ts + fields + "}";

    private static TranscriptRecord Single(IReadOnlyList<TranscriptRecord> records)
    {
        Assert.Single(records);
        return records[0];
    }

    [Fact]
    public void User_StringContent()
    {
        var r = Single(Map(User("\"Please fix the build\"")));
        Assert.Equal(RecordKind.UserText, r.Kind);
        Assert.Equal("Please fix the build", r.Text);
        Assert.Null(r.ToolName);
        Assert.Equal(10, r.StartOffset);
        Assert.Equal(99, r.EndOffset);
    }

    [Fact]
    public void User_TextBlocksJoined_ImagesIgnored()
    {
        var r = Single(Map(User("[" + Text("first") + ",{\"type\":\"image\",\"data\":\"AAAA\",\"mimeType\":\"image/png\"}," + Text("second") + "]")));
        Assert.Equal(RecordKind.UserText, r.Kind);
        Assert.Equal("first\n\nsecond", r.Text);
    }

    [Fact]
    public void User_EmptyText_IsNothing()
    {
        Assert.Empty(Map(User("\"\"")));
        Assert.Empty(Map(User("\"  \\n \"")));
        Assert.Empty(Map(User("[]")));
        Assert.Empty(Map(User("[" + Text(" ") + ",{\"type\":\"image\",\"data\":\"AAAA\"}]")));
    }

    [Fact]
    public void Assistant_TextAndToolCalls_ThinkingDropped()
    {
        var records = Map(Assistant(
            "{\"type\":\"thinking\",\"thinking\":\"secret plan\"}," + Text("I will look.") + ","
            + ToolCall("bash", "{\"command\":\"ls -l\"}") + "," + Text("And read.") + ","
            + ToolCall("read", "{\"path\":\"a.txt\"}")));
        Assert.Collection(records,
            r => { Assert.Equal(RecordKind.AssistantText, r.Kind); Assert.Equal("I will look.\n\nAnd read.", r.Text); },
            r => { Assert.Equal(RecordKind.ToolStub, r.Kind); Assert.Equal("bash", r.ToolName); Assert.Equal("ls -l", r.Text); },
            r => { Assert.Equal(RecordKind.ToolStub, r.Kind); Assert.Equal("read", r.ToolName); Assert.Equal("a.txt", r.Text); });
        Assert.DoesNotContain(records, r => r.Text is not null && r.Text.Contains("secret plan", StringComparison.Ordinal));
    }

    [Fact]
    public void Assistant_ErrorOrAborted_KeptAsItIs()
    {
        var error = Single(Map(Assistant(Text("partial answer"), ",\"stopReason\":\"error\",\"errorMessage\":\"overloaded\"")));
        Assert.Equal(RecordKind.AssistantText, error.Kind);
        Assert.Equal("partial answer", error.Text);
        var aborted = Single(Map(Assistant(Text("cut short"), ",\"stopReason\":\"aborted\"")));
        Assert.Equal("cut short", aborted.Text);
        Assert.Empty(Map(Assistant("", ",\"stopReason\":\"aborted\"")));
    }

    [Fact]
    public void ToolResult_IsError_IsToolError_OtherwiseNothing()
    {
        var r = Single(Map(Message("toolResult",
            "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"content\":[" + Text("no such table") + "," + Text("exit 1") + "],\"isError\":true")));
        Assert.Equal(RecordKind.ToolError, r.Kind);
        Assert.Equal("no such table\n\nexit 1", r.Text);

        Assert.Empty(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"read\",\"content\":[" + Text("file body") + "],\"isError\":false")));
        Assert.Empty(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"read\",\"content\":[" + Text("file body") + "]")));
    }

    [Fact]
    public void ToolResult_IsError_WithoutText_IsNothing()
    {
        Assert.Empty(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"isError\":true")));
        Assert.Empty(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"content\":[],\"isError\":true")));
        Assert.Empty(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"content\":[" + Text("") + "],\"isError\":true")));
        Assert.Empty(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"content\":[" + Text(" \n ") + "],\"isError\":true")));

        var r = Single(Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"content\":[" + Text("boom") + "],\"isError\":true")));
        Assert.Equal(RecordKind.ToolError, r.Kind);
        Assert.Equal("boom", r.Text);
    }

    [Fact]
    public void BashExecution_IsBashStubWithCommand_OutputDropped()
    {
        var records = Map(Message("bashExecution",
            "\"command\":\"git status\",\"output\":\"zqpbashoutput\",\"exitCode\":0,\"cancelled\":false,\"truncated\":false"));
        var r = Single(records);
        Assert.Equal(RecordKind.ToolStub, r.Kind);
        Assert.Equal("bash", r.ToolName);
        Assert.Equal("git status", r.Text);
    }

    [Fact]
    public void SystemAndUnknownRoles_AreNothing()
    {
        Assert.Empty(Map(Message("system", "\"content\":\"You are pi\"")));
        Assert.Empty(Map(Message("zz-role", "\"content\":\"words\"")));
        Assert.Empty(Map(Message("custom", "\"content\":[" + Text("words") + "]")));
    }

    [Fact]
    public void Compaction_BoundaryThenSummary()
    {
        var records = Map(Entry("compaction", ",\"summary\":\"the zqpsummary\",\"firstKeptEntryId\":\"a\",\"tokensBefore\":1000"));
        Assert.Collection(records,
            r => { Assert.Equal(RecordKind.CompactionBoundary, r.Kind); Assert.Null(r.Text); },
            r => { Assert.Equal(RecordKind.CompactionSummary, r.Kind); Assert.Equal("the zqpsummary", r.Text); });

        var blank = Single(Map(Entry("compaction", ",\"summary\":\" \"")));
        Assert.Equal(RecordKind.CompactionBoundary, blank.Kind);
        Assert.Equal(RecordKind.CompactionBoundary, Single(Map(Entry("compaction"))).Kind);
    }

    [Fact]
    public void BranchSummary_IsASummary()
    {
        var r = Single(Map(Entry("branch_summary", ",\"fromId\":\"a\",\"summary\":\"the abandoned branch\"")));
        Assert.Equal(RecordKind.CompactionSummary, r.Kind);
        Assert.Equal("the abandoned branch", r.Text);
        Assert.Empty(Map(Entry("branch_summary", ",\"summary\":\"\"")));
    }

    [Theory]
    [InlineData("total-recall-context", false)]
    [InlineData("subagent-notification", true)]
    [InlineData("another-extension", true)]
    public void CustomMessage_EveryCustomType_IsNothing(string customType, bool display)
    {
        Assert.Empty(Map(Entry("custom_message",
            ",\"customType\":\"" + customType + "\",\"content\":\"injected words\",\"display\":" + (display ? "true" : "false"))));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("usage")]
    [InlineData("custom")]
    [InlineData("model_change")]
    [InlineData("thinking_level_change")]
    [InlineData("session_info")]
    [InlineData("label")]
    [InlineData("context_edit")]
    [InlineData("zz-unknown")]
    public void IgnoredTypes_AreNothing_NotErrors(string type)
    {
        Assert.Empty(Map(Entry(type, ",\"summary\":\"not read\",\"content\":\"not read\"")));
    }

    [Theory]
    [InlineData("{\"command\":\"ls\"}", "ls")]
    [InlineData("{\"path\":\"a.txt\",\"command\":\"ls\"}", "ls")]
    [InlineData("{\"file_path\":\"b.txt\"}", "b.txt")]
    [InlineData("{\"pattern\":\"*.cs\"}", "*.cs")]
    [InlineData("{\"url\":\"https://example.test\"}", "https://example.test")]
    [InlineData("{\"query\":\"pi sessions\"}", "pi sessions")]
    [InlineData("{\"description\":\"find it\"}", "find it")]
    [InlineData("{\"question\":\"which one?\"}", "which one?")]
    [InlineData("{\"other\":\"x\"}", "x")]
    [InlineData("{\"n\":1,\"other\":\"y\"}", "y")]
    [InlineData("{\"n\":1}", null)]
    [InlineData("{\"command\":\"\"}", null)]
    [InlineData("{\"command\":\"\",\"path\":\"p\"}", "p")]
    [InlineData("{\"command\":5,\"other\":\"z\"}", "z")]
    [InlineData("{}", null)]
    [InlineData("\"not an object\"", null)]
    public void StubDetail_FollowsTheOrder(string arguments, string? expected)
    {
        var r = Single(Map(Assistant(ToolCall("tool", arguments))));
        Assert.Equal(RecordKind.ToolStub, r.Kind);
        Assert.Equal("tool", r.ToolName);
        Assert.Equal(expected, r.Text);
    }

    [Fact]
    public void Timestamp_IsTheEntrysIso()
    {
        // The message's own millisecond timestamp is not the one read.
        var records = Map(Assistant(Text("a") + "," + ToolCall("bash", "{\"command\":\"ls\"}"), ",\"timestamp\":1"));
        var expected = DateTimeOffset.Parse(Iso, System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(records, r => Assert.Equal(expected, r.Ts));

        var compaction = Map(Entry("compaction", ",\"summary\":\"s\""));
        Assert.All(compaction, r => Assert.Equal(expected, r.Ts));

        var noTs = Single(Map("{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"q\"}}"));
        Assert.Null(noTs.Ts);
    }

    [Theory]
    [InlineData("\"x\"")]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"type\":5}")]
    [InlineData("{\"type\":null}")]
    [InlineData("{\"type\":\"message\"}")]
    [InlineData("{\"type\":\"message\",\"message\":\"x\"}")]
    [InlineData("{\"type\":\"message\",\"message\":null}")]
    [InlineData("{\"type\":\"message\",\"message\":[]}")]
    public void BadLines_Throw(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<InvalidOperationException>(() => PiRecordMapper.Map(doc.RootElement, 0, 1));
    }

    [Theory]
    [InlineData("{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"a \\ud800 b\"}}")]
    [InlineData("{\"type\":\"message\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"\\udc00\"}]}}")]
    [InlineData("{\"type\":\"message\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"toolCall\",\"name\":\"bash\",\"arguments\":{\"command\":\"\\ud800\"}}]}}")]
    [InlineData("{\"type\":\"message\",\"message\":{\"role\":\"toolResult\",\"isError\":true,\"content\":[{\"type\":\"text\",\"text\":\"\\ud800\"}]}}")]
    [InlineData("{\"type\":\"compaction\",\"summary\":\"\\ud800\"}")]
    [InlineData("{\"type\":\"message\\ud800\"}")]
    public void UndecodableString_Throws(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<InvalidOperationException>(() => PiRecordMapper.Map(doc.RootElement, 0, 1));
    }

    [Fact]
    public void UndecodableStringInIgnoredPlaces_IsNotAnError()
    {
        var records = Map(Assistant("{\"type\":\"thinking\",\"thinking\":\"\\ud800\"}," + Text("fine")));
        Assert.Equal("fine", Single(records).Text);
        Assert.Empty(Map(Message("toolResult", "\"content\":[{\"type\":\"text\",\"text\":\"\\ud800\"}],\"isError\":false")));
        Assert.Empty(Map(Entry("custom_message", ",\"customType\":\"x\",\"content\":\"\\ud800\"")));
    }

    [Fact]
    public void Error_CutTo500_AfterRedaction()
    {
        var secret = new FakeSecrets(11).Get("github-token");
        foreach (var at in new[] { 490, 470 })
        {
            var raw = Padded(at, secret, 2000);
            Assert.Equal(at, raw.IndexOf(secret, StringComparison.Ordinal));
            Assert.Equal(2000, raw.Length);

            var records = Map(Message("toolResult", "\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"content\":[" + Text(raw) + "],\"isError\":true"));
            var built = ExchangeBuilder.Build(records, null, 0);
            var text = Assert.Single(Assert.Single(built.Units).Blocks).Text;

            Assert.StartsWith("[error: ", text);
            Assert.EndsWith("...]", text);
            Assert.True(text.Length <= "[error: ".Length + ExchangeBuilder.ErrorLimit + "...]".Length);
            foreach (var w in LeakScan.Windows(secret))
                Assert.DoesNotContain(w, text, StringComparison.OrdinalIgnoreCase);
            // The secret is redacted before the cut: where the marker fits under 500 it is stored whole, and where it
            // would straddle 500 the cut moves before it, so neither the secret nor part of the marker remains.
            if (at == 470) Assert.Contains("[redacted:token]", text, StringComparison.Ordinal);
            else Assert.DoesNotContain("[redacted", text, StringComparison.Ordinal);
        }
    }

    private static string Padded(int secretStart, string secret, int total)
    {
        var sb = new StringBuilder(total);
        while (sb.Length < secretStart - 1) sb.Append("alpha beta ");
        sb.Length = secretStart - 1;
        sb.Append(' ').Append(secret).Append(' ');
        while (sb.Length < total) sb.Append("gamma delta ");
        sb.Length = total;
        return sb.ToString();
    }
}

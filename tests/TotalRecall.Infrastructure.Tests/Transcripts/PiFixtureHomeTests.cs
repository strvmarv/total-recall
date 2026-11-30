using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TotalRecall.Infrastructure.Eval;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>The pi fixture corpus and its harness (sub-spec section 7): placement, rendering, the copied-history shape.</summary>
public sealed class PiFixtureHomeTests
{
    private const string Cwd = "/tmp/work/a";
    private const string Id = "01a1f222-0391-72be-9b34-3529b517bd7a";
    private const string ParentPath = "/tmp/pi/sessions/--tmp-work-a--/2026-01-01T00-00-00-000Z_parent.jsonl";

    private static readonly string[] AllFixtures =
    {
        "branch", "child", "child-followup", "child-reopened", "clone", "compaction", "error", "fork", "fork-early",
        "fork-parent", "handoff", "injected", "secrets",
    };

    private static readonly string[] SecretNames =
    {
        "github-token", "github-pat", "gitlab-token", "slack-token", "openai-key", "anthropic-key", "openai-project-key",
        "openai-svcacct-key", "openai-admin-key", "aws-key", "private-key", "private-key-unterminated", "pgp-private-key",
        "bearer-token", "url-password", "api-key-value",
    };

    public static IEnumerable<object[]> FixtureNames() => AllFixtures.Select(n => new object[] { n });

    private static List<JsonElement> Lines(byte[] bytes)
    {
        var list = new List<JsonElement>();
        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n'))
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            list.Add(doc.RootElement.Clone());
        }
        return list;
    }

    private static DateTimeOffset Time(JsonElement e) =>
        DateTimeOffset.Parse(e.GetProperty("timestamp").GetString()!, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Corpus_HoldsTheThirteenFixtures()
    {
        var names = Directory.GetFiles(PiFixtureHome.FixturesDir, "*.jsonl")
            .Select(Path.GetFileNameWithoutExtension).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(AllFixtures, names);
    }

    [Fact]
    public void EncodeDir_IsPisFolderName()
    {
        Assert.Equal("--tmp-work-a--", PiFixtureHome.EncodeDir("/tmp/work/a"));
        Assert.Equal("--C--Users-a b--", PiFixtureHome.EncodeDir("C:\\Users\\a b"));
        Assert.Equal("--home-u-my.repo--", PiFixtureHome.EncodeDir("/home/u/my.repo"));
    }

    [Fact]
    public void FileName_IsTimestampUnderscoreId()
    {
        var t = new DateTimeOffset(2026, 11, 19, 4, 47, 57, 842, TimeSpan.Zero);
        Assert.Equal("2026-11-19T04-47-57-842Z_abc.jsonl", PiFixtureHome.FileName(t, "abc"));
    }

    [Fact]
    public void Place_NestedLayout_NameAndFolder()
    {
        using var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id);

        Assert.Equal(Path.Combine(home.SessionsDir, "--tmp-work-a--", "2026-01-01T00-16-40-000Z_" + Id + ".jsonl"), s.Path);
        Assert.Equal(Id, s.Id);
        Assert.Equal(Cwd, s.Cwd);
        Assert.Equal(Path.Combine(home.Root, "sessions"), home.SessionsDir);
        var header = Lines(File.ReadAllBytes(s.Path))[0];
        Assert.Equal("session", header.GetProperty("type").GetString());
        Assert.Equal(Id, header.GetProperty("id").GetString());
        Assert.Equal(Cwd, header.GetProperty("cwd").GetString());
        Assert.Equal("2026-01-01T00:16:40.000Z", header.GetProperty("timestamp").GetString());
    }

    [Fact]
    public void Place_DefaultId_IsFreshEachTime()
    {
        using var home = new PiFixtureHome();
        var a = home.Place("compaction", Cwd);
        var b = home.Place("compaction", Cwd);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(a.Id, Lines(File.ReadAllBytes(a.Path))[0].GetProperty("id").GetString());
    }

    [Fact]
    public void Place_FlatLayout_IsDirectlyUnderFlatDir()
    {
        using var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id, flat: true);
        Assert.Equal(Path.Combine(home.Root, "flat"), home.FlatDir);
        Assert.Equal(Path.Combine(home.FlatDir, "2026-01-01T00-16-40-000Z_" + Id + ".jsonl"), s.Path);
        Assert.True(File.Exists(s.Path));
    }

    [Fact]
    public void Place_ParentPlaceholder_IsTheGivenPath()
    {
        using var home = new PiFixtureHome();
        var parent = home.Place("fork-parent", Cwd);
        var child = home.Place("child", Cwd, parentPath: parent.Path);
        var header = Lines(File.ReadAllBytes(child.Path))[0];
        Assert.Equal(parent.Path, header.GetProperty("parentSession").GetString());
    }

    [Fact]
    public void Place_ParentFixtureWithoutParentPath_Throws()
    {
        using var home = new PiFixtureHome();
        Assert.Throws<FormatException>(() => home.Place("child", Cwd));
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void EveryFixture_RendersAndParses(string fixture)
    {
        using var home = new PiFixtureHome();
        var rendered = home.Render(fixture, Cwd, Id, ParentPath);
        var text = Encoding.UTF8.GetString(rendered);
        Assert.EndsWith("\n", text);
        Assert.DoesNotContain("{{", text);
        Assert.DoesNotContain((byte)'\r', rendered);

        var lines = Lines(rendered);
        Assert.True(lines.Count >= 2);
        foreach (var line in lines)
        {
            Assert.Equal(JsonValueKind.Object, line.ValueKind);
            Assert.Equal(JsonValueKind.String, line.GetProperty("type").ValueKind);
        }

        var header = lines[0];
        Assert.Equal("session", header.GetProperty("type").GetString());
        Assert.Equal(3, header.GetProperty("version").GetInt32());
        Assert.Equal(Id, header.GetProperty("id").GetString());
        Assert.Equal(Cwd, header.GetProperty("cwd").GetString());
        Assert.Equal(home.BaseTime.AddSeconds(1000), Time(header));

        // Every entry after the header has an id, a parentId and a timestamp (pi's entry base).
        foreach (var entry in lines.Skip(1))
        {
            Assert.Equal(JsonValueKind.String, entry.GetProperty("id").ValueKind);
            Assert.True(entry.TryGetProperty("parentId", out _));
            Time(entry);
        }
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void Fixtures_HoldNoLiteralSecret(string fixture)
    {
        var raw = File.ReadAllText(Path.Combine(PiFixtureHome.FixturesDir, fixture + ".jsonl"));
        // "{{SECRET:name}}" reads as a "SECRET:" assignment to the detector, and a name such as openai-svcacct-key
        // shares a window with the fixed prefix of its value, so placeholders are swapped for a neutral one first.
        var scanned = Regex.Replace(raw, @"\{\{SECRET:[a-z0-9-]+\}\}", "{{S}}");
        var secrets = new FakeSecrets(1);
        foreach (var name in SecretNames)
            foreach (var window in LeakScan.Windows(secrets.Get(name)))
                Assert.DoesNotContain(window, scanned, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, SensitiveContentScanner.Redact(scanned).Count);
        Assert.DoesNotContain("/home/", raw);
        Assert.DoesNotContain("/Users/", raw);
    }

    [Fact]
    public void SecretsFixture_PlantsEveryShape_InUserTextToolCallAndFailingResult()
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render("secrets", Cwd, Id, null));
        var messages = lines.Where(l => l.GetProperty("type").GetString() == "message")
            .Select(l => l.GetProperty("message")).ToList();

        var firstUser = messages.First(m => m.GetProperty("role").GetString() == "user");
        var userText = firstUser.GetProperty("content").ValueKind == JsonValueKind.String
            ? firstUser.GetProperty("content").GetString()!
            : string.Concat(firstUser.GetProperty("content").EnumerateArray().Select(b => b.GetProperty("text").GetString()));
        foreach (var name in SecretNames)
            Assert.Contains(home.Secrets.Get(name), userText, StringComparison.Ordinal);

        var callArgs = messages.Where(m => m.GetProperty("role").GetString() == "assistant")
            .SelectMany(m => m.GetProperty("content").EnumerateArray())
            .Where(b => b.GetProperty("type").GetString() == "toolCall")
            .Select(b => b.GetProperty("arguments").GetRawText()).ToList();
        Assert.Contains(callArgs, a => SecretNames.Any(n => a.Contains(JsonEncodedText.Encode(home.Secrets.Get(n)).ToString(), StringComparison.Ordinal)));

        var failing = messages.Where(m => m.GetProperty("role").GetString() == "toolResult"
                                          && m.TryGetProperty("isError", out var e) && e.GetBoolean())
            .SelectMany(m => m.GetProperty("content").EnumerateArray())
            .Select(b => b.GetProperty("text").GetString()!).ToList();
        Assert.Contains(failing, t => SecretNames.Any(n => t.Contains(home.Secrets.Get(n), StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("fork", true)]
    [InlineData("fork-early", true)]
    [InlineData("clone", true)]
    [InlineData("child-reopened", true)]
    [InlineData("child", false)]
    [InlineData("child-followup", false)]
    [InlineData("handoff", false)]
    public void ForkFixtures_CopiedEntriesAreOlderThanTheHeader(string fixture, bool copied)
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render(fixture, Cwd, Id, ParentPath));
        Assert.Equal(ParentPath, lines[0].GetProperty("parentSession").GetString());
        Assert.Equal(copied, Time(lines[1]) < Time(lines[0]));
    }

    [Theory]
    [InlineData("compaction")]
    [InlineData("error")]
    [InlineData("fork-parent")]
    [InlineData("branch")]
    [InlineData("injected")]
    [InlineData("secrets")]
    public void RootFixtures_NameNoParent_AndStartWithAModelChange(string fixture)
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render(fixture, Cwd, Id, null));
        Assert.False(lines[0].TryGetProperty("parentSession", out _));
        Assert.Equal("model_change", lines[1].GetProperty("type").GetString());
        Assert.Equal(Time(lines[0]), Time(lines[1]));
    }

    [Fact]
    public void ForkFixture_CopiesTheParentsFirstTurn_ThenFourOwnTurns()
    {
        using var home = new PiFixtureHome();
        var parentTexts = UserTexts(Lines(home.Render("fork-parent", Cwd, Id, null)));
        var fork = Lines(home.Render("fork", Cwd, Id, ParentPath));
        var header = Time(fork[0]);
        var copied = fork.Skip(1).TakeWhile(e => Time(e) < header).ToList();
        var own = fork.Skip(1 + copied.Count).ToList();

        Assert.All(copied, e => Assert.InRange(Time(e), home.BaseTime.AddSeconds(1), home.BaseTime.AddSeconds(20)));
        Assert.Equal(new[] { parentTexts[0] }, UserTexts(copied));
        Assert.Equal(4, UserTexts(own).Count);
        Assert.All(own, e => Assert.True(Time(e) > header));
    }

    [Fact]
    public void CloneFixture_HasNoOwnTurn()
    {
        using var home = new PiFixtureHome();
        var clone = Lines(home.Render("clone", Cwd, Id, ParentPath));
        var header = Time(clone[0]);
        Assert.All(clone.Skip(1), e => Assert.True(Time(e) < header));
        Assert.Equal(2, UserTexts(clone).Count);
    }

    [Theory]
    [InlineData("child", 1)]
    [InlineData("child-followup", 2)]
    [InlineData("handoff", 1)]
    [InlineData("fork-parent", 2)]
    [InlineData("fork-early", 1)]
    public void UserTurnCounts(string fixture, int turns)
    {
        using var home = new PiFixtureHome();
        Assert.Equal(turns, UserTexts(Lines(home.Render(fixture, Cwd, Id, ParentPath))).Count);
    }

    [Fact]
    public void ForkEarly_CopiesOnlySetupEntries()
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render("fork-early", Cwd, Id, ParentPath));
        var header = Time(lines[0]);
        var copied = lines.Skip(1).TakeWhile(e => Time(e) < header).Select(e => e.GetProperty("type").GetString()).ToArray();
        Assert.Equal(new[] { "model_change", "thinking_level_change" }, copied);
    }

    [Fact]
    public void CompactionFixture_SummaryWord_IsFoundNowhereElse()
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render("compaction", Cwd, Id, null));
        var compaction = Assert.Single(lines, l => l.GetProperty("type").GetString() == "compaction");
        Assert.Contains("zqpbucketsummary", compaction.GetProperty("summary").GetString());
        Assert.Single(lines, l => l.GetRawText().Contains("zqpbucketsummary", StringComparison.Ordinal));
        var compactionIndex = lines.FindIndex(l => l.GetProperty("type").GetString() == "compaction");
        Assert.NotEmpty(UserTexts(lines.Take(compactionIndex).ToList()));
        Assert.NotEmpty(UserTexts(lines.Skip(compactionIndex + 1).ToList()));
    }

    [Fact]
    public void BranchFixture_HasTwoBranchesAndASummary()
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render("branch", Cwd, Id, null));
        var parents = lines.Skip(1).Where(l => l.GetProperty("parentId").ValueKind == JsonValueKind.String)
            .GroupBy(l => l.GetProperty("parentId").GetString()).Where(g => g.Count() > 1).ToList();
        Assert.NotEmpty(parents);
        var summary = Assert.Single(lines, l => l.GetProperty("type").GetString() == "branch_summary");
        Assert.Contains("zqpbranchsummary", summary.GetProperty("summary").GetString());
        Assert.Contains(lines, l => l.GetRawText().Contains("zqpabandoned", StringComparison.Ordinal));
    }

    [Fact]
    public void InjectedFixture_HoldsEveryDroppedShape()
    {
        using var home = new PiFixtureHome();
        var lines = Lines(home.Render("injected", Cwd, Id, null));
        var types = lines.Select(l => l.GetProperty("type").GetString()).ToHashSet();
        foreach (var t in new[] { "usage", "custom", "session_info", "thinking_level_change", "context_edit", "custom_message" })
            Assert.Contains(t, types);
        Assert.Contains(types, t => t is not ("session" or "message" or "model_change" or "usage" or "custom" or "session_info"
            or "thinking_level_change" or "context_edit" or "custom_message" or "compaction" or "branch_summary" or "label"));

        var customTypes = lines.Where(l => l.GetProperty("type").GetString() == "custom_message")
            .Select(l => (l.GetProperty("customType").GetString(), l.GetProperty("display").GetBoolean())).ToList();
        Assert.Contains(("total-recall-context", false), customTypes);
        Assert.Contains(("subagent-notification", true), customTypes);

        var roles = lines.Where(l => l.GetProperty("type").GetString() == "message")
            .Select(l => l.GetProperty("message")).ToList();
        Assert.Contains(roles, m => m.GetProperty("role").GetString() == "system");
        var bash = Assert.Single(roles, m => m.GetProperty("role").GetString() == "bashExecution");
        Assert.False(string.IsNullOrEmpty(bash.GetProperty("command").GetString()));
        Assert.False(string.IsNullOrEmpty(bash.GetProperty("output").GetString()));
        Assert.Contains(roles, m => m.GetProperty("role").GetString() == "assistant"
                                    && m.GetProperty("content").EnumerateArray().Any(b => b.GetProperty("type").GetString() == "thinking"));
    }

    [Fact]
    public void ErrorFixture_HoldsAFailingAndASucceedingToolResult()
    {
        using var home = new PiFixtureHome();
        var results = Lines(home.Render("error", Cwd, Id, null))
            .Where(l => l.GetProperty("type").GetString() == "message")
            .Select(l => l.GetProperty("message"))
            .Where(m => m.GetProperty("role").GetString() == "toolResult").ToList();
        var failing = Assert.Single(results, r => r.GetProperty("isError").GetBoolean());
        Assert.StartsWith("Error: no such table: zqp_audit_log", failing.GetProperty("content")[0].GetProperty("text").GetString());
        var ok = Assert.Single(results, r => !r.GetProperty("isError").GetBoolean());
        Assert.Contains("zqpsuccessoutput", ok.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void AppendExchange_WritesTwoMessageEntries()
    {
        using var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id);
        var lastBefore = Lines(File.ReadAllBytes(s.Path))[^1].GetProperty("id").GetString();

        home.AppendExchange(s, "A second question", "A second answer", 2000);
        var lines = Lines(File.ReadAllBytes(s.Path));
        var user = lines[^2];
        var assistant = lines[^1];

        Assert.Equal("message", user.GetProperty("type").GetString());
        Assert.Equal("user", user.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("A second question", user.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("2026-01-01T00:33:20.000Z", user.GetProperty("timestamp").GetString());
        Assert.Equal(lastBefore, user.GetProperty("parentId").GetString());

        Assert.Equal("message", assistant.GetProperty("type").GetString());
        Assert.Equal("assistant", assistant.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("A second answer", assistant.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("2026-01-01T00:33:21.000Z", assistant.GetProperty("timestamp").GetString());
        Assert.Equal(user.GetProperty("id").GetString(), assistant.GetProperty("parentId").GetString());
        Assert.NotEqual(user.GetProperty("id").GetString(), assistant.GetProperty("id").GetString());
    }

    [Fact]
    public void AppendExchange_AfterAPartialLine_ChainsToTheLastCompleteEntry()
    {
        using var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id);
        var lastBefore = Lines(File.ReadAllBytes(s.Path))[^1].GetProperty("id").GetString();
        home.AppendPartial(s, "{\"type\":\"message\",\"id\":\"zz");
        home.AppendLine(s, "");  // completes the broken line so the file is line-delimited again
        home.AppendExchange(s, "q", "a", 3000);

        var text = File.ReadAllText(s.Path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var user = JsonDocument.Parse(text[^2]);
        Assert.Equal(lastBefore, user.RootElement.GetProperty("parentId").GetString());
    }

    [Fact]
    public void AppendCompaction_WritesACompactionEntry()
    {
        using var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id);
        home.AppendCompaction(s, "a later summary zqplater", 2500);
        var entry = Lines(File.ReadAllBytes(s.Path))[^1];
        Assert.Equal("compaction", entry.GetProperty("type").GetString());
        Assert.Equal("a later summary zqplater", entry.GetProperty("summary").GetString());
        Assert.Equal(home.BaseTime.AddSeconds(2500), Time(entry));
        Assert.Equal(JsonValueKind.String, entry.GetProperty("parentId").ValueKind);
        Assert.Equal(JsonValueKind.String, entry.GetProperty("firstKeptEntryId").ValueKind);
    }

    [Fact]
    public void AppendPartial_LeavesNoTrailingNewline()
    {
        using var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id);
        var before = File.ReadAllBytes(s.Path);
        home.AppendPartial(s, "{\"type\":\"mess");
        var after = File.ReadAllBytes(s.Path);
        Assert.Equal(before.Length + "{\"type\":\"mess".Length, after.Length);
        Assert.NotEqual((byte)'\n', after[^1]);
    }

    [Fact]
    public void DeleteSetMtimeAndDispose_ActOnTheHome()
    {
        var home = new PiFixtureHome();
        var s = home.Place("compaction", Cwd, Id);
        home.SetMtime(s, home.BaseTime.AddDays(1));
        Assert.Equal(home.BaseTime.AddDays(1).UtcDateTime, File.GetLastWriteTimeUtc(s.Path));
        home.Delete(s);
        Assert.False(File.Exists(s.Path));
        var root = home.Root;
        home.Dispose();
        Assert.False(Directory.Exists(root));
    }

    // ---- FixtureTemplate ----

    [Fact]
    public void FixtureTemplate_NamedValuesAreJsonEscaped_UnknownNameThrows()
    {
        var t = new FixtureTemplate(new FakeSecrets(1), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var values = new Dictionary<string, string> { ["CWD"] = "C:\\a \"b\"", ["PARENT"] = "/p" };
        var bytes = t.RenderText("{\"cwd\":\"{{CWD}}\",\"p\":\"{{PARENT}}\",\"t\":\"{{T+61}}\"}\r\n", values);
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal("C:\\a \"b\"", doc.RootElement.GetProperty("cwd").GetString());
        Assert.Equal("/p", doc.RootElement.GetProperty("p").GetString());
        Assert.Equal("2026-01-01T00:01:01.000Z", doc.RootElement.GetProperty("t").GetString());
        Assert.Equal((byte)'\n', bytes[^1]);

        Assert.Throws<FormatException>(() => t.RenderText("{\"x\":\"{{NOPE}}\"}", values));
        Assert.Throws<FormatException>(() => t.RenderText("{\"x\":\"{{ID}}\"}", values));
    }

    private static List<string> UserTexts(IReadOnlyList<JsonElement> lines) =>
        lines.Where(l => l.GetProperty("type").GetString() == "message")
            .Select(l => l.GetProperty("message"))
            .Where(m => m.GetProperty("role").GetString() == "user")
            .Select(m => m.GetProperty("content").ValueKind == JsonValueKind.String
                ? m.GetProperty("content").GetString()!
                : string.Join("\n\n", m.GetProperty("content").EnumerateArray()
                    .Where(b => b.GetProperty("type").GetString() == "text").Select(b => b.GetProperty("text").GetString())))
            .ToList();
}

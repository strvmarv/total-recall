using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TotalRecall.Infrastructure.Eval;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// The one parser of the chunk text <see cref="TranscriptChunker"/> writes (retention spec section 4 "the layout" and
/// section 5 "the header replacement"): every chunk the archive builds parses, the spans are the pieces ingestion
/// redacted, and rebuilding the text around the spans keeps every structural byte.
/// </summary>
public sealed class ChunkLayoutTests : IDisposable
{
    private static readonly FakeSecrets Fakes = new(11);
    private static readonly string Token = Fakes.Get("github-token");
    private const string TokenMarker = "[redacted:token]";

    private readonly IngestHarness _claude = new();
    private readonly PiIngestHarness _pi = new();

    public void Dispose()
    {
        _claude.Dispose();
        _pi.Dispose();
    }

    private static string Header(string type = "dialogue", string key = "proj") =>
        TranscriptChunker.Header("claude-code", "abcd1234", key, "2026-01-01", "interactive", type, 3, 3);

    private static string Chunk(string body, string type = "dialogue") => Header(type) + "\n\n" + body;

    private static string Redact(string s) => SensitiveContentScanner.Redact(s).Text;

    private static string Rebuilt(string content)
    {
        Assert.True(ChunkLayout.TryRedact(content, s => s, out var same));
        return same;
    }

    // ------------------------------------------------------------------
    // The corpus: the Claude and pi fixtures through TranscriptBackfill, plus sessions written for these tests
    // ------------------------------------------------------------------

    private static readonly string[] ClaudeFixtures =
    [
        "decision", "compaction", "error", "automated-sdk", "automated-opening",
        "secrets", "no-kept", "straddle", "worktree-missing", "worktree-repo",
    ];

    private static readonly string[] PiFixtures =
    [
        "compaction", "error", "child", "child-followup", "fork", "fork-early",
        "clone", "handoff", "child-reopened", "branch", "injected", "secrets",
    ];

    /// <summary>The bodies written by hand (no ingestion builds them from one record each): see the error tests.</summary>
    private static readonly string[] SyntheticBodies =
    [
        "Assistant: hi\n\n[error: a\n\n[x]\n\nb]\n\n[Bash: ls]",
        "Assistant: hi\n\n[error: a\n\n[x]\n\nb]",
        "[error: boom]\n\n[Bash: ls]",
        "[error: a\n\nb",
        "[error]\n\nAssistant: ok",
    ];

    private string Stamp(int seconds) =>
        _claude.Home.BaseTime.AddSeconds(seconds).UtcDateTime.ToString(FixtureTemplate.TimeFormat, CultureInfo.InvariantCulture);

    private string ClaudeLine(PlacedSession s, string type, string message, int seconds, string extra = "") =>
        "{\"parentUuid\":null,\"isSidechain\":false,\"type\":\"" + type + "\",\"message\":" + message + "," + extra +
        "\"uuid\":\"" + Guid.NewGuid() + "\",\"timestamp\":\"" + Stamp(seconds) + "\",\"userType\":\"external\"," +
        "\"entrypoint\":\"cli\",\"cwd\":" + FixtureTemplate.Json(s.Cwd) + ",\"sessionId\":" + FixtureTemplate.Json(s.Id) +
        ",\"version\":\"2.1.0\",\"gitBranch\":\"main\"}";

    private void ToolUse(PlacedSession s, string id, string name, string inputJson, int seconds) =>
        _claude.Home.AppendLine(s, ClaudeLine(s, "assistant",
            "{\"model\":\"fixture-model\",\"id\":\"msg_" + id + "\",\"type\":\"message\",\"role\":\"assistant\",\"content\":" +
            "[{\"type\":\"tool_use\",\"id\":\"toolu_" + id + "\",\"name\":" + FixtureTemplate.Json(name) + ",\"input\":" + inputJson +
            "}],\"stop_reason\":\"end_turn\"}", seconds));

    private void ToolError(PlacedSession s, string id, string text, int seconds) =>
        _claude.Home.AppendLine(s, ClaudeLine(s, "user",
            "{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_" + id + "\",\"content\":" +
            FixtureTemplate.Json(text) + ",\"is_error\":true}]}", seconds, "\"toolUseOutcome\":\"error\","));

    /// <summary>
    /// A session written for these tests: tools named <c>get_token</c>, <c>read_secret</c> and <c>set_api_key</c>, an error
    /// text with blank lines, one with a <c>]</c> at the end of an inner line and a blank line after it, and a long
    /// assistant message the chunker splits over continuation parts.
    /// </summary>
    private void PlaceLayoutSession()
    {
        var cwd = Path.Combine(_claude.Home.Root, "work", "layout");
        var s = _claude.Home.Place("decision", cwd, "corpus-layout");
        _claude.Home.AppendExchange(s, "Run the credential tools.", "Running them now.", 100);
        ToolUse(s, "l1", "get_token", "{\"scope\":\"repo read\"}", 102);
        ToolUse(s, "l2", "read_secret", "{\"path\":\"/etc/app/config\"}", 103);
        ToolUse(s, "l3", "set_api_key", "{\"name\":\"staging\"}", 104);
        ToolError(s, "l3", "failed\n[step 1]\n\nsee log", 105);
        ToolError(s, "l2", "first line\n\nsecond paragraph\n\nthird paragraph", 106);
        _claude.Home.AppendLine(s, ClaudeLine(s, "assistant",
            "{\"model\":\"fixture-model\",\"id\":\"msg_l4\",\"type\":\"message\",\"role\":\"assistant\",\"content\":" +
            "[{\"type\":\"text\",\"text\":\"Two of them failed.\"}],\"stop_reason\":\"end_turn\"}", 107));
        _claude.Home.AppendExchange(s, "Show the whole build log.", LongText(5_000), 200);
    }

    private static string LongText(int length)
    {
        var sb = new StringBuilder();
        var n = 0;
        while (sb.Length < length)
        {
            if (sb.Length > 0) sb.Append(n % 7 == 0 ? "\n\n" : " ");
            sb.Append("line").Append(n++.ToString(CultureInfo.InvariantCulture)).Append(" of the build log");
        }
        return sb.ToString();
    }

    private List<(string Content, string Host, string Session, string Key, string Kind, string Type, int Start, int End, string? Ts)> Rows()
    {
        PlaceLayoutSession();
        var repo = IngestHarness.MakeRepo(Path.Combine(_claude.Home.Root, "repos", "widgets"), "https://github.com/Owner/Repo.git");
        foreach (var fixture in ClaudeFixtures)
        {
            var cwd = fixture switch
            {
                "worktree-missing" => Path.Combine(repo, ".claude", "worktrees", "gone"),
                "worktree-repo" => repo,
                _ => Path.Combine(_claude.Home.Root, "work", fixture),
            };
            _claude.Home.Place(fixture, cwd, "corpus-" + fixture);
        }
        new TranscriptBackfill(_claude.Db.Store, _claude.Adapter(), resolver: null, userHome: _claude.UserHome)
            .Run(System.Threading.CancellationToken.None);

        var parent = _pi.Home.Place("fork-parent", _pi.Cwd("fork-parent"), "corpus-fork-parent");
        foreach (var fixture in PiFixtures)
        {
            var named = fixture is "child" or "child-followup" or "fork" or "fork-early" or "clone" or "handoff" or "child-reopened";
            _pi.Home.Place(fixture, _pi.Cwd(fixture), "corpus-" + fixture, named ? parent.Path : null);
        }
        _pi.Backfill();

        var rows = new List<(string, string, string, string, string, string, int, int, string?)>();
        foreach (var db in new[] { _claude.Db, _pi.Db })
        {
            using var conn = db.Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT c.content, s.host, s.host_session_id, s.project_key, s.kind, c.chunk_type, " +
                              "c.exchange_start, c.exchange_end, c.ts FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id " +
                              "ORDER BY c.id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    r.GetInt32(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8)));
            }
        }
        return rows;
    }

    private List<string> Corpus()
    {
        var contents = Rows().Select(r => r.Content).ToList();
        contents.AddRange(SyntheticBodies.Select(b => Chunk(b)));
        return contents;
    }

    // ------------------------------------------------------------------
    // The header
    // ------------------------------------------------------------------

    [Fact]
    public void Header_ParsesEveryChunkerHeader()
    {
        var rows = Rows();
        Assert.True(rows.Count > 30, "the corpus holds only " + rows.Count + " chunks");
        Assert.Contains(rows, r => r.Host == PiIngestHarness.Host);
        Assert.Contains(rows, r => r.Host == IngestHarness.Host);
        Assert.Contains(rows, r => r.Type == "compaction-summary");
        Assert.Contains(rows, r => r.Kind == "automated");

        foreach (var row in rows)
        {
            var firstLine = row.Content[..row.Content.IndexOf('\n')];
            Assert.True(ChunkLayout.TryParseHeader(firstLine, out var h), "unparsed header: " + firstLine);
            Assert.Equal(row.Host, h.Host);
            Assert.Equal(row.Session.Length > 8 ? row.Session[..8] : row.Session, h.Session);
            Assert.Equal(row.Key, h.ProjectKey);
            Assert.Equal(row.Ts is null ? "unknown" : row.Ts[..10], h.Date);
            Assert.Equal(row.Kind, h.Kind);
            Assert.Equal(row.Type, h.Type);
            Assert.Equal(row.Start, h.Start);
            Assert.Equal(row.End, h.End);
        }
    }

    [Fact]
    public void Header_KeyHoldingPipe_ParsesAndReplaces()
    {
        var unit = new ExchangeUnit(12, 0, new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), false, "question",
            [new UnitBlock(BlockKind.User, "User: question"), new UnitBlock(BlockKind.Assistant, "Assistant: answer")], 1);
        var key = "odd | key | 2026-01-01 | interactive";
        var chunk = Assert.Single(TranscriptChunker.Chunk(unit, new ChunkHeaderFacts("pi", "0123456789abcdef", key, "automated")));
        var firstLine = chunk.Content[..chunk.Content.IndexOf('\n')];

        Assert.True(ChunkLayout.TryParseHeader(firstLine, out var h));
        Assert.Equal(new ChunkHeader("pi", "01234567", key, "2026-03-04", "automated", "dialogue", 12, 12), h);

        Assert.True(ChunkLayout.TryReplaceProject(chunk.Content, "owner/repo", out var replaced));
        Assert.Equal("pi session 01234567 | project owner/repo | 2026-03-04 | automated | dialogue | exchanges 12-12",
            replaced[..replaced.IndexOf('\n')]);
        Assert.Equal(chunk.Content[firstLine.Length..], replaced[replaced.IndexOf('\n')..]);

        // And back: a key holding " | " is written and read again.
        Assert.True(ChunkLayout.TryReplaceProject(replaced, key, out var back));
        Assert.Equal(chunk.Content, back);
    }

    [Theory]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 1-2", true)]
    [InlineData("claude-code session abcd1234 | project  | unknown | automated | compaction-summary | exchanges 0-0", true)]
    [InlineData("claude-code session abcd1234 | project p | 2026-1-01 | interactive | dialogue | exchanges 1-2", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | other | dialogue | exchanges 1-2", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | prose | exchanges 1-2", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 1", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 01-2", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 1-x", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 99999999999-1", false)]
    [InlineData("claude-code session abcd1234 | project p | 2026-01-01 | interactive | dialogue", false)]
    [InlineData("claude-code abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 1-2", false)]
    [InlineData("claude-code session  | project p | 2026-01-01 | interactive | dialogue | exchanges 1-2", false)]
    [InlineData(" session abcd1234 | project p | 2026-01-01 | interactive | dialogue | exchanges 1-2", false)]
    [InlineData("User: hello", false)]
    [InlineData("", false)]
    public void Header_Table(string line, bool parses)
    {
        Assert.Equal(parses, ChunkLayout.TryParseHeader(line, out _));
    }

    // ------------------------------------------------------------------
    // The layout over the corpus
    // ------------------------------------------------------------------

    [Fact]
    public void Corpus_EveryChunkParses_ZeroUnparsed()
    {
        var corpus = Corpus();

        // The shapes this test is about are really in the corpus.
        Assert.Contains(corpus, c => c.Contains("\n\nUser (continued): ", StringComparison.Ordinal));
        Assert.Contains(corpus, c => c.Contains("| compaction-summary |", StringComparison.Ordinal));
        Assert.Contains(corpus, c => c.Contains("[error: first line\n\nsecond paragraph\n\nthird paragraph]", StringComparison.Ordinal));
        Assert.Contains(corpus, c => c.Contains("[error: failed\n[step 1]\n\nsee log]", StringComparison.Ordinal));
        Assert.Contains(corpus, c => c.Contains("\n\n[get_token: repo read]", StringComparison.Ordinal));
        Assert.Contains(corpus, c => c.Contains("[redacted:", StringComparison.Ordinal));

        var unparsed = corpus.Where(c => ChunkLayout.Spans(c) is null).ToList();
        Assert.Empty(unparsed);

        foreach (var content in corpus)
        {
            // Lossless: rebuilding around unchanged spans gives the same bytes.
            Assert.Equal(content, Rebuilt(content));
        }
    }

    [Fact]
    public void Corpus_RedactSpans_UnderCurrentVersion_ChangesNothing()
    {
        foreach (var content in Corpus())
        {
            Assert.True(ChunkLayout.TryRedact(content, Redact, out var redacted));
            Assert.Equal(content, redacted);
        }
    }

    [Fact]
    public void ReplaceProject_OnlyFirstLineChanges()
    {
        foreach (var content in Corpus())
        {
            var nl = content.IndexOf('\n');
            Assert.True(ChunkLayout.TryParseHeader(content[..nl], out var before));
            Assert.True(ChunkLayout.TryReplaceProject(content, "new-owner/new-repo", out var result));

            var newNl = result.IndexOf('\n');
            Assert.Equal(content[nl..], result[newNl..]);
            Assert.True(ChunkLayout.TryParseHeader(result[..newNl], out var after));
            Assert.Equal(before with { ProjectKey = "new-owner/new-repo" }, after);

            Assert.True(ChunkLayout.TryReplaceProject(result, before.ProjectKey, out var back));
            Assert.Equal(content, back);
        }
    }

    // ------------------------------------------------------------------
    // Paragraph classes and spans
    // ------------------------------------------------------------------

    [Fact]
    public void Spans_LabelledRunsStubsAndSummary()
    {
        Assert.Equal(new[] { "q\n\nmore", "a" }, ChunkLayout.Spans(Chunk("User: q\n\nmore\n\nAssistant: a")));
        // The continuation label is a label: the unlabelled pieces after it join its span (spec section 4).
        Assert.Equal(new[] { "asked\n\npiece one\n\npiece two" },
            ChunkLayout.Spans(Chunk("User (continued): asked\n\npiece one\n\npiece two")));
        Assert.Equal(new[] { "summary one\n\nsummary two" },
            ChunkLayout.Spans(Chunk("summary one\n\nsummary two", "compaction-summary")));
        Assert.Equal(new[] { "Read", "Bash", "ls -la: x" },
            ChunkLayout.Spans(Chunk("[Read]\n\n[Bash: ls -la: x]")));
        Assert.Equal(new[] { "Bash", "ls", "tail of a split", "Assistant text" },
            ChunkLayout.Spans(Chunk("[Bash: ls]\n\ntail of a split\n\nAssistant: Assistant text")));
    }

    [Fact]
    public void Error_StubShapedParagraphInside_IsOneSpan()
    {
        Assert.Equal(new[] { "hi", "a\n\n[x]\n\nb", "Bash", "ls" },
            ChunkLayout.Spans(Chunk("Assistant: hi\n\n[error: a\n\n[x]\n\nb]\n\n[Bash: ls]")));
        Assert.Equal(new[] { "hi", "a\n\n[x]\n\nb" },
            ChunkLayout.Spans(Chunk("Assistant: hi\n\n[error: a\n\n[x]\n\nb]")));
    }

    [Fact]
    public void Error_ThenStub_ClosesAtFirstBracket()
    {
        Assert.Equal(new[] { "boom", "Bash", "ls" }, ChunkLayout.Spans(Chunk("[error: boom]\n\n[Bash: ls]")));
        Assert.Equal(new[] { "boom", "ok" }, ChunkLayout.Spans(Chunk("[error: boom]\n\nAssistant: ok")));
        Assert.Equal(new[] { "one", "two" }, ChunkLayout.Spans(Chunk("[error: one]\n\n[error: two]")));
    }

    [Fact]
    public void Error_NoClosingBracket_RunsToEndOfPart()
    {
        Assert.Equal(new[] { "a\n\nb" }, ChunkLayout.Spans(Chunk("[error: a\n\nb")));
        Assert.Equal(new[] { "a]\n\nb" }, ChunkLayout.Spans(Chunk("[error: a]\n\nb")));
    }

    [Fact]
    public void Error_Bare_HasNoSpan()
    {
        Assert.Equal(new[] { "ok" }, ChunkLayout.Spans(Chunk("[error]\n\nAssistant: ok")));
    }

    [Fact]
    public void Error_BracketAtInnerLineEnd_IsOneSpan()
    {
        var body = "[error: failed\n[step 1]\n\nsee log]\n\nAssistant: ok";
        Assert.Equal(new[] { "failed\n[step 1]\n\nsee log", "ok" }, ChunkLayout.Spans(Chunk(body)));

        var planted = Chunk("[error: failed\n[step 1]\n\nsee " + Token + " log]\n\nAssistant: ok");
        Assert.True(ChunkLayout.TryRedact(planted, Redact, out var redacted));
        Assert.Equal(planted.Replace(Token, TokenMarker, StringComparison.Ordinal), redacted);
    }

    [Fact]
    public void Error_ResidualSplit_EveryByteStillRedacted()
    {
        // Contradiction 13: error text holding "]" + blank line + a stub-shaped paragraph is split there.
        Assert.Equal(new[] { "a", "x", "b]" }, ChunkLayout.Spans(Chunk("[error: a]\n\n[x]\n\nb]")));

        var planted = Chunk("[error: a " + Token + "]\n\n[x " + Token + "]\n\nb " + Token + "]");
        Assert.True(ChunkLayout.TryRedact(planted, Redact, out var redacted));
        Assert.Equal(planted.Replace(Token, TokenMarker, StringComparison.Ordinal), redacted);
    }

    public static IEnumerable<object[]> Shapes() =>
        new (string Name, string Body, string Type)[]
        {
            ("labelled", "User: here is {T} for you\n\nAssistant: thanks", "dialogue"),
            ("labelled-run", "Assistant: first\n\nsecond with {T}\n\nthird", "dialogue"),
            ("continuation", "User (continued): ask\n\nmore text {T}", "dialogue"),
            ("summary", "the summary says {T}\n\nand more", "compaction-summary"),
            ("stub-name", "Assistant: hi\n\n[{T}: ls]", "dialogue"),
            ("stub-name-only", "Assistant: hi\n\n[{T}]", "dialogue"),
            ("stub-detail", "[Bash: echo {T} done]", "dialogue"),
            ("error-blank-lines", "[error: a\n\nfailed with {T}\n\nend]\n\nAssistant: ok", "dialogue"),
            ("error-inner-bracket", "[error: failed\n[step 1] {T}\n\nsee log]\n\nAssistant: ok", "dialogue"),
            ("error-stub-inside", "Assistant: hi\n\n[error: a\n\n[x]\n\n{T} b]\n\n[Bash: ls]", "dialogue"),
        }.Select(s => new object[] { s.Name, s.Body, s.Type });

    [Theory]
    [MemberData(nameof(Shapes))]
    public void PlantedToken_InEachShape_Redacted(string name, string body, string type)
    {
        var content = Chunk(body.Replace("{T}", Token, StringComparison.Ordinal), type);
        Assert.True(ChunkLayout.TryRedact(content, Redact, out var redacted), name);
        Assert.Equal(content.Replace(Token, TokenMarker, StringComparison.Ordinal), redacted);
    }

    [Fact]
    public void Spans_ProseThatLooksLikeStructure_TokenRedacted_RestIdentical()
    {
        // Review Focus 2: assistant text whose paragraphs start like structure.
        var text = "Assistant: here is what the log said\n\n" +
                   "User: " + Token + " was pasted\n\n" +
                   "[x: y " + Token + "]\n\n" +
                   "[note]\n\n" +
                   "[error: in prose " + Token + "\n\nstill prose]\n\n" +
                   "the project a | b | 2026-01-01 holds " + Token;
        var content = Chunk(text);

        Assert.NotNull(ChunkLayout.Spans(content));
        Assert.Equal(content, Rebuilt(content));
        Assert.True(ChunkLayout.TryRedact(content, Redact, out var redacted));
        Assert.Equal(content.Replace(Token, TokenMarker, StringComparison.Ordinal), redacted);

        // A header whose key holds " | " and prose after it.
        var keyed = TranscriptChunker.Header("pi", "abcd", "a | b", "unknown", "interactive", "dialogue", 0, 0)
                    + "\n\nAssistant: key " + Token;
        Assert.True(ChunkLayout.TryRedact(keyed, Redact, out var keyedRedacted));
        Assert.Equal(keyed.Replace(Token, TokenMarker, StringComparison.Ordinal), keyedRedacted);
    }

    [Fact]
    public void PrivateKeys_WithBlankLine_OneMarker()
    {
        var pgp = Fakes.Get("pgp-private-key");
        var pem = Fakes.Get("encrypted-private-key");
        Assert.Contains("\n\n", pgp, StringComparison.Ordinal);
        Assert.Contains("\n\n", pem, StringComparison.Ordinal);

        // A long assistant message the chunker splits over parts; each key lies inside one part.
        // The fillers are single paragraphs long enough that the chunker's paragraph breaks fall before and after a
        // key, never on the blank line inside it.
        var filler = LongText(1_700).Replace("\n\n", " ", StringComparison.Ordinal);
        var text = "The keys follow.\n\n" + pgp + "\n\n" + filler + "\n\n" + pem + "\n\n" + filler + "\n\nThat was all.";
        var unit = new ExchangeUnit(4, 0, new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero), false, "paste the keys",
            [new UnitBlock(BlockKind.User, "User: paste the keys"), new UnitBlock(BlockKind.Assistant, "Assistant: " + text)], 1);
        var chunks = TranscriptChunker.Chunk(unit, new ChunkHeaderFacts("claude-code", "keys-session", "proj", "interactive"));
        Assert.True(chunks.Count >= 3, "the message was not split: " + chunks.Count);
        Assert.Single(chunks, c => c.Content.Contains(pgp, StringComparison.Ordinal));
        Assert.Single(chunks, c => c.Content.Contains(pem, StringComparison.Ordinal));
        Assert.Contains(chunks, c => c.Content.Contains(pem, StringComparison.Ordinal)
                                     && c.Content.Contains("\n\nUser (continued): ", StringComparison.Ordinal));

        var markers = 0;
        foreach (var chunk in chunks)
        {
            Assert.True(ChunkLayout.TryRedact(chunk.Content, Redact, out var redacted));
            Assert.DoesNotContain("PRIVATE KEY", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("Proc-Type", redacted, StringComparison.Ordinal);
            var count = CountOf(redacted, "[redacted:private-key]");
            var expected = (chunk.Content.Contains(pgp, StringComparison.Ordinal) ? 1 : 0)
                           + (chunk.Content.Contains(pem, StringComparison.Ordinal) ? 1 : 0);
            Assert.Equal(expected, count);
            markers += count;

            // Only the keys changed.
            var expectedText = chunk.Content.Replace(pgp, "[redacted:private-key]", StringComparison.Ordinal)
                .Replace(pem, "[redacted:private-key]", StringComparison.Ordinal);
            Assert.Equal(expectedText, redacted);
        }
        Assert.Equal(2, markers);
    }

    private static int CountOf(string text, string what)
    {
        var n = 0;
        for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // ------------------------------------------------------------------
    // Unparsable text
    // ------------------------------------------------------------------

    public static IEnumerable<object[]> Unparsable() =>
        new[]
        {
            "",
            "no header at all",
            "User: hi\n\nAssistant: there",
            Header() + "\nUser: one newline only",
            Header(),
            Header() + "\n",
            "claude-code session abcd1234 | project p | someday | interactive | dialogue | exchanges 1-1\n\nUser: hi",
        }.Select(s => new object[] { s });

    [Theory]
    [MemberData(nameof(Unparsable))]
    public void NoHeader_Unparsable(string content)
    {
        Assert.Null(ChunkLayout.Spans(content));
        Assert.False(ChunkLayout.TryRedact(content, Redact, out var redacted));
        Assert.Equal(content, redacted);
        Assert.False(ChunkLayout.TryReplaceProject(content, "x", out var replaced));
        Assert.Equal(content, replaced);
    }

    [Fact]
    public void HeaderAndBlankLine_EmptyBody_ParsesWithNoSpans()
    {
        Assert.Equal(Array.Empty<string>(), ChunkLayout.Spans(Header() + "\n\n"));
    }

    [Fact]
    public void TryReplaceProject_KeyWithLineBreak_ReturnsFalseAndLeavesTheContent()
    {
        var content = Header() + "\n\nUser: hello";
        Assert.False(ChunkLayout.TryReplaceProject(content, "a\nb", out var result));
        Assert.Equal(content, result);
        Assert.False(ChunkLayout.TryReplaceProject(content, "a\rb", out result));
        Assert.Equal(content, result);
    }
}

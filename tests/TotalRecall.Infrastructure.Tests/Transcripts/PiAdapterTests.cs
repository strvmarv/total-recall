using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>Spec section 1 and section 7 test 1: where pi's sessions are, their names, the header and the lines.</summary>
public sealed class PiAdapterTests : IDisposable
{
    private const string Cwd = "/work/example-repo";
    private const string Stamp = "2026-01-01T00-16-40-000Z";
    private const string Header =
        "{\"type\":\"session\",\"version\":3,\"id\":\"x\",\"timestamp\":\"2026-01-01T00:16:40.000Z\",\"cwd\":\"/p\"}";

    private readonly PiFixtureHome _home = new();

    public void Dispose() => _home.Dispose();

    private PiAdapter Nested() => new(_home.SessionsDir, 2);

    private PiAdapter Flat() => new(_home.FlatDir, 1);

    private static string Sha(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static string Ids(SessionEnumeration e) =>
        string.Join(",", e.Sources.Select(s => s.HostSessionId).OrderBy(x => x, StringComparer.Ordinal));

    private SessionSource Source(PlacedSession s, PiAdapter? a = null) =>
        Assert.Single((a ?? Nested()).EnumerateSessions().Sources, x => x.Path == s.Path);

    /// <summary>A session file holding exactly <paramref name="content"/>, under the nested root.</summary>
    private PlacedSession Raw(string content, string id = "raw")
    {
        var s = _home.Place("compaction", Cwd, id);
        _home.Write(s, Encoding.UTF8.GetBytes(content));
        return s;
    }

    // --- roots -------------------------------------------------------------------------------------------

    private const string Home = "/home/u";

    public static IEnumerable<object?[]> RootRows() => new[]
    {
        // session dir, agent dir, home, expected root, expected depth
        new object?[] { "/s", null, Home, "/s", 1 },
        new object?[] { "/s", "/a", Home, "/s", 1 },
        new object?[] { "~", null, Home, Home, 1 },
        new object?[] { "~/s", null, Home, Path.Combine(Home, "s"), 1 },
        new object?[] { "~user/s", "/a", Home, "", 2 },     // no fall back to the agent directory
        new object?[] { "s", "/a", Home, "", 2 },
        new object?[] { "./s", null, Home, "", 2 },
        new object?[] { "x/y", null, Home, "", 2 },
        new object?[] { "  ", "/a", Home, "", 2 },          // whitespace is a relative path, not unset
        new object?[] { "", "/a", Home, Path.Combine("/a", "sessions"), 2 },
        new object?[] { null, "/a", Home, Path.Combine("/a", "sessions"), 2 },
        new object?[] { null, "~", Home, Path.Combine(Home, "sessions"), 2 },
        new object?[] { null, "~/a", Home, Path.Combine(Home, "a", "sessions"), 2 },
        new object?[] { null, "a", Home, "", 2 },
        new object?[] { null, " ", Home, "", 2 },
        new object?[] { "", "", Home, Path.Combine(Home, ".pi", "agent", "sessions"), 2 },
        new object?[] { null, null, Home, Path.Combine(Home, ".pi", "agent", "sessions"), 2 },
        new object?[] { null, null, "", "", 2 },
        new object?[] { "~", null, "", "", 2 },
        new object?[] { null, "~/a", "", "", 2 },
        new object?[] { "/s", null, "", "/s", 1 },
    };

    [Theory]
    [MemberData(nameof(RootRows))]
    public void ResolveRoot_Table(string? sessionDir, string? agentDir, string home, string root, int depth)
    {
        if (OperatingSystem.IsWindows()) return;   // the rows use POSIX absolute paths
        Assert.Equal((root, depth), PiAdapter.ResolveRoot(sessionDir, agentDir, home));
    }

    [Fact]
    public void Detect_EmptyRoot_IsFalse()
    {
        var a = new PiAdapter("", 2);
        Assert.False(a.Detect());
        Assert.Empty(a.EnumerateSessions().Sources);
        Assert.True(Nested().Detect());
    }

    [Fact]
    public void Constants_AndHost()
    {
        var a = Nested();
        Assert.Equal("pi", a.Host);
        Assert.Equal(PiAdapter.HostName, a.Host);
        Assert.Equal(2, a.SessionPathDepth);
        Assert.Equal(1, Flat().SessionPathDepth);
        Assert.False(a.UsesProjectFolderFallback);
        Assert.Equal(_home.SessionsDir, a.Root);
    }

    // --- enumeration -------------------------------------------------------------------------------------

    [Fact]
    public void Enumerate_Nested_NamesIdsAndSkipped()
    {
        var a = _home.Place("compaction", "/work/a", "id-a");
        var b = _home.Place("error", "/work/b", "id-b");
        var dir = Path.GetDirectoryName(a.Path)!;
        File.WriteAllText(Path.Combine(dir, "not-a-pi-name.jsonl"), "{}\n");      // counted
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "x");                   // not a session file: ignored
        File.WriteAllText(Path.Combine(_home.SessionsDir, Stamp + "_loose.jsonl"), Header + "\n");   // not in a project folder

        if (!OperatingSystem.IsWindows())
        {
            var outside = Path.Combine(_home.Root, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, Stamp + "_viadir.jsonl"), Header + "\n");
            File.WriteAllText(Path.Combine(outside, "target.jsonl"), Header + "\n");
            File.CreateSymbolicLink(Path.Combine(dir, Stamp + "_linked.jsonl"), Path.Combine(outside, "target.jsonl"));
            Directory.CreateSymbolicLink(Path.Combine(_home.SessionsDir, "--linked--"), outside);
        }

        var e = Nested().EnumerateSessions();
        Assert.Equal("id-a,id-b", Ids(e));
        Assert.Equal(1, e.Skipped);
        Assert.Equal(new[] { a.Path, b.Path }.OrderBy(x => x, StringComparer.Ordinal), e.Sources.Select(s => s.Path));
    }

    [Fact]
    public void Enumerate_Flat_FilesOnly_SubdirectoryIgnored()
    {
        var s = _home.Place("compaction", Cwd, "flat-id", flat: true);
        Directory.CreateDirectory(Path.Combine(_home.FlatDir, "sub"));
        File.WriteAllText(Path.Combine(_home.FlatDir, "sub", Stamp + "_nested.jsonl"), Header + "\n");
        File.WriteAllText(Path.Combine(_home.FlatDir, "bad.jsonl"), "{}\n");

        var e = Flat().EnumerateSessions();
        Assert.Equal("flat-id", Ids(e));
        Assert.Equal(s.Path, e.Sources[0].Path);
        Assert.Equal(1, e.Skipped);
    }

    [Fact]
    public void Enumerate_DuplicateId_BothListed()
    {
        _home.Place("compaction", "/work/one", "work");
        _home.Place("compaction", "/work/two", "work");
        var e = Nested().EnumerateSessions();
        Assert.Equal("work,work", Ids(e));
        Assert.Equal(0, e.Skipped);
    }

    [Fact]
    public void Enumerate_IdOver128_Skipped()
    {
        _home.Place("compaction", Cwd, new string('a', 128));
        var dir = Path.Combine(_home.SessionsDir, PiFixtureHome.EncodeDir(Cwd));
        File.WriteAllText(Path.Combine(dir, Stamp + "_" + new string('b', 129) + ".jsonl"), Header + "\n");
        var e = Nested().EnumerateSessions();
        Assert.Equal(new string('a', 128), Ids(e));
        Assert.Equal(1, e.Skipped);
    }

    [Fact]
    public void Enumerate_SourceCarriesSizeAndMtime()
    {
        var s = _home.Place("compaction", Cwd, "sz");
        var t = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 89, TimeSpan.Zero);
        _home.SetMtime(s, t);
        var src = Source(s);
        Assert.Equal("sz", src.HostSessionId);
        Assert.Equal(new FileInfo(s.Path).Length, src.Size);
        Assert.Equal(t.ToUnixTimeMilliseconds() / 1000, src.MtimeMs / 1000);
    }

    [Fact]
    public void Enumerate_EmptyFile_Listed_HeadHasNoFingerprint()
    {
        var s = Raw("", "empty");
        var src = Source(s);
        Assert.Equal(0, src.Size);
        var head = Nested().ReadHead(src);
        Assert.Null(head.Fingerprint);
        Assert.Null(head.Cwd);
    }

    // --- head --------------------------------------------------------------------------------------------

    [Fact]
    public void Head_Fingerprint_Cwd_Timestamp()
    {
        var s = _home.Place("compaction", Cwd, "head");
        var firstLine = File.ReadAllText(s.Path).Split('\n')[0];
        var head = Nested().ReadHead(Source(s));
        Assert.Equal(Sha(firstLine), head.Fingerprint);
        Assert.Equal(Cwd, head.Cwd);
        Assert.Equal(_home.BaseTime.AddSeconds(PiFixtureHome.HeaderSeconds), head.FirstTimestamp);
        Assert.Null(head.Entrypoint);
        Assert.Null(head.ParentSession);
        Assert.False(head.CopiedHistory);
    }

    [Fact]
    public void Head_Parent_And_CopiedHistory()
    {
        var a = Nested();
        var parent = _home.Place("fork-parent", Cwd, "parent");
        SessionHead Head(string fixture) =>
            a.ReadHead(Source(_home.Place(fixture, Cwd, fixture, parentPath: parent.Path), a));

        var child = Head("child");
        Assert.Equal(parent.Path, child.ParentSession);
        Assert.False(child.CopiedHistory);
        Assert.True(a.IsChild(child));

        var fork = Head("fork");
        Assert.Equal(parent.Path, fork.ParentSession);
        Assert.True(fork.CopiedHistory);
        Assert.False(a.IsChild(fork));

        var early = Head("fork-early");
        Assert.True(early.CopiedHistory);
        Assert.False(a.IsChild(early));

        var root = Head("compaction");
        Assert.Null(root.ParentSession);
        Assert.False(root.CopiedHistory);
        Assert.False(a.IsChild(root));
    }

    [Fact]
    public void Head_EmptyParent_IsNoParent()
    {
        var s = Raw(Header.Replace("\"cwd\"", "\"parentSession\":\"\",\"cwd\"") + "\n");
        var head = Nested().ReadHead(Source(s));
        Assert.NotNull(head.Fingerprint);
        Assert.Null(head.ParentSession);
    }

    [Fact]
    public void Head_HeaderOnly_NoSecondLine_NoCopiedHistory()
    {
        var older = "{\"type\":\"model_change\",\"id\":\"a\",\"parentId\":null,\"timestamp\":\"2026-01-01T00:00:01.000Z\"}";
        var withParent = Header.Replace("\"cwd\"", "\"parentSession\":\"/p/x.jsonl\",\"cwd\"");

        var only = Nested().ReadHead(Source(Raw(withParent + "\n", "only")));
        Assert.NotNull(only.Fingerprint);
        Assert.False(only.CopiedHistory);

        // An older line 2 still being written (no newline yet) is not copied history.
        var partial = Nested().ReadHead(Source(Raw(withParent + "\n" + older, "partial")));
        Assert.False(partial.CopiedHistory);

        var complete = Nested().ReadHead(Source(Raw(withParent + "\n" + older + "\n", "complete")));
        Assert.True(complete.CopiedHistory);
    }

    [Theory]
    [InlineData("{\"type\":\"session\",\"id\":\"x\",\"timestamp\":\"2026-01-01T00:16:40.000Z\",\"cwd\":\"/p\"}")]
    [InlineData("{\"type\":\"session\",\"version\":1,\"id\":\"x\",\"timestamp\":\"2026-01-01T00:16:40.000Z\",\"cwd\":\"/p\"}")]
    [InlineData("{\"type\":\"session\",\"version\":2,\"id\":\"x\",\"timestamp\":\"2026-01-01T00:16:40.000Z\",\"cwd\":\"/p\"}")]
    [InlineData("{\"type\":\"session\",\"version\":\"3\",\"id\":\"x\",\"timestamp\":\"2026-01-01T00:16:40.000Z\",\"cwd\":\"/p\"}")]
    public void Head_Version1And2_NoFingerprint(string header)
    {
        var head = Nested().ReadHead(Source(Raw(header + "\n")));
        Assert.Null(head.Fingerprint);
        Assert.Null(head.Cwd);
    }

    [Theory]
    [InlineData("{\"type\":\"model_change\",\"id\":\"a\",\"timestamp\":\"2026-01-01T00:16:40.000Z\",\"cwd\":\"/p\"}")]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    [InlineData("")]
    public void Head_FirstLineNotAHeader_NoFingerprint(string first)
    {
        var head = Nested().ReadHead(Source(Raw(first + "\n" + Header + "\n")));
        Assert.Null(head.Fingerprint);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"cwd\":\"\"")]
    [InlineData(",\"cwd\":\"   \"")]
    [InlineData(",\"cwd\":7")]
    public void Head_NoCwd_HeadWithNoCwd(string cwdPart)
    {
        var header = "{\"type\":\"session\",\"version\":3,\"id\":\"x\",\"timestamp\":\"2026-01-01T00:16:40.000Z\"" + cwdPart + "}";
        var head = Nested().ReadHead(Source(Raw(header + "\n")));
        Assert.NotNull(head.Fingerprint);
        Assert.Null(head.Cwd);
    }

    [Fact]
    public void Head_FirstLineTooLong_NoFingerprint()
    {
        var s = Raw(Header.Replace("\"cwd\"", "\"pad\":\"" + new string('x', 2000) + "\",\"cwd\"") + "\n");
        var a = new PiAdapter(_home.SessionsDir, 2, 1024);
        Assert.Null(a.ReadHead(Source(s, a)).Fingerprint);
        Assert.NotNull(Nested().ReadHead(Source(s)).Fingerprint);
    }

    [Fact]
    public void Head_GrowingFile_SameFingerprint()
    {
        var s = _home.Place("compaction", Cwd, "grow");
        var before = Nested().ReadHead(Source(s));
        _home.AppendExchange(s, "more", "reply", 5000);
        Assert.Equal(before.Fingerprint, Nested().ReadHead(Source(s)).Fingerprint);
    }

    // --- lines -------------------------------------------------------------------------------------------

    [Fact]
    public void IsLineStart_AsClaude()
    {
        var s = Raw("abcdefg\nxyz\n");
        var a = Nested();
        var src = Source(s);
        Assert.True(a.IsLineStart(src, 0));
        Assert.True(a.IsLineStart(src, 8));
        Assert.False(a.IsLineStart(src, 9));
        Assert.True(a.IsLineStart(src, 12));
        Assert.False(a.IsLineStart(src, 13));
        Assert.False(a.IsLineStart(src, -1));
    }

    private static string UserLine(string text) =>
        "{\"type\":\"message\",\"id\":\"u\",\"parentId\":null,\"timestamp\":\"2026-01-01T00:17:00.000Z\"," +
        "\"message\":{\"role\":\"user\",\"content\":\"" + text + "\"}}";

    private List<TranscriptRecord> Read(PlacedSession s, ReadStats stats, long start = 0, PiAdapter? a = null) =>
        (a ?? Nested()).ReadRecords(Source(s, a), start, stats, CancellationToken.None).ToList();

    [Fact]
    public void ReadRecords_BadLinesCounted_BlankNot()
    {
        var deep = new string('[', 70) + new string(']', 70);
        var s = Raw(Header + "\n" + UserLine("one") + "\n\n   \nnot json\n" + deep + "\n" +
                    "{\"type\":\"message\",\"message\":7}\n" + UserLine("two") + "\n" + UserLine("partial"));
        var stats = new ReadStats();
        var records = Read(s, stats);
        Assert.Equal(new[] { "one", "two" }, records.Select(r => r.Text));
        Assert.All(records, r => Assert.Equal(RecordKind.UserText, r.Kind));
        Assert.Equal(3, stats.SkippedLines);
    }

    [Fact]
    public void ReadRecords_TooLongLine_Counted()
    {
        var s = Raw(Header + "\n" + UserLine(new string('x', 3000)) + "\n" + UserLine("ok") + "\n");
        var a = new PiAdapter(_home.SessionsDir, 2, 1024);
        var stats = new ReadStats();
        Assert.Equal(new[] { "ok" }, Read(s, stats, a: a).Select(r => r.Text));
        Assert.Equal(1, stats.SkippedLines);
    }

    [Fact]
    public void ReadRecords_FromAnOffset()
    {
        var first = Header + "\n" + UserLine("one") + "\n";
        var s = Raw(first + UserLine("two") + "\n");
        var stats = new ReadStats();
        var records = Read(s, stats, Encoding.UTF8.GetByteCount(first));
        var r = Assert.Single(records);
        Assert.Equal("two", r.Text);
        Assert.Equal(Encoding.UTF8.GetByteCount(first), r.StartOffset);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 17, 0, TimeSpan.Zero), r.Ts);
    }

    [Fact]
    public void ReadRecords_Compaction_Fixture()
    {
        var s = _home.Place("compaction", Cwd, "c");
        var stats = new ReadStats();
        var records = Read(s, stats);
        Assert.Contains(records, r => r.Kind == RecordKind.CompactionBoundary);
        Assert.Contains(records, r => r.Kind == RecordKind.CompactionSummary);
        Assert.Contains(records, r => r.Kind == RecordKind.UserText);
        Assert.All(records, r => Assert.NotNull(r.Ts));
        Assert.Equal(0, stats.SkippedLines);
    }

    [Fact]
    public void ReadRecords_ZeroSizeSource_IsNeverOpened()
    {
        var s = _home.Place("compaction", Cwd, "zero");
        var zero = Source(s) with { Size = 0 };
        var a = Nested();
        Assert.Empty(a.ReadRecords(zero, 0, new ReadStats(), CancellationToken.None));
        Assert.Null(a.ReadHead(zero).Fingerprint);
        Assert.False(a.IsLineStart(zero, 5));
    }

    // --- names and ids -----------------------------------------------------------------------------------

    [Fact]
    public void IsSessionFileName_AndIdRule()
    {
        var a = Nested();
        Assert.True(a.IsSessionFileName(Stamp + "_abc.jsonl", "abc"));
        Assert.False(a.IsSessionFileName(Stamp + "_abc.jsonl", "ab"));
        Assert.False(a.IsSessionFileName("abc.jsonl", "abc"));
        Assert.False(a.IsSessionFileName(Stamp + "_abc.jsonl.bak", "abc"));
        Assert.True(a.IsValidSessionId("01a1f222-0391-72be-9b34-3529b517bd7a"));
        Assert.False(a.IsValidSessionId(new string('a', 129)));
        Assert.False(a.IsValidSessionId("a b"));
        Assert.True(PiAdapter.TryParseFileName(Stamp + "_x-1.jsonl", out var id));
        Assert.Equal("x-1", id);
    }
}

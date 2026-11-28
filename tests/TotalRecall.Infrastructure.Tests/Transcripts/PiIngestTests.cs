using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>A temporary pi agent directory, a user home and archives, ingested through the nested <see cref="PiAdapter"/>.</summary>
internal sealed class PiIngestHarness : IDisposable
{
    public const string Host = PiAdapter.HostName;

    private readonly List<TranscriptTestDb> _dbs = new();

    public PiFixtureHome Home { get; } = new();
    public string UserHome { get; }
    public TranscriptTestDb Db { get; }

    public PiIngestHarness()
    {
        UserHome = Path.Combine(Home.Root, "me");
        Directory.CreateDirectory(UserHome);
        Db = NewDb();
    }

    public TranscriptTestDb NewDb()
    {
        var db = new TranscriptTestDb(userHome: UserHome);
        _dbs.Add(db);
        return db;
    }

    /// <summary>A working directory that is never created: its project key is its folder name.</summary>
    public string Cwd(string name) => Path.Combine(Home.Root, "work", name);

    public PiAdapter Adapter() => new(Home.SessionsDir, 2);

    public SessionIngestResult Ingest(TranscriptTestDb db, PlacedSession s) =>
        new TranscriptIngester(db.Store, Adapter(), new ProjectResolver(), UserHome)
            .IngestSession(IngestHarness.Stat(s), CancellationToken.None);

    public SessionIngestResult Ingest(PlacedSession s) => Ingest(Db, s);

    public BackfillSummary Backfill(TranscriptTestDb? db = null) =>
        new TranscriptBackfill((db ?? Db).Store, Adapter(), resolver: null, userHome: UserHome).Run(CancellationToken.None);

    /// <summary>A root session to name as the parent of children and forks.</summary>
    public PlacedSession Parent() => Home.Place("fork-parent", Cwd("parent"), "parent-1");

    public static string? Col(TranscriptTestDb db, string column, string id) =>
        db.Text($"SELECT CAST({column} AS TEXT) FROM tx_session WHERE host_session_id = '{id}'");

    public static List<string> ContentsOf(TranscriptTestDb db, string id)
    {
        var list = new List<string>();
        using var conn = db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT c.content FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id " +
                          "WHERE s.host_session_id = $id ORDER BY c.exchange_start, c.part";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>The complete lines of <paramref name="bytes"/>, each with its LF.</summary>
    public static List<byte[]> Lines(byte[] bytes)
    {
        var lines = new List<byte[]>();
        var start = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0x0A) continue;
            lines.Add(bytes[start..(i + 1)]);
            start = i + 1;
        }
        return lines;
    }

    public static byte[] Concat(IEnumerable<byte[]> parts) => parts.SelectMany(p => p).ToArray();

    public void Dispose()
    {
        foreach (var db in _dbs) db.Dispose();
        Home.Dispose();
    }
}

/// <summary>Spec section 3 and calls 2 and 3 at the ingest level: the child rule, forks, clones and partial fork files.</summary>
public sealed class PiIngestTests : IDisposable
{
    private readonly PiIngestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private PiFixtureHome Home => _h.Home;
    private TranscriptTestDb Db => _h.Db;

    private string? Kind(string id, TranscriptTestDb? db = null) => PiIngestHarness.Col(db ?? Db, "kind", id);

    private PlacedSession PlaceWithParent(string fixture, string id) =>
        Home.Place(fixture, _h.Cwd(fixture), id, _h.Parent().Path);

    [Fact]
    public void Child_OneTurn_Automated()
    {
        var s = PlaceWithParent("child", "child-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("automated", Kind(s.Id));
        Assert.All(PiIngestHarness.ContentsOf(Db, s.Id), c => Assert.Contains("| automated |", c));
    }

    [Fact]
    public void ChildFollowup_TwoTurns_Automated()
    {
        var s = PlaceWithParent("child-followup", "child-2");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("automated", Kind(s.Id));
    }

    [Fact]
    public void Child_GrowsFrom2To3_FlipsToInteractive_ThroughTheRewrite()
    {
        var s = PlaceWithParent("child-followup", "child-grow");
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("automated", Kind(s.Id));

        Home.AppendExchange(s, "A third question zqpthirdturn", "A third answer.", 1100);
        Assert.Equal(SessionIngestStatus.Updated, _h.Ingest(s).Status);

        Assert.Equal("interactive", Kind(s.Id));
        var contents = PiIngestHarness.ContentsOf(Db, s.Id);
        Assert.Contains(contents, c => c.Contains("zqpthirdturn"));
        Assert.All(contents, c =>
        {
            Assert.Contains("| interactive |", c);
            Assert.DoesNotContain("| automated |", c);
        });

        var fresh = _h.NewDb();
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(fresh, s).Status);
        Assert.Equal(fresh.Scalar("SELECT count(*) FROM tx_chunk"), Db.Scalar("SELECT count(*) FROM tx_chunk"));
        Assert.Equal(ArchiveSnapshot.Read(fresh.Path).Chunks, ArchiveSnapshot.Read(Db.Path).Chunks);
    }

    [Fact]
    public void Fork_AfterOneTurn_Interactive_CopiedTextStoredUnderTheFork()
    {
        var s = PlaceWithParent("fork", "fork-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("interactive", Kind(s.Id));
        var all = string.Join("\n", PiIngestHarness.ContentsOf(Db, s.Id));
        Assert.Contains("zqpdarkmode", all);   // copied from the parent
        Assert.Contains("zqpforkown", all);    // the fork's own turn
    }

    [Fact]
    public void ForkEarly_OnlySetupCopied_Interactive()
    {
        var s = PlaceWithParent("fork-early", "fork-early-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("interactive", Kind(s.Id));   // one turn, a parent, but copied setup entries
    }

    [Fact]
    public void Clone_Interactive()
    {
        var s = PlaceWithParent("clone", "clone-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("interactive", Kind(s.Id));
    }

    [Fact]
    public void Handoff_ParentNoCopies_Automated()
    {
        // The recorded limit: newSession({parentSession}) names a parent and copies nothing.
        var s = PlaceWithParent("handoff", "handoff-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("automated", Kind(s.Id));
    }

    [Fact]
    public void ChildReopened_CopiedHistory_Interactive()
    {
        // The recorded limit: a pi-subagents child reopened with forkFrom carries copied history.
        var s = PlaceWithParent("child-reopened", "child-reopened-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("interactive", Kind(s.Id));
    }

    [Fact]
    public void Ingest_ForkHeaderWithPartialSecondLine_StoresNothing()
    {
        var s = PlaceWithParent("fork", "fork-partial");
        var lines = PiIngestHarness.Lines(File.ReadAllBytes(s.Path));
        Home.Write(s, PiIngestHarness.Concat([lines[0], lines[1][..(lines[1].Length / 2)]]));

        Assert.Equal(SessionIngestStatus.Empty, _h.Ingest(s).Status);
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_session"));
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_chunk"));
    }

    [Fact]
    public void Ingest_ForkHeaderCopiedSetupAndFirstCopiedUserLine_Interactive()
    {
        var s = PlaceWithParent("fork", "fork-first");
        var lines = PiIngestHarness.Lines(File.ReadAllBytes(s.Path));
        Assert.Contains("\"role\":\"user\"", Encoding.UTF8.GetString(lines[2]));
        Home.Write(s, PiIngestHarness.Concat(lines.Take(3)));

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("interactive", Kind(s.Id));
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("fork-early")]
    public void Ingest_EveryLineBoundaryPrefixOfAFork_NeverAutomated(string fixture)
    {
        var s = PlaceWithParent(fixture, "prefix-" + fixture);
        var lines = PiIngestHarness.Lines(File.ReadAllBytes(s.Path));
        var stored = 0;

        for (var n = 1; n <= lines.Count; n++)
        {
            Home.Write(s, PiIngestHarness.Concat(lines.Take(n)));
            var db = _h.NewDb();
            _h.Ingest(db, s);

            var kind = Kind(s.Id, db);
            Assert.True(kind is null or "interactive", $"prefix of {n} lines stored as {kind}");
            if (kind is not null) stored++;
        }

        Assert.True(stored > 0, "no prefix was stored at all");
    }

    [Theory]
    [InlineData("fork", 6)]          // forked after one turn: the copied turn and the fork's own first turn
    [InlineData("fork-early", 0)]    // only setup entries copied
    [InlineData("clone", 0)]         // the whole file
    public void Ingest_CopiedLinesAppendedBetweenHeadAndRecords_NeverAutomated(string fixture, int lineCount)
    {
        // pi writes a fork as the header, then the copied entries: the head read can see the header alone and the
        // record read the copied turns. lineCount 0 means every line.
        var s = PlaceWithParent(fixture, "race-" + fixture);
        var lines = PiIngestHarness.Lines(File.ReadAllBytes(s.Path));
        var later = PiIngestHarness.Concat(lineCount == 0 ? lines : lines.Take(lineCount));
        Home.Write(s, lines[0]);
        var source = IngestHarness.Stat(s);
        var adapter = new HookAdapter(_h.Adapter(), _ => Home.Write(s, later));

        new TranscriptIngester(Db.Store, adapter, new ProjectResolver(), _h.UserHome)
            .IngestSession(source, CancellationToken.None);

        Assert.Equal(1, adapter.HookFired);
        Assert.Equal("interactive", Kind(s.Id));
    }

    [Fact]
    public void RootSession_Interactive()
    {
        var s = Home.Place("compaction", _h.Cwd("compaction"), "root-1");

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal("interactive", Kind(s.Id));
    }

    [Fact]
    public void NoCwd_ProjectUnknown_NoFolderNameKey()
    {
        var cwd = _h.Cwd("nocwd");
        var s = Home.Place("compaction", cwd, "nocwd-1");
        var text = File.ReadAllText(s.Path);
        var header = text[..text.IndexOf('\n')];
        var cwdField = ",\"cwd\":" + FixtureTemplate.Json(cwd);
        Assert.Contains(cwdField, header);
        Home.Write(s, Encoding.UTF8.GetBytes(header.Replace(cwdField, "") + text[text.IndexOf('\n')..]));

        Assert.Equal(SessionIngestStatus.New, _h.Ingest(s).Status);
        Assert.Equal(ProjectIdentityRule.Unknown, PiIngestHarness.Col(Db, "project_key", s.Id));
        Assert.Null(PiIngestHarness.Col(Db, "project_root", s.Id));
        Assert.Null(PiIngestHarness.Col(Db, "cwd", s.Id));
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_session WHERE project_key LIKE '%nocwd%'"));
    }

    [Fact]
    public void Version2File_SkippedAndCounted()
    {
        var s = Home.Place("compaction", _h.Cwd("old"), "old-1");
        var text = File.ReadAllText(s.Path);
        Assert.StartsWith("{\"type\":\"session\",\"version\":3,", text);
        Home.Write(s, Encoding.UTF8.GetBytes(text.Replace("\"version\":3,", "\"version\":2,")));

        Assert.Equal(SessionIngestStatus.Skipped, _h.Ingest(s).Status);
        var summary = _h.Backfill();

        Assert.Equal(1, summary.Seen);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal(0, summary.New);
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void DuplicateId_TwoFolders_OneArchived_OneSkipped()
    {
        Home.Place("compaction", _h.Cwd("a"), "work");
        Home.Place("branch", _h.Cwd("b"), "work");

        var summary = _h.Backfill();

        Assert.Equal(2, summary.Seen);
        Assert.Equal(1, summary.New);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal(1, Db.Scalar("SELECT count(*) FROM tx_session WHERE host_session_id = 'work'"));
    }
}

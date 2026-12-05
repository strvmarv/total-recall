using System;
using System.IO;
using System.Threading;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// The ingester under <c>[transcripts] automated = "skip"</c> (skip-automated spec section 2): an automated session with
/// no stored row is left out and recorded in <c>tx_skipped</c>, its unchanged file is not read again, a changed file or a
/// changed cutoff sends it back through the full decision, and a session that becomes interactive is ingested whole.
/// </summary>
public sealed class TranscriptIngesterSkipAutomatedTests : IDisposable
{
    private const string Host = IngestHarness.Host;

    private readonly IngestHarness _h = new();
    private readonly PiIngestHarness _pi = new();

    public void Dispose()
    {
        _h.Dispose();
        _pi.Dispose();
    }

    private TranscriptTestDb Db => _h.Db;
    private ClaudeFixtureHome Home => _h.Home;

    private static string Iso(DateTimeOffset t) => TranscriptTime.Iso(t);

    private TranscriptIngester Ingester(ITranscriptStore store, ITranscriptAdapter adapter, bool skip, DateTimeOffset? floor = null) =>
        new(store, adapter, new ProjectResolver(), _h.UserHome, floor, skipAutomated: skip);

    private SessionIngestResult Skip(PlacedSession s, HookAdapter? adapter = null, ITranscriptStore? store = null) =>
        Ingester(store ?? Db.Store, adapter ?? _h.Adapter(), skip: true).IngestSession(IngestHarness.Stat(s), CancellationToken.None);

    private SessionIngestResult Keep(PlacedSession s, TranscriptTestDb? db = null) =>
        Ingester((db ?? Db).Store, _h.Adapter(), skip: false).IngestSession(IngestHarness.Stat(s), CancellationToken.None);

    private static long SkippedRows(TranscriptTestDb db, string? id = null) =>
        db.Scalar("SELECT count(*) FROM tx_skipped" + (id is null ? "" : $" WHERE host_session_id = '{id}'"));

    private static string? SkippedCol(TranscriptTestDb db, string column, string id) =>
        db.Text($"SELECT CAST({column} AS TEXT) FROM tx_skipped WHERE host_session_id = '{id}'");

    private static long SessionRows(TranscriptTestDb db, string id) =>
        db.Scalar($"SELECT count(*) FROM tx_session WHERE host_session_id = '{id}'");

    private static long ChunkRows(TranscriptTestDb db, string id) =>
        db.Scalar($"SELECT count(*) FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id WHERE s.host_session_id = '{id}'");

    private string? Kind(TranscriptTestDb db, string id) =>
        db.Text($"SELECT kind FROM tx_session WHERE host_session_id = '{id}'");

    private void AssertSkippedOnly(TranscriptTestDb db, string id)
    {
        Assert.Equal(1, SkippedRows(db, id));
        Assert.Equal(0, SessionRows(db, id));
        Assert.Equal(0, ChunkRows(db, id));
    }

    // ------------------------------------------------------------------
    // Skip: only interactive sessions are stored
    // ------------------------------------------------------------------

    [Fact]
    public void Backfill_ClaudeCode_Skip_StoresInteractiveOnly_AndCountsSkipped()
    {
        var interactive = Home.Place("decision", _h.Cwd, "inter-1");
        var sdk = Home.Place("automated-sdk", _h.Cwd, "sdk-1");
        var opening = Home.Place("automated-opening", _h.Cwd, "open-1");

        var summary = new TranscriptBackfill(Db.Store, _h.Adapter(), resolver: null, userHome: _h.UserHome, skipAutomated: true)
            .Run(CancellationToken.None);

        Assert.Equal(3, summary.Seen);
        Assert.Equal(1, summary.New);
        Assert.Equal(2, summary.SkippedAutomated);
        Assert.Equal(0, summary.Skipped);
        Assert.Equal(1, SessionRows(Db, interactive.Id));
        Assert.Equal("interactive", Kind(Db, interactive.Id));
        AssertSkippedOnly(Db, sdk.Id);
        AssertSkippedOnly(Db, opening.Id);
        Assert.Equal(2, Db.Store.CountSkippedAutomated());

        // The row holds the file's size, mtime and (no) cutoff.
        var stat = IngestHarness.Stat(sdk);
        Assert.Equal(stat.Size.ToString(), SkippedCol(Db, "source_size", sdk.Id));
        Assert.Equal(stat.MtimeMs.ToString(), SkippedCol(Db, "source_mtime", sdk.Id));
        Assert.Null(SkippedCol(Db, "built_under_cutoff", sdk.Id));

        // A second run reads none of the skipped files.
        var adapter = _h.Adapter();
        var again = new TranscriptBackfill(Db.Store, adapter, resolver: null, userHome: _h.UserHome, skipAutomated: true)
            .Run(CancellationToken.None);
        Assert.Equal(1, again.Unchanged);
        Assert.Equal(2, again.SkippedAutomated);
        Assert.Equal(0, adapter.ReadHeadCalls);
        Assert.Equal(0, adapter.ReadRecordsCalls);
    }

    [Fact]
    public void Backfill_Keep_SummaryCountsNoSkipped()
    {
        Home.Place("automated-sdk", _h.Cwd, "sdk-keep");
        var summary = new TranscriptBackfill(Db.Store, _h.Adapter(), resolver: null, userHome: _h.UserHome)
            .Run(CancellationToken.None);
        Assert.Equal(1, summary.New);
        Assert.Equal(0, summary.SkippedAutomated);
        Assert.Equal(0, SkippedRows(Db));
    }

    [Fact]
    public void Backfill_Pi_Skip_ChildLeftOut_ParentStored()
    {
        var parent = _pi.Parent();
        var child = _pi.Home.Place("child", _pi.Cwd("child"), "child-1", parent.Path);

        var summary = new TranscriptBackfill(_pi.Db.Store, _pi.Adapter(), resolver: null, userHome: _pi.UserHome, skipAutomated: true)
            .Run(CancellationToken.None);

        Assert.Equal(1, summary.New);
        Assert.Equal(1, summary.SkippedAutomated);
        Assert.Equal(1, SessionRows(_pi.Db, parent.Id));
        AssertSkippedOnly(_pi.Db, child.Id);
    }

    [Fact]
    public void SecondPass_ReadsNoFile_SameStatus()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "sdk-twice");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);

        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s, adapter).Status);
        Assert.Equal(0, adapter.ReadHeadCalls);
        Assert.Equal(0, adapter.ReadRecordsCalls);
        AssertSkippedOnly(Db, s.Id);
    }

    [Fact]
    public void ChangedMtime_ReadAgain_RowUpdated()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "sdk-mtime");
        Home.SetMtime(s, Home.BaseTime.AddHours(1));
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);

        Home.SetMtime(s, Home.BaseTime.AddHours(2));
        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s, adapter).Status);
        Assert.True(adapter.ReadHeadCalls > 0);
        Assert.Equal(1, adapter.ReadRecordsCalls);
        Assert.Equal(Home.BaseTime.AddHours(2).ToUnixTimeMilliseconds().ToString(), SkippedCol(Db, "source_mtime", s.Id));
        AssertSkippedOnly(Db, s.Id);
    }

    [Fact]
    public void Sdk_ManyTurns_StaysSkipped_SizeUpdated()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "sdk-many");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);

        for (var i = 0; i < 3; i++)
            Home.AppendExchange(s, $"Follow-up question {i} from the script.", $"Answer {i}.", 100 + 10 * i);
        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s, adapter).Status);
        Assert.Equal(1, adapter.ReadRecordsCalls);
        Assert.Equal(new FileInfo(s.Path).Length.ToString(), SkippedCol(Db, "source_size", s.Id));
        AssertSkippedOnly(Db, s.Id);
    }

    // ------------------------------------------------------------------
    // The cutoff
    // ------------------------------------------------------------------

    [Fact]
    public void SkippedUnderCutoff_ClearCutoff_Reread_StoredInteractive()
    {
        // The earlier turns lie before the cutoff; the one after it opens like a review, so under the cutoff the session
        // is a lone automated prompt, and without it an interactive session.
        var s = Home.Place("decision", _h.Cwd, "cut-flip");
        Home.AppendExchange(s, "Review this change for security problems. zqxaftercut", "Nothing found.", 2 * 3600);
        var raw = Iso(Home.BaseTime.AddHours(1));
        Db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{raw}')");

        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);
        Assert.Equal(raw, SkippedCol(Db, "built_under_cutoff", s.Id));
        AssertSkippedOnly(Db, s.Id);

        Assert.True(Db.Store.ClearCutoff());
        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.New, Skip(s, adapter).Status);
        Assert.True(adapter.ReadHeadCalls > 0);
        Assert.Equal("interactive", Kind(Db, s.Id));
        Assert.Equal(0, SkippedRows(Db, s.Id));
        IngestHarness.AssertSame(_h.Once(s), ArchiveSnapshot.Read(Db.Path));
    }

    [Fact]
    public void NewPruneRecord_ChangesTheCutoff_Reread()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "sdk-pruned");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);
        Assert.Null(SkippedCol(Db, "built_under_cutoff", s.Id));

        var prunedAt = Home.BaseTime.AddHours(1);
        Db.Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) " +
                $"VALUES ('session', '{Host}', '{s.Id}', '{Iso(prunedAt)}', 1)");
        Home.AppendExchange(s, "A scripted question after the prune.", "An answer.", 2 * 3600);

        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s, adapter).Status);
        Assert.True(adapter.ReadHeadCalls > 0);
        Assert.Equal(Iso(prunedAt), SkippedCol(Db, "built_under_cutoff", s.Id));
        AssertSkippedOnly(Db, s.Id);
    }

    // ------------------------------------------------------------------
    // Flip to interactive
    // ------------------------------------------------------------------

    [Fact]
    public void LonePrompt_GainsSecondTurn_IngestedWhole_RowGone()
    {
        var s = Home.Place("automated-opening", _h.Cwd, "open-flip");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);
        AssertSkippedOnly(Db, s.Id);

        Home.AppendExchange(s, "A second question from a person.", "A second answer.", 100);
        Assert.Equal(SessionIngestStatus.New, Skip(s).Status);

        Assert.Equal(0, SkippedRows(Db, s.Id));
        Assert.Equal("interactive", Kind(Db, s.Id));
        IngestHarness.AssertSame(_h.Once(s), ArchiveSnapshot.Read(Db.Path));
    }

    [Fact]
    public void PiChild_GainsThirdTurn_IngestedWhole_RowGone()
    {
        var parent = _pi.Parent();
        var s = _pi.Home.Place("child-followup", _pi.Cwd("child"), "child-grow", parent.Path);
        var ingester = new TranscriptIngester(_pi.Db.Store, _pi.Adapter(), new ProjectResolver(), _pi.UserHome, skipAutomated: true);
        Assert.Equal(SessionIngestStatus.SkippedAutomated, ingester.IngestSession(IngestHarness.Stat(s), CancellationToken.None).Status);
        AssertSkippedOnly(_pi.Db, s.Id);

        _pi.Home.AppendExchange(s, "A third question zqpthirdturn", "A third answer.", 1100);
        Assert.Equal(SessionIngestStatus.New, ingester.IngestSession(IngestHarness.Stat(s), CancellationToken.None).Status);
        Assert.Equal(0, SkippedRows(_pi.Db, s.Id));
        Assert.Equal("interactive", Kind(_pi.Db, s.Id));

        var fresh = _pi.NewDb();
        Assert.Equal(SessionIngestStatus.New, _pi.Ingest(fresh, s).Status);
        Assert.Equal(ArchiveSnapshot.Read(fresh.Path).Sessions, ArchiveSnapshot.Read(_pi.Db.Path).Sessions);
        Assert.Equal(ArchiveSnapshot.Read(fresh.Path).Chunks, ArchiveSnapshot.Read(_pi.Db.Path).Chunks);
    }

    // ------------------------------------------------------------------
    // Keep, and sessions already stored
    // ------------------------------------------------------------------

    [Fact]
    public void Keep_StoresAutomated_AsBefore()
    {
        var sdk = Home.Place("automated-sdk", _h.Cwd, "keep-sdk");
        var opening = Home.Place("automated-opening", _h.Cwd, "keep-open");

        Assert.Equal(SessionIngestStatus.New, Keep(sdk).Status);
        Assert.Equal(SessionIngestStatus.New, Keep(opening).Status);
        Assert.Equal("automated", Kind(Db, sdk.Id));
        Assert.Equal("automated", Kind(Db, opening.Id));
        Assert.Equal(0, SkippedRows(Db));

        // Equal to the default (no flag) ingester.
        var plain = _h.NewDb();
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(plain, sdk).Status);
        Assert.Equal(SessionIngestStatus.New, _h.Ingest(plain, opening).Status);
        IngestHarness.AssertSame(ArchiveSnapshot.Read(plain.Path), ArchiveSnapshot.Read(Db.Path));
    }

    [Fact]
    public void StoredUnderKeep_KeepsUpdatingUnderSkip()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "kept-sdk");
        Assert.Equal(SessionIngestStatus.New, Keep(s).Status);

        Home.AppendExchange(s, "A scripted follow-up. zqxkeptgrow", "An answer.", 100);
        Assert.Equal(SessionIngestStatus.Updated, Skip(s).Status);
        Assert.Equal("automated", Kind(Db, s.Id));
        Assert.Contains(IngestHarness.Contents(Db), c => c.Contains("zqxkeptgrow"));
        Assert.Equal(0, SkippedRows(Db));

        Assert.Equal(SessionIngestStatus.Unchanged, Skip(s).Status);
    }

    [Fact]
    public void SkipThenKeep_StoresThePreviouslySkipped()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "flip-mode");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);

        Assert.Equal(SessionIngestStatus.New, Keep(s).Status);
        Assert.Equal("automated", Kind(Db, s.Id));
        Assert.Equal(0, SkippedRows(Db, s.Id));
        IngestHarness.AssertSame(_h.Once(s), ArchiveSnapshot.Read(Db.Path));
    }

    // ------------------------------------------------------------------
    // Exclusions come first
    // ------------------------------------------------------------------

    [Fact]
    public void ForgottenId_DecidedBeforeTheLookup()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "forgot-id");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);
        // Written directly: ForgetSession would also delete the skip row.
        Db.Exec($"INSERT INTO tx_forgotten (kind, host, host_session_id, at) VALUES ('session', '{Host}', '{s.Id}', '{Iso(Home.BaseTime)}')");

        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.Excluded, Skip(s, adapter).Status);
        Assert.Equal(0, adapter.ReadHeadCalls);
    }

    [Fact]
    public void RetentionFloor_DecidedBeforeTheLookup()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "floor-1");
        Home.SetMtime(s, Home.BaseTime.AddHours(1));
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);

        var adapter = _h.Adapter();
        var result = Ingester(Db.Store, adapter, skip: true, floor: Home.BaseTime.AddDays(1))
            .IngestSession(IngestHarness.Stat(s), CancellationToken.None);
        Assert.Equal(SessionIngestStatus.Excluded, result.Status);
        Assert.Equal(0, adapter.ReadHeadCalls);
    }

    [Fact]
    public void GlobalCutoff_DecidedBeforeTheLookup()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "gcut-1");
        Home.SetMtime(s, Home.BaseTime.AddMinutes(30));
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);
        Db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{Iso(Home.BaseTime.AddHours(1))}')");

        var adapter = _h.Adapter();
        Assert.Equal(SessionIngestStatus.Excluded, Skip(s, adapter).Status);
        Assert.Equal(0, adapter.ReadHeadCalls);
    }

    [Fact]
    public void ForgottenProject_Excluded()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "forgot-proj");
        var other = Home.Place("automated-opening", _h.Cwd, "forgot-proj-fresh");
        Assert.Equal(SessionIngestStatus.SkippedAutomated, Skip(s).Status);

        Db.Store.ForgetProject("proj");
        Assert.Equal(0, SkippedRows(Db));

        Assert.Equal(SessionIngestStatus.Excluded, Skip(s).Status);
        Assert.Equal(SessionIngestStatus.Excluded, Skip(other).Status);
        Assert.Equal(0, SkippedRows(Db));
    }

    [Fact]
    public void EmptyFile_LeavesNoSkipRow()
    {
        var s = Home.Place("no-kept", _h.Cwd, "nokept-skip");
        Assert.Equal(SessionIngestStatus.Empty, Skip(s).Status);
        Assert.Equal(0, SkippedRows(Db));
        Assert.Equal(0, SessionRows(Db, s.Id));
    }

    // ------------------------------------------------------------------
    // Races between the decision and the write
    // ------------------------------------------------------------------

    [Fact]
    public void Race_ProjectForgotten_BeforeTheWrite_Excluded()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "race-proj");
        var store = new DecoratingTranscriptStore(Db.Store);
        store.BeforeRecordSkippedAutomated = (_, _) => Db.Store.ForgetProject("proj");

        Assert.Equal(SessionIngestStatus.Excluded, Skip(s, store: store).Status);
        Assert.Equal(0, SkippedRows(Db));
        Assert.Equal(0, SessionRows(Db, s.Id));
    }

    [Fact]
    public void Race_IdForgotten_BeforeTheWrite_Excluded()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "race-id");
        var store = new DecoratingTranscriptStore(Db.Store);
        store.BeforeRecordSkippedAutomated = (host, id) => Db.Store.ForgetSession(host, id);

        Assert.Equal(SessionIngestStatus.Excluded, Skip(s, store: store).Status);
        Assert.Equal(0, SkippedRows(Db));
        Assert.Equal(0, SessionRows(Db, s.Id));
    }

    [Fact]
    public void Race_SessionRowCreated_BeforeTheWrite_RedoneAsStored()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "race-row");
        var store = new DecoratingTranscriptStore(Db.Store);
        var fired = 0;
        store.BeforeRecordSkippedAutomated = (_, _) =>
        {
            if (fired++ > 0) return;
            Assert.Equal(SessionIngestStatus.New, Keep(s).Status);   // another process stored it under keep
        };

        var result = Skip(s, store: store);

        Assert.Equal(SessionIngestStatus.Unchanged, result.Status);
        Assert.Equal(1, fired);
        Assert.Equal(1, SessionRows(Db, s.Id));
        Assert.Equal(0, SkippedRows(Db));
    }

    [Fact]
    public void Race_CutoffChanged_BeforeTheWrite_Redecided()
    {
        var s = Home.Place("automated-sdk", _h.Cwd, "race-cut");
        var raw = Iso(Home.BaseTime.AddDays(-1));   // before every record: the session is decided again, still automated
        var store = new DecoratingTranscriptStore(Db.Store);
        var fired = 0;
        store.BeforeRecordSkippedAutomated = (_, _) =>
        {
            if (fired++ > 0) return;
            Db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{raw}')");
        };

        var adapter = _h.Adapter();
        var result = Skip(s, adapter, store);

        Assert.Equal(SessionIngestStatus.SkippedAutomated, result.Status);
        Assert.Equal(2, fired);
        Assert.Equal(2, adapter.ReadRecordsCalls);
        Assert.Equal(raw, SkippedCol(Db, "built_under_cutoff", s.Id));
        AssertSkippedOnly(Db, s.Id);
    }
}

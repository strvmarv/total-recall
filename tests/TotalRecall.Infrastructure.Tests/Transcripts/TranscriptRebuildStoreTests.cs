using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// The archive's vector reset and the rebuild markers <c>reembed.target</c> / <c>reembed.maxid</c> (sub-spec section 6,
/// "The reset", calls 9 and 10). Not <c>Integration</c>-trait.
/// </summary>
public sealed class TranscriptRebuildStoreTests : IDisposable
{
    private static readonly ArchiveFingerprint A = new("local", "model-a", "1", 384);
    private static readonly ArchiveFingerprint B = new("local", "model-b", "1", 384);
    private static readonly ArchiveFingerprint C = new("local", "model-c", "1", 384);
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmbedLeaseHolder Me = new("m", 100, "run-me");
    private static readonly Func<string, int, bool> Alive = (_, _) => true;

    private readonly TranscriptTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ITranscriptStore Store => _db.Store;

    private static float[] Vec(long seed)
    {
        var rng = new Random((int)seed);
        var v = new float[384];
        for (var i = 0; i < v.Length; i++)
            v[i] = (float)(rng.NextDouble() - 0.5);
        return v;
    }

    private List<long> Chunks(long session, int count, int firstExchange = 0)
    {
        var ids = new List<long>();
        for (var i = 0; i < count; i++)
            ids.Add(_db.AddChunk(session, "chunk " + session + " " + (firstExchange + i), firstExchange + i));
        return ids;
    }

    private string ContentOf(long id) => _db.Text($"SELECT content FROM tx_chunk WHERE id = {id}")!;

    /// <summary>Stores a vector for each chunk with <paramref name="fp"/> under the lease of <see cref="Me"/>, then releases it.</summary>
    private EmbedBatchOutcome Embed(ArchiveFingerprint fp, params long[] ids)
    {
        Assert.True(Store.TryAcquireEmbedLease(Me, T0, Alive));
        try
        {
            return Store.StoreEmbeddings(ids.Select(id => new ChunkEmbedding(id, ContentOf(id), Vec(id))).ToArray(), fp, Me, T0);
        }
        finally
        {
            Store.ReleaseEmbedLease(Me);
        }
    }

    private void Lease(EmbedLeaseHolder holder, DateTimeOffset at) =>
        Assert.True(Store.TryAcquireEmbedLease(holder, at, Alive));

    private long Vectors => _db.Scalar("SELECT count(*) FROM tx_chunk_vec");

    private long MarkerRows => _db.Scalar("SELECT count(*) FROM tx_state WHERE key IN ('reembed.target', 'reembed.maxid')");

    private long StampRows => _db.Scalar(
        "SELECT count(*) FROM tx_state WHERE key IN ('embed.provider', 'embed.model', 'embed.revision', 'embed.dimensions')");

    private RebuildResetKind Reset(ArchiveFingerprint fp, string machine = "m", DateTimeOffset? now = null,
        Func<string, int, bool>? alive = null) =>
        Store.ResetVectorsForRebuild(fp, machine, now ?? T0, alive ?? Alive);

    // ---------------- the reset ----------------

    [Fact]
    public void Reset_DeletesVectors_ResetsFlags_RemovesStamp_WritesMarkers()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 4);
        Assert.Equal(EmbedBatchKind.Stored, Embed(A, ids[0], ids[1], ids[2]).Kind);
        _db.Exec($"UPDATE tx_chunk SET embed_attempts = 2 WHERE id = {ids[3]}");
        Assert.Equal(3, Vectors);
        Assert.Equal(A, Store.ReadEmbedFingerprint());

        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        Assert.Equal(0, Vectors);
        Assert.Equal(0, _db.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded <> 0 OR embed_attempts <> 0"));
        Assert.Equal(4, _db.Scalar("SELECT count(*) FROM tx_chunk"));
        Assert.Equal(0, StampRows);
        Assert.Equal(ids.Max().ToString(System.Globalization.CultureInfo.InvariantCulture),
            _db.Text("SELECT value FROM tx_state WHERE key = 'reembed.maxid'"));
        using (var doc = JsonDocument.Parse(_db.Text("SELECT value FROM tx_state WHERE key = 'reembed.target'")!))
        {
            var root = doc.RootElement;
            Assert.Equal("local", root.GetProperty("provider").GetString());
            Assert.Equal("model-b", root.GetProperty("model").GetString());
            Assert.Equal("1", root.GetProperty("revision").GetString());
            Assert.Equal(384, root.GetProperty("dimensions").GetInt32());
        }
        Assert.Equal(new RebuildMarkers(B, ids.Max()), Store.ReadRebuildMarkers());
        Assert.Equal(B, Store.ReadEmbedFingerprint());
    }

    [Fact]
    public void Reset_SecondCall_SameTarget_IsResume_NoDelete()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 3);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        Assert.Equal(EmbedBatchKind.Stored, Embed(B, ids[0]).Kind);
        var markers = _db.Text("SELECT value FROM tx_state WHERE key = 'reembed.target'");

        // a restart with the same model: no second reset
        Assert.Equal(RebuildResetKind.Resumed, Reset(B));

        Assert.Equal(1, Vectors);
        Assert.Equal(1, _db.Scalar($"SELECT embedded FROM tx_chunk WHERE id = {ids[0]}"));
        Assert.Equal(markers, _db.Text("SELECT value FROM tx_state WHERE key = 'reembed.target'"));
    }

    [Fact]
    public void Reset_FingerprintMatches_NotNeeded()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());

        Assert.Equal(RebuildResetKind.NotNeeded, Reset(A));

        Assert.Equal(2, Vectors);
        Assert.Equal(0, MarkerRows);
        Assert.Equal(A, Store.ReadEmbedFingerprint());
    }

    [Fact]
    public void Reset_Unstamped_NotNeeded()
    {
        var s = _db.AddSession("pi", "s1");
        Chunks(s, 2);

        Assert.Equal(RebuildResetKind.NotNeeded, Reset(B));

        Assert.Equal(0, MarkerRows);
        Assert.Null(Store.ReadEmbedFingerprint());
    }

    [Fact]
    public void Reset_LeaseHeldByLiveHolder_Refused()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Lease(new EmbedLeaseHolder("m", 7, "run-x"), T0);

        Assert.Equal(RebuildResetKind.Refused, Reset(B, "m", T0.AddMinutes(1), (_, _) => true));

        Assert.Equal(2, Vectors);
        Assert.Equal(0, MarkerRows);
        Assert.Equal(A, Store.ReadEmbedFingerprint());
    }

    [Theory]
    [InlineData(60, RebuildResetKind.Refused)]
    [InlineData(61, RebuildResetKind.Reset)]
    public void Reset_LeaseDatedInTheFuture_CountsOnlyWithinTheSkew(int secondsAhead, RebuildResetKind expected)
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Lease(new EmbedLeaseHolder("other", 7, "run-x"), T0.AddSeconds(secondsAhead));

        Assert.Equal(expected, Reset(B, "m", T0, (_, _) => true));
    }

    [Fact]
    public void Reset_LeaseSameMachineDeadHolder_Resets()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Lease(new EmbedLeaseHolder("m", 7, "run-x"), T0);
        var asked = new List<(string, int)>();

        var kind = Reset(B, "m", T0.AddMinutes(1), (machine, pid) => { asked.Add((machine, pid)); return false; });

        Assert.Equal(RebuildResetKind.Reset, kind);
        Assert.Equal(new[] { ("m", 7) }, asked);
        Assert.Equal(0, Vectors);
    }

    [Fact]
    public void Reset_LeaseOtherMachineFresh_Refused()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Lease(new EmbedLeaseHolder("other", 7, "run-x"), T0);

        var kind = Reset(B, "m", T0.AddMinutes(1), (_, _) => throw new InvalidOperationException("must not be asked"));

        Assert.Equal(RebuildResetKind.Refused, kind);
        Assert.Equal(2, Vectors);
    }

    [Fact]
    public void Reset_OtherTarget_LeaseFresh_Refused()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        Embed(B, ids[0]);
        Lease(new EmbedLeaseHolder("other", 7, "run-x"), T0);

        Assert.Equal(RebuildResetKind.Refused, Reset(C, "m", T0.AddMinutes(5)));

        Assert.Equal(B, Store.ReadRebuildMarkers()!.Target);
        Assert.Equal(1, Vectors);
    }

    [Fact]
    public void Reset_OtherTarget_LeaseStale_ResetsToNewTarget()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        Embed(B, ids[0]);
        Lease(new EmbedLeaseHolder("other", 7, "run-x"), T0);

        Assert.Equal(RebuildResetKind.Reset, Reset(C, "m", T0.AddMinutes(11)));

        Assert.Equal(new RebuildMarkers(C, ids.Max()), Store.ReadRebuildMarkers());
        Assert.Equal(0, Vectors);
        Assert.Equal(0, _db.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded <> 0"));
    }

    [Fact]
    public void Reset_OtherTarget_NoLease_ResetsToNewTarget()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        Assert.Equal(RebuildResetKind.Reset, Reset(C));

        Assert.Equal(C, Store.ReadRebuildMarkers()!.Target);
    }

    // ---------------- the target rules ----------------

    [Fact]
    public void CheckFingerprint_WithMarkers_MatchOrMismatch_NoVectorsNeeded()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        Assert.Equal(0, Vectors);

        Assert.Equal(FingerprintState.Match, Store.CheckFingerprint(B));
        Assert.Equal(FingerprintState.Mismatch, Store.CheckFingerprint(A));

        // an unreadable target reads as markers for an unknown target
        _db.Exec("UPDATE tx_state SET value = 'not json' WHERE key = 'reembed.target'");
        Assert.Equal(FingerprintState.Mismatch, Store.CheckFingerprint(B));
        Assert.Null(Store.ReadRebuildMarkers());
        Assert.Null(Store.ReadRebuildProgress());
        Assert.Null(Store.ReadEmbedFingerprint());
        Assert.Equal(EmbedBatchKind.FingerprintMismatch, Embed(B, ids[0]).Kind);

        // and a reset is allowed while the lease is free
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        Assert.Equal(FingerprintState.Match, Store.CheckFingerprint(B));
    }

    [Fact]
    public void StoreEmbeddings_OtherFingerprintThanTarget_Refused_NothingWritten()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        var outcome = Embed(A, ids[0]);

        Assert.Equal(new EmbedBatchOutcome(EmbedBatchKind.FingerprintMismatch, 0, 0), outcome);
        Assert.Equal(0, Vectors);
        Assert.Equal(0, _db.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1"));
        Assert.Equal(0, StampRows);
        Assert.Equal(B, Store.ReadRebuildMarkers()!.Target);
    }

    [Fact]
    public void StoreEmbeddings_LastChunk_ClearsMarkers_AndStamps()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        Assert.Equal(EmbedBatchKind.Stored, Embed(B, ids[0]).Kind);
        Assert.Equal(2, MarkerRows);
        Assert.Equal(4, StampRows);

        Assert.Equal(EmbedBatchKind.Stored, Embed(B, ids[1]).Kind);

        Assert.Equal(0, MarkerRows);
        Assert.Null(Store.ReadRebuildMarkers());
        Assert.Equal(B, Store.ReadEmbedFingerprint());
        Assert.Equal(FingerprintState.Match, Store.CheckFingerprint(B));
        Assert.Equal(FingerprintState.Mismatch, Store.CheckFingerprint(A));
        Assert.Equal(2, Vectors);
    }

    // ---------------- clearing the markers ----------------

    [Fact]
    public void Markers_ClearedWhenLastChunksGiveUp()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        foreach (var id in ids)
            for (var i = 0; i < 3; i++)
                Assert.True(Store.RecordEmbedFailure(id, ContentOf(id)));
        Assert.Equal(2, MarkerRows);

        var worker = new TranscriptEmbedWorker(Store, new ThrowingEmbedder(throwOnCall: 1), machineName: "m", pid: 100,
            holderIsAlive: Alive);
        worker.Run(TranscriptEmbedWorkerTests.Ready, B, new EmbedBudget(null, null), CancellationToken.None);

        Assert.Equal(0, MarkerRows);
        Assert.Null(Store.ReadRebuildMarkers());
    }

    [Fact]
    public void ClearRebuildMarkersIfDone_KeepsThemWhileChunksWait()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        Assert.False(Store.ClearRebuildMarkersIfDone());
        Assert.Equal(2, MarkerRows);

        _db.Exec("UPDATE tx_chunk SET embed_attempts = 3");
        Assert.True(Store.ClearRebuildMarkersIfDone());
        Assert.Equal(0, MarkerRows);
        Assert.False(Store.ClearRebuildMarkersIfDone());
    }

    [Fact]
    public void Markers_ClearedByForgetAll()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 2);
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        Store.ForgetAll(T0);

        Assert.Equal(0, MarkerRows);
    }

    [Fact]
    public void Markers_ClearedByPruneEmptyingTheRange()
    {
        var old1 = _db.AddSession("pi", "old1");
        var old2 = _db.AddSession("pi", "old2");
        _db.Exec($"UPDATE tx_session SET ended_at = '2020-01-01T00:00:00Z' WHERE id = {old1}");
        _db.Exec($"UPDATE tx_session SET ended_at = '2021-01-01T00:00:00Z' WHERE id = {old2}");
        var ids = Chunks(old1, 2).Concat(Chunks(old2, 2)).ToArray();
        Embed(A, ids);
        Assert.Equal(RebuildResetKind.Reset, Reset(B));
        // a session archived after the reset: its chunks are above reembed.maxid
        var recent = _db.AddSession("pi", "recent");
        _db.Exec($"UPDATE tx_session SET ended_at = '2026-12-01T00:00:00Z' WHERE id = {recent}");
        Chunks(recent, 2);

        // old2's chunks still wait: the markers stay
        Store.PruneOlderThan(new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero), null);
        Assert.Equal(2, MarkerRows);

        // the range is empty now: the markers go, the recent session stays
        Store.PruneOlderThan(new DateTimeOffset(2022, 1, 1, 0, 0, 0, TimeSpan.Zero), null);
        Assert.Equal(0, MarkerRows);
        Assert.Equal(2, _db.Scalar("SELECT count(*) FROM tx_chunk"));
    }

    [Fact]
    public void ReadRebuildProgress_DoneLeTotal()
    {
        var s = _db.AddSession("pi", "s1");
        var ids = Chunks(s, 4);
        Assert.Null(Store.ReadRebuildProgress());
        Embed(A, ids.ToArray());
        Assert.Equal(RebuildResetKind.Reset, Reset(B));

        Assert.Equal(new RebuildProgress(B, 0, 4, 4), Store.ReadRebuildProgress());

        Embed(B, ids[0]);
        for (var i = 0; i < 3; i++)
            Store.RecordEmbedFailure(ids[1], ContentOf(ids[1]));
        Chunks(s, 1, firstExchange: 10); // above reembed.maxid: not counted

        var progress = Store.ReadRebuildProgress()!;
        Assert.Equal(new RebuildProgress(B, 2, 4, 2), progress);
        Assert.True(progress.Done <= progress.Total);
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using Xunit.Abstractions;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// One-off measurements (sub-spec 2026-11-30, section 8, test 11): a prune of 2,000 sessions, a rescan of 20,000 chunks
/// and the vector reset of a rebuild over 20,000 embedded chunks. No bound; the numbers are recorded in the PR. Skipped;
/// run by hand by removing the Skip, and read the output. Generated data is never committed.
/// </summary>
public sealed class TranscriptMaintenanceMeasurement
{
    private const int Sessions = 2000;
    private const int ChunksPerSession = 10;

    private static readonly ArchiveFingerprint A = new("local", "model-a", "1", 384);
    private static readonly ArchiveFingerprint B = new("local", "model-b", "1", 384);
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Old = new(2020, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly EmbedLeaseHolder Me = new("m", 100, "run-me");

    private readonly ITestOutputHelper _out;

    public TranscriptMaintenanceMeasurement(ITestOutputHelper output) => _out = output;

    [Fact(Skip = "measurement")]
    public void Prune_2000Sessions() => Prune(embedded: true);

    /// <summary>The same prune over chunks with no vector: the share of the time the vec0 deletes take.</summary>
    [Fact(Skip = "measurement")]
    public void Prune_2000Sessions_NoVectors() => Prune(embedded: false);

    private void Prune(bool embedded)
    {
        using var db = new TranscriptTestDb();
        Build(db, redactionVersion: 1, plantEvery: 0);
        if (embedded)
            Embed(db, A);

        var sw = Stopwatch.StartNew();
        var result = db.Store.PruneOlderThan(Now.AddDays(-30), budget: null);
        sw.Stop();

        Assert.Equal(Sessions, result.Sessions);
        Assert.Equal(0, db.Scalar("SELECT count(*) FROM tx_chunk"));
        _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"prune of {result.Sessions} sessions ({result.Chunks} chunks, {(embedded ? Sessions * ChunksPerSession : 0)} vectors): " +
            $"{sw.Elapsed.TotalMilliseconds:F0} ms, {result.Batches} batches, checkpointed {result.Checkpointed}, " +
            $"WAL truncated {result.WalTruncated}"));
    }

    [Fact(Skip = "measurement")]
    public void Rescan_20000Chunks()
    {
        using var db = new TranscriptTestDb();
        Build(db, redactionVersion: 0, plantEvery: 100);
        Embed(db, A);

        var sw = Stopwatch.StartNew();
        var result = db.Store.Rescan();
        sw.Stop();

        Assert.Equal(Sessions * ChunksPerSession, result.Chunks);
        Assert.Equal(0, result.Unparsed);
        _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"rescan of {result.Chunks} chunks ({result.Changed} changed, {result.TitlesChanged} titles changed, " +
            $"{result.Unparsed} unparsed): {sw.Elapsed.TotalMilliseconds:F0} ms, WAL truncated {result.WalTruncated}"));

        var second = Stopwatch.StartNew();
        var again = db.Store.Rescan();
        second.Stop();
        Assert.Equal(0, again.Chunks);
        _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"second rescan (nothing below the version, {Sessions} titles checked): {second.Elapsed.TotalMilliseconds:F0} ms"));
    }

    [Fact(Skip = "measurement")]
    public void ResetVectorsForRebuild_20000Chunks()
    {
        using var db = new TranscriptTestDb();
        Build(db, redactionVersion: 1, plantEvery: 0);
        Embed(db, A);
        Assert.Equal(Sessions * ChunksPerSession, db.Scalar("SELECT count(*) FROM tx_chunk_vec"));

        var sw = Stopwatch.StartNew();
        var kind = db.Store.ResetVectorsForRebuild(B, "m", Now, (_, _) => false);
        sw.Stop();

        Assert.Equal(RebuildResetKind.Reset, kind);
        Assert.Equal(0, db.Scalar("SELECT count(*) FROM tx_chunk_vec"));
        _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"ResetVectorsForRebuild over {Sessions * ChunksPerSession} embedded chunks: {sw.Elapsed.TotalMilliseconds:F0} ms"));
    }

    /// <summary>
    /// <see cref="Sessions"/> sessions last active in 2020, each with <see cref="ChunksPerSession"/> chunks in the
    /// chunker's layout (a header line, a blank line, a labelled user and assistant paragraph and a stub) and a title;
    /// every <paramref name="plantEvery"/>-th chunk (0: none) carries a token the redactor catches.
    /// </summary>
    private void Build(TranscriptTestDb db, int redactionVersion, int plantEvery)
    {
        var secrets = new FakeSecrets(7);
        var token = secrets.Get("github-token");
        var sw = Stopwatch.StartNew();
        using var conn = db.Connect();
        using var tx = conn.BeginTransaction();

        using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText =
            "INSERT INTO tx_session (host, host_session_id, project_key, project_key_source, kind, title, started_at, ended_at) " +
            "VALUES ('claude-code', $h, $p, 'remote', 'interactive', $t, $st, $en); SELECT last_insert_rowid();";
        var ph = session.Parameters.Add("$h", SqliteType.Text);
        var pp = session.Parameters.Add("$p", SqliteType.Text);
        var ptitle = session.Parameters.Add("$t", SqliteType.Text);
        var pst = session.Parameters.Add("$st", SqliteType.Text);
        var pen = session.Parameters.Add("$en", SqliteType.Text);

        using var chunk = conn.CreateCommand();
        chunk.Transaction = tx;
        chunk.CommandText =
            "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, ts, redaction_version, content) " +
            "VALUES ($s, $e, $e, 0, 'dialogue', $ts, $v, $c)";
        var cs = chunk.Parameters.Add("$s", SqliteType.Integer);
        var ce = chunk.Parameters.Add("$e", SqliteType.Integer);
        var cts = chunk.Parameters.Add("$ts", SqliteType.Text);
        var cv = chunk.Parameters.Add("$v", SqliteType.Integer);
        var cc = chunk.Parameters.Add("$c", SqliteType.Text);
        cv.Value = redactionVersion;

        var n = 0;
        for (var s = 0; s < Sessions; s++)
        {
            var id = string.Create(CultureInfo.InvariantCulture, $"s{s:D7}-0000-4000-8000-000000000000");
            var key = "owner/proj" + (s % 20).ToString(CultureInfo.InvariantCulture);
            var start = Old.AddMinutes(s);
            ph.Value = id;
            pp.Value = key;
            ptitle.Value = "How do we deploy the staging site number " + s.ToString(CultureInfo.InvariantCulture);
            pst.Value = start.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
            pen.Value = start.AddSeconds(ChunksPerSession * 2).UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
            var sessionId = Convert.ToInt64(session.ExecuteScalar(), CultureInfo.InvariantCulture);

            for (var e = 0; e < ChunksPerSession; e++, n++)
            {
                var header = TranscriptChunker.Header(
                    "claude-code", id.Substring(0, 8), key, "2020-06-01", "interactive", "dialogue", e, e);
                var answer = plantEvery > 0 && n % plantEvery == 0
                    ? "Set GITHUB_TOKEN=" + token + " before the deploy and run the blue-green script."
                    : "Run the blue-green script in tools/deploy, then check the health endpoint before switching.";
                cs.Value = sessionId;
                ce.Value = e;
                cts.Value = start.AddSeconds(e * 2).UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
                cc.Value = header + "\n\n" +
                           "User: how do we deploy the staging site, step " + e.ToString(CultureInfo.InvariantCulture) + "?\n\n" +
                           "Assistant: " + answer + "\n\n" +
                           "[Bash: ./tools/deploy staging]";
                chunk.ExecuteNonQuery();
            }
        }
        tx.Commit();
        _out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"built {Sessions} sessions, {n} chunks in {sw.ElapsedMilliseconds} ms"));
    }

    /// <summary>Stores a vector for every chunk with <paramref name="fp"/>, in batches of 500, under one lease.</summary>
    private void Embed(TranscriptTestDb db, ArchiveFingerprint fp)
    {
        var sw = Stopwatch.StartNew();
        var rows = new List<(long Id, string Content)>();
        using (var conn = db.Connect())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, content FROM tx_chunk ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add((r.GetInt64(0), r.GetString(1)));
        }

        Assert.True(db.Store.TryAcquireEmbedLease(Me, Now, (_, _) => true));
        try
        {
            foreach (var batch in rows.Chunk(500))
                db.Store.StoreEmbeddings(batch.Select(c => new ChunkEmbedding(c.Id, c.Content, Vec(c.Id))).ToArray(), fp, Me, Now);
        }
        finally
        {
            db.Store.ReleaseEmbedLease(Me);
        }
        Assert.Equal(rows.Count, db.Scalar("SELECT count(*) FROM tx_chunk_vec"));
        _out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"embedded {rows.Count} chunks in {sw.ElapsedMilliseconds} ms"));
    }

    private static float[] Vec(long seed)
    {
        var rng = new Random((int)seed);
        var v = new float[384];
        for (var i = 0; i < v.Length; i++)
            v[i] = (float)(rng.NextDouble() - 0.5);
        return v;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// Archive migration 5 (<c>tx_skipped</c>) and the store's skipped-session API: the lookup, the guarded write, the count,
/// and which store operations clear the table. Not <c>Integration</c>-trait.
/// </summary>
public sealed class SkippedAutomatedStoreTests
{
    private const string Cutoff = "2026-05-01T00:00:00.0000000Z";
    private const string At = "2026-01-01T00:00:00.0000000Z";

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static long Scalar(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Exec(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static List<string> Rows(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            var parts = new string[r.FieldCount];
            for (var i = 0; i < r.FieldCount; i++)
                parts[i] = r.IsDBNull(i) ? "<null>" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
            list.Add(string.Join("|", parts));
        }
        return list;
    }

    private static long SkippedRows(TranscriptTestDb db) => db.Scalar("SELECT count(*) FROM tx_skipped");

    private static SkipWriteOutcome Skip(
        TranscriptTestDb db, string id, long size = 10, long mtime = 100, string? cutoff = null,
        string host = "claude-code", string? key = "owner/repo", string? cwd = null) =>
        db.Store.RecordSkippedAutomated(host, id, key, cwd, size, mtime, cutoff);

    private static SessionIngest Ingest(string id, string? cutoff = null, string host = "claude-code") => new(
        host, id, "owner/repo", "remote", null, null, null, null, "interactive", null, "/src/" + id + ".jsonl",
        10, 100, null, 0, 1, 1, cutoff, null, 0,
        new[] { new IngestChunk(0, 0, 0, "dialogue", false, null, 1, "User: hello\n\nAssistant: hi") });

    // ------------------------------------------------------------------
    // Migration 5
    // ------------------------------------------------------------------

    [Fact]
    public void Migration5_CreatesTxSkipped_WithTheSpecColumns()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TranscriptMigrationRunner.Run(conn, 4);
        Assert.Equal(0, Scalar(conn, "SELECT count(*) FROM sqlite_master WHERE name = 'tx_skipped'"));

        TranscriptMigrationRunner.Run(conn);

        Assert.Equal(5, TranscriptMigrationRunner.CurrentVersion(conn));
        Assert.Equal(
            new[]
            {
                "host|TEXT|1|1", "host_session_id|TEXT|1|2", "source_size|INTEGER|1|0", "source_mtime|INTEGER|1|0",
                "built_under_cutoff|TEXT|0|0", "at|TEXT|1|0",
            },
            Rows(conn, "SELECT name, type, \"notnull\", pk FROM pragma_table_info('tx_skipped') ORDER BY cid"));
        Assert.Contains("WITHOUT ROWID",
            Rows(conn, "SELECT sql FROM sqlite_master WHERE name = 'tx_skipped'").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Migration5_RunTwice_IsIdempotent()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TranscriptMigrationRunner.Run(conn);
        Exec(conn, "INSERT INTO tx_skipped (host, host_session_id, source_size, source_mtime, at) VALUES ('pi', 's1', 1, 2, 't')");
        var schema = Rows(conn, "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_master ORDER BY type, name");

        TranscriptMigrationRunner.Run(conn);

        Assert.Equal(schema, Rows(conn, "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_master ORDER BY type, name"));
        Assert.Equal(new[] { "pi|s1|1|2|<null>|t" }, Rows(conn, "SELECT * FROM tx_skipped"));
        Assert.Equal(new[] { "5|1" },
            Rows(conn, "SELECT version, count(*) FROM tx_schema_version WHERE version = 5 GROUP BY version"));
    }

    [Fact]
    public void Migration5_PrimaryKeyIsHostAndSessionId()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TranscriptMigrationRunner.Run(conn);
        Exec(conn, "INSERT INTO tx_skipped (host, host_session_id, source_size, source_mtime, at) VALUES ('pi', 's1', 1, 2, 't')");
        Exec(conn, "INSERT INTO tx_skipped (host, host_session_id, source_size, source_mtime, at) VALUES ('claude-code', 's1', 1, 2, 't')");

        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            Exec(conn, "INSERT INTO tx_skipped (host, host_session_id, source_size, source_mtime, at) VALUES ('pi', 's1', 3, 4, 't')"));
    }

    [Fact]
    public void Migration5_Version4ArchiveWithRows_MigratesInPlace_KeepsEveryRow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tr-v5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "archive.db");
        try
        {
            using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(path, pooling: false))
            {
                TranscriptMigrationRunner.Run(conn, 4);
                for (var s = 0; s < 3; s++)
                {
                    Exec(conn,
                        "INSERT INTO tx_session (host, host_session_id, project_key, project_key_source, kind, ingested_offset, exchange_count) " +
                        $"VALUES ('pi', 's{s}', 'owner/repo', 'remote', 'automated', 0, 0)");
                    var sid = Scalar(conn, "SELECT last_insert_rowid()");
                    for (var c = 0; c < 2; c++)
                        Exec(conn,
                            "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) " +
                            $"VALUES ({sid}, {c}, {c}, 0, 'dialogue', 1, 'chunk {s} {c}')");
                }
                Exec(conn, "INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) VALUES ('session', 'pi', 'p1', 't', 1)");
            }
            var before = ArchiveSnapshot.Read(path, includeIds: true);

            using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(path, pooling: false))
            {
                TranscriptMigrationRunner.Run(conn);
                Assert.Equal(5, TranscriptMigrationRunner.CurrentVersion(conn));
                Assert.Equal(0, Scalar(conn, "SELECT count(*) FROM tx_skipped"));
                Assert.Equal(1, Scalar(conn, "SELECT count(*) FROM tx_forgotten WHERE pruned = 1"));
            }
            var after = ArchiveSnapshot.Read(path, includeIds: true);

            Assert.Equal(before.Sessions, after.Sessions);
            Assert.Equal(before.Chunks, after.Chunks);
        }
        finally
        {
            MsSqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    // ------------------------------------------------------------------
    // Lookup, write, count
    // ------------------------------------------------------------------

    [Fact]
    public void SkippedAutomated_NoRow_IsNull()
    {
        using var db = new TranscriptTestDb();
        Assert.Null(db.Store.SkippedAutomated("claude-code", "s1"));
        Assert.Equal(0, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void RecordSkippedAutomated_Writes_ThenUpdates()
    {
        using var db = new TranscriptTestDb();

        Assert.Equal(SkipWriteOutcome.Written, Skip(db, "s1", 10, 100));
        Assert.Equal(new SkippedRecord(10, 100, null), db.Store.SkippedAutomated("claude-code", "s1"));
        Assert.NotNull(db.Text("SELECT at FROM tx_skipped WHERE host_session_id = 's1'"));
        Assert.Null(db.Store.SkippedAutomated("pi", "s1"));

        db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{Cutoff}')");
        Assert.Equal(SkipWriteOutcome.Written, Skip(db, "s1", 20, 200, Cutoff));
        Assert.Equal(new SkippedRecord(20, 200, Cutoff), db.Store.SkippedAutomated("claude-code", "s1"));
        Assert.Equal(1, db.Store.CountSkippedAutomated());

        Assert.Equal(SkipWriteOutcome.Written, Skip(db, "s2", 1, 1, Cutoff, host: "pi"));
        Assert.Equal(2, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void RecordSkippedAutomated_UnderPrunedSessionCutoff_StoresIt()
    {
        using var db = new TranscriptTestDb();
        db.Exec($"INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) VALUES ('session', 'claude-code', 's1', '{Cutoff}', 1)");

        Assert.Equal(SkipWriteOutcome.Stale, Skip(db, "s1"));
        Assert.Equal(SkipWriteOutcome.Written, Skip(db, "s1", cutoff: Cutoff));
        Assert.Equal(Cutoff, db.Store.SkippedAutomated("claude-code", "s1")!.BuiltUnderCutoff);
    }

    [Fact]
    public void RecordSkippedAutomated_ForgottenId_IsExcluded()
    {
        using var db = new TranscriptTestDb();
        db.Store.ForgetSession("claude-code", "s1");

        Assert.Equal(SkipWriteOutcome.Excluded, Skip(db, "s1"));
        Assert.Equal(0, SkippedRows(db));
    }

    [Fact]
    public void RecordSkippedAutomated_ForgottenProjectKey_IsExcluded()
    {
        using var db = new TranscriptTestDb();
        db.Exec($"INSERT INTO tx_forgotten (kind, project_key, roots, at) VALUES ('project', 'owner/gone', '[]', '{At}')");

        Assert.Equal(SkipWriteOutcome.Excluded, Skip(db, "s1", key: "owner/gone"));
        Assert.Equal(0, SkippedRows(db));
    }

    [Fact]
    public void RecordSkippedAutomated_CwdUnderForgottenRoot_IsExcluded()
    {
        using var db = new TranscriptTestDb();
        db.Exec($"INSERT INTO tx_forgotten (kind, project_key, roots, at) VALUES ('project', 'owner/gone', '[\"/work/gone\"]', '{At}')");

        Assert.Equal(SkipWriteOutcome.Excluded, Skip(db, "s1", key: "owner/other", cwd: "/work/gone/sub"));
        Assert.Equal(0, SkippedRows(db));
        Assert.Equal(SkipWriteOutcome.Written, Skip(db, "s2", key: "owner/other", cwd: "/work/gonest"));
    }

    [Fact]
    public void RecordSkippedAutomated_SessionRowExists_IsStale()
    {
        using var db = new TranscriptTestDb();
        db.AddSession("claude-code", "s1");

        Assert.Equal(SkipWriteOutcome.Stale, Skip(db, "s1"));
        Assert.Equal(0, SkippedRows(db));
    }

    [Fact]
    public void RecordSkippedAutomated_CutoffDiffers_IsStale()
    {
        using var db = new TranscriptTestDb();
        db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{Cutoff}')");

        Assert.Equal(SkipWriteOutcome.Stale, Skip(db, "s1", cutoff: null));
        Assert.Equal(SkipWriteOutcome.Stale, Skip(db, "s1", cutoff: "2026-04-01T00:00:00.0000000Z"));
        Assert.Equal(0, SkippedRows(db));

        db.Store.ClearCutoff();
        Assert.Equal(SkipWriteOutcome.Stale, Skip(db, "s1", cutoff: Cutoff));
        Assert.Equal(SkipWriteOutcome.Written, Skip(db, "s1", cutoff: null));
    }

    // ------------------------------------------------------------------
    // What clears the table
    // ------------------------------------------------------------------

    [Fact]
    public void ApplyIngest_ClearsThatSessionsRow_Only()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        Skip(db, "s2");

        Assert.Equal(IngestOutcomeKind.Applied, db.Store.ApplyIngest(Ingest("s1")).Kind);

        Assert.Null(db.Store.SkippedAutomated("claude-code", "s1"));
        Assert.NotNull(db.Store.SkippedAutomated("claude-code", "s2"));
        Assert.Equal(1, db.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void ApplyIngest_NotApplied_LeavesTheRow()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{Cutoff}')");

        Assert.Equal(IngestOutcomeKind.Stale, db.Store.ApplyIngest(Ingest("s1")).Kind);

        Assert.NotNull(db.Store.SkippedAutomated("claude-code", "s1"));
    }

    [Fact]
    public void ForgetSession_ClearsThatSessionsRow_AndWritesTheExclusion()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        Skip(db, "s2");

        db.Store.ForgetSession("claude-code", "s1");

        Assert.Null(db.Store.SkippedAutomated("claude-code", "s1"));
        Assert.NotNull(db.Store.SkippedAutomated("claude-code", "s2"));
        Assert.True(db.Store.IsExcluded("claude-code", "s1", null, null));
    }

    [Fact]
    public void ForgetAll_ClearsEveryRow()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        Skip(db, "s2", host: "pi");

        db.Store.ForgetAll(DateTimeOffset.UtcNow);

        Assert.Equal(0, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void ForgetProject_ClearsEveryRow()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1", key: "owner/a");
        Skip(db, "s2", key: "owner/b");

        db.Store.ForgetProject("owner/a");

        Assert.Equal(0, db.Store.CountSkippedAutomated());
        Assert.Equal(SkipWriteOutcome.Excluded, Skip(db, "s1", key: "owner/a"));
    }

    [Fact]
    public void UnforgetProject_ClearsEveryRow_ReturnValueCountsTheExclusionOnly()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");

        Assert.False(db.Store.UnforgetProject("owner/none"));
        Assert.Equal(0, db.Store.CountSkippedAutomated());

        db.Exec($"INSERT INTO tx_forgotten (kind, project_key, roots, at) VALUES ('project', 'owner/gone', '[]', '{At}')");
        Skip(db, "s2");
        Assert.True(db.Store.UnforgetProject("owner/gone"));
        Assert.Equal(0, db.Store.CountSkippedAutomated());
        Assert.Equal(0, db.Scalar("SELECT count(*) FROM tx_forgotten"));
    }

    [Fact]
    public void UnforgetSession_LeavesRows_AndKeepsItsReturnValue()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        Skip(db, "s2");
        db.Exec($"INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) VALUES ('session', 'claude-code', 's2', '{Cutoff}', 1)");

        Assert.False(db.Store.UnforgetSession("claude-code", "s1"));
        Assert.True(db.Store.UnforgetSession("claude-code", "s2"));

        Assert.Equal(2, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void ClearCutoff_LeavesRows_AndKeepsItsReturnValue()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");

        Assert.False(db.Store.ClearCutoff());
        db.Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{Cutoff}')");
        Assert.True(db.Store.ClearCutoff());

        Assert.Equal(1, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void Reproject_AddingAnExclusion_ClearsEveryRow()
    {
        using var db = new TranscriptTestDb();
        db.Exec($"INSERT INTO tx_forgotten (kind, project_key, roots, at) VALUES ('project', 'owner/my-repo', '[\"/f/my-repo\"]', '{At}')");
        Skip(db, "s1");

        var result = ((TranscriptStore)db.Store).Reproject(
            (cwd, _) => new ProjectIdentity("owner/myrepo", "remote", cwd, cwd), TranscriptAdapters.Create);

        Assert.Equal(1, result.ExclusionsAdded);
        Assert.Equal(0, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void Reproject_AddingNoExclusion_LeavesRows()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        db.AddSession("claude-code", "stored", cwd: "/work/x");

        var result = ((TranscriptStore)db.Store).Reproject(
            (cwd, _) => new ProjectIdentity("owner/moved", "remote", cwd, cwd), TranscriptAdapters.Create);

        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(1, result.Moved);
        Assert.Equal(1, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void PruneOlderThan_LeavesRows()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");
        var old = db.AddSession("claude-code", "old");
        db.Exec($"UPDATE tx_session SET started_at = '2020-01-01T00:00:00.0000000Z' WHERE id = {old}");

        var result = db.Store.PruneOlderThan(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), null);

        Assert.Equal(1, result.Sessions);
        Assert.Equal(1, db.Store.CountSkippedAutomated());
    }

    [Fact]
    public void Rescan_LeavesRows()
    {
        using var db = new TranscriptTestDb();
        Skip(db, "s1");

        db.Store.Rescan();

        Assert.Equal(1, db.Store.CountSkippedAutomated());
    }
}

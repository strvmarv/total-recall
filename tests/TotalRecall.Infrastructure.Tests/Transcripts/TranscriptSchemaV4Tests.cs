using System;
using System.Collections.Generic;
using System.IO;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>Archive migration 4 (the <c>pruned</c> flag on <c>tx_forgotten</c>). Not <c>Integration</c>-trait.</summary>
public sealed class TranscriptSchemaV4Tests
{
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

    [Fact]
    public void Migration4_AddsPrunedColumn_NotNullDefaultZero()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TranscriptMigrationRunner.Run(conn, 3);
        Exec(conn, "INSERT INTO tx_forgotten (kind, host, host_session_id, at) VALUES ('session', 'pi', 's1', 't')");
        Exec(conn, "INSERT INTO tx_forgotten (kind, project_key, roots, at) VALUES ('project', 'o/r', '[]', 't')");
        Assert.Equal(3, TranscriptMigrationRunner.CurrentVersion(conn));
        Assert.Empty(Rows(conn, "SELECT name FROM pragma_table_info('tx_forgotten') WHERE name = 'pruned'"));

        TranscriptMigrationRunner.Run(conn);

        Assert.Equal(
            new[] { "pruned|INTEGER|1|0" },
            Rows(conn, "SELECT name, type, \"notnull\", dflt_value FROM pragma_table_info('tx_forgotten') WHERE name = 'pruned'"));
        Assert.Equal(new[] { "session|0", "project|0" }, Rows(conn, "SELECT kind, pruned FROM tx_forgotten ORDER BY id"));
        Assert.Equal(5, TranscriptMigrationRunner.CurrentVersion(conn));
    }

    [Fact]
    public void Migration4_Version3Archive_KeepsEverySessionAndChunk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tr-v4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "archive.db");
        try
        {
            using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(path, pooling: false))
            {
                TranscriptMigrationRunner.Run(conn, 3);
                for (var s = 0; s < 3; s++)
                {
                    Exec(conn,
                        "INSERT INTO tx_session (host, host_session_id, project_key, project_key_source, kind, ingested_offset, exchange_count) " +
                        $"VALUES ('pi', 's{s}', 'owner/repo', 'remote', 'interactive', 0, 0)");
                    var sid = Scalar(conn, "SELECT last_insert_rowid()");
                    for (var c = 0; c < 2; c++)
                        Exec(conn,
                            "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) " +
                            $"VALUES ({sid}, {c}, {c}, 0, 'dialogue', 1, 'chunk {s} {c}')");
                }
            }
            var before = ArchiveSnapshot.Read(path, includeIds: true);
            Assert.Equal(3, before.Sessions.Count);
            Assert.Equal(6, before.Chunks.Count);

            using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(path, pooling: false))
            {
                TranscriptMigrationRunner.Run(conn);
                Assert.Equal(5, TranscriptMigrationRunner.CurrentVersion(conn));
            }
            var after = ArchiveSnapshot.Read(path, includeIds: true);

            Assert.Equal(before.Sessions, after.Sessions);
            Assert.Equal(before.Chunks, after.Chunks);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Migration4_RunTwice_OneRowPerVersion()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TranscriptMigrationRunner.Run(conn);
        TranscriptMigrationRunner.Run(conn);

        Assert.Equal(new[] { "1|1", "2|1", "3|1", "4|1", "5|1" },
            Rows(conn, "SELECT version, count(*) FROM tx_schema_version GROUP BY version ORDER BY version"));
        Assert.Equal(1, Scalar(conn, "SELECT count(*) FROM pragma_table_info('tx_forgotten') WHERE name = 'pruned'"));
    }

    [Fact]
    public void NewerArchive_Version6_LeftAlone()
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        TranscriptMigrationRunner.Run(conn);
        Exec(conn, "INSERT INTO tx_schema_version (version, applied_at) VALUES (6, 1)");
        var before = Rows(conn, "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_master ORDER BY type, name");
        var versions = Rows(conn, "SELECT version, applied_at FROM tx_schema_version ORDER BY version");

        TranscriptMigrationRunner.Run(conn);

        Assert.Equal(before, Rows(conn, "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_master ORDER BY type, name"));
        Assert.Equal(versions, Rows(conn, "SELECT version, applied_at FROM tx_schema_version ORDER BY version"));
        Assert.Equal(6, TranscriptMigrationRunner.CurrentVersion(conn));
    }
}

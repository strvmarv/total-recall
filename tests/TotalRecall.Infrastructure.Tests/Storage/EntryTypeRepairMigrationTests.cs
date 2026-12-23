using System;
using System.Collections.Generic;
using System.Linq;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Storage;

/// <summary>
/// Migration 19: the one-time repair of stored entry types (#256). Not <c>Integration</c>-trait, so the
/// standard verify runs them.
/// </summary>
public sealed class EntryTypeRepairMigrationTests
{
    private static readonly string[] ContentTables =
    {
        "hot_memories", "hot_knowledge", "warm_memories", "warm_knowledge", "cold_memories", "cold_knowledge",
        "pinned_memories", "pinned_knowledge",
    };

    private static readonly (string Meta, string Column)[] Types =
    {
        ("correction", "Correction"), ("decision", "Decision"), ("surfaced", "Surfaced"),
        ("imported", "Imported"), ("compacted", "Compacted"), ("ingested", "Ingested"),
    };

    private static MsSqliteConnection Migrated()
    {
        var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        return conn;
    }

    /// <summary>Puts the database back at version 18 (data only, no schema change) and migrates again.</summary>
    private static void Rerun(MsSqliteConnection conn)
    {
        Exec(conn, "DELETE FROM _schema_version WHERE version >= 19");
        MigrationRunner.RunMigrations(conn);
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

    private static void Insert(
        MsSqliteConnection conn, string table, string id, string? metadata, string entryType = "Preference")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"INSERT INTO {table} (id, content, created_at, updated_at, last_accessed_at, decay_score, metadata, entry_type) " +
            "VALUES ($id, 'text', 1700000000000, 1700000000001, 1700000000002, 0.25, $m, $e)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$m", (object?)metadata ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$e", entryType);
        cmd.ExecuteNonQuery();
    }

    private static string Meta(string type) => $$"""{"entry_type":"{{type}}"}""";

    private static string TypeOf(MsSqliteConnection conn, string table, string id) =>
        Rows(conn, $"SELECT entry_type FROM {table} WHERE id = '{id}'").Single();

    [Fact]
    public void Repairs_every_content_table()
    {
        using var conn = Migrated();
        foreach (var table in ContentTables)
            foreach (var (meta, _) in Types)
                Insert(conn, table, $"{table}-{meta}", Meta(meta));

        Rerun(conn);

        foreach (var table in ContentTables)
            foreach (var (meta, column) in Types)
                Assert.Equal(column, TypeOf(conn, table, $"{table}-{meta}"));
        Assert.Equal(new[] { "19" }, Rows(conn, "SELECT MAX(version) FROM _schema_version"));
    }

    [Fact]
    public void Leaves_other_rows()
    {
        using var conn = Migrated();
        Insert(conn, "warm_memories", "other-column", Meta("correction"), "Imported");
        var metadata = new[]
        {
            null, "not json", "{}", Meta("preference"), Meta("bogus"), Meta("Decision"), """{"entry_type":3}""",
        };
        for (var i = 0; i < metadata.Length; i++)
            Insert(conn, "warm_memories", $"m{i}", metadata[i]);
        var before = Rows(conn, "SELECT * FROM warm_memories ORDER BY id");

        Rerun(conn);

        Assert.Equal(before, Rows(conn, "SELECT * FROM warm_memories ORDER BY id"));
    }

    [Fact]
    public void Keeps_updated_at_and_decay_score()
    {
        using var conn = Migrated();
        Insert(conn, "cold_memories", "a", Meta("correction"));
        const string others = "SELECT content, metadata, created_at, updated_at, last_accessed_at, decay_score FROM cold_memories";
        var before = Rows(conn, others);

        Rerun(conn);

        Assert.Equal("Correction", TypeOf(conn, "cold_memories", "a"));
        Assert.Equal(before, Rows(conn, others));
    }

    [Fact]
    public void Succeeds_without_pinned_tables()
    {
        using var conn = Migrated();
        foreach (var t in new[] { "pinned_memories", "pinned_knowledge" })
        {
            Exec(conn, $"DROP TABLE {t}_fts");
            Exec(conn, $"DROP TABLE {t}_vec");
            Exec(conn, $"DROP TABLE {t}");
        }
        Insert(conn, "warm_memories", "a", Meta("decision"));

        Rerun(conn);

        Assert.Equal("Decision", TypeOf(conn, "warm_memories", "a"));
    }

    [Fact]
    public void Git_sync_skips()
    {
        using var conn = Migrated();
        void Synced(string id) => Exec(conn, $"INSERT INTO git_sync_entry (entry_id, state) VALUES ('{id}', 'active')");
        void PinEdit(string id, string state) => Exec(
            conn, $"INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('{id}', 'pin-edit', '{state}', 1)");

        var skipped = new List<(string Table, string Id)>();
        foreach (var table in new[] { "hot_memories", "hot_knowledge" })
        {
            Insert(conn, table, $"{table}-sticky-synced", Meta("correction"));
            Exec(conn, $"UPDATE {table} SET sticky = 1 WHERE id = '{table}-sticky-synced'");
            Synced($"{table}-sticky-synced");
            skipped.Add((table, $"{table}-sticky-synced"));
        }
        foreach (var table in ContentTables)
        {
            foreach (var state in new[] { "open", "approved" })
            {
                Insert(conn, table, $"{table}-{state}", Meta("correction"));
                PinEdit($"{table}-{state}", state);
                skipped.Add((table, $"{table}-{state}"));
            }
        }
        foreach (var table in new[] { "pinned_memories", "pinned_knowledge" })
        {
            Insert(conn, table, $"{table}-synced", Meta("correction"));
            Synced($"{table}-synced");
            skipped.Add((table, $"{table}-synced"));
        }

        Insert(conn, "hot_memories", "sticky-unsynced", Meta("correction"));
        Exec(conn, "UPDATE hot_memories SET sticky = 1 WHERE id = 'sticky-unsynced'");
        Insert(conn, "hot_memories", "unpinned-synced", Meta("correction"));
        Synced("unpinned-synced");
        Insert(conn, "warm_memories", "warm-synced", Meta("correction"));
        Synced("warm-synced");
        Insert(conn, "warm_memories", "warm-conflict", Meta("correction"));
        Exec(conn, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('warm-conflict', 'conflict', 'open', 1)");
        const string sync = "SELECT * FROM git_sync_entry ORDER BY entry_id";
        const string reviews = "SELECT * FROM git_sync_review ORDER BY entry_id";
        var entriesBefore = Rows(conn, sync);
        var reviewsBefore = Rows(conn, reviews);

        Rerun(conn);

        foreach (var (table, id) in skipped)
            Assert.Equal("Preference", TypeOf(conn, table, id));
        Assert.Equal("Correction", TypeOf(conn, "hot_memories", "sticky-unsynced"));
        Assert.Equal("Correction", TypeOf(conn, "hot_memories", "unpinned-synced"));
        Assert.Equal("Correction", TypeOf(conn, "warm_memories", "warm-synced"));
        Assert.Equal("Correction", TypeOf(conn, "warm_memories", "warm-conflict"));
        Assert.Equal(entriesBefore, Rows(conn, sync));
        Assert.Equal(reviewsBefore, Rows(conn, reviews));
    }
}

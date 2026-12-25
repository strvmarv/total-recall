using System;
using Npgsql;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// Schema migration runner for Postgres/pgvector. Creates a two-table layout
/// (<c>memories</c> and <c>knowledge</c>) where tier is a column rather than
/// part of the table name, unlike the SQLite six-table layout in
/// <see cref="MigrationRunner"/>.
///
/// Each content table has: all content columns, <c>owner_id</c>,
/// <c>visibility</c>, <c>internal_key BIGSERIAL</c>,
/// <c>embedding vector({dimensions})</c>, and a generated <c>fts tsvector</c>
/// column. System tables mirror the SQLite schema.
///
/// Running <see cref="RunMigrations"/> is idempotent: if
/// <c>_schema_version</c> already contains version 1 the method returns
/// immediately without executing any DDL.
/// </summary>
public static class PostgresMigrationRunner
{
    internal const int SchemaVersion = 7;

    private const string SchemaVersionDdl = """
        CREATE TABLE IF NOT EXISTS _schema_version (
            version    INTEGER NOT NULL,
            applied_at BIGINT  NOT NULL
        )
        """;

    /// <summary>
    /// The two content table names in the Postgres schema.
    /// </summary>
    internal static readonly string[] ContentTableNames = { "memories", "knowledge" };

    private static string ContentTableDdl(string name, int dimensions) => $$"""
        CREATE TABLE IF NOT EXISTS {{name}} (
            id                TEXT    PRIMARY KEY NOT NULL,
            tier              TEXT    NOT NULL,
            content           TEXT    NOT NULL,
            summary           TEXT,
            source            TEXT,
            source_tool       TEXT,
            project           TEXT,
            tags              JSONB   NOT NULL DEFAULT '[]'::jsonb,
            created_at        BIGINT  NOT NULL,
            updated_at        BIGINT  NOT NULL,
            last_accessed_at  BIGINT  NOT NULL,
            access_count      INTEGER NOT NULL DEFAULT 0,
            decay_score       REAL    NOT NULL DEFAULT 1.0,
            parent_id         TEXT,
            collection_id     TEXT,
            metadata          JSONB   NOT NULL DEFAULT '{}'::jsonb,
            entry_type        TEXT    NOT NULL DEFAULT 'Preference',
            times_injected    INTEGER NOT NULL DEFAULT 0,
            owner_id          TEXT    NOT NULL DEFAULT 'local',
            visibility        TEXT    NOT NULL DEFAULT 'private',
            internal_key      BIGSERIAL NOT NULL UNIQUE,
            embedding         vector({{dimensions}})
        )
        """;

    /// <summary>
    /// ALTER-column DDL for existing tables upgraded from SchemaVersion 1 to 2.
    /// Adds the <c>entry_type</c> column required by the outbound Cortex sync
    /// DTO (Phase 1 of the cortex-sync bug hunt). Pre-v2 rows default to
    /// <c>'Preference'</c> so historical data keeps a valid value.
    /// </summary>
    private static string EntryTypeColumnDdl(string name) => $$"""
        ALTER TABLE {{name}}
            ADD COLUMN IF NOT EXISTS entry_type TEXT NOT NULL DEFAULT 'Preference'
        """;

    /// <summary>
    /// ALTER-column DDL for existing tables upgraded to SchemaVersion 4.
    /// Adds the <c>sticky</c> column (tier model v2, Task 3). Postgres has a
    /// single content table per type with a <c>tier</c> column, so unlike
    /// the SQLite hot-only per-table migration, this adds the column
    /// unconditionally to both tables (rows outside the hot tier simply
    /// carry the default <c>FALSE</c>).
    /// </summary>
    private static string StickyColumnDdl(string name) => $$"""
        ALTER TABLE {{name}}
            ADD COLUMN IF NOT EXISTS sticky BOOLEAN NOT NULL DEFAULT FALSE
        """;

    private static string FtsColumnDdl(string name) => $$"""
        ALTER TABLE {{name}} ADD COLUMN IF NOT EXISTS fts tsvector
            GENERATED ALWAYS AS (
                to_tsvector('english', coalesce(content, '') || ' ' || coalesce(tags::text, ''))
            ) STORED
        """;

    private static string[] ContentTableIndexes(string name) =>
    [
        $"CREATE INDEX IF NOT EXISTS idx_{name}_tier       ON {name}(tier)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_owner      ON {name}(owner_id)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_visibility ON {name}(owner_id, visibility)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_project    ON {name}(project)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_decay      ON {name}(decay_score)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_collection ON {name}(collection_id)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_parent     ON {name}(parent_id)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_fts        ON {name} USING GIN(fts)",
        $"CREATE INDEX IF NOT EXISTS idx_{name}_embedding  ON {name} USING hnsw (embedding vector_cosine_ops)",
    ];

    private static readonly string[] SystemTableDdls =
    [
        """
        CREATE TABLE IF NOT EXISTS _meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS compaction_log (
            id                  TEXT   PRIMARY KEY NOT NULL,
            timestamp           BIGINT NOT NULL,
            session_id          TEXT,
            source_tier         TEXT   NOT NULL,
            source              TEXT   NOT NULL DEFAULT 'compaction',
            target_tier         TEXT,
            source_entry_ids    JSONB  NOT NULL DEFAULT '[]'::jsonb,
            target_entry_id     TEXT,
            semantic_drift      REAL,
            facts_preserved     INTEGER,
            facts_in_original   INTEGER,
            preservation_ratio  REAL,
            decay_scores        JSONB  NOT NULL DEFAULT '[]'::jsonb,
            reason              TEXT   NOT NULL,
            config_snapshot_id  TEXT   NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS retrieval_events (
            id                       TEXT   PRIMARY KEY NOT NULL,
            timestamp                BIGINT NOT NULL,
            session_id               TEXT   NOT NULL,
            query_text               TEXT   NOT NULL,
            query_source             TEXT   NOT NULL,
            query_embedding          BYTEA,
            results                  JSONB  NOT NULL DEFAULT '[]'::jsonb,
            result_count             INTEGER NOT NULL DEFAULT 0,
            top_score                REAL,
            top_tier                 TEXT,
            top_content_type         TEXT,
            outcome_used             BOOLEAN,
            outcome_signal           TEXT,
            config_snapshot_id       TEXT   NOT NULL,
            latency_ms               INTEGER,
            tiers_searched           JSONB  NOT NULL DEFAULT '[]'::jsonb,
            total_candidates_scanned INTEGER
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS config_snapshots (
            id        TEXT   PRIMARY KEY NOT NULL,
            name      TEXT,
            timestamp BIGINT NOT NULL,
            config    TEXT   NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS import_log (
            id              TEXT   PRIMARY KEY NOT NULL,
            timestamp       BIGINT NOT NULL,
            source_tool     TEXT   NOT NULL,
            source_path     TEXT   NOT NULL,
            content_hash    TEXT   NOT NULL,
            target_entry_id TEXT   NOT NULL,
            target_tier     TEXT   NOT NULL,
            target_type     TEXT   NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS benchmark_candidates (
            id                  TEXT   PRIMARY KEY NOT NULL,
            query_text          TEXT   NOT NULL UNIQUE,
            top_score           REAL   NOT NULL,
            top_result_content  TEXT,
            top_result_entry_id TEXT,
            first_seen          BIGINT NOT NULL,
            last_seen           BIGINT NOT NULL,
            times_seen          INTEGER NOT NULL DEFAULT 1,
            status              TEXT    NOT NULL DEFAULT 'pending'
        )
        """,
    ];

    private static readonly string[] SystemTableIndexes =
    [
        "CREATE INDEX IF NOT EXISTS idx_retrieval_events_timestamp  ON retrieval_events(timestamp)",
        "CREATE INDEX IF NOT EXISTS idx_retrieval_events_session_id ON retrieval_events(session_id)",
        "CREATE INDEX IF NOT EXISTS idx_compaction_log_timestamp    ON compaction_log(timestamp)",
        "CREATE INDEX IF NOT EXISTS idx_compaction_log_source_tier  ON compaction_log(source_tier)",
        "CREATE INDEX IF NOT EXISTS idx_import_log_content_hash     ON import_log(content_hash)",
        "CREATE INDEX IF NOT EXISTS idx_import_log_source_tool      ON import_log(source_tool)",
        "CREATE INDEX IF NOT EXISTS idx_benchmark_candidates_status ON benchmark_candidates(status)",
    ];

    /// <summary>
    /// Apply the Postgres schema to the database reachable via
    /// <paramref name="dataSource"/>. Idempotent: safe to call on an
    /// already-migrated database.
    /// </summary>
    /// <param name="dataSource">Open Npgsql data source.</param>
    /// <param name="dimensions">
    /// Embedding vector dimensionality (e.g. 384 for bge-small-en-v1.5).
    /// Must be &gt; 0 and must match the model in use.
    /// </param>
    public static void RunMigrations(NpgsqlDataSource dataSource, int dimensions)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        if (dimensions <= 0)
            throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions,
                "Embedding dimensions must be greater than zero.");

        using var conn = dataSource.OpenConnection();

        // Ensure version-tracking table exists outside the main transaction so
        // the idempotency check is always safe.
        Exec(conn, null, SchemaVersionDdl);

        var currentVersion = GetCurrentVersion(conn);
        if (currentVersion >= SchemaVersion)
            return;

        using var tx = conn.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (currentVersion < 1)
        {
            // 1. Enable pgvector extension.
            Exec(conn, tx, "CREATE EXTENSION IF NOT EXISTS vector");

            // 2 & 3. Create content tables + FTS column + indexes.
            foreach (var name in ContentTableNames)
            {
                Exec(conn, tx, ContentTableDdl(name, dimensions));
                Exec(conn, tx, FtsColumnDdl(name));

                foreach (var idx in ContentTableIndexes(name))
                    Exec(conn, tx, idx);
            }

            // 4. Create system tables.
            foreach (var ddl in SystemTableDdls)
                Exec(conn, tx, ddl);

            // 5. Create system table indexes.
            foreach (var idx in SystemTableIndexes)
                Exec(conn, tx, idx);

            RecordSchemaVersion(conn, tx, 1, now);
        }

        if (currentVersion < 2)
        {
            // v2: add entry_type column to content tables. Guarded with IF NOT
            // EXISTS so a v1→v2 upgrade AND a fresh install (where the CREATE
            // TABLE in the v1 block already included the column) both work.
            foreach (var name in ContentTableNames)
                Exec(conn, tx, EntryTypeColumnDdl(name));

            RecordSchemaVersion(conn, tx, 2, now);
        }

        if (currentVersion < 3)
        {
            // v3: add times_injected column (Phase 2 idea 1c).
            var timesInjectedDdl = $$"""
                ALTER TABLE {{"{"}}{{"{"}}name{{"}"}}{{"}"}}
                    ADD COLUMN IF NOT EXISTS times_injected INTEGER NOT NULL DEFAULT 0
                """;
            foreach (var name in ContentTableNames)
                Exec(conn, tx,
                    $"ALTER TABLE {name} ADD COLUMN IF NOT EXISTS times_injected INTEGER NOT NULL DEFAULT 0");

            RecordSchemaVersion(conn, tx, 3, now);
        }

        if (currentVersion < 4)
        {
            // v4: add sticky column to content tables (tier model v2, Task 3).
            foreach (var name in ContentTableNames)
            {
                Exec(conn, tx, StickyColumnDdl(name));
                Exec(conn, tx, $"CREATE INDEX IF NOT EXISTS idx_{name}_sticky ON {name}(sticky)");
            }

            RecordSchemaVersion(conn, tx, 4, now);
        }

        if (currentVersion < 5)
        {
            // v5 (tier model v2, Task 6): merge the pinned tier into hot as a
            // `sticky` flag, in place. Postgres keeps tier as a COLUMN, so the
            // move is a lossless SQL UPDATE — rows never leave their table and
            // the pgvector embedding is preserved (no re-embed needed, unlike
            // the SQLite six-table layout).
            //
            // Order matters and MUST match the SQLite path: hot -> warm FIRST,
            // then pinned -> hot. Doing it the other way would demote the
            // freshly-promoted sticky rows back to warm.
            foreach (var name in ContentTableNames)
            {
                Exec(conn, tx, $"UPDATE {name} SET tier = 'warm' WHERE tier = 'hot'");
                Exec(conn, tx,
                    $"UPDATE {name} SET tier = 'hot', sticky = TRUE, decay_score = 1.0 WHERE tier = 'pinned'");
            }

            // Set the shared flag so the SQLite app-layer step (TierV2DataMigration
            // .RunOnce) is a guaranteed no-op if it ever runs against this store.
            // Belt-and-suspenders: Step 4's `_store is SqliteStore` guard already
            // excludes Postgres stores from that path.
            Exec(conn, tx,
                "INSERT INTO _meta (key, value) VALUES ('tier_v2_migrated', '1') " +
                "ON CONFLICT (key) DO UPDATE SET value = '1'");

            RecordSchemaVersion(conn, tx, 5, now);
        }

        if (currentVersion < 6)
        {
            // v6 (#256): memory_store wrote 'Preference' to entry_type whatever type it was given and kept
            // the given one only in metadata.entry_type. Such rows get their type back. Only entry_type is
            // written: updated_at and decay_score are left as they are. Same six values as the SQLite
            // migration 19 (Schema.cs).
            foreach (var name in ContentTableNames)
            {
                Exec(conn, tx, $"""
                    UPDATE {name}
                    SET entry_type = CASE metadata->>'entry_type'
                        WHEN 'correction' THEN 'Correction'
                        WHEN 'decision'   THEN 'Decision'
                        WHEN 'surfaced'   THEN 'Surfaced'
                        WHEN 'imported'   THEN 'Imported'
                        WHEN 'compacted'  THEN 'Compacted'
                        WHEN 'ingested'   THEN 'Ingested'
                    END
                    WHERE entry_type = 'Preference'
                      AND metadata->>'entry_type' IN ('correction','decision','surfaced','imported','compacted','ingested')
                    """);
            }

            RecordSchemaVersion(conn, tx, 6, now);
        }

        if (currentVersion < 7)
        {
            // v7 (#262): PostgresStore wrote, filtered and read a scope column that no step created.
            // Rows kept from earlier releases get '', which reads count as the default scope.
            // Same shape as the SQLite migration 8 (Schema.cs).
            foreach (var name in ContentTableNames)
            {
                Exec(conn, tx, $"ALTER TABLE {name} ADD COLUMN IF NOT EXISTS scope TEXT NOT NULL DEFAULT ''");
                Exec(conn, tx, $"CREATE INDEX IF NOT EXISTS idx_{name}_scope ON {name}(scope)");
            }

            RecordSchemaVersion(conn, tx, 7, now);
        }

        tx.Commit();

        // The data source loaded its type catalog before v1 created the vector extension, so on a new database it
        // cannot write a vector until the catalog is loaded again. Reloading through this connection also reaches
        // the pool, and needs no second connection.
        conn.ReloadTypes();
    }

    private static void RecordSchemaVersion(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        int version,
        long appliedAt)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO _schema_version (version, applied_at) VALUES (@v, @t)";
        cmd.Parameters.AddWithValue("v", version);
        cmd.Parameters.AddWithValue("t", appliedAt);
        cmd.ExecuteNonQuery();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static int GetCurrentVersion(NpgsqlConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM _schema_version";
        var result = cmd.ExecuteScalar();
        return result is int i ? i : result is long l ? (int)l : 0;
    }

    private static void Exec(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

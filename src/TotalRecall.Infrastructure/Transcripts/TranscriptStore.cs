using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteOpener = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>The outcome kind of <see cref="TranscriptStore.Open"/>.</summary>
public enum TranscriptOpenStatus
{
    /// <summary>The archive is open; <see cref="TranscriptOpenResult.Store"/> is set.</summary>
    Opened,

    /// <summary>
    /// No archive tables (or no file) and <c>create</c> was false: nothing is stored. Nothing was created.
    /// <see cref="TranscriptOpenResult.Message"/> is null, or why a later create would refuse the file.
    /// </summary>
    Absent,

    /// <summary>The file is in a state the archive must not touch; <see cref="TranscriptOpenResult.Message"/> says why. Nothing was changed.</summary>
    Refused,

    /// <summary>The file could not be inspected or opened; <see cref="TranscriptOpenResult.Message"/> says why.</summary>
    Failed,

    /// <summary>
    /// The archive is at an older schema version and the caller did not ask to migrate it: the file was not opened for
    /// writing. <see cref="TranscriptOpenResult.Message"/> names both versions.
    /// </summary>
    Outdated,
}

/// <summary>The result of <see cref="TranscriptStore.Open"/>; the caller disposes <paramref name="Store"/>.</summary>
public sealed record TranscriptOpenResult(TranscriptOpenStatus Status, ITranscriptStore? Store, string? Message);

/// <summary>
/// The SQLite transcript archive (spec sections 6 and 7). It owns its connection (never the main store's), opened
/// with pooling off and <c>PRAGMA secure_delete = ON</c>. A separate file still loads sqlite-vec, because
/// <see cref="SqliteOpener.Open"/> is the only open helper. All SQL is parameterised.
/// </summary>
public sealed partial class TranscriptStore : ITranscriptStore
{
    private const string CutoffKey = "ingest_not_before";
    private const int CheckpointRetries = 3;
    private const int CheckpointRetryDelayMs = 200;
    private const int CheckpointBusyTimeoutMs = 50;
    private const int ReadOnlyTimeoutSeconds = 2; // must fit inside the panel's time limit for its command

    private readonly MsSqliteConnection _conn;
    private readonly string _location;
    private readonly string _path;
    private readonly string _userHome;

    private TranscriptStore(MsSqliteConnection conn, string path, bool isMain, string userHome)
    {
        _conn = conn;
        _path = path;
        _userHome = userHome;
        _location = isMain ? $"main database ({path})" : path;
    }

    // ------------------------------------------------------------------
    // Location and opening
    // ------------------------------------------------------------------

    /// <summary>
    /// Where the archive lives. An empty <c>DbPath</c>, or one that names the main database file in a different
    /// spelling (after <c>~/</c> expansion and full-path normalisation), is the main database; any other valid path
    /// is a separate file. Null with <paramref name="error"/> set when the setting is invalid.
    /// </summary>
    public static TranscriptLocation? ResolveLocation(TranscriptsSettings s, string mainDbPath, out string? error) =>
        ResolveLocation(s, mainDbPath, out error, DiskView.Real);

    internal static TranscriptLocation? ResolveLocation(
        TranscriptsSettings s, string mainDbPath, out string? error, DiskView disk)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentException.ThrowIfNullOrWhiteSpace(mainDbPath);

        if (s.DbPathError is not null)
        {
            error = s.DbPathError;
            return null;
        }

        var main = Path.GetFullPath(mainDbPath);
        if (string.IsNullOrWhiteSpace(s.DbPath))
        {
            error = null;
            return new TranscriptLocation(main, IsMainDatabase: true);
        }

        string configured;
        try
        {
            // Idempotent for a value LoadTranscriptsSettings already validated; expands a hand-built "~/" value.
            configured = Path.GetFullPath(ConfigLoader.ValidateDbPath(s.DbPath, "transcripts.db_path"));
        }
        catch (Exception ex) when (ex is SqliteDbPathException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex.Message;
            return null;
        }

        error = null;
        return NamesMainDatabase(configured, main, disk)
            ? new TranscriptLocation(main, IsMainDatabase: true)
            : new TranscriptLocation(configured, IsMainDatabase: false);
    }

    /// <summary>
    /// Whether two full paths name one file. Paths that differ only by case are decided by the disk when both exist:
    /// one file when every folder level that differs holds a single entry of that name ignoring case. When either is
    /// missing there is nothing to ask, and the platform's usual rule stands.
    /// </summary>
    private static bool NamesMainDatabase(string configured, string main, DiskView disk)
    {
        if (string.Equals(configured, main, StringComparison.Ordinal))
            return true;
        if (!string.Equals(configured, main, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!disk.FileExists(configured) || !disk.FileExists(main))
            return OperatingSystem.IsWindows();

        try
        {
            // Walk up from the file; the root itself (a drive letter) is not an entry of any folder.
            for (string a = configured, b = main; Path.GetDirectoryName(b) is { } folder;
                 a = Path.GetDirectoryName(a)!, b = folder)
            {
                var name = Path.GetFileName(b);
                if (!string.Equals(Path.GetFileName(a), name, StringComparison.Ordinal)
                    && disk.EntryNames(folder).Count(e => string.Equals(e, name, StringComparison.OrdinalIgnoreCase)) != 1)
                {
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the archive at <paramref name="location"/> following "Opening safely" (spec section 6). With
    /// <paramref name="create"/> false nothing is ever created: a missing file or one without
    /// <c>tx_schema_version</c> is <see cref="TranscriptOpenStatus.Absent"/>, checked read-only. With it true, the main
    /// database is probed first (<see cref="LegacyDatabaseProbe"/>) and a missing or empty one gets the main schema
    /// before the archive runner; a separate file is created user-only, and an existing database there that is not
    /// an archive is refused.
    /// </summary>
    /// <param name="userHome">
    /// The home directory <see cref="ForgetProject"/> never records as a root; null means the UserProfile folder
    /// (an empty string when that is unknown, which skips only the home check).
    /// </param>
    /// <param name="busyTimeoutMs">
    /// A shorter (or longer) SQLite lock wait than the 5 s default, for a caller that must not block (the sync-on-read
    /// uses about 500 ms); null keeps the default.
    /// </param>
    public static TranscriptOpenResult Open(
        TranscriptLocation location, bool create, string? userHome = null, int? busyTimeoutMs = null, bool migrate = false) =>
        OpenCore(location, create, userHome, busyTimeoutMs, migrate, readOnly: false);

    /// <summary>
    /// Opens an archive that exists without being able to change it (<see cref="ReadOnlyDatabase"/> plus sqlite-vec:
    /// no pragma, no migration, no file created). Statuses are those of <see cref="Open"/> with <c>create</c> false,
    /// and <see cref="TranscriptOpenStatus.Failed"/> with <see cref="ReadOnlyDatabase.PendingWalText"/> when a
    /// write-ahead log is pending. The store is for its reads only: <c>Status</c>, <c>CountEmbedding</c>,
    /// <c>ReadEmbedRun</c>, <c>CheckFingerprint</c> and <c>ReadEmbedFingerprint</c>; a write throws. A locked database
    /// is given up on after about 2 s.
    /// </summary>
    public static TranscriptOpenResult OpenReadOnly(TranscriptLocation location) =>
        OpenCore(location, create: false, userHome: string.Empty, busyTimeoutMs: null, migrate: false, readOnly: true);

    private static TranscriptOpenResult OpenCore(
        TranscriptLocation location, bool create, string? userHome, int? busyTimeoutMs, bool migrate, bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(location);
        try
        {
            var path = Path.GetFullPath(location.Path);
            var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? string.Empty;
            return location.IsMainDatabase
                ? OpenMain(path, create, migrate, home, busyTimeoutMs, readOnly)
                : OpenSeparate(path, create, migrate, home, busyTimeoutMs, readOnly);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] transcripts: could not open the archive", ex);
            return new TranscriptOpenResult(TranscriptOpenStatus.Failed, null, ex.Message);
        }
    }

    // ArchiveOnly: tx_schema_version without _schema_version (a former separate archive file). Fine as a separate
    // archive, refused at the main database path. Archive: tx_schema_version and _schema_version (a main database).
    private enum FileState { Missing, Empty, Archive, ArchiveOnly, MainSchema, Other }

    /// <summary>Classifies the file read-only (no sidecar, no pragma); null state with a message when it cannot be read.</summary>
    private static (FileState State, string? Unknown) Inspect(string path, int? timeoutSeconds = null)
    {
        var open = ReadOnlyDatabase.Open(path, timeoutSeconds);
        if (open.Unknown is not null)
            return (FileState.Other, open.Unknown);
        if (open.Connection is null)
            return (FileState.Missing, null);

        using var conn = open.Connection;
        if (CountRo(conn, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'tx_schema_version'") > 0)
        {
            return CountRo(conn, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '_schema_version'") > 0
                ? (FileState.Archive, null)
                : (FileState.ArchiveOnly, null);
        }
        if (CountRo(conn, "SELECT count(*) FROM sqlite_master") == 0)
            return (FileState.Empty, null);
        if (CountRo(conn, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '_schema_version'") > 0)
            return (FileState.MainSchema, null);
        return (FileState.Other, null);
    }

    /// <summary>
    /// Whether the database at <paramref name="path"/> holds archive tables, read without writing anything (no
    /// migration, unlike <see cref="Open"/> with <c>create</c> or <c>migrate</c>). <c>Unknown</c> says why it could not be told; <c>Present</c> is then false.
    /// </summary>
    public static (bool Present, string? Unknown) ProbeArchive(string path)
    {
        try
        {
            var (state, unknown) = Inspect(Path.GetFullPath(path));
            return (state is FileState.Archive or FileState.ArchiveOnly, unknown);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (false, ex.Message);
        }
    }

    private static TranscriptOpenResult OpenMain(
        string path, bool create, bool migrate, string userHome, int? busyTimeoutMs, bool readOnly)
    {
        var (state, unknown) = Inspect(path, readOnly ? ReadOnlyTimeoutSeconds : null);
        if (unknown is not null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Failed, null, unknown);

        // An archive-only file at the main path is not a main database, with or without create: refuse before any write.
        if (state == FileState.ArchiveOnly)
            // Not LegacyDatabaseProbe.RefusalText: "start total-recall once" would make the migration guard take this
            // file for a TypeScript database and rename it to .ts-backup, hiding the archive.
            return new TranscriptOpenResult(TranscriptOpenStatus.Refused, null,
                $"{path} holds only a transcript archive, not a total-recall database; point TOTAL_RECALL_DB_PATH " +
                "at the main database (or set transcripts.db_path to this file)");

        if (!create)
        {
            return state == FileState.Archive
                ? readOnly
                    ? OpenWithoutWriting(path, isMain: true, userHome)
                    : OpenForReading(path, isMain: true, migrate, userHome, busyTimeoutMs)
                : new TranscriptOpenResult(TranscriptOpenStatus.Absent, null, null);
        }

        // The probe covers an orphan .ts-backup, a TypeScript-format file and a version below 5; the archive never
        // touches a main database file before it.
        var refusal = LegacyDatabaseProbe.Check(path);
        if (refusal is not null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Refused, null, refusal);

        switch (state)
        {
            case FileState.Missing:
            case FileState.Empty:
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir); // as the main store does: the main database is not made user-only
                return Opened(OpenStore(path, isMain: true, runMainSchema: true, userHome, busyTimeoutMs));
            case FileState.Archive:
            case FileState.MainSchema:
                return Opened(OpenStore(path, isMain: true, runMainSchema: false, userHome, busyTimeoutMs));
            default:
                return new TranscriptOpenResult(TranscriptOpenStatus.Refused, null, LegacyDatabaseProbe.RefusalText);
        }
    }

    private static TranscriptOpenResult OpenSeparate(
        string path, bool create, bool migrate, string userHome, int? busyTimeoutMs, bool readOnly)
    {
        var (state, unknown) = Inspect(path, readOnly ? ReadOnlyTimeoutSeconds : null);
        if (unknown is not null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Failed, null, unknown);

        // What enable refuses, and what a read says about the same file instead of pointing at enable.
        var notAnArchive = $"{path} is an existing database that does not hold the transcript archive; " +
                           "choose another transcripts.db_path";
        if (!create)
        {
            return state is FileState.Archive or FileState.ArchiveOnly
                ? readOnly
                    ? OpenWithoutWriting(path, isMain: false, userHome)
                    : OpenForReading(path, isMain: false, migrate, userHome, busyTimeoutMs)
                : new TranscriptOpenResult(TranscriptOpenStatus.Absent, null,
                    state is FileState.Missing or FileState.Empty ? null : notAnArchive);
        }

        switch (state)
        {
            case FileState.Missing:
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    PrivateFiles.EnsureDirectory(dir);
                PrivateFiles.CreateEmptyFile(path);
                return Opened(OpenStore(path, isMain: false, runMainSchema: false, userHome, busyTimeoutMs));
            case FileState.Empty:
                PrivateFiles.CreateEmptyFile(path); // keeps the (empty) content, tightens the mode
                return Opened(OpenStore(path, isMain: false, runMainSchema: false, userHome, busyTimeoutMs));
            case FileState.Archive:
            case FileState.ArchiveOnly:
                return Opened(OpenStore(path, isMain: false, runMainSchema: false, userHome, busyTimeoutMs));
            default:
                return new TranscriptOpenResult(TranscriptOpenStatus.Refused, null, notAnArchive);
        }
    }

    private static TranscriptOpenResult Opened(TranscriptStore store) =>
        new(TranscriptOpenStatus.Opened, store, null);

    /// <summary>
    /// Opens an archive that exists without creating one. Unless <paramref name="migrate"/> is asked for, an older
    /// schema version is found through a read-only connection and reported, and the runner never runs.
    /// </summary>
    private static TranscriptOpenResult OpenForReading(
        string path, bool isMain, bool migrate, string userHome, int? busyTimeoutMs)
    {
        if (!migrate && OutdatedResult(path) is { } outdated)
            return outdated;
        return Opened(OpenStore(path, isMain, runMainSchema: false, userHome, busyTimeoutMs, migrate));
    }

    /// <summary>Null when the archive at <paramref name="path"/> is current (or gone, which the open then reports).</summary>
    private static TranscriptOpenResult? OutdatedResult(string path)
    {
        var open = ReadOnlyDatabase.Open(path);
        if (open.Unknown is not null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Failed, null, open.Unknown);
        if (open.Connection is null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Absent, null, null);

        using var conn = open.Connection;
        return OutdatedResult(conn);
    }

    /// <summary>Null when the archive on <paramref name="conn"/> is current.</summary>
    private static TranscriptOpenResult? OutdatedResult(MsSqliteConnection conn)
    {
        var version = CountRo(conn, "SELECT coalesce(max(version), 0) FROM tx_schema_version");
        var latest = TranscriptMigrationRunner.LatestVersion;
        return version >= latest
            ? null
            : new TranscriptOpenResult(TranscriptOpenStatus.Outdated, null,
                "the transcript archive is at schema version " + version.ToString(CultureInfo.InvariantCulture) +
                " and this total-recall needs " + latest.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The <see cref="OpenReadOnly"/> open of a file <see cref="Inspect"/> found to be an archive.</summary>
    private static TranscriptOpenResult OpenWithoutWriting(string path, bool isMain, string userHome)
    {
        var open = ReadOnlyDatabase.Open(path, ReadOnlyTimeoutSeconds);
        if (open.Unknown is not null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Failed, null, open.Unknown);
        if (open.Connection is null)
            return new TranscriptOpenResult(TranscriptOpenStatus.Absent, null, null);

        var conn = open.Connection;
        try
        {
            if (OutdatedResult(conn) is { } outdated)
            {
                conn.Dispose();
                return outdated;
            }
            SqliteOpener.LoadVectorExtension(conn);
            return Opened(new TranscriptStore(conn, path, isMain, userHome));
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static TranscriptStore OpenStore(
        string path, bool isMain, bool runMainSchema, string userHome, int? busyTimeoutMs, bool migrate = true)
    {
        var conn = busyTimeoutMs is int ms
            ? SqliteOpener.Open(path, pooling: false, busyTimeoutMs: ms)
            : SqliteOpener.Open(path, pooling: false);
        try
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA secure_delete = ON";
                cmd.ExecuteNonQuery();
            }
            if (runMainSchema)
                MigrationRunner.RunMigrations(conn);
            // Not for a reader, so a file swapped after the version probe is not upgraded either.
            if (migrate)
                TranscriptMigrationRunner.Run(conn);
            return new TranscriptStore(conn, path, isMain, userHome);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    internal int ReadBusyTimeoutMs()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static long CountRo(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------
    // Status and counts
    // ------------------------------------------------------------------

    public TranscriptStatus Status()
    {
        var version = (int)TranscriptMigrationRunner.CurrentVersion(_conn);
        using var tx = _conn.BeginTransaction(deferred: true);

        var sessions = Count(tx, "SELECT count(*) FROM tx_session");
        var chunks = Count(tx, "SELECT count(*) FROM tx_chunk");

        var byKind = new Dictionary<string, long>(StringComparer.Ordinal) { ["interactive"] = 0, ["automated"] = 0 };
        using (var cmd = Command(tx, "SELECT kind, count(*) FROM tx_session GROUP BY kind"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                byKind[r.GetString(0)] = r.GetInt64(1);
        }

        var forgottenSessions = new List<ForgottenSession>();
        using (var cmd = Command(tx,
                   "SELECT host, host_session_id, at FROM tx_forgotten WHERE kind = 'session' AND pruned = 0 ORDER BY at, id"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                forgottenSessions.Add(new ForgottenSession(Str(r, 0), Str(r, 1), Str(r, 2)));
        }

        var forgottenProjects = new List<ForgottenProject>();
        using (var cmd = Command(tx,
                   "SELECT project_key, roots, at FROM tx_forgotten WHERE kind = 'project' ORDER BY at, id"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                forgottenProjects.Add(new ForgottenProject(Str(r, 0), ParseRoots(r.IsDBNull(1) ? null : r.GetString(1)), Str(r, 2)));
        }

        var byProjectAndKind = new List<ProjectKindCount>();
        using (var cmd = Command(tx,
                   "SELECT s.project_key, s.kind, count(DISTINCT s.id), count(c.id) " +
                   "FROM tx_session s LEFT JOIN tx_chunk c ON c.session_id = s.id " +
                   "GROUP BY s.project_key, s.kind ORDER BY count(c.id) DESC, s.project_key, s.kind"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                byProjectAndKind.Add(new ProjectKindCount(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3)));
        }

        var byHost = new List<HostCount>();
        using (var cmd = Command(tx,
                   "SELECT s.host, count(DISTINCT s.id), count(c.id) " +
                   "FROM tx_session s LEFT JOIN tx_chunk c ON c.session_id = s.id " +
                   "GROUP BY s.host ORDER BY s.host"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                byHost.Add(new HostCount(r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        }

        var pruned = Count(tx, "SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND pruned = 1");
        var cutoff = ReadCutoffText(tx);
        tx.Commit();

        return new TranscriptStatus(version, _location, sessions, chunks, byKind, forgottenSessions, forgottenProjects, cutoff)
        {
            ByProjectAndKind = byProjectAndKind,
            ByHost = byHost,
            PrunedSessions = pruned,
        };
    }

    private const string SessionIds = "SELECT id FROM tx_session WHERE host = $h AND host_session_id = $s";
    private const string ProjectIds = "SELECT id FROM tx_session WHERE project_key = $k";

    public ForgetCount CountSession(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        using var tx = _conn.BeginTransaction(deferred: true);
        var result = CountSessionCore(tx, host, hostSessionId);
        tx.Commit();
        return result;
    }

    public ForgetCount CountProject(string projectKey)
    {
        ArgumentNullException.ThrowIfNull(projectKey);
        using var tx = _conn.BeginTransaction(deferred: true);
        var result = CountProjectCore(tx, projectKey);
        tx.Commit();
        return result;
    }

    public ForgetCount CountAll()
    {
        using var tx = _conn.BeginTransaction(deferred: true);
        var result = CountAllCore(tx);
        tx.Commit();
        return result;
    }

    private ForgetCount CountSessionCore(SqliteTransaction tx, string host, string hostSessionId) => new(
        Count(tx, "SELECT count(*) FROM tx_session WHERE host = $h AND host_session_id = $s", ("$h", host), ("$s", hostSessionId)),
        Count(tx, $"SELECT count(*) FROM tx_chunk WHERE session_id IN ({SessionIds})", ("$h", host), ("$s", hostSessionId)));

    private ForgetCount CountProjectCore(SqliteTransaction tx, string projectKey) => new(
        Count(tx, "SELECT count(*) FROM tx_session WHERE project_key = $k", ("$k", projectKey)),
        Count(tx, $"SELECT count(*) FROM tx_chunk WHERE session_id IN ({ProjectIds})", ("$k", projectKey)));

    private ForgetCount CountAllCore(SqliteTransaction tx) => new(
        Count(tx, "SELECT count(*) FROM tx_session"),
        Count(tx, "SELECT count(*) FROM tx_chunk"));

    // ------------------------------------------------------------------
    // Forget
    // ------------------------------------------------------------------

    public ForgetResult ForgetSession(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);

        ForgetCount removed;
        using (var tx = _conn.BeginTransaction())
        {
            removed = CountSessionCore(tx, host, hostSessionId);
            Exec(tx, $"DELETE FROM tx_chunk WHERE session_id IN ({SessionIds})", ("$h", host), ("$s", hostSessionId));
            Exec(tx, "DELETE FROM tx_session WHERE host = $h AND host_session_id = $s", ("$h", host), ("$s", hostSessionId));
            Exec(tx, "DELETE FROM tx_skipped WHERE host = $h AND host_session_id = $s", ("$h", host), ("$s", hostSessionId));
            Exec(tx,
                "INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at) " +
                "VALUES ('session', $h, $s, NULL, NULL, $at) " +
                // Forgetting is stronger than pruning: a pruned row becomes an exclusion.
                "ON CONFLICT (host, host_session_id) DO UPDATE SET at = excluded.at, pruned = 0",
                ("$h", host), ("$s", hostSessionId), ("$at", TranscriptTime.Iso(DateTimeOffset.UtcNow)));
            tx.Commit();
        }
        return Finish(removed);
    }

    public ForgetResult ForgetProject(string projectKey)
    {
        ArgumentNullException.ThrowIfNull(projectKey);

        ForgetCount removed;
        using (var tx = _conn.BeginTransaction())
        {
            removed = CountProjectCore(tx, projectKey);

            var roots = new List<string>();
            using (var cmd = Command(tx, "SELECT roots FROM tx_forgotten WHERE kind = 'project' AND project_key = $k", ("$k", projectKey)))
            {
                if (cmd.ExecuteScalar() is string existing)
                    roots.AddRange(ParseRoots(existing));
            }
            // Each session's project_root (a null root records nothing: such a project is excluded by its key only).
            // A cwd outside its own root (a sibling worktree such as ../app-hotfix) is recorded too: once that worktree
            // is removed its sessions derive a path key and a root of their own, which neither the key nor the main
            // repository's root would keep out. A filesystem root, the home directory or an ancestor of it never is,
            // nor a cwd above its own root (recording it would exclude every sibling project beneath it).
            using (var cmd = Command(tx,
                       "SELECT DISTINCT project_root, cwd FROM tx_session WHERE project_key = $k AND project_root IS NOT NULL AND project_root <> '' ORDER BY project_root, cwd",
                       ("$k", projectKey)))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var root = r.GetString(0);
                    if (!roots.Contains(root, StringComparer.Ordinal))
                        roots.Add(root);

                    if (r.IsDBNull(1)) continue;
                    var cwd = r.GetString(1);
                    if (cwd.Length == 0 || IsUnder(cwd, root) || IsUnder(root, cwd)) continue;
                    var extra = ProjectIdentityRule.AcceptableCwdRoot(cwd, _userHome);
                    if (extra is not null && !roots.Contains(extra, StringComparer.Ordinal))
                        roots.Add(extra);
                }
            }

            Exec(tx, $"DELETE FROM tx_chunk WHERE session_id IN ({ProjectIds})", ("$k", projectKey));
            Exec(tx, "DELETE FROM tx_session WHERE project_key = $k", ("$k", projectKey));
            // A skipped record holds no project key, so every record goes: a file is read once more and found excluded.
            Exec(tx, "DELETE FROM tx_skipped");
            Exec(tx,
                "INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at) " +
                "VALUES ('project', NULL, NULL, $k, $r, $at) " +
                "ON CONFLICT (project_key) DO UPDATE SET roots = excluded.roots, at = excluded.at",
                ("$k", projectKey), ("$r", WriteRoots(roots)), ("$at", TranscriptTime.Iso(DateTimeOffset.UtcNow)));
            tx.Commit();
        }
        return Finish(removed);
    }

    public ForgetResult ForgetAll(DateTimeOffset now)
    {
        ForgetCount removed;
        using (var tx = _conn.BeginTransaction())
        {
            removed = CountAllCore(tx);
            Exec(tx, "DELETE FROM tx_chunk");
            Exec(tx, "DELETE FROM tx_session");
            Exec(tx, "DELETE FROM tx_skipped");

            var cutoff = now.ToUniversalTime();
            if (TranscriptTime.TryParse(ReadCutoffText(tx), out var existing) && existing > cutoff)
                cutoff = existing;
            Exec(tx,
                "INSERT INTO tx_state (key, value) VALUES ($k, $v) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
                ("$k", CutoffKey), ("$v", TranscriptTime.Iso(cutoff)));
            ClearRebuildMarkersIfDone(tx); // no chunk is left, so a rebuild in progress has ended
            tx.Commit();
        }
        return Finish(removed);
    }

    private ForgetResult Finish(ForgetCount removed)
    {
        // Spec section 7, step 2 (FTS5 optimize) is omitted: the byte-scan tests pass with the index's
        // secure-delete option, secure_delete = ON and the truncating checkpoint alone.
        var truncated = CheckpointTruncate();
        return new ForgetResult(removed.Sessions, removed.Chunks, truncated, truncated ? null : WalWarning());
    }

    private string WalWarning(string done = "the rows are deleted", string held = "their text") =>
        done + ", but the write-ahead log (" + _path + "-wal) may still hold " + held + " until it is " +
        "checkpointed: another process has the database open; close it (or stop total-recall) and run the command again";

    /// <summary>
    /// <c>PRAGMA wal_checkpoint(TRUNCATE)</c>, retried <see cref="CheckpointRetries"/> times
    /// <see cref="CheckpointRetryDelayMs"/> ms apart with a short <c>busy_timeout</c> set only around it. True when
    /// the log was checkpointed and truncated.
    /// </summary>
    private bool CheckpointTruncate()
    {
        long original;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA busy_timeout";
            original = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        try
        {
            SetBusyTimeout(CheckpointBusyTimeoutMs);
            for (var attempt = 0; attempt <= CheckpointRetries; attempt++)
            {
                if (attempt > 0)
                    Thread.Sleep(CheckpointRetryDelayMs);
                if (TryCheckpoint())
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] transcripts: checkpoint after forget failed", ex);
            return false;
        }
        finally
        {
            try { SetBusyTimeout(original); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExceptionLogger.LogChain("[total-recall] transcripts: could not restore busy_timeout", ex);
            }
        }
    }

    private bool TryCheckpoint()
    {
        try
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var r = cmd.ExecuteReader();
            // (busy, log frames, checkpointed frames); busy = 1 when a reader or writer blocked it
            return r.Read() && r.GetInt64(0) == 0;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY, SQLITE_LOCKED
        {
            return false;
        }
    }

    private void SetBusyTimeout(long ms)
    {
        using var cmd = _conn.CreateCommand();
        // PRAGMA values cannot be parameters; ms is an integer from this class or from SQLite itself.
        cmd.CommandText = "PRAGMA busy_timeout = " + ms.ToString(CultureInfo.InvariantCulture);
        cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------------
    // Prune
    // ------------------------------------------------------------------

    /// <summary>The fixed number of sessions one prune transaction removes.</summary>
    public const int PruneBatchSize = 50;

    // A session's last activity (sub-spec call 2): ended_at, else started_at (ISO text compare, as the --before filter
    // of transcript_sessions does), else the stored source mtime (ms); a session with none of them never matches.
    private const string OlderWhere =
        "(COALESCE(ended_at, started_at) < $iso " +
        "OR (ended_at IS NULL AND started_at IS NULL AND source_mtime IS NOT NULL AND source_mtime < $ms))";

    private static (string Name, object Value)[] OlderParameters(DateTimeOffset olderThan) =>
        [("$iso", TranscriptTime.Iso(olderThan)), ("$ms", olderThan.ToUnixTimeMilliseconds())];

    public PruneCount CountOlderThan(DateTimeOffset olderThan)
    {
        if (olderThan == DateTimeOffset.MinValue)
            return new PruneCount(0, 0, 0);

        var p = OlderParameters(olderThan);
        using var tx = _conn.BeginTransaction(deferred: true);
        var result = new PruneCount(
            Count(tx, $"SELECT count(*) FROM tx_session WHERE {OlderWhere}", p),
            Count(tx, $"SELECT count(*) FROM tx_chunk WHERE session_id IN (SELECT id FROM tx_session WHERE {OlderWhere})", p),
            Count(tx, $"SELECT count(*) FROM tx_session WHERE kind = 'interactive' AND {OlderWhere}", p));
        tx.Commit();
        return result;
    }

    public PruneResult PruneOlderThan(DateTimeOffset olderThan, TimeSpan? budget, TimeProvider? time = null)
    {
        if (olderThan == DateTimeOffset.MinValue)
            return new PruneResult(0, 0, 0, 0, Checkpointed: false, WalTruncated: true, Warning: null);

        time ??= TimeProvider.System;
        var start = time.GetTimestamp();
        var p = OlderParameters(olderThan);
        var at = TranscriptTime.Iso(olderThan);
        long sessions = 0, chunks = 0;
        var batches = 0;

        try
        {
            while (true)
            {
                var batch = new List<(long Id, string Host, string HostSessionId)>(PruneBatchSize);
                using (var tx = _conn.BeginTransaction())
                {
                    using (var cmd = Command(tx,
                               $"SELECT id, host, host_session_id FROM tx_session WHERE {OlderWhere} ORDER BY id LIMIT {PruneBatchSize}",
                               p))
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                            batch.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
                    }

                    if (batch.Count == 0)
                    {
                        tx.Commit();
                        break;
                    }

                    foreach (var (id, host, hostSessionId) in batch)
                    {
                        chunks += Count(tx, "SELECT count(*) FROM tx_chunk WHERE session_id = $id", ("$id", id));
                        // The vectors and the text index entries go through the chunk triggers.
                        Exec(tx, "DELETE FROM tx_chunk WHERE session_id = $id", ("$id", id));
                        Exec(tx, "DELETE FROM tx_session WHERE id = $id", ("$id", id));
                        Exec(tx,
                            "INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at, pruned) " +
                            "VALUES ('session', $h, $s, NULL, NULL, $at, 1) " +
                            // A forgotten row (pruned = 0) is stronger and is kept as it is.
                            "ON CONFLICT (host, host_session_id) DO UPDATE SET at = excluded.at, pruned = 1 WHERE tx_forgotten.pruned = 1",
                            ("$h", host), ("$s", hostSessionId), ("$at", at));
                    }
                    ClearRebuildMarkersIfDone(tx); // a rebuild whose remaining chunks were all pruned has ended
                    tx.Commit();
                }

                batches++;
                sessions += batch.Count;
                if (budget is { } b && time.GetElapsedTime(start) >= b)
                    break;
            }
        }
        catch when (sessions > 0)
        {
            // Batches already committed removed text: truncate the WAL before the failure propagates.
            CheckpointTruncate();
            throw;
        }

        long left;
        using (var tx = _conn.BeginTransaction(deferred: true))
        {
            left = Count(tx, $"SELECT count(*) FROM tx_session WHERE {OlderWhere}", p);
            tx.Commit();
        }

        if (sessions == 0)
            return new PruneResult(0, 0, left, batches, Checkpointed: false, WalTruncated: true, Warning: null);

        var truncated = CheckpointTruncate();
        return new PruneResult(sessions, chunks, left, batches, Checkpointed: true, truncated, truncated ? null : WalWarning());
    }

    // ------------------------------------------------------------------
    // Rescan
    // ------------------------------------------------------------------

    /// <summary>The fixed number of chunks one rescan transaction looks at.</summary>
    public const int RescanBatchSize = 200;

    public RescanResult Rescan()
    {
        var version = Eval.SensitiveContentScanner.RedactionVersion;
        long chunks = 0, changed = 0, unparsed = 0, titles = 0;
        var wrote = false;

        try
        {
            long last = 0;
            while (true)
            {
                var batch = new List<(long Id, string Content)>(RescanBatchSize);
                using var tx = _conn.BeginTransaction();
                using (var cmd = Command(tx,
                           $"SELECT id, content FROM tx_chunk WHERE redaction_version < $v AND id > $last ORDER BY id LIMIT {RescanBatchSize}",
                           ("$v", version), ("$last", last)))
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                        batch.Add((r.GetInt64(0), r.GetString(1)));
                }

                if (batch.Count == 0)
                {
                    tx.Commit();
                    break;
                }

                foreach (var (id, content) in batch)
                {
                    chunks++;
                    last = id;
                    // Only the spans ingestion redacted are redacted again; the structure around them is kept.
                    if (!ChunkLayout.TryRedact(content, s => Eval.SensitiveContentScanner.Redact(s).Text, out var text))
                    {
                        // Left as it is, version included, so a later parser tries it again (plan ruling 8).
                        unparsed++;
                        continue;
                    }

                    if (!string.Equals(text, content, StringComparison.Ordinal))
                    {
                        // The content triggers re-index the text, drop the vector and queue the chunk for embedding.
                        Exec(tx, "UPDATE tx_chunk SET content = $c WHERE id = $id", ("$c", text), ("$id", id));
                        changed++;
                    }
                    // A column update that fires none of the content triggers.
                    Exec(tx, "UPDATE tx_chunk SET redaction_version = $v WHERE id = $id", ("$v", version), ("$id", id));
                }
                tx.Commit();
                wrote = true;
            }

            using (var tx = _conn.BeginTransaction())
            {
                var rows = new List<(long Id, string Title)>();
                using (var cmd = Command(tx, "SELECT id, title FROM tx_session WHERE title IS NOT NULL ORDER BY id"))
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                        rows.Add((r.GetInt64(0), r.GetString(1)));
                }

                foreach (var (id, title) in rows)
                {
                    var redacted = Eval.SensitiveContentScanner.Redact(title).Text;
                    // A clean title is never re-cut: a stored title is already cut and may be longer than the limit.
                    if (string.Equals(redacted, title, StringComparison.Ordinal)) continue;
                    Exec(tx, "UPDATE tx_session SET title = $t WHERE id = $id",
                        ("$t", (object?)SessionTitle.From(redacted) ?? DBNull.Value), ("$id", id));
                    titles++;
                }
                tx.Commit();
            }
        }
        catch when (wrote || changed > 0 || titles > 0)
        {
            // Batches already committed replaced text: truncate the WAL before the failure propagates.
            CheckpointTruncate();
            throw;
        }

        var truncated = CheckpointTruncate();
        return new RescanResult(chunks, changed, unparsed, titles, truncated,
            truncated ? null : WalWarning("the text is replaced", "the text that was replaced"));
    }

    // ------------------------------------------------------------------
    // Reproject
    // ------------------------------------------------------------------

    /// <summary>The fixed number of sessions one reproject transaction looks at.</summary>
    public const int ReprojectBatchSize = 100;

    public ReprojectResult Reproject(Memory.ProjectResolver resolver, Func<string, ITranscriptAdapter> adapterFor)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(adapterFor);
        return Reproject((cwd, folder) => ProjectIdentityRule.Derive(cwd, folder, resolver, _userHome), adapterFor);
    }

    /// <summary>The reproject with the derivation as a seam: <c>derive(cwd, folderName)</c>.</summary>
    internal ReprojectResult Reproject(Func<string?, string, ProjectIdentity> derive, Func<string, ITranscriptAdapter> adapterFor)
    {
        ArgumentNullException.ThrowIfNull(derive);
        ArgumentNullException.ThrowIfNull(adapterFor);

        long sessions = 0, moved = 0, left = 0, skipped = 0, lineBreak = 0, unparsed = 0, reembed = 0, added = 0;
        var wrote = false;

        try
        {
            // Step 0: the exclusions first, so the moves below see them.
            added = AddExclusionSpellings(derive);

            // Steps 1 and 2: derive every session again and move it unless it falls under a forgotten project.
            long last = 0;
            while (true)
            {
                var batch = new List<ReprojectRow>(ReprojectBatchSize);
                using var tx = _conn.BeginTransaction();
                using (var cmd = Command(tx,
                           "SELECT id, host, cwd, source_path, project_key, project_key_source, project_root FROM tx_session " +
                           $"WHERE id > $last ORDER BY id LIMIT {ReprojectBatchSize}",
                           ("$last", last)))
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        batch.Add(new ReprojectRow(r.GetInt64(0), r.GetString(1), NullableStr(r, 2), NullableStr(r, 3),
                            r.GetString(4), r.GetString(5), NullableStr(r, 6)));
                    }
                }

                if (batch.Count == 0)
                {
                    tx.Commit();
                    break;
                }

                var changedInBatch = false;
                foreach (var row in batch)
                {
                    sessions++;
                    last = row.Id;

                    ProjectIdentity derived;
                    try
                    {
                        var adapter = adapterFor(row.Host);
                        derived = derive(row.Cwd, TranscriptIngester.FolderNameFor(adapter, row.SourcePath ?? string.Empty));
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // An unknown host or a derivation that throws leaves the session alone.
                        skipped++;
                        continue;
                    }

                    string key = derived.Key, source = derived.KeySource;
                    var root = derived.Root;
                    if (row.KeySource == ProjectIdentityRule.SourceRemote && source == ProjectIdentityRule.SourcePath)
                    {
                        // The ingester's rule: a path key never replaces a stored remote key; the root goes with the key.
                        key = row.Key;
                        source = row.KeySource;
                        root = row.Root;
                    }

                    // Never move archived text under a key (or into a directory) ingestion would refuse.
                    if (IsProjectExcludedCore(tx, key, derived.Cwd ?? row.Cwd))
                    {
                        left++;
                        continue;
                    }

                    var keyChanged = !string.Equals(key, row.Key, StringComparison.Ordinal);
                    if (keyChanged && (key.Contains('\n') || key.Contains('\r')))
                    {
                        // No one-line header can carry such a key (ChunkLayout.TryReplaceProject refuses it).
                        lineBreak++;
                        continue;
                    }

                    if (!keyChanged
                        && string.Equals(source, row.KeySource, StringComparison.Ordinal)
                        && string.Equals(root, row.Root, StringComparison.Ordinal))
                        continue;

                    // The trigger tx_session_vec_ku carries a changed key into the session's vector rows.
                    Exec(tx,
                        "UPDATE tx_session SET project_key = $k, project_key_source = $s, project_root = $r WHERE id = $id",
                        ("$k", key), ("$s", source), ("$r", Db(root)), ("$id", row.Id));
                    moved++;
                    changedInBatch = true;

                    if (!keyChanged) continue;

                    var chunks = new List<(long Id, string Content)>();
                    using (var cmd = Command(tx, "SELECT id, content FROM tx_chunk WHERE session_id = $sid ORDER BY id",
                               ("$sid", row.Id)))
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                            chunks.Add((r.GetInt64(0), r.GetString(1)));
                    }

                    foreach (var (id, content) in chunks)
                    {
                        if (!ChunkLayout.TryReplaceProject(content, key, out var text))
                        {
                            unparsed++;
                            continue;
                        }
                        if (string.Equals(text, content, StringComparison.Ordinal)) continue;
                        // The content triggers re-index the text, drop the vector and queue the chunk for embedding.
                        Exec(tx, "UPDATE tx_chunk SET content = $c WHERE id = $id", ("$c", text), ("$id", id));
                        reembed++;
                    }
                }
                tx.Commit();
                wrote |= changedInBatch;
            }
        }
        catch when (wrote || added > 0)
        {
            // Batches already committed rewrote headers: truncate the WAL before the failure propagates.
            CheckpointTruncate();
            throw;
        }

        var truncated = CheckpointTruncate();
        return new ReprojectResult(sessions, moved, left, skipped, lineBreak, unparsed, reembed, added, truncated,
            truncated ? null : WalWarning("the headers are rewritten", "the old headers"));
    }

    private sealed record ReprojectRow(
        long Id, string Host, string? Cwd, string? SourcePath, string Key, string KeySource, string? Root);

    /// <summary>
    /// Step 0 of reproject, in one transaction: each stored root of each forgotten project is derived again, and a
    /// <c>remote</c> key that differs from the row's key but is the same repository is added (a new row with the row's
    /// <c>at</c> and the root, or the root joined to that key's row). Returns how many keys or roots were added.
    /// </summary>
    private long AddExclusionSpellings(Func<string?, string, ProjectIdentity> derive)
    {
        long added = 0;
        using var tx = _conn.BeginTransaction();
        var rows = new List<(string Key, string? Roots, string At)>();
        using (var cmd = Command(tx,
                   "SELECT project_key, roots, at FROM tx_forgotten WHERE kind = 'project' AND project_key IS NOT NULL ORDER BY id"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                rows.Add((r.GetString(0), NullableStr(r, 1), r.GetString(2)));
        }

        foreach (var (rowKey, rowRoots, at) in rows)
        {
            foreach (var root in ParseRoots(rowRoots))
            {
                ProjectIdentity derived;
                try { derived = derive(root, string.Empty); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { continue; }

                var key = derived.Key;
                if (derived.KeySource != ProjectIdentityRule.SourceRemote
                    || string.Equals(key, rowKey, StringComparison.Ordinal)
                    || !ProjectIdentityRule.SameRepository(key, rowKey))
                    continue;

                object? existing;
                using (var cmd = Command(tx, "SELECT roots FROM tx_forgotten WHERE kind = 'project' AND project_key = $k", ("$k", key)))
                using (var r = cmd.ExecuteReader())
                    existing = r.Read() ? (r.IsDBNull(0) ? DBNull.Value : r.GetString(0)) : null;

                if (existing is null)
                {
                    Exec(tx,
                        "INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at, pruned) " +
                        "VALUES ('project', NULL, NULL, $k, $r, $at, 0)",
                        ("$k", key), ("$r", WriteRoots([root])), ("$at", at));
                    added++;
                    continue;
                }

                var text = existing as string;
                var roots = new List<string>(ParseRoots(text));
                // A damaged value that holds something is never overwritten (nothing is ever removed).
                if (roots.Count == 0 && !string.IsNullOrWhiteSpace(text) && text.Trim() != "[]") continue;
                if (roots.Contains(root, StringComparer.Ordinal)) continue;
                roots.Add(root);
                Exec(tx, "UPDATE tx_forgotten SET roots = $r WHERE kind = 'project' AND project_key = $k",
                    ("$r", WriteRoots(roots)), ("$k", key));
                added++;
            }
        }
        // A new exclusion may cover a skipped session (the records hold no project key): clear them all.
        if (added > 0)
            Exec(tx, "DELETE FROM tx_skipped");
        tx.Commit();
        return added;
    }

    // ------------------------------------------------------------------
    // Unforget
    // ------------------------------------------------------------------

    public bool UnforgetSession(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        return Exec(null,
            "DELETE FROM tx_forgotten WHERE kind = 'session' AND host = $h AND host_session_id = $s",
            ("$h", host), ("$s", hostSessionId)) > 0;
    }

    public bool UnforgetProject(string projectKey)
    {
        ArgumentNullException.ThrowIfNull(projectKey);
        using var tx = _conn.BeginTransaction(deferred: false);
        var removed = Exec(tx, "DELETE FROM tx_forgotten WHERE kind = 'project' AND project_key = $k", ("$k", projectKey)) > 0;
        // Every skipped record goes (they hold no project key), so the next pass decides each file again. The return
        // value counts the exclusion record only.
        Exec(tx, "DELETE FROM tx_skipped");
        tx.Commit();
        return removed;
    }

    public bool ClearCutoff() =>
        Exec(null, "DELETE FROM tx_state WHERE key = $k", ("$k", CutoffKey)) > 0;

    // ------------------------------------------------------------------
    // Exclusion primitives
    // ------------------------------------------------------------------

    public bool IsExcluded(string host, string hostSessionId, string? projectKey, string? cwd)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        return IsExcludedCore(null, host, hostSessionId, projectKey, cwd);
    }

    public string? SessionCutoff(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        return ReadSessionCutoff(null, host, hostSessionId);
    }

    public IngestCutoff? EffectiveCutoff(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        return ReadEffectiveCutoff(null, host, hostSessionId);
    }

    private bool IsExcludedCore(SqliteTransaction? tx, string host, string hostSessionId, string? projectKey, string? cwd)
    {
        if (Count(tx,
                "SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND pruned = 0 AND host = $h AND host_session_id = $s",
                ("$h", host), ("$s", hostSessionId)) > 0)
            return true;

        return IsProjectExcludedCore(tx, projectKey, cwd);
    }

    /// <summary>True when a <c>project</c> record matches <paramref name="projectKey"/> or has a root <paramref name="cwd"/> lies under.</summary>
    private bool IsProjectExcludedCore(SqliteTransaction? tx, string? projectKey, string? cwd)
    {
        if (projectKey is not null && Count(tx,
                "SELECT count(*) FROM tx_forgotten WHERE kind = 'project' AND project_key = $k",
                ("$k", projectKey)) > 0)
            return true;

        if (string.IsNullOrEmpty(cwd))
            return false;

        using var cmd = Command(tx, "SELECT roots FROM tx_forgotten WHERE kind = 'project' AND roots IS NOT NULL");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            foreach (var root in ParseRoots(r.GetString(0)))
            {
                if (IsUnder(cwd, root))
                    return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------
    // Ingest
    // ------------------------------------------------------------------

    public SessionIngestState? GetIngestState(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        return GetIngestStateCore(null, host, hostSessionId);
    }

    private SessionIngestState? GetIngestStateCore(SqliteTransaction? tx, string host, string hostSessionId)
    {
        using var cmd = Command(tx,
            "SELECT source_size, source_mtime, source_fingerprint, ingested_offset, exchange_count, settled_user_turns, " +
            "kind, project_key, project_key_source, project_root, cwd, title, started_at, ended_at, built_under_cutoff, " +
            "source_path FROM tx_session WHERE host = $h AND host_session_id = $s",
            ("$h", host), ("$s", hostSessionId));
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return null;
        return new SessionIngestState(
            r.IsDBNull(0) ? null : r.GetInt64(0),
            r.IsDBNull(1) ? null : r.GetInt64(1),
            NullableStr(r, 2),
            r.GetInt64(3),
            (int)r.GetInt64(4),
            (int)r.GetInt64(5),
            r.GetString(6),
            r.GetString(7),
            r.GetString(8),
            NullableStr(r, 9),
            NullableStr(r, 10),
            NullableStr(r, 11),
            NullableStr(r, 12),
            NullableStr(r, 13),
            NullableStr(r, 14),
            NullableStr(r, 15));
    }

    public IngestCutoff? IngestNotBefore() => ReadGlobalCutoff(null);

    /// <summary>
    /// Rejects a pass the rebuild rule cannot apply, before any transaction: a negative first rebuilt unit, a chunk below
    /// it (it would survive the removal of vanished parts only by chance) or two chunks with the same unit and part.
    /// </summary>
    private static void ValidateChunks(SessionIngest ingest)
    {
        if (ingest.FirstRebuiltUnit < 0)
            throw new ArgumentException(
                $"FirstRebuiltUnit must not be negative (got {ingest.FirstRebuiltUnit}).", nameof(ingest));
        var seen = new HashSet<(int Start, int Part)>();
        foreach (var chunk in ingest.Chunks)
        {
            if (chunk.ExchangeStart < ingest.FirstRebuiltUnit)
                throw new ArgumentException(
                    $"Chunk at unit {chunk.ExchangeStart} is below FirstRebuiltUnit {ingest.FirstRebuiltUnit}.", nameof(ingest));
            if (!seen.Add((chunk.ExchangeStart, chunk.Part)))
                throw new ArgumentException(
                    $"Duplicate chunk at unit {chunk.ExchangeStart}, part {chunk.Part}.", nameof(ingest));
        }
    }

    public IngestOutcome ApplyIngest(SessionIngest ingest)
    {
        ArgumentNullException.ThrowIfNull(ingest);
        ArgumentNullException.ThrowIfNull(ingest.Chunks);
        ValidateChunks(ingest);

        using var tx = _conn.BeginTransaction(deferred: false); // immediate: the checks and the writes see one state

        if (IsExcludedCore(tx, ingest.Host, ingest.HostSessionId, ingest.ProjectKey, ingest.Cwd))
            return new IngestOutcome(IngestOutcomeKind.Excluded);
        if (!string.Equals(ReadEffectiveCutoff(tx, ingest.Host, ingest.HostSessionId)?.Raw, ingest.BuiltUnderCutoff, StringComparison.Ordinal))
            return new IngestOutcome(IngestOutcomeKind.Stale);
        if (GetIngestStateCore(tx, ingest.Host, ingest.HostSessionId) != ingest.ExpectedPrior)
            return new IngestOutcome(IngestOutcomeKind.Conflict);

        // The session row first: the chunks reference it and foreign keys are on.
        Exec(tx,
            "INSERT INTO tx_session (host, host_session_id, project_key, project_key_source, project_root, cwd, " +
            "started_at, ended_at, kind, title, source_path, source_size, source_mtime, source_fingerprint, " +
            "ingested_offset, exchange_count, settled_user_turns, built_under_cutoff) VALUES " +
            "($host, $id, $key, $keysrc, $root, $cwd, $started, $ended, $kind, $title, $path, $size, $mtime, $fp, " +
            "$offset, $count, $turns, $cutoff) " +
            "ON CONFLICT (host, host_session_id) DO UPDATE SET project_key = excluded.project_key, " +
            "project_key_source = excluded.project_key_source, project_root = excluded.project_root, " +
            "cwd = excluded.cwd, started_at = excluded.started_at, ended_at = excluded.ended_at, " +
            "kind = excluded.kind, title = excluded.title, source_path = excluded.source_path, " +
            "source_size = excluded.source_size, source_mtime = excluded.source_mtime, " +
            "source_fingerprint = excluded.source_fingerprint, ingested_offset = excluded.ingested_offset, " +
            "exchange_count = excluded.exchange_count, settled_user_turns = excluded.settled_user_turns, " +
            "built_under_cutoff = excluded.built_under_cutoff",
            ("$host", ingest.Host), ("$id", ingest.HostSessionId), ("$key", ingest.ProjectKey),
            ("$keysrc", ingest.ProjectKeySource), ("$root", Db(ingest.ProjectRoot)), ("$cwd", Db(ingest.Cwd)),
            ("$started", Db(ingest.StartedAt)), ("$ended", Db(ingest.EndedAt)), ("$kind", ingest.Kind),
            ("$title", Db(ingest.Title)), ("$path", ingest.SourcePath), ("$size", ingest.SourceSize),
            ("$mtime", ingest.SourceMtime), ("$fp", Db(ingest.SourceFingerprint)), ("$offset", ingest.IngestedOffset),
            ("$count", ingest.ExchangeCount), ("$turns", ingest.SettledUserTurns), ("$cutoff", Db(ingest.BuiltUnderCutoff)));

        // A stored session is never a skipped one: its skipped record (an automated session that turned interactive, or
        // one stored under automated = "keep") goes in the same transaction.
        Exec(tx, "DELETE FROM tx_skipped WHERE host = $h AND host_session_id = $s",
            ("$h", ingest.Host), ("$s", ingest.HostSessionId));

        long sessionId;
        using (var cmd = Command(tx, "SELECT id FROM tx_session WHERE host = $h AND host_session_id = $s",
                   ("$h", ingest.Host), ("$s", ingest.HostSessionId)))
            sessionId = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);

        int added = 0, changed = 0, unchanged = 0;
        var keep = new HashSet<(int Start, int Part)>();
        foreach (var chunk in ingest.Chunks)
        {
            keep.Add((chunk.ExchangeStart, chunk.Part));

            long? existingId = null;
            var same = false;
            using (var cmd = Command(tx,
                       "SELECT id, exchange_end, chunk_type, has_error, ts, redaction_version, content FROM tx_chunk " +
                       "WHERE session_id = $sid AND exchange_start = $start AND part = $part",
                       ("$sid", sessionId), ("$start", chunk.ExchangeStart), ("$part", chunk.Part)))
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    existingId = r.GetInt64(0);
                    same = r.GetInt64(1) == chunk.ExchangeEnd
                        && r.GetString(2) == chunk.ChunkType
                        && (r.GetInt64(3) != 0) == chunk.HasError
                        && string.Equals(NullableStr(r, 4), chunk.Ts, StringComparison.Ordinal)
                        && r.GetInt64(5) == chunk.RedactionVersion
                        && string.Equals(r.GetString(6), chunk.Content, StringComparison.Ordinal);
                }
            }

            if (existingId is null)
            {
                Exec(tx,
                    "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, has_error, ts, " +
                    "redaction_version, embedded, content) VALUES ($sid, $start, $end, $part, $type, $err, $ts, $rv, 0, $content)",
                    ChunkParameters(sessionId, chunk));
                added++;
            }
            else if (same)
            {
                unchanged++;
            }
            else
            {
                Exec(tx,
                    "UPDATE tx_chunk SET exchange_end = $end, chunk_type = $type, has_error = $err, ts = $ts, " +
                    "redaction_version = $rv, embedded = 0, content = $content " +
                    "WHERE session_id = $sid AND exchange_start = $start AND part = $part",
                    ChunkParameters(sessionId, chunk));
                changed++;
            }
        }

        var vanished = new List<long>();
        using (var cmd = Command(tx,
                   "SELECT id, exchange_start, part FROM tx_chunk WHERE session_id = $sid AND exchange_start >= $first",
                   ("$sid", sessionId), ("$first", ingest.FirstRebuiltUnit)))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (!keep.Contains(((int)r.GetInt64(1), (int)r.GetInt64(2))))
                    vanished.Add(r.GetInt64(0));
            }
        }
        foreach (var id in vanished)
            Exec(tx, "DELETE FROM tx_chunk WHERE id = $id", ("$id", id));

        tx.Commit();
        return new IngestOutcome(IngestOutcomeKind.Applied, added, changed, unchanged, vanished.Count,
            Created: ingest.ExpectedPrior is null);
    }

    private static (string Name, object Value)[] ChunkParameters(long sessionId, IngestChunk c) => new (string, object)[]
    {
        ("$sid", sessionId), ("$start", c.ExchangeStart), ("$end", c.ExchangeEnd), ("$part", c.Part),
        ("$type", c.ChunkType), ("$err", c.HasError ? 1 : 0), ("$ts", Db(c.Ts)), ("$rv", c.RedactionVersion),
        ("$content", c.Content),
    };

    private static object Db(string? value) => value is null ? DBNull.Value : value;

    public bool IsBeforeCutoff(DateTimeOffset timestamp) =>
        TranscriptTime.TryParse(ReadCutoffText(null), out var cutoff) && timestamp < cutoff;

    // ------------------------------------------------------------------
    // Skipped automated sessions
    // ------------------------------------------------------------------

    public SkippedRecord? SkippedAutomated(string host, string hostSessionId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);
        using var cmd = Command(null,
            "SELECT source_size, source_mtime, built_under_cutoff FROM tx_skipped WHERE host = $h AND host_session_id = $s",
            ("$h", host), ("$s", hostSessionId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new SkippedRecord(r.GetInt64(0), r.GetInt64(1), NullableStr(r, 2)) : null;
    }

    public SkipWriteOutcome RecordSkippedAutomated(
        string host, string hostSessionId, string? projectKey, string? cwd, long size, long mtime, string? builtUnderCutoff)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(hostSessionId);

        using var tx = _conn.BeginTransaction(deferred: false); // immediate: the checks and the write see one state

        if (IsExcludedCore(tx, host, hostSessionId, projectKey, cwd))
            return SkipWriteOutcome.Excluded;
        if (!string.Equals(ReadEffectiveCutoff(tx, host, hostSessionId)?.Raw, builtUnderCutoff, StringComparison.Ordinal)
            || Count(tx, "SELECT count(*) FROM tx_session WHERE host = $h AND host_session_id = $s",
                ("$h", host), ("$s", hostSessionId)) > 0)
            return SkipWriteOutcome.Stale;

        Exec(tx,
            "INSERT INTO tx_skipped (host, host_session_id, source_size, source_mtime, built_under_cutoff, at) " +
            "VALUES ($h, $s, $size, $mtime, $cutoff, $at) " +
            "ON CONFLICT (host, host_session_id) DO UPDATE SET source_size = excluded.source_size, " +
            "source_mtime = excluded.source_mtime, built_under_cutoff = excluded.built_under_cutoff, at = excluded.at",
            ("$h", host), ("$s", hostSessionId), ("$size", size), ("$mtime", mtime), ("$cutoff", Db(builtUnderCutoff)),
            ("$at", TranscriptTime.Iso(DateTimeOffset.UtcNow)));
        tx.Commit();
        return SkipWriteOutcome.Written;
    }

    public int CountSkippedAutomated() => (int)Count(null, "SELECT count(*) FROM tx_skipped");

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or lies under it on a directory boundary.</summary>
    internal static bool IsUnder(string path, string root)
    {
        var windows = OperatingSystem.IsWindows();
        bool IsSep(char c) => c == '/' || (windows && c == '\\');

        var r = root;
        while (r.Length > 1 && IsSep(r[^1]))
            r = r[..^1];
        if (r.Length == 0)
            return false;

        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(r, comparison))
            return false;
        if (path.Length == r.Length)
            return true;
        return IsSep(r[^1]) || IsSep(path[r.Length]);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private string? ReadCutoffText(SqliteTransaction? tx)
    {
        using var cmd = Command(tx, "SELECT value FROM tx_state WHERE key = $k", ("$k", CutoffKey));
        return cmd.ExecuteScalar() as string;
    }

    private IngestCutoff? ReadGlobalCutoff(SqliteTransaction? tx) =>
        ReadCutoffText(tx) is { } raw ? IngestCutoff.FromRaw(raw) : null;

    private string? ReadSessionCutoff(SqliteTransaction? tx, string host, string hostSessionId)
    {
        using var cmd = Command(tx,
            "SELECT at FROM tx_forgotten WHERE kind = 'session' AND pruned = 1 AND host = $h AND host_session_id = $s",
            ("$h", host), ("$s", hostSessionId));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>
    /// The effective cutoff of one session. A write reads it inside its own transaction, so a prune that lands between
    /// an ingester's read and that write makes the write stale.
    /// </summary>
    private IngestCutoff? ReadEffectiveCutoff(SqliteTransaction? tx, string host, string hostSessionId) =>
        IngestCutoff.Effective(ReadGlobalCutoff(tx), ReadSessionCutoff(tx, host, hostSessionId));

    private static readonly JsonWriterOptions RootsWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string WriteRoots(IReadOnlyList<string> roots)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, RootsWriterOptions))
        {
            writer.WriteStartArray();
            foreach (var root in roots)
                writer.WriteStringValue(root);
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The string elements of a JSON array; an unreadable value reads as no roots.</summary>
    private static IReadOnlyList<string> ParseRoots(string? json)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(json))
            return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    list.Add(s);
            }
        }
        catch (JsonException)
        {
            // a damaged record excludes by key only
        }
        return list;
    }

    private static string? NullableStr(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static string Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? string.Empty : r.GetString(i);

    private SqliteCommand Command(SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private long Count(SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = Command(tx, sql, parameters);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private int Exec(SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = Command(tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    public ITranscriptSearchReads BeginSearchReads() => new SqliteTranscriptSearchReads(_conn);

    public ITranscriptReads BeginReads() => new SqliteTranscriptReads(_conn);

    public void Dispose() => _conn.Dispose();
}

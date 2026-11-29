using System.Text;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.GitSync;

// Git sync, milestone 1b-iii part 6 (#166), D4 and D5: the one reader of the `sync` block that `sync status`,
// `sync now` and the MCP `status` tool show, so the three never disagree.

/// <summary>
/// Where the block's configuration comes from: the configured remote and branch, and the clone directory.
/// <c>CloneDirectory</c> must be an absolute path: a relative one is resolved against the process's current
/// directory, which is not where the clone lives.
/// </summary>
public sealed record SyncStatusSource(string? Remote, string? Branch, string? CloneDirectory);

/// <summary>
/// Reads the <see cref="SyncReport.Block"/> with count-only statements on the connection it is given: no review text
/// is read, no transaction is opened, no lock is taken, nothing is written and nothing is created (it works on a
/// read-only connection). The damaged clones are counted from the directories beside the clone (D4). It never throws:
/// a database without the git sync tables, or any read error, gives <see cref="SyncReport.unreadable"/>.
/// </summary>
public static class GitSyncStatusReader
{
    public static SyncReport.Block Read(MsSqliteConnection connection, SyncStatusSource source)
    {
        FSharpOption<string>? remote = null;
        FSharpOption<string>? branch = null;
        try
        {
            remote = source?.Remote is { } r ? FSharpOption<string>.Some(SyncSetup.displayRemote(r)) : null;
            branch = source?.Branch is { } b ? FSharpOption<string>.Some(b) : null;
            ArgumentNullException.ThrowIfNull(connection);

            using (var probe = connection.CreateCommand())
            {
                probe.CommandText = """
                    SELECT count(DISTINCT name) FROM sqlite_master
                    WHERE type = 'table' AND name IN ('git_sync_entry', 'git_sync_issue', 'git_sync_review')
                    """;
                if ((long)probe.ExecuteScalar()! != 3)
                    return SyncReport.unreadable(remote, branch, SyncSetupService.NoSyncStateText);
            }

            var meta = new ReadOnlyMeta(connection);
            var lastOk = SyncReport.parseLastOk(Option(meta.GetMeta("git_sync_last_ok")));
            var rawError = meta.GetMeta("git_sync_last_error");
            var shownError = rawError is null ? "" : Sanitise(rawError);
            var lastError = shownError.Length == 0 ? null : FSharpOption<string>.Some(shownError);
            var formatTooNew = rawError is not null && SyncCycle.isNewerFormatError(rawError);
            var clock = SyncReport.clockWarningKinds(Option(meta.GetMeta("git_sync_clock_warning")));

            int blocked;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT count(*) FROM git_sync_entry WHERE state = 'active' AND blocked_reason IS NOT NULL";
                blocked = checked((int)(long)cmd.ExecuteScalar()!);
            }

            int rejected = 0, ineligible = 0, applyFailed = 0, applyFailedMax = 0;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT kind, count(*), max(attempts) FROM git_sync_issue GROUP BY kind";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var count = checked((int)reader.GetInt64(1));
                    switch (reader.GetString(0))
                    {
                        case "rejected-record":
                            rejected = count;
                            break;
                        case "ineligible-id":
                            ineligible = count;
                            break;
                        case "apply-failed":
                            applyFailed = count;
                            applyFailedMax = reader.IsDBNull(2) ? 0 : checked((int)reader.GetInt64(2));
                            break;
                    }
                }
            }

            int pins = 0, conflicts = 0, held = 0, accepted = 0;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT kind, state, count(*) FROM git_sync_review GROUP BY kind, state";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var kind = reader.GetString(0);
                    var state = reader.GetString(1);
                    var count = checked((int)reader.GetInt64(2));
                    var waiting = state is "open" or "unseen";
                    if (kind is "new-pin" or "pin-edit" && waiting)
                        pins += count;
                    else if (kind == "conflict" && waiting)
                        conflicts += count;
                    else if (kind == "held-delete" && state == "open")
                        held += count;
                    else if (kind == "held-delete" && state == "approved")
                        accepted += count;
                }
            }

            var (sidelined, newest) = Sidelines(source?.CloneDirectory);

            return new SyncReport.Block(
                remote, branch, lastOk, lastError, formatTooNew,
                blocked, rejected, ineligible, applyFailed, applyFailedMax,
                pins, conflicts, held, accepted,
                clock, sidelined, newest,
                null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return SyncReport.unreadable(remote, branch, Sanitise(ex.Message));
        }
    }

    /// <summary>
    /// The one-line form of a stored text (the review list's rule, D5): control characters other than newline and tab,
    /// the line and paragraph separators and the bidirectional controls removed, then newline and tab become a space,
    /// then cut at <see cref="SyncCycle.maxErrorLineChars"/> UTF-16 units, one fewer when the last kept unit is a high
    /// surrogate. Null is empty.
    /// </summary>
    public static string Sanitise(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var shown = ReviewService.ShownText(text, int.MaxValue).Text;
        var sb = new StringBuilder(shown.Length);
        foreach (var c in shown)
            sb.Append(c is '\n' or '\t' ? ' ' : c);
        var cap = SyncCycle.maxErrorLineChars;
        if (sb.Length <= cap)
            return sb.ToString();
        var length = char.IsHighSurrogate(sb[cap - 1]) ? cap - 1 : cap;
        return sb.ToString(0, length);
    }

    private static FSharpOption<string>? Option(string? value) =>
        value is null ? null : FSharpOption<string>.Some(value);

    /// <summary>The damaged copies beside the clone (D4); a file-system error gives none.</summary>
    private static (int Count, FSharpOption<string>? Newest) Sidelines(string? cloneDirectory)
    {
        if (string.IsNullOrEmpty(cloneDirectory))
            return (0, null);
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cloneDirectory));
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return (0, null);
            var names = Directory.EnumerateDirectories(parent).Select(Path.GetFileName).OfType<string>();
            var result = SyncReport.sidelinedClones(Path.GetFileName(full), ListModule.OfSeq(names));
            var newest = result.Item2 is { } n ? FSharpOption<string>.Some(Path.Combine(parent, n.Value)) : null;
            return (result.Item1, newest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                       or ArgumentException or NotSupportedException)
        {
            return (0, null);
        }
    }
}

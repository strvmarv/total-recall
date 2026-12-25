// src/TotalRecall.Infrastructure/Panel/PanelStatsReader.cs
//
// The store health figures of the panel's Stats view, read without changing
// anything, as PanelStatusReader reads. Apart from it because the panel runs
// this only while Stats is on show: it walks the data folder and reads a row
// per recent memory and search. A value that cannot be read is null.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Json;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>The warm memories, and those of them that no search has returned.</summary>
public sealed record PanelWarm(int Total, int NeverRecalled);

/// <summary>One local day: the memories still stored that were created on it, and the assistant's searches.</summary>
public sealed record PanelDay(string Date, int Stored, int Searched);

/// <summary>
/// <see cref="DatabaseBytes"/> is the database file with its write-ahead log; <see cref="FolderBytes"/> the files
/// under the data directory; <see cref="Days"/> the last <see cref="PanelStatsReader.DayCount"/> days, oldest first.
/// </summary>
public sealed record PanelStats(long? DatabaseBytes, long? FolderBytes, PanelWarm? Warm, IReadOnlyList<PanelDay>? Days);

public static class PanelStatsReader
{
    public const int DayCount = 14;

    /// <summary>
    /// Reads the figures. Without the config, or in postgres mode, all are null. Never throws.
    /// </summary>
    /// <param name="now">The end of the days; the default is the current time.</param>
    /// <param name="zone">The zone the days are counted in; the default is the local one.</param>
    public static PanelStats Read(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, Func<string> dataDir,
        Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(loadConfig);
        ArgumentNullException.ThrowIfNull(dbPath);
        ArgumentNullException.ThrowIfNull(dataDir);

        var nothing = new PanelStats(null, null, null, null);
        var mode = ReadValue("config", () =>
        {
            var cfg = loadConfig();
            var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
            return SyncSetup.effectiveMode(
                storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
        });
        if (mode is null or "postgres")
            return nothing;

        var stats = nothing with
        {
            DatabaseBytes = ReadValue("database size", () => DatabaseBytes(dbPath())),
            FolderBytes = ReadValue("data folder size", () => FolderBytes(dataDir())),
        };

        try
        {
            var open = ReadOnlyDatabase.Open(dbPath());
            if (open.Connection is null)
            {
                if (open.Unknown is not null)
                    Console.Error.WriteLine($"[total-recall] panel stats: the database was not opened: {open.Unknown}");
                return stats;
            }

            using var connection = open.Connection;
            return stats with
            {
                Warm = ReadValue("warm memories", () => ReadWarm(connection)),
                Days = ReadValue(
                    "daily counts",
                    () => ReadDays(connection, (now ?? (static () => DateTimeOffset.UtcNow))(), zone ?? TimeZoneInfo.Local)),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel stats: the database could not be read", ex);
            return stats;
        }
    }

    /// <summary>One line of JSON with every key always present; an unread value is <c>null</c>.</summary>
    public static string ToJson(PanelStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        var sb = new StringBuilder("{\"databaseBytes\":");
        AppendNumberOrNull(sb, stats.DatabaseBytes);
        sb.Append(",\"folderBytes\":");
        AppendNumberOrNull(sb, stats.FolderBytes);

        sb.Append(",\"warm\":");
        if (stats.Warm is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append("{\"total\":");
            JsonWriter.AppendNumber(sb, stats.Warm.Total);
            sb.Append(",\"neverRecalled\":");
            JsonWriter.AppendNumber(sb, stats.Warm.NeverRecalled);
            sb.Append('}');
        }

        sb.Append(",\"days\":");
        if (stats.Days is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append('[');
            for (var i = 0; i < stats.Days.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"date\":");
                JsonWriter.AppendString(sb, stats.Days[i].Date);
                sb.Append(",\"stored\":");
                JsonWriter.AppendNumber(sb, stats.Days[i].Stored);
                sb.Append(",\"searched\":");
                JsonWriter.AppendNumber(sb, stats.Days[i].Searched);
                sb.Append('}');
            }
            sb.Append(']');
        }

        return sb.Append('}').ToString();
    }

    private static void AppendNumberOrNull(StringBuilder sb, long? value)
    {
        if (value is { } number) JsonWriter.AppendNumber(sb, number);
        else JsonWriter.AppendNull(sb);
    }

    private static T? ReadValue<T>(string what, Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain($"[total-recall] panel stats: the {what} could not be read", ex);
            return default;
        }
    }

    /// <summary>Null without a database file.</summary>
    private static long? DatabaseBytes(string path)
    {
        var file = new FileInfo(path);
        if (file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            file = target;
        if (!file.Exists)
            return null;
        var wal = new FileInfo(file.FullName + "-wal");
        return file.Length + (wal.Exists ? wal.Length : 0);
    }

    /// <summary>The lengths of the files under the directory; no link is followed or counted.</summary>
    private static long? FolderBytes(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // the default also leaves out hidden files
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        long total = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
        {
            try
            {
                total += file.Length;
            }
            catch (FileNotFoundException)
            {
                // removed while the folder was walked
            }
        }
        return total;
    }

    private static PanelWarm ReadWarm(MsSqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(access_count = 0), 0) FROM warm_memories";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new PanelWarm(reader.GetInt32(0), reader.GetInt32(1));
    }

    private static IReadOnlyList<PanelDay> ReadDays(MsSqliteConnection connection, DateTimeOffset now, TimeZoneInfo zone)
    {
        var first = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1 - DayCount);
        // a day earlier than the window, so no offset leaves a row of the first day out
        var since = new DateTimeOffset(first.AddDays(-1), TimeSpan.Zero).ToUnixTimeMilliseconds();

        var stored = CountByDay(
            connection,
            "SELECT created_at FROM hot_memories WHERE created_at >= $since "
            + "UNION ALL SELECT created_at FROM warm_memories WHERE created_at >= $since "
            + "UNION ALL SELECT created_at FROM cold_memories WHERE created_at >= $since",
            since, first, zone);
        var searched = CountByDay(
            connection,
            "SELECT timestamp FROM retrieval_events WHERE timestamp >= $since AND query_source = 'assistant'",
            since, first, zone);

        var days = new PanelDay[DayCount];
        for (var i = 0; i < DayCount; i++)
        {
            days[i] = new PanelDay(
                first.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), stored[i], searched[i]);
        }
        return days;
    }

    /// <summary>How many of the query's times (Unix milliseconds) fall on each day from <paramref name="first"/>.</summary>
    private static int[] CountByDay(
        MsSqliteConnection connection, string sql, long since, DateTime first, TimeZoneInfo zone)
    {
        var counts = new int[DayCount];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$since", since);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0));
            var day = (TimeZoneInfo.ConvertTime(at, zone).Date - first).Days;
            if (day >= 0 && day < DayCount)
                counts[day]++;
        }
        return counts;
    }
}

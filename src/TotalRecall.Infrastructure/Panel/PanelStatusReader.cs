// src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs
//
// The values the Claude Code panel draws, read without changing anything: no
// migration, no pragma, no extension, no file created, no connection to a
// server, no embedding model loaded. In git mode the sync join check may run git
// commands that only read the local clone. A value that cannot be read is null,
// never zero, and one that cannot be read does not drop another.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Json;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Infrastructure.Usage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>The pinned entries that would be injected: how many, and the estimated tokens of their rendered block.</summary>
public sealed record PanelPins(int Count, int Tokens);

/// <summary>Memory entries of all projects in each tier; <see cref="Hot"/> leaves out the pinned ones.</summary>
public sealed record PanelMemory(int Hot, int Warm, int Cold);

/// <summary>The knowledge collections, and the cold knowledge rows that are not one.</summary>
public sealed record PanelKnowledge(int Collections, int Chunks);

/// <summary>Input (with cache writes and cache reads) and output tokens of one window; null is unknown.</summary>
public sealed record PanelTokenWindow(long? In, long? Out);

/// <summary>
/// Token usage of all hosts since local midnight and over the last 7 and 30 days. <see cref="CountedAt"/> is when the
/// Claude Code usage import last completed (Unix milliseconds), null when it never has.
/// </summary>
public sealed record PanelTokens(PanelTokenWindow Today, PanelTokenWindow Week, PanelTokenWindow Month, long? CountedAt);

/// <summary>
/// The panel's values; each is null when it could not be read, and the cause goes to stderr.
/// <see cref="Reembed"/> says whether the stored memory embeddings are of another embedder than the configured one;
/// <see cref="Update"/> is the newer release that is waiting, null also when there is none;
/// <see cref="Tokens"/> is null also when usage was never counted;
/// <see cref="Sync"/> is null also outside git mode and when no repository is recorded for this machine.
/// </summary>
public sealed record PanelStatus(
    string? Storage, PanelPins? Pins, PanelMemory? Memory, PanelKnowledge? Knowledge, bool? Reembed, string? Update,
    PanelTokens? Tokens = null, PanelSync? Sync = null);

public static class PanelStatusReader
{
    // HierarchicalIndex marks a collection row this way; `status` counts them by it too
    private static readonly IReadOnlyDictionary<string, string> _collectionFilter =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["type"] = "collection" };

    /// <summary>
    /// Reads the configured storage mode, the pins of <paramref name="projectDir"/>'s project, the memory and
    /// knowledge counts, whether the stored embeddings are stale, the waiting release, the token usage and, in git
    /// mode, the sync state. Without the config all are null, because neither the backend nor the pin scoping is then
    /// known. Never throws.
    /// </summary>
    /// <param name="readUpdate">The waiting release (<see cref="PanelUpdate.Read"/>); none is offered without it.</param>
    /// <param name="describeEmbedder">The configured embedder's identity; the default builds it without loading a model.</param>
    /// <param name="now">The end of the token windows; the default is the current time.</param>
    /// <param name="zone">The zone whose midnight starts today's window; the default is the local one.</param>
    /// <param name="sync">What the sync join check runs on; the default is this machine.</param>
    public static PanelStatus Read(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, string projectDir,
        Func<string?>? readUpdate = null,
        Func<Core.Config.EmbeddingConfig, EmbedderDescriptor>? describeEmbedder = null,
        Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null, PanelSyncEnvironment? sync = null)
    {
        ArgumentNullException.ThrowIfNull(loadConfig);
        ArgumentNullException.ThrowIfNull(dbPath);
        ArgumentNullException.ThrowIfNull(projectDir);

        string mode;
        bool projectScoping;
        Core.Config.EmbeddingConfig embedding;
        Core.Config.GitSyncConfig gitSync;
        try
        {
            var cfg = loadConfig();
            var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
            mode = SyncSetup.effectiveMode(
                storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
            var pinned = cfg.Tiers.Pinned;
            projectScoping = !FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(pinned)
                || pinned.Value.ProjectScoping;
            embedding = cfg.Embedding;
            gitSync = FSharpOption<Core.Config.GitSyncConfig>.get_IsSome(cfg.GitSync)
                ? cfg.GitSync.Value
                : Core.Config.GitSyncSettings.defaults;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel status: the config could not be read", ex);
            return new PanelStatus(null, null, null, null, null, null);
        }

        var name = mode == "local" ? "sqlite" : mode;
        // the waiting release does not depend on the database, so it is offered in every mode
        var update = readUpdate is null ? null : ReadValue("waiting update", readUpdate);
        var unread = new PanelStatus(name, null, null, null, null, update);
        var describe = describeEmbedder ?? DescribeConfigured;
        // postgres keeps its entries on the server, which this reader does not connect to
        return mode == "postgres"
            ? unread
            : ReadDatabase(
                unread, dbPath, projectDir, projectScoping, () => describe(embedding),
                now ?? (static () => DateTimeOffset.UtcNow), zone, gitSync, sync);
    }

    /// <summary>One line of JSON with every key always present; an unread value is <c>null</c>.</summary>
    public static string ToJson(PanelStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var sb = new StringBuilder("{\"storage\":");
        if (status.Storage is null) JsonWriter.AppendNull(sb);
        else JsonWriter.AppendString(sb, status.Storage);

        sb.Append(",\"pins\":");
        if (status.Pins is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append("{\"count\":");
            JsonWriter.AppendNumber(sb, status.Pins.Count);
            sb.Append(",\"tokens\":");
            JsonWriter.AppendNumber(sb, status.Pins.Tokens);
            sb.Append('}');
        }

        sb.Append(",\"memory\":");
        if (status.Memory is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append("{\"hot\":");
            JsonWriter.AppendNumber(sb, status.Memory.Hot);
            sb.Append(",\"warm\":");
            JsonWriter.AppendNumber(sb, status.Memory.Warm);
            sb.Append(",\"cold\":");
            JsonWriter.AppendNumber(sb, status.Memory.Cold);
            sb.Append('}');
        }

        sb.Append(",\"knowledge\":");
        if (status.Knowledge is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append("{\"collections\":");
            JsonWriter.AppendNumber(sb, status.Knowledge.Collections);
            sb.Append(",\"chunks\":");
            JsonWriter.AppendNumber(sb, status.Knowledge.Chunks);
            sb.Append('}');
        }

        sb.Append(",\"reembed\":");
        if (status.Reembed is { } reembed) sb.Append(reembed ? "true" : "false");
        else JsonWriter.AppendNull(sb);

        sb.Append(",\"update\":");
        if (status.Update is null) JsonWriter.AppendNull(sb);
        else JsonWriter.AppendString(sb, status.Update);

        sb.Append(",\"tokens\":");
        if (status.Tokens is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append("{\"today\":");
            AppendWindow(sb, status.Tokens.Today);
            sb.Append(",\"week\":");
            AppendWindow(sb, status.Tokens.Week);
            sb.Append(",\"month\":");
            AppendWindow(sb, status.Tokens.Month);
            sb.Append(",\"countedAt\":");
            AppendNumberOrNull(sb, status.Tokens.CountedAt);
            sb.Append('}');
        }

        sb.Append(",\"sync\":");
        AppendSync(sb, status.Sync);

        return sb.Append('}').ToString();
    }

    private static void AppendSync(StringBuilder sb, PanelSync? sync)
    {
        if (sync is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else if (!sync.Joined)
        {
            sb.Append("{\"joined\":false}");
        }
        else
        {
            sb.Append("{\"joined\":true,\"lastSuccess\":");
            AppendNumberOrNull(sb, sync.LastSuccess);
            sb.Append(",\"lastError\":").Append(sync.LastError ? "true" : "false");
            sb.Append(",\"intervalSeconds\":");
            JsonWriter.AppendNumber(sb, sync.IntervalSeconds);
            sb.Append(",\"review\":");
            JsonWriter.AppendNumber(sb, sync.Review);
            sb.Append(",\"blocked\":");
            JsonWriter.AppendNumber(sb, sync.Blocked);
            sb.Append('}');
        }
    }

    private static void AppendWindow(StringBuilder sb, PanelTokenWindow window)
    {
        sb.Append("{\"in\":");
        AppendNumberOrNull(sb, window.In);
        sb.Append(",\"out\":");
        AppendNumberOrNull(sb, window.Out);
        sb.Append('}');
    }

    private static void AppendNumberOrNull(StringBuilder sb, long? value)
    {
        if (value is { } number) JsonWriter.AppendNumber(sb, number);
        else JsonWriter.AppendNull(sb);
    }

    private static PanelStatus ReadDatabase(
        PanelStatus unread, Func<string> dbPath, string projectDir, bool projectScoping,
        Func<EmbedderDescriptor> configured, Func<DateTimeOffset> now, TimeZoneInfo? zone,
        Core.Config.GitSyncConfig gitSync, PanelSyncEnvironment? sync)
    {
        try
        {
            var path = dbPath();
            var open = ReadOnlyDatabase.Open(path);
            if (open.Connection is null)
            {
                // no reason means there is no database file yet, which is not a fault
                if (open.Unknown is not null)
                    Console.Error.WriteLine($"[total-recall] panel status: the database was not opened: {open.Unknown}");
                return unread;
            }

            using var connection = open.Connection;
            var store = new SqliteStore(connection);
            return unread with
            {
                Pins = ReadValue("pins", () => ReadPins(store, projectDir, projectScoping)),
                Memory = ReadValue("memory counts", () => ReadMemory(store)),
                // cortex keeps its knowledge on the server
                Knowledge = unread.Storage == "cortex"
                    ? null
                    : ReadValue("knowledge counts", () => ReadKnowledge(store)),
                Reembed = ReadValue("embeddings state", () => ReadReembed(connection, configured)),
                Tokens = ReadValue("token usage", () => ReadTokens(connection, now(), zone ?? TimeZoneInfo.Local)),
                Sync = unread.Storage == "git"
                    ? ReadValue(
                        "sync state",
                        () => PanelSyncReader.Read(
                            connection, gitSync, path, sync ?? PanelSyncEnvironment.ForCurrentMachine()))
                    : null,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel status: the database could not be read", ex);
            return unread;
        }
    }

    private static T? ReadValue<T>(string what, Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain($"[total-recall] panel status: the {what} could not be read", ex);
            return default;
        }
    }

    /// <summary>
    /// Null when no usage import has ever completed. The row the rollup keeps for itself does not count: it is
    /// written even when no importer found anything.
    /// </summary>
    private static PanelTokens? ReadTokens(MsSqliteConnection connection, DateTimeOffset now, TimeZoneInfo zone)
    {
        long? countedAt;
        // read before the windows: a count that completes in between then leaves a window unknown, not zero
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*), MAX(CASE WHEN host = 'claude-code' THEN last_scan_at END) "
                + "FROM usage_watermarks WHERE host <> '__rollup__'";
            using var r = cmd.ExecuteReader();
            r.Read();
            if (r.GetInt64(0) == 0)
                return null;
            countedAt = r.IsDBNull(1) ? null : r.GetInt64(1);
        }

        var usage = new UsageQueryService(connection);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        // a midnight that comes twice starts the day the first time, which is the one at the larger offset
        var offset = zone.IsAmbiguousTime(today)
            ? zone.GetAmbiguousTimeOffsets(today).Max()
            : zone.GetUtcOffset(today);
        return new PanelTokens(
            ReadWindow(usage, new DateTimeOffset(today, offset), now, countedAt),
            ReadWindow(usage, now.AddDays(-7), now, countedAt),
            ReadWindow(usage, now.AddDays(-30), now, countedAt),
            countedAt);
    }

    private static PanelTokenWindow ReadWindow(
        UsageQueryService usage, DateTimeOffset start, DateTimeOffset now, long? countedAt)
    {
        var total = usage.QueryTotals(new UsageQuery(start, now, null, null, GroupBy.None, 0));
        if (total.TurnCount == 0)
        {
            // nothing was counted in a window that began after the last count, so its total is unknown, not zero
            return countedAt is { } at && start.ToUnixTimeMilliseconds() <= at
                ? new PanelTokenWindow(0, 0)
                : new PanelTokenWindow(null, null);
        }

        long? input = total is { InputTokens: null, CacheCreationTokens: null, CacheReadTokens: null }
            ? null
            : (total.InputTokens ?? 0) + (total.CacheCreationTokens ?? 0) + (total.CacheReadTokens ?? 0);
        return new PanelTokenWindow(input, total.OutputTokens);
    }

    /// <summary>Null without a complete stamp, and then the configured embedder is not asked about.</summary>
    private static bool? ReadReembed(MsSqliteConnection connection, Func<EmbedderDescriptor> configured)
    {
        var stamp = EmbedderFingerprint.ReadStamp(new ReadOnlyMeta(connection));
        return stamp is null ? null : stamp != configured();
    }

    private static EmbedderDescriptor DescribeConfigured(Core.Config.EmbeddingConfig cfg)
    {
        var embedder = EmbedderFactory.CreateFromConfigWithoutSideEffects(cfg);
        try
        {
            return embedder.Descriptor;
        }
        finally
        {
            (embedder as IDisposable)?.Dispose();
        }
    }

    private static PanelPins ReadPins(SqliteStore store, string projectDir, bool projectScoping)
    {
        var scope = PinnedScope.OptsFor(new ProjectResolver().Resolve(projectDir), projectScoping)
            ?? new ListEntriesOpts();
        var sticky = scope with { StickyOnly = true };
        var (block, ids) = PinnedBlockRenderer.Render(
            store.List(Tier.Hot, ContentType.Memory, sticky),
            store.List(Tier.Hot, ContentType.Knowledge, sticky));
        return new PanelPins(ids.Count, ExchangeText.Tokens(block));
    }

    private static PanelMemory ReadMemory(SqliteStore store)
    {
        var pinned = store.List(Tier.Hot, ContentType.Memory, new ListEntriesOpts { StickyOnly = true }).Count;
        // two statements: a live writer can pin between them
        return new PanelMemory(
            Math.Max(0, store.Count(Tier.Hot, ContentType.Memory) - pinned),
            store.Count(Tier.Warm, ContentType.Memory),
            store.Count(Tier.Cold, ContentType.Memory));
    }

    /// <summary>Loads the collection rows only, as <c>status</c> does; chunk rows are counted, not loaded.</summary>
    private static PanelKnowledge ReadKnowledge(SqliteStore store)
    {
        var collections = store.ListByMetadata(Tier.Cold, ContentType.Knowledge, _collectionFilter).Count;
        return new PanelKnowledge(
            collections, Math.Max(0, store.Count(Tier.Cold, ContentType.Knowledge) - collections));
    }
}

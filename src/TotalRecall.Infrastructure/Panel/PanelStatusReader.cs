// src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs
//
// The values the Claude Code panel draws, read without changing anything: no
// migration, no pragma, no extension, no file created, no connection to a
// server, no embedding model loaded. A value that cannot be read is null, never
// zero, and one that cannot be read does not drop another.

using System;
using System.Collections.Generic;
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
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>The pinned entries that would be injected: how many, and the estimated tokens of their rendered block.</summary>
public sealed record PanelPins(int Count, int Tokens);

/// <summary>Memory entries of all projects in each tier; <see cref="Hot"/> leaves out the pinned ones.</summary>
public sealed record PanelMemory(int Hot, int Warm, int Cold);

/// <summary>The knowledge collections, and the cold knowledge rows that are not one.</summary>
public sealed record PanelKnowledge(int Collections, int Chunks);

/// <summary>
/// The panel's values; each is null when it could not be read, and the cause goes to stderr.
/// <see cref="Reembed"/> says whether the stored memory embeddings are of another embedder than the configured one;
/// <see cref="Update"/> is the newer release that is waiting, null also when there is none.
/// </summary>
public sealed record PanelStatus(
    string? Storage, PanelPins? Pins, PanelMemory? Memory, PanelKnowledge? Knowledge, bool? Reembed, string? Update);

public static class PanelStatusReader
{
    // HierarchicalIndex marks a collection row this way; `status` counts them by it too
    private static readonly IReadOnlyDictionary<string, string> _collectionFilter =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["type"] = "collection" };

    /// <summary>
    /// Reads the configured storage mode, the pins of <paramref name="projectDir"/>'s project, the memory and
    /// knowledge counts, whether the stored embeddings are stale, and the waiting release. Without the config all are
    /// null, because neither the backend nor the pin scoping is then known. Never throws.
    /// </summary>
    /// <param name="readUpdate">The waiting release (<see cref="PanelUpdate.Read"/>); none is offered without it.</param>
    /// <param name="describeEmbedder">The configured embedder's identity; the default builds it without loading a model.</param>
    public static PanelStatus Read(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, string projectDir,
        Func<string?>? readUpdate = null,
        Func<Core.Config.EmbeddingConfig, EmbedderDescriptor>? describeEmbedder = null)
    {
        ArgumentNullException.ThrowIfNull(loadConfig);
        ArgumentNullException.ThrowIfNull(dbPath);
        ArgumentNullException.ThrowIfNull(projectDir);

        string mode;
        bool projectScoping;
        Core.Config.EmbeddingConfig embedding;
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
            : ReadDatabase(unread, dbPath, projectDir, projectScoping, () => describe(embedding));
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

        return sb.Append('}').ToString();
    }

    private static PanelStatus ReadDatabase(
        PanelStatus unread, Func<string> dbPath, string projectDir, bool projectScoping,
        Func<EmbedderDescriptor> configured)
    {
        try
        {
            var open = ReadOnlyDatabase.Open(dbPath());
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

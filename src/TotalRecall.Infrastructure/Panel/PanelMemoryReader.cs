// src/TotalRecall.Infrastructure/Panel/PanelMemoryReader.cs
//
// The pinned entries, and one entry in full, for a panel outside Claude Code
// that has no total-recall server to ask. Read without changing anything, as
// PanelStatusReader reads: no migration, no server connection, no model.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Json;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>One pinned entry; <see cref="Content"/> is cut to <see cref="PanelMemoryReader.MaxContent"/> units.</summary>
public sealed record PanelPinRow(string Id, string ContentType, string Content, string? Project);

/// <summary>The first <see cref="PanelMemoryReader.MaxPins"/> pinned entries of all projects, and how many there are.</summary>
public sealed record PanelPinList(IReadOnlyList<PanelPinRow> Pins, int Total);

/// <summary>One entry. <see cref="State"/> is <c>shown</c>, <c>gone</c> or <c>unreadable</c>; the rest is null unless shown.</summary>
public sealed record PanelEntry(string State, string? ContentType, string? Project, string? Text);

public static class PanelMemoryReader
{
    public const int MaxPins = 200;
    public const int MaxContent = 1000;

    // a panel must not wait the driver's 30 s for a locked database
    private const int TimeoutSeconds = 2;

    private static readonly PanelEntry _gone = new("gone", null, null, null);
    private static readonly PanelEntry _unreadable = new("unreadable", null, null, null);

    /// <summary>The pinned memories, then the pinned knowledge; null when they could not be read. Never throws.</summary>
    public static PanelPinList? Pins(Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath) =>
        Read("pins", loadConfig, dbPath, new PanelPinList([], 0), null, static store =>
        {
            var pinned = new[] { ContentType.Memory, ContentType.Knowledge }
                .SelectMany(type => store.List(Tier.Hot, type, new ListEntriesOpts { StickyOnly = true })
                    .Select(entry => (Type: type, Entry: entry)))
                .ToList();
            return new PanelPinList(
                pinned.Take(MaxPins)
                    .Select(p => new PanelPinRow(
                        p.Entry.Id, TierNames.ContentTypeName(p.Type), Cut(p.Entry.Content), ProjectOf(p.Entry)))
                    .ToList(),
                pinned.Count);
        });

    /// <summary>The entry with this id, in whatever tier it is, with its whole text. Never throws.</summary>
    public static PanelEntry Show(Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Read("show", loadConfig, dbPath, _gone, _unreadable, store =>
        {
            foreach (var (tier, type) in TierNames.AllTablePairs)
            {
                if (store.Get(tier, type, id) is { } entry)
                    return new PanelEntry("shown", TierNames.ContentTypeName(type), ProjectOf(entry), entry.Content);
            }
            return _gone;
        })!;
    }

    /// <summary>One line of JSON; pins that could not be read are <c>null</c>.</summary>
    public static string ToJson(PanelPinList? list)
    {
        if (list is null)
            return "{\"pins\":null,\"total\":null}";
        var sb = new StringBuilder("{\"pins\":[");
        for (var i = 0; i < list.Pins.Count; i++)
        {
            var pin = list.Pins[i];
            sb.Append(i > 0 ? ",{\"id\":" : "{\"id\":");
            JsonWriter.AppendString(sb, pin.Id);
            sb.Append(",\"content_type\":");
            JsonWriter.AppendString(sb, pin.ContentType);
            sb.Append(",\"content\":");
            JsonWriter.AppendString(sb, pin.Content);
            sb.Append(",\"project\":");
            AppendStringOrNull(sb, pin.Project);
            sb.Append('}');
        }
        sb.Append("],\"total\":");
        JsonWriter.AppendNumber(sb, list.Total);
        return sb.Append('}').ToString();
    }

    /// <summary>One line of JSON; only a shown entry has more than its state.</summary>
    public static string ToJson(PanelEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sb = new StringBuilder("{\"state\":");
        JsonWriter.AppendString(sb, entry.State);
        if (entry.State == "shown")
        {
            sb.Append(",\"content_type\":");
            AppendStringOrNull(sb, entry.ContentType);
            sb.Append(",\"project\":");
            AppendStringOrNull(sb, entry.Project);
            sb.Append(",\"text\":");
            AppendStringOrNull(sb, entry.Text);
        }
        return sb.Append('}').ToString();
    }

    private static T? Read<T>(
        string what, Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath,
        T noDatabase, T? unread, Func<SqliteStore, T> read) where T : class
    {
        ArgumentNullException.ThrowIfNull(loadConfig);
        ArgumentNullException.ThrowIfNull(dbPath);
        try
        {
            var cfg = loadConfig();
            var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
            var mode = SyncSetup.effectiveMode(
                storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
            // postgres keeps its entries on the server, which this reader does not connect to
            if (mode == "postgres")
                return unread;

            var open = ReadOnlyDatabase.Open(dbPath(), TimeoutSeconds);
            if (open.Connection is null)
            {
                if (open.Unknown is null)
                    return noDatabase;
                Console.Error.WriteLine($"[total-recall] panel {what}: the database was not opened: {open.Unknown}");
                return unread;
            }
            using var connection = open.Connection;
            return read(new SqliteStore(connection));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain($"[total-recall] panel {what}: the store could not be read", ex);
            return unread;
        }
    }

    private static string? ProjectOf(Entry entry) =>
        FSharpOption<string>.get_IsSome(entry.Project) ? entry.Project.Value : null;

    private static string Cut(string text) =>
        text.Length <= MaxContent ? text
        : text[..(char.IsHighSurrogate(text[MaxContent - 1]) ? MaxContent - 1 : MaxContent)];

    private static void AppendStringOrNull(StringBuilder sb, string? value)
    {
        if (value is null) JsonWriter.AppendNull(sb);
        else JsonWriter.AppendString(sb, value);
    }
}

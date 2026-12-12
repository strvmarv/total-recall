// src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs
//
// The values the Claude Code panel draws, read without changing anything: no
// migration, no pragma, no extension, no file created, no connection to a
// server. A value that cannot be read is null, never zero.

using System;
using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Json;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>The pinned entries that would be injected: how many, and the estimated tokens of their rendered block.</summary>
public sealed record PanelPins(int Count, int Tokens);

/// <summary>The panel's values; each is null when it could not be read, and the cause goes to stderr.</summary>
public sealed record PanelStatus(string? Storage, PanelPins? Pins);

public static class PanelStatusReader
{
    /// <summary>
    /// Reads the configured storage mode and the pins of <paramref name="projectDir"/>'s project. Without the config
    /// both are null, because neither the backend nor the pin scoping is then known. Never throws.
    /// </summary>
    public static PanelStatus Read(
        Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, string projectDir)
    {
        ArgumentNullException.ThrowIfNull(loadConfig);
        ArgumentNullException.ThrowIfNull(dbPath);
        ArgumentNullException.ThrowIfNull(projectDir);

        string mode;
        bool projectScoping;
        try
        {
            var cfg = loadConfig();
            var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
            mode = SyncSetup.effectiveMode(
                storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
            var pinned = cfg.Tiers.Pinned;
            projectScoping = !FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(pinned)
                || pinned.Value.ProjectScoping;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel status: the config could not be read", ex);
            return new PanelStatus(null, null);
        }

        var name = mode == "local" ? "sqlite" : mode;
        // postgres keeps its pins on the server, which this reader does not connect to
        var pins = mode == "postgres" ? null : ReadPins(dbPath, projectDir, projectScoping);
        return new PanelStatus(name, pins);
    }

    /// <summary>One line of JSON with both keys always present; an unread value is <c>null</c>.</summary>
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

        return sb.Append('}').ToString();
    }

    private static PanelPins? ReadPins(Func<string> dbPath, string projectDir, bool projectScoping)
    {
        try
        {
            var open = ReadOnlyDatabase.Open(dbPath());
            if (open.Connection is null)
            {
                // no reason means there is no database file yet, which is not a fault
                if (open.Unknown is not null)
                    Console.Error.WriteLine($"[total-recall] panel status: the database was not opened: {open.Unknown}");
                return null;
            }

            using var connection = open.Connection;
            var store = new SqliteStore(connection);
            var scope = PinnedScope.OptsFor(new ProjectResolver().Resolve(projectDir), projectScoping)
                ?? new ListEntriesOpts();
            var sticky = scope with { StickyOnly = true };
            var (block, ids) = PinnedBlockRenderer.Render(
                store.List(Tier.Hot, ContentType.Memory, sticky),
                store.List(Tier.Hot, ContentType.Knowledge, sticky));
            return new PanelPins(ids.Count, ExchangeText.Tokens(block));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel status: the pins could not be read", ex);
            return null;
        }
    }
}

// src/TotalRecall.Server/PanelAct.cs
//
// `total-recall panel act`: one memory action for a panel that has no running server. One JSON request on standard
// input (so that memory text is in no process list), one line of JSON on standard output, exit 0 for every outcome it
// can name. It is not a server: before anything is opened for writing it checks, read-only, that this engine may
// write the database, and it creates, upgrades, imports, sweeps and syncs nothing.

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Server.Handlers;

namespace TotalRecall.Server;

/// <summary>What <see cref="PanelAct"/> reads from its surroundings; the tests give their own.</summary>
public sealed record PanelActOptions(
    Func<Core.Config.TotalRecallConfig> LoadConfig,
    Func<string> DbPath,
    Func<Core.Config.EmbeddingConfig, IEmbedder> CreateEmbedder,
    string? PathVariable);

public static class PanelAct
{
    // a panel must not wait the driver's 30 s for a locked database
    private const int TimeoutSeconds = 2;

    public static async Task<int> RunAsync(TextReader input, TextWriter output, PanelActOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        options ??= new PanelActOptions(
            () => new ConfigLoader().LoadEffectiveConfig(),
            ConfigLoader.GetDbPath,
            embedding => EmbedderFactory.CreateFromConfig(embedding),
            Environment.GetEnvironmentVariable("PATH"));

        string answer;
        try
        {
            answer = await AnswerAsync(await input.ReadToEndAsync().ConfigureAwait(false), options).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Console.Error, "panel act", ex);
            answer = Refused("failed");
        }
        output.WriteLine(answer);
        return 0;
    }

    private static async Task<string> AnswerAsync(string text, PanelActOptions options)
    {
        if (Parse(text) is not { } request)
            return Refused("badRequest");

        var cfg = options.LoadConfig();
        if (Gate(cfg, options) is { } reason)
            return Refused(reason);

        if (request.Tool is null)
            return "{\"state\":\"ready\",\"pinMaxChars\":"
                + cfg.Tiers.Hot.MaxContentChars.ToString(CultureInfo.InvariantCulture) + "}";

        var arguments = request.Arguments;
        if (request.ProjectDir is { } directory && request.Tool == "memory_store")
        {
            // never a silent global: "this project" asked for a folder that names none stores nothing
            if (new ProjectResolver().Resolve(directory) is not { } project)
                return Refused("noProject");
            arguments = WithProject(arguments, project);
        }

        var result = await CallAsync(request.Tool, arguments, cfg, options).ConfigureAwait(false);
        return "{\"state\":\"done\",\"result\":"
            + JsonSerializer.Serialize(result, JsonContext.Default.ToolCallResult) + "}";
    }

    /// <summary>A check has no tool.</summary>
    private sealed record Request(string? Tool, JsonElement Arguments, string? ProjectDir);

    private static Request? Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!root.EnumerateObject().MoveNext())
                return new Request(null, default, null);
            if (!root.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object)
                return null;
            var name = tool.GetString()!;
            if (name is not ("memory_store" or "memory_update" or "memory_delete" or "memory_pin"
                or "memory_unpin" or "panel_search" or "insights"))
                return null;
            var directory = root.TryGetProperty("projectDir", out var dir) && dir.ValueKind == JsonValueKind.String
                ? dir.GetString()
                : null;
            return new Request(name, arguments.Clone(), directory);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement WithProject(JsonElement arguments, string project)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in arguments.EnumerateObject())
            {
                if (property.Name != "project")
                    property.WriteTo(writer);
            }
            writer.WriteString("project", project);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Runs the server's own handler for the tool, over what <see cref="ServerComposition"/> would give it and no
    /// more. The gate has passed, so the database is opened for writing and not migrated.
    /// </summary>
    private static async Task<ToolCallResult> CallAsync(
        string tool, JsonElement arguments, Core.Config.TotalRecallConfig cfg, PanelActOptions options)
    {
        try
        {
            if (tool == "insights")
            {
                return await InsightsHandler.ForDatabase(cfg, options.DbPath(), options.CreateEmbedder)
                    .ExecuteAsync(arguments, CancellationToken.None).ConfigureAwait(false);
            }

            using var conn = SqliteConnection.Open(options.DbPath());
            var scope = ScopeDefault.Resolve(ScopeDefault.FromConfig(cfg));
            var local = new SqliteStore(conn, scope);
            var vectors = new VectorSearch(conn);
            var embedder = options.CreateEmbedder(cfg.Embedding);
            try
            {
                IStore store = local;
                CortexClient? cortex = null;
                SyncQueue? queue = null;
                if (ModeOf(cfg) == "cortex")
                {
                    // the change is queued here and goes out when a server next syncs
                    cortex = CortexClient.Create(cfg.Cortex.Value.Url, cfg.Cortex.Value.Pat);
                    queue = new SyncQueue(conn);
                    store = new RoutingStore(local, cortex, queue);
                }

                var pinnedMax = FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(cfg.Tiers.Pinned)
                    ? cfg.Tiers.Pinned.Value.MaxContentChars
                    : PinnedTierLimits.DefaultMaxContentChars;
                var hotMax = cfg.Tiers.Hot.MaxContentChars;
                IToolHandler handler = tool switch
                {
                    "memory_store" => new MemoryStoreHandler(store, embedder, vectors, scope, pinnedMax, hotMax),
                    "memory_update" => new MemoryUpdateHandler(store, embedder, vectors),
                    "memory_delete" => new MemoryDeleteHandler(store, vectors),
                    "memory_pin" => new MemoryPinHandler(store, vectors, embedder, new CompactionLog(conn), queue, hotMax),
                    "memory_unpin" => new MemoryUnpinHandler(store, vectors, embedder, new CompactionLog(conn), queue),
                    _ => new PanelSearchHandler(
                        embedder, new HybridSearch(vectors, new FtsSearch(conn), local, scope), cortex, scope),
                };
                return await handler.ExecuteAsync(arguments, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                (embedder as IDisposable)?.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // as the server words a failed tool call
            return ErrorTranslator.Translate(ex);
        }
    }

    private static string Refused(string reason) => "{\"state\":\"refused\",\"reason\":\"" + reason + "\"}";

    /// <summary>Null when the database may be written, else why not. Changes nothing.</summary>
    private static string? Gate(Core.Config.TotalRecallConfig cfg, PanelActOptions options)
    {
        switch (ModeOf(cfg))
        {
            case "postgres":
                return "postgres";
            // the server would have fallen back to the local store, which is not the one the person means
            case "cortex" when !FSharpOption<Core.Config.CortexConfig>.get_IsSome(cfg.Cortex):
                return "fallback";
            case "git" when GitSyncStartupCheck.Problem(
                FSharpOption<Core.Config.GitSyncConfig>.get_IsSome(cfg.GitSync)
                    ? cfg.GitSync.Value
                    : Core.Config.GitSyncSettings.defaults,
                OperatingSystem.IsWindows(), options.PathVariable) is not null:
                return "fallback";
        }

        var open = ReadOnlyDatabase.Open(options.DbPath(), TimeoutSeconds);
        if (open.Connection is null)
            return open.Unknown is null ? "noDatabase" : "locked";

        using var conn = open.Connection;
        if (SchemaVersion(conn) != MigrationRunner.LatestVersion)
            return "version";

        var stamp = EmbedderFingerprint.ReadStamp(new ReadOnlyMeta(conn));
        if (stamp is null)
            return "embedder";
        var embedder = options.CreateEmbedder(cfg.Embedding);
        try
        {
            return stamp == embedder.Descriptor ? null : "embedder";
        }
        finally
        {
            (embedder as IDisposable)?.Dispose();
        }
    }

    private static string ModeOf(Core.Config.TotalRecallConfig cfg)
    {
        var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
        return Core.SyncSetup.effectiveMode(
            storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
    }

    private static long SchemaVersion(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '_schema_version'";
        if (command.ExecuteScalar() is not (long and > 0))
            return 0;
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM _schema_version";
        return command.ExecuteScalar() is long version ? version : 0;
    }
}

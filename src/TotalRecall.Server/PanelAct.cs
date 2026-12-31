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
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;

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
            answer = Answer(await input.ReadToEndAsync().ConfigureAwait(false), options);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Console.Error, "panel act", ex);
            answer = Refused("failed");
        }
        output.WriteLine(answer);
        return 0;
    }

    private static string Answer(string text, PanelActOptions options)
    {
        if (!IsCheck(text))
            return Refused("badRequest");

        var cfg = options.LoadConfig();
        if (Gate(cfg, options) is { } reason)
            return Refused(reason);

        return "{\"state\":\"ready\",\"pinMaxChars\":"
            + cfg.Tiers.Hot.MaxContentChars.ToString(CultureInfo.InvariantCulture) + "}";
    }

    private static bool IsCheck(string text)
    {
        try
        {
            using var request = JsonDocument.Parse(text);
            return request.RootElement.ValueKind == JsonValueKind.Object
                && !request.RootElement.EnumerateObject().MoveNext();
        }
        catch (JsonException)
        {
            return false;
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

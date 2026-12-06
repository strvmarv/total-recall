// The production wiring of the git sync setup commands: reads the configuration and resolves the paths when a command
// runs, and turns a failure to do so into a LoadError the service reports (init, join and leave answer `failed`; status
// prints unknown for the facts that need it). Milestone 1b-iii part 2 (held deletions, D1): the review environment adds
// the embedder and the tier limits from the same configuration. The environment itself is built by
// `SyncEnvironmentFactory` in Infrastructure, which the MCP server uses too.

using System;
using System.IO;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

internal static class SyncSetupFactory
{
    /// <summary>Builds the environment; the caller disposes <paramref name="probe"/> when the command ends.</summary>
    public static SyncSetupEnvironment Create(Action<string> report, out PublicRepoProbe probe)
    {
        Read(out var cfg, out var loadError, out var dbPath, out var configPath);
        return SyncEnvironmentFactory.Create(cfg, loadError, dbPath, configPath, CliApp.CurrentVersion, report, pathVariable: null, out probe);
    }

    /// <summary>
    /// Builds the review environment over the setup environment of <see cref="Create"/>: the hot tier limit, the cap of a
    /// shown text (<c>tiers.pinned.max_content_chars</c>, else the pinned default) and an embedder created from the
    /// configuration on first use. When the configuration could not be read the limits are none and the pinned default,
    /// and the embedder throws the load error (the service answers <c>failed</c> on a load error before it embeds). The
    /// caller disposes <paramref name="probe"/> when the command ends.
    /// </summary>
    public static ReviewEnvironment CreateReview(Action<string> report, out PublicRepoProbe probe)
    {
        Read(out var cfg, out var loadError, out var dbPath, out var configPath);
        return SyncEnvironmentFactory.CreateReview(cfg, loadError, dbPath, configPath, CliApp.CurrentVersion, report, pathVariable: null, embedder: null, out probe);
    }

    /// <summary>The loaded configuration (null when it could not be read), the load error and the resolved paths.</summary>
    private static void Read(out Core.Config.TotalRecallConfig? config, out string? loadError, out string dbPath, out string configPath)
    {
        loadError = null;
        config = null;
        dbPath = Path.Combine(Path.GetTempPath(), "total-recall-unknown.db");
        configPath = Path.Combine(Path.GetTempPath(), "total-recall-unknown.toml");

        try
        {
            config = new ConfigLoader().LoadEffectiveConfig();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            loadError = $"the configuration could not be read: {ex.Message}";
        }

        try
        {
            dbPath = ConfigLoader.GetDbPath();
            configPath = Path.Combine(ConfigLoader.GetDataDir(), "config.toml");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            loadError ??= $"the database path could not be resolved: {ex.Message}";
        }
    }
}

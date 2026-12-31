// Builds the git sync setup environment (and the review environment over it) from an already loaded configuration. The
// CLI reads the configuration and resolves the paths itself; the MCP server passes the configuration it composed with.
// No I/O happens here: the probe, the user config file and the host identity are only constructed.

using System;
using System.Security.Cryptography;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Memory;

namespace TotalRecall.Infrastructure.GitSync;

public static class SyncEnvironmentFactory
{
    /// <summary>The embedder's error when no configuration and no load error were given.</summary>
    public const string NoConfigText = "the configuration was not loaded";

    /// <summary>Builds the setup environment; the caller disposes <paramref name="probe"/> when it is done.</summary>
    /// <param name="config">The loaded configuration, or null when it could not be read.</param>
    /// <param name="loadError">Why the configuration could not be read or the paths resolved; required when
    /// <paramref name="config"/> is null.</param>
    public static SyncSetupEnvironment Create(
        Core.Config.TotalRecallConfig? config,
        string? loadError,
        string databasePath,
        string configFilePath,
        string appVersion,
        Action<string> report,
        string? pathVariable,
        out PublicRepoProbe probe)
    {
        var settings = Core.Config.GitSyncSettings.defaults;
        var mode = "local";
        if (config is not null)
        {
            if (FSharpOption<Core.Config.GitSyncConfig>.get_IsSome(config.GitSync))
                settings = config.GitSync.Value;
            var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(config.Storage) ? config.Storage.Value : null;
            mode = SyncSetup.effectiveMode(storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
        }

        probe = new PublicRepoProbe();
        var caseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        return new SyncSetupEnvironment(
            databasePath,
            caseInsensitive,
            settings,
            mode,
            pathVariable,
            new GitProcess(),
            GitOptions: null,
            probe,
            new UserConfigFile(configFilePath),
            HostIdentity.ForCurrentMachine(databasePath),
            () => DateTimeOffset.UtcNow,
            RandomNumberGenerator.GetBytes,
            appVersion,
            report,
            Fault: null,
            Move: null,
            loadError,
            Gh: () => GhCli.TryCreate(pathVariable));
    }

    /// <summary>
    /// The review environment over <see cref="Create"/>: the hot tier limit, the cap of a shown text
    /// (<c>tiers.pinned.max_content_chars</c>, else the pinned default) and the embedder (the given one, else one created
    /// from the configuration on first use). With no configuration the limits are none and the pinned default, and the
    /// embedder throws the load error (<see cref="NoConfigText"/> when none was given).
    /// </summary>
    /// <param name="loadError">Required when <paramref name="config"/> is null (see <see cref="Create"/>).</param>
    public static ReviewEnvironment CreateReview(
        Core.Config.TotalRecallConfig? config,
        string? loadError,
        string databasePath,
        string configFilePath,
        string appVersion,
        Action<string> report,
        string? pathVariable,
        Func<IEmbedder>? embedder,
        out PublicRepoProbe probe)
    {
        var setup = Create(config, loadError, databasePath, configFilePath, appVersion, report, pathVariable, out probe);
        if (config is null)
            return new ReviewEnvironment(
                setup, () => throw new InvalidOperationException(loadError ?? NoConfigText), 0, PinnedTierLimits.DefaultMaxContentChars);
        var pinnedMax = FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(config.Tiers.Pinned)
            ? config.Tiers.Pinned.Value.MaxContentChars
            : PinnedTierLimits.DefaultMaxContentChars;
        return new ReviewEnvironment(
            setup, embedder ?? (() => EmbedderFactory.CreateFromConfig(config.Embedding)), config.Tiers.Hot.MaxContentChars, pinnedMax);
    }
}

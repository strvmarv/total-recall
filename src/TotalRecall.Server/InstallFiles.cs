// The engine loads some installed files late (the embedding model on the first embed, sqlite-vec on each new
// connection), so a plugin reinstall or update that removes its folder breaks a running session. This remembers
// which of those files existed at startup, so a failure after their removal can say to restart (#302).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TotalRecall.Server;

/// <summary>A snapshot of the engine's installed files, taken once at startup.</summary>
public sealed class InstallFiles
{
    public const string RestartMessage =
        "total-recall's installed files are gone (probably an update, reinstall or removal while this session " +
        "was running). Restart the session (or `total-recall ui`), then try again.";

    private static volatile InstallFiles _current = new(Array.Empty<string>());

    private readonly IReadOnlyList<string> _recorded;

    private InstallFiles(IReadOnlyList<string> recorded) => _recorded = recorded;

    /// <summary>Takes the process's snapshot. Call once, before the first tool call.</summary>
    public static void CaptureCurrent(string baseDirectory) => _current = Capture(baseDirectory);

    /// <summary>False until <see cref="CaptureCurrent"/> ran.</summary>
    public static bool CurrentAnyMissing() => _current.AnyMissing();

    /// <summary>
    /// Records which of the install's files exist under <paramref name="baseDirectory"/> now: a file that was never
    /// there (a dev build without bundled models) is not reported later. Never throws.
    /// </summary>
    public static InstallFiles Capture(string baseDirectory)
    {
        try
        {
            var candidates = new List<string>
            {
                Path.Combine(baseDirectory, "total-recall"),
                Path.Combine(baseDirectory, "total-recall.exe"),
            };
            candidates.AddRange(Directory.GetFiles(baseDirectory, "*onnxruntime*"));
            var runtimes = Path.Combine(baseDirectory, "runtimes");
            if (Directory.Exists(runtimes))
                candidates.AddRange(Directory.GetFiles(runtimes, "vec0.*"));
            if (FindModels(baseDirectory) is { } models)
            {
                candidates.Add(Path.Combine(models, "registry.json"));
                candidates.AddRange(Directory.GetDirectories(models).SelectMany(Directory.GetFiles));
            }

            // .verified is a cache the engine itself writes beside the model, not an installed file.
            return new InstallFiles(
                candidates.Where(f => File.Exists(f) && Path.GetFileName(f) != ".verified").ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new InstallFiles(Array.Empty<string>());
        }
    }

    // The same walk as EmbedderFactory's: the first models/registry.json at or above the engine folder.
    private static string? FindModels(string baseDirectory)
    {
        for (var dir = new DirectoryInfo(baseDirectory); dir is not null; dir = dir.Parent)
        {
            var models = Path.Combine(dir.FullName, "models");
            if (File.Exists(Path.Combine(models, "registry.json")))
                return models;
        }
        return null;
    }

    /// <summary>True when a file recorded at capture no longer exists.</summary>
    public bool AnyMissing() => _recorded.Any(f => !File.Exists(f));
}

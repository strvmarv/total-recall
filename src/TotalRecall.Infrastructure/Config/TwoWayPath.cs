using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TotalRecall.Infrastructure.Config;

/// <summary>
/// Finds a path that names two places. The system (and so SQLite) follows a symlink and then applies a following
/// <c>..</c>; .NET's file calls first collapse <c>..</c> in the text. Never on Windows, where both collapse first.
/// </summary>
internal static class TwoWayPath
{
    private const int MaxLinks = 40;

    /// <summary>The two places of <paramref name="path"/>, or null when it names one.</summary>
    public static (string Followed, string Collapsed)? Find(string path)
    {
        if (OperatingSystem.IsWindows() || !path.Split('/').Contains("..")) return null;

        var full = Path.IsPathRooted(path) ? path : Directory.GetCurrentDirectory() + "/" + path;
        var followed = Follow(full);
        var collapsed = Follow(Path.GetFullPath(full));
        if (followed is not null && string.Equals(followed, collapsed, StringComparison.Ordinal)) return null;
        return (followed ?? "a symlink loop", collapsed ?? "a symlink loop");
    }

    /// <summary>Walks <paramref name="path"/> as the system does; null for a symlink loop. A missing part is kept.</summary>
    private static string? Follow(string path)
    {
        var parts = new Stack<string>(path.Split('/').Reverse());
        var at = "/";
        var links = 0;
        while (parts.TryPop(out var part))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                at = Path.GetDirectoryName(at) ?? "/";
                continue;
            }

            var next = Path.Combine(at, part);
            var target = new FileInfo(next).LinkTarget;
            if (target is null)
            {
                at = Path.Combine(at, NameOnDisk(at, part));
                continue;
            }

            if (++links > MaxLinks) return null;
            if (Path.IsPathRooted(target)) at = "/";
            foreach (var t in target.Split('/').Reverse()) parts.Push(t);
        }
        return at;
    }

    /// <summary>
    /// The name of an existing entry as the directory holds it, so one directory typed in two cases (a disk that
    /// ignores case) compares equal. The typed name when there is no such entry or the directory cannot be listed.
    /// </summary>
    private static string NameOnDisk(string directory, string name)
    {
        if (!Path.Exists(Path.Combine(directory, name))) return name;
        try
        {
            var names = Directory.EnumerateFileSystemEntries(directory).Select(e => Path.GetFileName(e)!).ToList();
            return names.Contains(name, StringComparer.Ordinal)
                ? name
                : names.FirstOrDefault(n => string.Equals(n.Normalize(), name.Normalize(), StringComparison.OrdinalIgnoreCase)) ?? name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return name;
        }
    }

    /// <summary>Throws <see cref="SqliteDbPathException"/> when <paramref name="path"/> names two places.</summary>
    public static void Require(string path, string settingName)
    {
        if (Find(path) is { } places)
        {
            throw new SqliteDbPathException(
                $"{settingName} \"{path}\" names two different places: following its symlink gives {places.Followed}, " +
                $"collapsing \"..\" in the text gives {places.Collapsed}. Write the path without \"..\".");
        }
    }
}

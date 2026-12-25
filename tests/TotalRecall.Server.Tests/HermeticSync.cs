// tests/TotalRecall.Server.Tests/HermeticSync.cs
//
// The sync-on-read options that keep a composition-level test off the real Claude Code directory (spec 2026-11-24,
// section 3): no ancestors (so no marker is ever looked for) and no adapters (so the guess enumerates nothing). Every
// Server test that calls a transcript tool through a composition passes these through ArchivePassOptions.Sync, whether
// or not it also redirects HOME and CLAUDE_CONFIG_DIR (ServerTests_CallingTranscriptTools_AreHermetic checks it).
// The working directory is pinned to an empty folder outside any repository, so a test that runs with the pi host
// (spec 2026-11-27, section 5) never takes this repository's project as its default.

namespace TotalRecall.Server.Tests;

using System;
using System.IO;
using TotalRecall.Infrastructure.Transcripts;

internal static class HermeticSync
{
    private static readonly Lazy<string> OutsideAnyRepository = new(CreateWorkingDirectory);

    /// <summary>A sync that finds no current session: nothing is read from the real host directories.</summary>
    public static TranscriptSyncOptions Options { get; } =
        new(Ancestors: () => Array.Empty<int>(),
            Adapters: () => Array.Empty<ITranscriptAdapter>(),
            WorkingDirectory: () => OutsideAnyRepository.Value);

    /// <summary>One empty temporary directory per test process, removed when the process exits.</summary>
    private static string CreateWorkingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tr-hermetic-cwd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".git"), ""); // no repository, even when TMPDIR is inside one
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
        return dir;
    }
}

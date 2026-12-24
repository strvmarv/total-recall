using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// What <see cref="TranscriptStore.ResolveLocation(Config.TranscriptsSettings, string, out string?)"/> asks the disk
/// about two paths that differ only by case. A seam, so a case-insensitive disk can be tested on a case-sensitive one.
/// </summary>
internal sealed record DiskView(Func<string, bool> FileExists, Func<string, IEnumerable<string>> EntryNames)
{
    public static DiskView Real { get; } = new(
        File.Exists,
        directory => Directory.EnumerateFileSystemEntries(directory).Select(e => Path.GetFileName(e)));
}

using System;
using System.Collections.Generic;
using System.IO;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>The file helpers the transcript adapters share.</summary>
internal static class TranscriptFileIo
{
    /// <summary>Read-only, sharing every access so a host that is writing or rotating the file is never blocked.</summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);

    public static bool IsLink(FileSystemInfo info) =>
        info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>Empty, or only the ASCII white space a line can carry (a CR from CRLF, indentation).</summary>
    public static bool IsBlank(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b is not (0x20 or 0x09 or 0x0D or 0x0B or 0x0C)) return false;
        }
        return true;
    }

    /// <summary>The listing, materialised; empty when the directory cannot be read.</summary>
    public static IEnumerable<T> SafeList<T>(Func<IEnumerable<T>> list)
    {
        try
        {
            return new List<T>(list());
        }
        catch (IOException) { return Array.Empty<T>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<T>(); }
    }
}

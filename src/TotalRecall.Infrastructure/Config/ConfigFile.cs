using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Infrastructure.Config;

/// <summary>The two file operations <see cref="ConfigWriter"/> writes <c>config.toml</c> with.</summary>
internal static class ConfigFile
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>How long a rename is retried while Windows refuses it because a reader has the file open.</summary>
    private static readonly TimeSpan RenameWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Holds <c>&lt;path&gt;.lock</c> until disposed; the operating system releases it if the holder dies, and the file
    /// stays. As with <see cref="SyncLock"/>, a file system without locking excludes no one; the rename in
    /// <see cref="Replace"/> still keeps the file whole.
    /// </summary>
    public static IDisposable Lock(string path, TimeSpan wait)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (SyncLock.IsSharingViolation(e.HResult, OperatingSystem.IsWindows()))
            {
                if (clock.Elapsed >= wait)
                    throw new IOException($"{path} is being changed by another total-recall process: try again in a moment", e);
                Thread.Sleep(PollInterval);
            }
        }
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a temporary file beside <paramref name="path"/> and renames it over. A symlink
    /// stays a link (its target is replaced) and an existing file keeps its Unix mode, which may be what protects a
    /// connection string; one without write permission is refused.
    /// </summary>
    public static void Replace(string path, string text)
    {
        var target = new FileInfo(path).LinkTarget is null
            ? path
            : File.ResolveLinkTarget(path, returnFinalTarget: true)!.FullName;
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            mode = File.GetUnixFileMode(target);
            if ((mode & UnixFileMode.UserWrite) == 0) // the rename would go through; a write in place would not
                throw new UnauthorizedAccessException($"{path} is read-only");
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows() && mode is { } keep)
                File.SetUnixFileMode(temp, keep);
            Rename(temp, target);
        }
        finally
        {
            File.Delete(temp); // nothing to delete once the rename happened
        }
    }

    private static void Rename(string from, string to)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                && OperatingSystem.IsWindows() && clock.Elapsed < RenameWait)
            {
                Thread.Sleep(PollInterval);
            }
        }
    }
}

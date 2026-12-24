// Where `memory export --out` writes (#258). A file is replaced only after a whole export.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TotalRecall.Cli.Commands.Memory;

/// <summary>
/// The <c>--out</c> target. A regular (or new) file is written to a temporary file beside it, which
/// <see cref="Commit"/> renames over it; until then the target is untouched, and <see cref="Dispose"/>
/// or <see cref="Abandon"/> deletes the temporary file. A device, a pipe or anything under
/// <c>/dev/</c>, <c>/proc/</c> or <c>\\.\</c> is written directly.
/// Known limit: on Windows through the npm launcher, Ctrl+C kills the engine outright, so a temporary
/// file can stay (the existing target is untouched).
/// A replaced file keeps its mode bits, but not its group or its ACLs.
/// While blocked opening or writing a FIFO, the first Ctrl+C is not seen: a second one ends the process.
/// </summary>
internal sealed class ExportTarget : IDisposable
{
    private const int MaxLinks = 40;

    private readonly FileStream _stream;
    private readonly string _target;
    private readonly string? _temp;
    private bool _committed;

    private ExportTarget(FileStream stream, string target, string? temp)
    {
        _stream = stream;
        _target = target;
        _temp = temp;
        // Strict, as File.WriteAllText is.
        Writer = new StreamWriter(stream, new UTF8Encoding(false, true));
    }

    public TextWriter Writer { get; }

    /// <param name="beforeProbe">Test seam: runs after a link at <paramref name="path"/> was read.</param>
    public static ExportTarget Open(string path, Action? beforeProbe = null)
    {
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (IsDevicePath(full)) return Direct(path);
        var target = new FileInfo(full).LinkTarget is null ? full : ResolveLink(full);
        if (IsDevicePath(target)) return Direct(path);
        if (Directory.Exists(target)) throw new IOException($"'{path}' is a directory");

        beforeProbe?.Invoke();
        var probe = Probe(full);
        // The probe judged the link only if it is still there and still led to the file we would replace.
        if (target != full
            && (new FileInfo(full).LinkTarget is null || (probe is null && File.Exists(target))))
        {
            probe?.Dispose();
            throw new IOException($"'{path}' changed while it was being opened");
        }
        if (probe is not null)
        {
            // A FIFO blocks in the open until it is read, so keep this stream.
            if (!probe.CanSeek) return new ExportTarget(probe, target, temp: null);
            probe.Dispose();
        }

        var temp = TempName(target);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Delete,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new ExportTarget(new FileStream(temp, options), target, temp);
    }

    /// <summary>Puts the written export in place.</summary>
    public void Commit()
    {
        Writer.Flush();
        if (_temp is not null) _stream.Flush(flushToDisk: true);
        Writer.Dispose();
        if (_temp is not null)
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_temp, File.Exists(_target) ? File.GetUnixFileMode(_target) : NewFileMode());
            File.Move(_temp, _target, overwrite: true);
        }
        _committed = true;
    }

    /// <summary>
    /// Deletes the temporary file, leaving the target as it was. Safe to call twice and from another
    /// thread: the export runs it inside the first Ctrl+C, as a second one ends the process.
    /// </summary>
    public void Abandon()
    {
        if (_temp is null) return;
        try
        {
            File.Delete(_temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to do: the target is untouched either way.
        }
    }

    public void Dispose()
    {
        if (_committed) return;
        try
        {
            _stream.Dispose();
        }
        catch (IOException)
        {
            // The export has already failed; that error is the one to report.
        }
        Abandon();
    }

    // Opens the path as the person gave it, without truncating, so the kernel applies its own rules to any link
    // on it (Linux's fs.protected_symlinks refuses another user's link in /tmp), which reading the link here
    // would skip. It also refuses a file we may not write, which a rename would replace. Null: no file yet.
    private static FileStream? Probe(string full)
    {
        try
        {
            return new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static ExportTarget Direct(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), path, temp: null);

    private static bool IsDevicePath(string path) =>
        path.StartsWith("/dev/", StringComparison.Ordinal)
        || path.StartsWith("/proc/", StringComparison.Ordinal)
        || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    // Not built from the target's name, which may already be as long as a file name can be.
    private static string TempName(string target) =>
        Path.Combine(Path.GetDirectoryName(target)!, $".tr-export-{Path.GetRandomFileName()}.tmp");

    // What a file created here gets by default (the umask applied).
    private UnixFileMode NewFileMode()
    {
        var probe = TempName(_target);
        try
        {
            new FileStream(probe, FileMode.CreateNew, FileAccess.Write).Dispose();
            return OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(probe);
        }
        finally
        {
            File.Delete(probe);
        }
    }

    // The final target of a symlink (it may not exist), or the first device path on the way to it.
    private static string ResolveLink(string full)
    {
        if (OperatingSystem.IsWindows())
            return File.ResolveLinkTarget(full, returnFinalTarget: true)!.FullName;

        // File.ResolveLinkTarget applies a relative link to the path that led to it, which names the wrong
        // file when a directory on that path is itself a link. Walk the components as the kernel does.
        var pending = new Stack<string>(Components(full).Reverse());
        var resolved = "/";
        var links = 0;
        while (pending.TryPop(out var part))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (!Directory.Exists(resolved))
                    throw new IOException($"'{full}' leads through '{resolved}', which is not a directory");
                resolved = Path.GetDirectoryName(resolved) ?? "/";
                continue;
            }
            var next = Path.Combine(resolved, part);
            if (IsDevicePath(next)) return next;
            var link = new FileInfo(next).LinkTarget;
            if (link is null)
            {
                resolved = next;
                continue;
            }
            if (++links > MaxLinks) throw new IOException($"too many symbolic links at '{full}'");
            if (link.StartsWith('/')) resolved = "/";
            foreach (var c in Components(link).Reverse()) pending.Push(c);
        }
        return resolved;
    }

    private static string[] Components(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);
}

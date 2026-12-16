using System.Diagnostics;
using System.Runtime.CompilerServices;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// On macOS <c>/usr/bin/git</c> is a stub that finds the real git and starts it, which costs a few milliseconds per
/// process, and the git tests start tens of thousands. When that stub is the first <c>git</c> on this process's PATH, a
/// module initializer puts a prefix (<c>&lt;tmp&gt;/usr/bin/git</c>, a link to the real git, with <c>libexec</c>,
/// <c>share</c> and <c>etc</c> linked to the real prefix, because Apple's git finds its helpers at
/// <c>../libexec/git-core</c> relative to the binary as started) first on PATH. Anything else leaves PATH alone.
/// </summary>
internal static class RealGitPath
{
    private const string Stub = "/usr/bin/git";

    private static string _status = "git: not decided";
    private static string? _real;

    /// <summary>One line naming the git in use.</summary>
    internal static string Status => _status;

    /// <summary>The real git the prefix links to, or null when PATH was left alone.</summary>
    internal static string? Real => _real;

    /// <summary>
    /// The real git file to link, or null to leave PATH alone. <paramref name="xcrunGit"/> runs only when the first git on
    /// the PATH is exactly <c>/usr/bin/git</c>.
    /// </summary>
    internal static string? Decide(bool isMacOs, string? pathVariable, Func<string?> xcrunGit, Func<string, bool> fileExists)
    {
        if (!isMacOs || string.IsNullOrEmpty(pathVariable))
            return null;
        if (GitExecutable.TryFind(pathVariable, windows: false) != Stub)
            return null;
        var real = xcrunGit();
        if (real is null || real == Stub || !fileExists(real))
            return null;
        return real;
    }

    /// <summary>
    /// Removes the prefix. Each link is unlinked first (<see cref="File.Delete(string)"/> removes a link and never touches
    /// its target), and only then is the tree, which now holds no link, deleted. Best effort; never throws.
    /// </summary>
    internal static void Cleanup(string tmp)
    {
        try
        {
            if (!Directory.Exists(tmp))
                return;
        }
        catch
        {
            return;
        }
        var usr = Path.Combine(tmp, "usr");
        foreach (var link in new[] { Path.Combine(usr, "bin", "git"), Path.Combine(usr, "libexec"), Path.Combine(usr, "share"), Path.Combine(usr, "etc") })
        {
            try
            {
                File.Delete(link);
                // a directory link that File.Delete left (Windows): remove the link itself, never the contents
                if (Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null)
                    Directory.Delete(link, false);
            }
            catch
            {
            }
        }
        try
        {
            Directory.Delete(tmp, true);
        }
        catch
        {
        }
    }

#pragma warning disable CA2255 // a test assembly: the module initializer is the point
    [ModuleInitializer]
    internal static void Apply()
#pragma warning restore CA2255
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            var real = Decide(OperatingSystem.IsMacOS(), path, XcrunFindGit, File.Exists);
            if (real is null)
            {
                _status = LeftAlone(path);
                return;
            }
            Link(real, path!);
        }
        catch (Exception e)
        {
            _status = "git: " + (GitExecutable.TryFind() ?? "none") + " (left alone: " + e.GetType().Name + ")";
        }
    }

    private static string LeftAlone(string? path)
    {
        var first = GitExecutable.TryFind() ?? "none";
        string why;
        if (!OperatingSystem.IsMacOS())
            why = "not macOS";
        else if (string.IsNullOrEmpty(path))
            why = "PATH is empty";
        else if (first != Stub)
            why = "the first git is not " + Stub;
        else
            why = "xcrun gave no usable real git";
        return $"git: {first} (left alone: {why})";
    }

    private static void Link(string real, string path)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "tr-realgit-" + Guid.NewGuid().ToString("N"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup(tmp);
        var bin = Path.Combine(tmp, "usr", "bin");
        try
        {
            Directory.CreateDirectory(bin);
            var link = Path.Combine(bin, "git");
            File.CreateSymbolicLink(link, real);
            var realPrefix = Path.GetDirectoryName(Path.GetDirectoryName(real))!;
            foreach (var name in new[] { "libexec", "share", "etc" })
            {
                var target = Path.Combine(realPrefix, name);
                if (Directory.Exists(target))
                    Directory.CreateSymbolicLink(Path.Combine(tmp, "usr", name), target);
            }

            var version = Capture(link, "--version");
            if (version is null)
                throw new InvalidOperationException("--version failed");
            var exec = Capture(link, "--exec-path")?.Trim();
            if (string.IsNullOrEmpty(exec) || !Directory.Exists(exec) || !Directory.EnumerateFileSystemEntries(exec).Any())
                throw new InvalidOperationException("--exec-path is not a usable directory");

            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);
            _real = real;
            _status = $"git: {link} -> {real}";
        }
        catch (Exception e)
        {
            Cleanup(tmp);
            _status = $"git: {GitExecutable.TryFind() ?? "none"} (left alone: {e.Message})";
        }
    }

    private static string? XcrunFindGit() => Capture("xcrun", "--find", "git")?.Trim() is { Length: > 0 } s ? s : null;

    /// <summary>Standard output of a program that exits 0 within 3 s; null otherwise or on any exception.</summary>
    private static string? Capture(string file, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                info.ArgumentList.Add(a);
            using var process = Process.Start(info);
            if (process is null)
                return null;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                }
                return null;
            }
            process.WaitForExit();
            return process.ExitCode == 0 ? stdout.Result : null;
        }
        catch
        {
            return null;
        }
    }
}

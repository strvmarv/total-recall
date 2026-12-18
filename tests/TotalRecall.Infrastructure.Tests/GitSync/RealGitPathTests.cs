using TotalRecall.Infrastructure.GitSync;
using Xunit;
using Xunit.Abstractions;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>A fact that runs only where <c>/usr/bin/git</c> exists, so the literal PATH it uses finds that git first.</summary>
internal sealed class StubGitFactAttribute : FactAttribute
{
    public StubGitFactAttribute()
    {
        if (!File.Exists("/usr/bin/git"))
            Skip = "no /usr/bin/git on this machine";
    }
}

/// <summary>The report of which git the run uses; its name carries the per-run prefix, so it always differs in a test listing.</summary>
internal sealed class ActiveGitFactAttribute : FactAttribute
{
    public ActiveGitFactAttribute()
    {
        DisplayName = "ActiveGit [" + RealGitPath.Status + "]";
        // Outside the opt-in, and no `git --version` at discovery: only a missing git skips it.
        if (GitExecutable.TryFind() is null)
            Skip = "git is not on the PATH";
    }
}

/// <summary>
/// Always skipped, never gated and starts no git: the default console output prints the name of a skipped test but not
/// of a passing one, so this is how a reader of an ordinary run sees which git was active.
/// </summary>
internal sealed class GitInUseFactAttribute : FactAttribute
{
    public GitInUseFactAttribute()
    {
        DisplayName = "git in use [" + RealGitPath.Status + "]";
        Skip = "names the git in use; skipped on purpose so that its name is printed at the default log level";
    }
}

/// <summary>Runs only when the module initializer put the real git first.</summary>
internal sealed class RealGitActiveFactAttribute : FactAttribute
{
    public RealGitActiveFactAttribute()
    {
        if (!RealGitPath.Status.Contains("->", StringComparison.Ordinal))
            Skip = "the real git is not first on the PATH here (" + RealGitPath.Status + ")";
    }
}

public sealed class RealGitPathTests(ITestOutputHelper output)
{
    private const string MacPath = "/usr/bin:/Library/Developer/CommandLineTools/usr/bin";
    private const string RealGit = "/Library/Developer/CommandLineTools/usr/bin/git";

    [StubGitFact]
    public void Stub_First_OnMac_ReturnsTheRealGit() =>
        Assert.Equal(RealGit, RealGitPath.Decide(true, MacPath, () => RealGit, _ => true));

    [Fact]
    public void Xcrun_IsNotRun_WhenAnotherGitIsFirst()
    {
        using var first = new TempGitDirectory();
        using var second = new TempGitDirectory();
        var path = first.Path + Path.PathSeparator + second.Path;
        var result = RealGitPath.Decide(true, path, () => throw new InvalidOperationException("xcrun must not run"), _ => true);
        Assert.Null(result);
    }

    [Fact]
    public void OtherGitFirst_ReturnsNull()
    {
        using var first = new TempGitDirectory();
        using var second = new TempGitDirectory();
        var path = first.Path + Path.PathSeparator + second.Path;
        Assert.NotEqual("/usr/bin/git", GitExecutable.TryFind(path, windows: false));
        Assert.Null(RealGitPath.Decide(true, path, () => RealGit, _ => true));
    }

    [Fact]
    public void NotMac_ReturnsNull() =>
        Assert.Null(RealGitPath.Decide(false, MacPath, () => RealGit, _ => true));

    [StubGitFact]
    public void XcrunFailed_ReturnsNull() =>
        Assert.Null(RealGitPath.Decide(true, MacPath, () => null, _ => true));

    [StubGitFact]
    public void XcrunPointsAtTheStub_ReturnsNull() =>
        Assert.Null(RealGitPath.Decide(true, MacPath, () => "/usr/bin/git", _ => true));

    [StubGitFact]
    public void XcrunFileMissing_ReturnsNull() =>
        Assert.Null(RealGitPath.Decide(true, MacPath, () => RealGit, _ => false));

    [Fact]
    public void EmptyPath_ReturnsNull()
    {
        Assert.Null(RealGitPath.Decide(true, "", () => RealGit, _ => true));
        Assert.Null(RealGitPath.Decide(true, null, () => RealGit, _ => true));
    }

    [ShFact]
    public void Cleanup_RemovesThePrefix_AndLeavesTheLinkTargets()
    {
        var root = Path.Combine(Path.GetTempPath(), "tr-realgit-test-" + Guid.NewGuid().ToString("N"));
        var sentinel = Path.Combine(Path.GetTempPath(), "tr-realgit-sentinel-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(sentinel, "keep.txt");
        var sub = Path.Combine(sentinel, "sub");
        try
        {
            Directory.CreateDirectory(sub);
            File.WriteAllText(file, "keep");
            File.SetAttributes(file, FileAttributes.ReadOnly);

            Directory.CreateDirectory(Path.Combine(root, "usr", "bin"));
            File.CreateSymbolicLink(Path.Combine(root, "usr", "bin", "git"), file);
            foreach (var name in new[] { "libexec", "share", "etc" })
                Directory.CreateSymbolicLink(Path.Combine(root, "usr", name), sentinel);

            RealGitPath.Cleanup(root);

            Assert.False(Directory.Exists(root));
            Assert.True(Directory.Exists(sentinel));
            Assert.True(File.Exists(file));
            Assert.True((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0);
            Assert.True(Directory.Exists(sub));
            Assert.Equal("keep", File.ReadAllText(file));
        }
        finally
        {
            if (File.Exists(file))
                File.SetAttributes(file, FileAttributes.Normal);
            if (Directory.Exists(root))
                RealGitPath.Cleanup(root);
            if (Directory.Exists(sentinel))
                Directory.Delete(sentinel, true);
        }
    }

    [Fact]
    public void GitInUse_IsAlwaysSkipped_AndNamesTheGit()
    {
        var attribute = new GitInUseFactAttribute();
        Assert.False(string.IsNullOrEmpty(attribute.Skip));
        Assert.Contains(RealGitPath.Status, attribute.DisplayName, StringComparison.Ordinal);
    }

    [GitInUseFact]
    public void GitInUse()
    {
        // Never runs: it is skipped so that its name, which carries the git in use, is printed at the default log level.
    }

    [ActiveGitFact]
    public void ActiveGit_ReportsWhichGitIsFirst()
    {
        output.WriteLine(RealGitPath.Status);
        var git = GitExecutable.TryFind();
        output.WriteLine("first git on PATH: " + git);
        Assert.NotNull(git);
    }

    [RealGitActiveFact]
    public void OnAMacWithTheStub_TheFirstGitIsTheRealOne()
    {
        var found = GitExecutable.TryFind();
        Assert.NotNull(found);
        Assert.StartsWith(Path.GetTempPath(), found, StringComparison.Ordinal);
        Assert.Contains("tr-realgit-", found, StringComparison.Ordinal);

        using var env = new GitTestEnvironment();
        env.WriteGitConfig("[user]\n    name = Test\n    email = test@example.com\n[commit]\n    gpgsign = false\n");

        var foundVersion = env.RunGit(env.Root, "--version");
        var (code, realVersion, _) = Run(RealGitPath.Real!, "--version");
        Assert.Equal(0, code);
        Assert.Equal(realVersion, foundVersion);

        var source = Path.Combine(env.Root, "source");
        var clone = Path.Combine(env.Root, "clone");
        Directory.CreateDirectory(source);
        env.RunGit(source, "init", "-b", "main");
        File.WriteAllText(Path.Combine(source, "one.txt"), "one\n");
        env.RunGit(source, "add", "one.txt");
        env.RunGit(source, "commit", "-m", "one");
        env.RunGit(env.Root, "clone", source, clone);
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(clone, "one.txt")));
    }

    private static (int Code, string Output, string Error) Run(string file, params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            info.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(info)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, o.Result, e.Result);
    }

    /// <summary>A directory holding an empty file named <c>git</c>.</summary>
    private sealed class TempGitDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tr-fakegit-" + Guid.NewGuid().ToString("N"));

        public TempGitDirectory()
        {
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "git"), "");
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}

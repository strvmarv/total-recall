using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

public sealed class GitSyncStartupCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-startupcheck-" + Guid.NewGuid().ToString("N"));

    public GitSyncStartupCheckTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string? Problem(string? remote, string? branch = null) =>
        GitSyncStartupCheck.Problem(GuardSettings.For(remote, branch), windows: false, _root);

    [Fact]
    public void Problem_NoRemote_IsStartupText() =>
        Assert.Equal("[git_sync] remote is not set or is not a usable repository address", Problem(null));

    [Fact]
    public void Problem_RefusedRemote_StartsWithPrefixAndHidesAddress()
    {
        var problem = Problem("ext://someone:hunter2secret@host/repo")!;

        Assert.StartsWith("[git_sync] remote: ", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2secret", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Problem_NoBranch_IsStartupText() =>
        Assert.Equal("[git_sync] branch is not a usable branch name", Problem("https://host/o/r", "HEAD"));

    [Fact]
    public void Problem_NoGit_IsStartupText() =>
        Assert.Equal("no git executable was found on the PATH", Problem("https://host/o/r"));

    [Fact]
    public void Problem_UsableSettingsAndAGitFile_IsNull()
    {
        File.WriteAllText(Path.Combine(_root, OperatingSystem.IsWindows() ? "git.exe" : "git"), "");

        Assert.Null(Problem("https://host/o/r"));
    }
}

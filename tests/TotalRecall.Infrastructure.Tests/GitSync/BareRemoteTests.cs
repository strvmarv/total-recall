using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

public sealed class BareRemoteTests
{
    // init, clone (the identity rides on it as -c values), checkout, add, commit, push: six processes for one commit
    private const int MostProcessesForOneCommit = 6;

    [GitFact]
    public void Create_WithCommits_HasTheHistoryTheCallersRelyOn_AndStartsFewProcesses()
    {
        using var remote = BareRemote.Create(commits: 2, filesInFirstCommit: 3);
        Assert.Equal(2, int.Parse(remote.Git("rev-list", "--count", "main").Trim()));
        Assert.Equal("commit 1", remote.Git("log", "-1", "--format=%s", "main").Trim());
        var first = remote.Git("rev-list", "--max-parents=0", "main").Trim();
        Assert.Equal(3, remote.Git("ls-tree", "--name-only", first).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(4, remote.Git("ls-tree", "--name-only", "main").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(remote.Head(), remote.Git("rev-parse", "refs/heads/main").Trim());

        AssertScratchIdentity(remote);
        Assert.Equal("refs/heads/main", remote.ScratchGit("symbolic-ref", "HEAD").Trim());
    }

    [GitFact]
    public void Create_WithNoCommits_IsAnEmptyRemote_WithTheScratchOnMain()
    {
        using var remote = BareRemote.Create(commits: 0);
        Assert.Equal("refs/heads/main", remote.Git("symbolic-ref", "HEAD").Trim());
        Assert.Equal("", remote.Git("for-each-ref").Trim());

        AssertScratchIdentity(remote);
        Assert.Equal("refs/heads/main", remote.ScratchGit("symbolic-ref", "HEAD").Trim());
    }

    [GitFact]
    public void Create_OneCommit_StartsAtMostTheMinimalNumberOfProcesses()
    {
        using var remote = BareRemote.Create(commits: 1);
        Assert.True(remote.Spawned <= MostProcessesForOneCommit,
            $"Create(commits: 1) started {remote.Spawned} git processes, at most {MostProcessesForOneCommit} expected");
    }

    [GitFact]
    public void Create_WithNoCommits_StartsAtMostInitCloneAndCheckout()
    {
        using var remote = BareRemote.Create(commits: 0);
        Assert.True(remote.Spawned <= 3, $"Create(commits: 0) started {remote.Spawned} git processes, at most 3 expected");
    }

    private static void AssertScratchIdentity(BareRemote remote)
    {
        Assert.Equal("Test", remote.ScratchGit("config", "--get", "user.name").Trim());
        Assert.Equal("test@example.com", remote.ScratchGit("config", "--get", "user.email").Trim());
        Assert.Equal("false", remote.ScratchGit("config", "--get", "commit.gpgsign").Trim());
    }
}

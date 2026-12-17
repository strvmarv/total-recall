using System.Text;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// <see cref="PlumbingRepo"/> batches its blob writes and index updates (#213). These tests pin the process count and
/// that the committed tree and the repository's real index are what the one-process-per-entry version produced.
/// </summary>
public sealed class PlumbingRepoBatchTests
{
    [GitFact]
    public void Commit_OfFiftyFiles_StartsAConstantNumberOfProcesses()
    {
        using var repo = new PlumbingRepo();
        var start = repo.Env.Spawned;
        for (var i = 0; i < 50; i++)
            repo.Add("100644", repo.Blob(Encoding.UTF8.GetBytes($"file {i}\n")), $"dir/file-{i}.txt");

        var before = repo.Env.Spawned;
        repo.Commit("fifty");
        var started = repo.Env.Spawned - before;

        Assert.True(started <= 6, $"Commit of 50 files started {started} git processes");
        Assert.True(repo.Env.Spawned - start <= 6, $"staging and committing 50 files started {repo.Env.Spawned - start} git processes");
        Assert.Equal(50, repo.Git("ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [GitFact]
    public void Blob_ReturnsGitsOwnSha()
    {
        using var repo = new PlumbingRepo();
        byte[] content = [(byte)'a', 0, (byte)'\r', (byte)'\n', 0xFF, (byte)'z'];
        var reference = Path.Combine(repo.Env.Root, "reference.bin");
        File.WriteAllBytes(reference, content);

        Assert.Equal(repo.Env.RunGit(repo.WorkDir, "hash-object", reference).Trim(), repo.Blob(content));
        Assert.Equal("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", repo.Blob([])); // the well-known empty blob
    }

    [GitFact]
    public void TheCommittedTree_HoldsEveryMode()
    {
        using var repo = new PlumbingRepo();
        var normal = repo.Blob(Encoding.UTF8.GetBytes("plain\n"));
        var script = repo.Blob(Encoding.UTF8.GetBytes("#!/bin/sh\n"));
        var link = repo.Blob(Encoding.UTF8.GetBytes("../../etc/passwd"));
        var gitlink = new string('7', 40);
        var big = repo.Blob(new byte[1_048_577]);
        repo.Add("100644", normal, "a/normal.txt");
        repo.Add("100755", script, "a/run.sh");
        repo.Add("120000", link, "a/link");
        repo.Add("160000", gitlink, "a/sub");
        repo.Add("100644", big, "a/big.bin");
        repo.Commit("modes");

        var expected = new[]
        {
            $"100644 blob {normal}\ta/normal.txt",
            $"100755 blob {script}\ta/run.sh",
            $"120000 blob {link}\ta/link",
            $"160000 commit {gitlink}\ta/sub",
            $"100644 blob {big}\ta/big.bin",
        }.Order(StringComparer.Ordinal).ToArray();

        var tree = repo.Git("ls-tree", "-r", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, tree);

        var staged = repo.Git("ls-files", "-s").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t')[0].Split(' ') is [var mode, var sha, "0"] ? $"{mode} {sha}\t{l.Split('\t')[1]}" : l)
            .Order(StringComparer.Ordinal).ToArray();
        var fromTree = expected.Select(l => { var t = l.Split('\t'); var p = t[0].Split(' '); return $"{p[0]} {p[2]}\t{t[1]}"; }).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(fromTree, staged);
    }

    [GitFact]
    public void Remove_DropsTheEntryInTheNextCommit()
    {
        using var repo = new PlumbingRepo();
        var sha = repo.Blob(Encoding.UTF8.GetBytes("x"));
        repo.Add("100644", sha, "keep.txt");
        repo.Add("100644", sha, "drop.txt");
        repo.Commit("two");
        repo.Remove("drop.txt");
        repo.Commit("one");

        Assert.Equal(["keep.txt"], repo.Git("ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["keep.txt", "drop.txt"], repo.Git("ls-tree", "-r", "--name-only", "HEAD~1").Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).Reverse().ToArray());
    }

    [GitFact]
    public void ABlobNeverCommitted_IsStillThere_AfterAGitCall()
    {
        using var repo = new PlumbingRepo();
        var sha = repo.Blob(Encoding.UTF8.GetBytes("never committed"));

        // Git throws on a non-zero exit, so this is the exit-0 check of `cat-file -e`
        repo.Git("cat-file", "-e", sha);
        Assert.Equal("never committed", repo.Git("cat-file", "-p", sha));
    }

    [GitFact]
    public void TheIndexStaysReal_AfterABatchedCommit()
    {
        using var repo = new PlumbingRepo();
        var sha = repo.Blob(Encoding.UTF8.GetBytes("one"));
        repo.Add("100644", sha, "one.txt");
        var first = repo.Commit("first");
        var firstTree = repo.Git("rev-parse", first + "^{tree}").Trim();

        Assert.Equal(firstTree, repo.Git("write-tree").Trim());

        repo.Git("read-tree", first);
        repo.Add("100644", repo.Blob(Encoding.UTF8.GetBytes("two")), "two.txt");
        var second = repo.Commit("second");

        Assert.Equal(first, repo.Git("rev-parse", second + "^").Trim());
        Assert.Equal(["one.txt", "two.txt"], repo.Git("ls-tree", "-r", "--name-only", second).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static (string A, string B) TwoCommits(PlumbingRepo repo)
    {
        repo.Add("100644", repo.Blob(Encoding.UTF8.GetBytes("a")), "a.txt");
        var a = repo.Commit("A");
        repo.Add("100644", repo.Blob(Encoding.UTF8.GetBytes("b")), "b.txt");
        var b = repo.Commit("B");
        return (a, b);
    }

    [GitFact]
    public void ARefMovedThroughGit_MakesTheNextCommitUseTheRealHead()
    {
        using var repo = new PlumbingRepo();
        var (a, b) = TwoCommits(repo);
        Assert.NotEqual(a, b);

        repo.Git("update-ref", "refs/heads/main", a);
        repo.Git("read-tree", a);
        repo.Add("100644", repo.Blob(Encoding.UTF8.GetBytes("c")), "c.txt");
        var c = repo.Commit("C");

        Assert.Equal(a, repo.Git("rev-parse", c + "^").Trim());
        Assert.Equal(["a.txt", "c.txt"], repo.Git("ls-tree", "-r", "--name-only", c).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [GitFact]
    public void ARefMovedThroughTheWorkDirGetter_MakesTheNextCommitUseTheRealHead()
    {
        using var repo = new PlumbingRepo();
        var (a, b) = TwoCommits(repo);
        Assert.NotEqual(a, b);

        repo.Env.RunGit(repo.WorkDir, "update-ref", "refs/heads/main", a);
        repo.Env.RunGit(repo.WorkDir, "read-tree", a);
        repo.Add("100644", repo.Blob(Encoding.UTF8.GetBytes("c")), "c.txt");
        var c = repo.Commit("C");

        Assert.Equal(a, repo.Env.RunGit(repo.WorkDir, "rev-parse", c + "^").Trim());
        Assert.Equal(["a.txt", "c.txt"], repo.Env.RunGit(repo.WorkDir, "ls-tree", "-r", "--name-only", c).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [GitFact]
    public void PendingIndexChanges_AreAppliedInTheOrderTheyWereMade()
    {
        using var repo = new PlumbingRepo();
        var first = repo.Blob(Encoding.UTF8.GetBytes("first"));
        var second = repo.Blob(Encoding.UTF8.GetBytes("second"));

        repo.Add("100644", first, "p.txt");
        repo.Remove("p.txt");
        repo.Add("100644", second, "p.txt");
        repo.Remove("never.txt"); // never added: no error, and no entry
        var commit = repo.Commit("ordered");

        Assert.Equal([$"100644 blob {second}\tp.txt"], repo.Git("ls-tree", "-r", commit).Split('\n', StringSplitOptions.RemoveEmptyEntries));

        // a removal after a commit, then an add of the same path again
        repo.Remove("p.txt");
        var removed = repo.Commit("removed");
        Assert.Empty(repo.Git("ls-tree", "-r", removed).Split('\n', StringSplitOptions.RemoveEmptyEntries));

        var third = repo.Blob(Encoding.UTF8.GetBytes("third"));
        repo.Add("100644", third, "p.txt");
        var again = repo.Commit("again");
        Assert.Equal([$"100644 blob {third}\tp.txt"], repo.Git("ls-tree", "-r", again).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(removed, repo.Git("rev-parse", again + "^").Trim());
    }

    [GitFact]
    public void AnInvalidPath_FailsTheFlush_NamingThePath_NotSilentlyDropped()
    {
        // git skips such a path with `Ignoring path` and exits 0 under --index-info; the old per-entry
        // --cacheinfo died, and a test must not pass because its entry vanished
        using var repo = new PlumbingRepo();
        var sha = repo.Blob(Encoding.UTF8.GetBytes("x"));
        repo.Add("100644", sha, ".git/config");

        var viaGit = Assert.Throws<InvalidOperationException>(() => repo.Git("rev-parse", "--git-dir"));
        Assert.Contains(".git/config", viaGit.Message);

        repo.Add("100644", sha, "a/../b");
        var viaCommit = Assert.Throws<InvalidOperationException>(() => repo.Commit("invalid"));
        Assert.Contains("a/../b", viaCommit.Message);
    }
}

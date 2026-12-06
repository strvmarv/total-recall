// tests/TotalRecall.Server.Tests/GitSyncSchedulerIsolationTests.cs
//
// Git sync milestone 2 part 1, D11 and D12: the git sync timer exists only in the exact `git` mode of the sqlite
// composition and runs only in the MCP server. `ui` reaches OpenProduction too and builds a scheduler it never starts,
// so the start site is the protection: Program.RunServeAsync calls Start and nothing else does. Source scans in the
// style of ArchivePassIsolationTests.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

public sealed class GitSyncSchedulerIsolationTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "TotalRecall.Host", "Program.cs")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IEnumerable<string> Sources(string dir) =>
        Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    private static string Rel(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private static string Slice(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"missing '{from}'");
        var end = text.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"missing '{to}' after '{from}'");
        return text.Substring(start, end - start);
    }

    private static string OpenSqliteSlice(string root)
    {
        var composition = File.ReadAllText(Path.Combine(root, "src", "TotalRecall.Server", "ServerComposition.cs"));
        return Slice(composition, "private static ServerCompositionHandles OpenSqlite(", "/// The per-call context of <c>transcript_search</c>");
    }

    [Fact]
    public void TheTimer_IsStartedOnlyInRunServeAsync()
    {
        const string start = "GitSync?.Start(";
        var root = RepoRoot();
        var files = Sources(Path.Combine(root, "src"))
            .Where(f => File.ReadAllText(f).Contains(start, StringComparison.Ordinal))
            .Select(f => Rel(root, f))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "src/TotalRecall.Host/Program.cs" }, files);
        var program = File.ReadAllText(Path.Combine(root, "src", "TotalRecall.Host", "Program.cs"));
        Assert.Single(Regex.Matches(program, Regex.Escape(start)));
        var serve = Slice(program, "private static async Task<int> RunServeAsync()", "private static async Task<int> RunUiAsync(");
        Assert.Contains(start, serve);
    }

    [Fact]
    public void TheScheduler_IsBuiltOnlyInOpenSqlite()
    {
        var root = RepoRoot();
        var construct = new Regex(@"new\s+(?:[A-Za-z_][\w.]*\.)?GitSyncScheduler\s*\(");
        var sites = Sources(Path.Combine(root, "src"))
            .SelectMany(f => construct.Matches(File.ReadAllText(f)).Select(_ => Rel(root, f)))
            .ToArray();

        Assert.Equal(new[] { "src/TotalRecall.Server/ServerComposition.cs" }, sites);
        Assert.Single(construct.Matches(OpenSqliteSlice(root)));
    }

    [Fact]
    public void TheRunner_IsBuiltOnlyThereAndBySyncNow()
    {
        var root = RepoRoot();
        var construct = new Regex(@"new\s+(?:[A-Za-z_][\w.]*\.)?GitSyncRunner\s*\(");
        var sites = Sources(Path.Combine(root, "src"))
            .SelectMany(f => construct.Matches(File.ReadAllText(f)).Select(_ => Rel(root, f)))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs", "src/TotalRecall.Server/ServerComposition.cs" },
            sites);
        Assert.Single(construct.Matches(OpenSqliteSlice(root)));
    }

    [Fact]
    public void NeitherTheWebUiNorTheCliNamesTheScheduler()
    {
        var root = RepoRoot();
        // `.GitSync` the handles' property (handles.GitSync?.Start, ...), not the Infrastructure.GitSync namespace
        var property = new Regex(@"(?<!Infrastructure)\.GitSync\b");
        foreach (var dir in new[] { "TotalRecall.Web", "TotalRecall.Cli" })
        {
            foreach (var file in Sources(Path.Combine(root, "src", dir)))
            {
                var text = File.ReadAllText(file);
                Assert.False(
                    text.Contains("GitSyncScheduler", StringComparison.Ordinal),
                    $"{Rel(root, file)} names GitSyncScheduler");
                Assert.False(property.IsMatch(text), $"{Rel(root, file)} reads the handles' GitSync");
            }
        }
    }
}

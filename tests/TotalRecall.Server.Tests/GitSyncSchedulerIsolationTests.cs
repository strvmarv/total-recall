// tests/TotalRecall.Server.Tests/GitSyncSchedulerIsolationTests.cs
//
// Git sync milestone 2 part 1, D11 and D12, and #354: the git sync timer runs only in the MCP server. `ui` reaches
// OpenProduction too and builds a follower and scheduler it never starts, so the start sites are the protection:
// the follower starts the schedulers, and the follower is itself started only in Program.RunServeAsync. Source scans
// in the style of ArchivePassIsolationTests.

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

    // `.Start(` on the handles' property, whatever sits between (`GitSync?.Start(`, `GitSync!.Start(`, `GitSync.Start(`)
    private static readonly Regex DirectStart = new(@"\bGitSync\W*\.Start\s*\(");

    // a variable, field or parameter typed as the scheduler (`IGitSyncScheduler? s`, `GitSyncScheduler s`; not `GitSyncSchedulerRun`)
    private static readonly Regex TypedAlias = new(@"\b(?:I?GitSyncScheduler|GitSyncFollower)\??\s+(?<name>[A-Za-z_]\w*)");

    // a variable assigned from the handles' property or a new scheduler (`var s = handles.GitSync;`, `s = new GitSyncScheduler(`)
    private static readonly Regex AssignedAlias = new(
        @"\b(?<name>[A-Za-z_]\w*)\s*=\s*(?:[^;=]*\.GitSync\b(?!\w)|new\s+(?:[A-Za-z_][\w.]*\.)?(?:I?GitSyncScheduler|GitSyncFollower)\s*\()");

    /// <summary>The offsets of every call of <c>Start</c> on the scheduler in <paramref name="text"/>: on the handles' property or on a local alias.</summary>
    internal static IReadOnlyList<int> StartSites(string text)
    {
        var sites = DirectStart.Matches(text).Select(m => m.Index).ToList();
        var names = TypedAlias.Matches(text).Concat(AssignedAlias.Matches(text))
            .Select(m => m.Groups["name"].Value)
            .Where(n => n != "GitSync")
            .Distinct(StringComparer.Ordinal);
        foreach (var name in names)
            sites.AddRange(new Regex($@"\b{Regex.Escape(name)}\W*\.Start\s*\(").Matches(text).Select(m => m.Index));
        return sites.Distinct().OrderBy(i => i).ToList();
    }

    [Fact]
    public void TheTimer_IsStartedOnlyInRunServeAsync()
    {
        var root = RepoRoot();
        var sites = Sources(Path.Combine(root, "src"))
            .SelectMany(f => StartSites(File.ReadAllText(f)).Select(_ => Rel(root, f)))
            .ToArray();

        // the follower starts the timer it holds, and is itself started only as handles.GitSync in RunServeAsync
        Assert.Equal(
            new[] { "src/TotalRecall.Host/Program.cs", "src/TotalRecall.Infrastructure/GitSync/GitSyncFollower.cs" },
            sites.Distinct().OrderBy(f => f, StringComparer.Ordinal));
        Assert.Single(sites, f => f == "src/TotalRecall.Host/Program.cs");
        var program = File.ReadAllText(Path.Combine(root, "src", "TotalRecall.Host", "Program.cs"));
        var serve = Slice(program, "private static async Task<int> RunServeAsync()", "private static async Task<int> RunUiAsync(");
        Assert.Single(StartSites(serve));
        Assert.Contains("handles.GitSync?.Start()", serve, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFollower_IsBuiltOnlyInOpenSqlite()
    {
        var root = RepoRoot();
        var construct = new Regex(@"new\s+(?:[A-Za-z_][\w.]*\.)?GitSyncFollower\s*\(");
        var sites = Sources(Path.Combine(root, "src"))
            .SelectMany(f => construct.Matches(File.ReadAllText(f)).Select(_ => Rel(root, f)))
            .ToArray();

        Assert.Equal(new[] { "src/TotalRecall.Server/ServerComposition.cs" }, sites);
        Assert.Single(construct.Matches(OpenSqliteSlice(root)));
    }

    [Theory]
    [InlineData("gitSync = handles.GitSync?.Start();")]
    [InlineData("gitSync = handles.GitSync!.Start();")]
    [InlineData("gitSync = handles.GitSync.Start();")]
    [InlineData("var s = handles.GitSync; s?.Start();")]
    [InlineData("IGitSyncScheduler? s = handles.GitSync; s!.Start();")]
    [InlineData("Infrastructure.GitSync.IGitSyncScheduler sched = Make(); sched.Start();")]
    [InlineData("void Go(GitSyncScheduler timer) { timer.Start(); }")]
    [InlineData("var t = new GitSyncScheduler(runner, 60); t.Start();")]
    [InlineData("using var f = new GitSyncFollower(plan, watch, load); f.Start();")]
    public void TheStartScan_FindsEveryFormOfTheCall(string code) =>
        Assert.Single(StartSites(code));

    [Theory]
    [InlineData("GitSyncSchedulerRun? gitSync = null; updateCheck = UpdateChecker.Start(x);")]
    [InlineData("process.Start();")]
    [InlineData("public GitSyncSchedulerRun? Start()")]
    public void TheStartScan_IgnoresOtherStarts(string code) =>
        Assert.Empty(StartSites(code));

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

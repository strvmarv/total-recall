// tests/TotalRecall.Server.Tests/UsageRefreshCompositionTests.cs
//
// #198: the sqlite and cortex compositions build the Claude Code usage refresh unstarted, and only the MCP server
// (Program.RunServeAsync) starts it. No test here lets the composed pass run: it reads the real ~/.claude/projects.
// The source scans follow GitSyncSchedulerIsolationTests.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TotalRecall.Infrastructure.Config;
using Xunit;

[Collection("process-environment-console")]
public sealed class UsageRefreshCompositionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-usage-refresh-" + Guid.NewGuid().ToString("N"));
    private readonly string? _prevHome = Environment.GetEnvironmentVariable("TOTAL_RECALL_HOME");
    private readonly string? _prevCortexUrl = Environment.GetEnvironmentVariable("TOTAL_RECALL_CORTEX_URL");
    private readonly string? _prevCortexPat = Environment.GetEnvironmentVariable("TOTAL_RECALL_CORTEX_PAT");

    public UsageRefreshCompositionTests()
    {
        Directory.CreateDirectory(_root);
        // the composition reads the config and creates the data directory: keep both out of the real home
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", Path.Combine(_root, "home"));
        // these would give a configuration without [cortex] one, and the cortex fallback test needs the open to fail
        Environment.SetEnvironmentVariable("TOTAL_RECALL_CORTEX_URL", null);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_CORTEX_PAT", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", _prevHome);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_CORTEX_URL", _prevCortexUrl);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_CORTEX_PAT", _prevCortexPat);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private ServerCompositionHandles OpenSqlite() =>
        ServerComposition.OpenLocalForCatalog(Path.Combine(_root, "sqlite.db"));

    private ServerCompositionHandles OpenCortex() =>
        ServerComposition.OpenCortexForTest(Path.Combine(_root, "cortex.db"), "https://cortex.test", "tr_test123");

    /// <summary>The composition <c>[storage] mode</c> gives when that backend's own settings are missing.</summary>
    private ServerCompositionHandles OpenWithoutItsSettings(string mode)
    {
        var path = Path.Combine(_root, mode + ".toml");
        File.WriteAllText(path, $"[storage]\nmode = \"{mode}\"\n");
        return ServerComposition.OpenConfigured(
            new ConfigLoader().LoadEffectiveConfig(path), Path.Combine(_root, mode + ".db"), "assistant", pathVariable: null);
    }

    [Fact]
    public void CortexFallback_HasNoRefresh()
    {
        using var handles = OpenWithoutItsSettings("cortex");

        Assert.Equal("sqlite (cortex failed)", handles.StorageMode);
        // a refresh here would store events without queueing them, and a stored event is never queued later
        Assert.Null(handles.UsageRefresh);
    }

    [Fact]
    public void GitFallback_HasARefresh_NotForCortex()
    {
        using var handles = OpenWithoutItsSettings("git");

        Assert.Equal("sqlite (git failed)", handles.StorageMode);
        Assert.NotNull(handles.UsageRefresh);
        Assert.True(handles.UsageRefresh!.Completion.IsCompleted);
        Assert.False(handles.UsageRefreshQueuesForCortex);
    }

    [Fact]
    public void Sqlite_HasARefresh_NotForCortex()
    {
        using var handles = OpenSqlite();

        Assert.NotNull(handles.UsageRefresh);
        Assert.True(handles.UsageRefresh!.Completion.IsCompleted); // a started loop is pending for an interval
        Assert.False(handles.UsageRefreshQueuesForCortex);
    }

    [Fact]
    public void Cortex_HasARefresh_ForCortex()
    {
        using var handles = OpenCortex();

        Assert.NotNull(handles.UsageRefresh);
        Assert.True(handles.UsageRefresh!.Completion.IsCompleted);
        Assert.True(handles.UsageRefreshQueuesForCortex);
    }

    [Fact]
    public void Dispose_IsSafe_WhenNeverStarted()
    {
        var handles = OpenSqlite();
        var refresh = handles.UsageRefresh!;

        handles.Dispose();
        refresh.Start(); // does nothing once the handles have disposed it
        try
        {
            Assert.True(refresh.Completion.IsCompleted);
        }
        finally
        {
            refresh.Dispose();
        }
    }

    // ---- source scans -------------------------------------------------------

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

    [Fact]
    public void Start_IsCalledOnlyBy_RunServeAsync()
    {
        var root = RepoRoot();
        // `UsageRefresh?.Start(`, and the same call written with `!.` or `.`
        var start = new Regex(@"\bUsageRefresh\W*\.Start\s*\(");
        var sites = Sources(Path.Combine(root, "src"))
            .SelectMany(f => start.Matches(File.ReadAllText(f)).Select(_ => Rel(root, f)))
            .ToArray();

        Assert.Equal(new[] { "src/TotalRecall.Host/Program.cs" }, sites);
        var program = File.ReadAllText(Path.Combine(root, "src", "TotalRecall.Host", "Program.cs"));
        var serve = Slice(program, "private static async Task<int> RunServeAsync()", "private static async Task<int> RunUiAsync(");
        Assert.Single(start.Matches(serve));
    }

    [Fact]
    public void Refresh_ReadsTheHostSessionStartRecords()
    {
        var root = RepoRoot();
        var construct = new Regex(@"new\s+(?:[A-Za-z_][\w.]*\.)?UsageRefreshScheduler\s*\(");
        var sites = Sources(Path.Combine(root, "src"))
            .SelectMany(f => construct.Matches(File.ReadAllText(f)).Select(_ => Rel(root, f)))
            .ToArray();
        Assert.Equal(
            new[] { "src/TotalRecall.Server/ServerComposition.cs", "src/TotalRecall.Server/ServerComposition.cs" },
            sites);

        var composition = File.ReadAllText(Path.Combine(root, "src", "TotalRecall.Server", "ServerComposition.cs"));
        var slices = new[]
        {
            (QueueForCortex: "false", Slice: Slice(composition, "private static ServerCompositionHandles OpenSqlite(", "/// The per-call context of <c>transcript_search</c>")),
            (QueueForCortex: "true", Slice: Slice(composition, "private static ServerCompositionHandles OpenCortexCore(", "private static string ResolveUserId(")),
        };
        foreach (var (queueForCortex, slice) in slices)
        {
            // one current host per composition: the one session_start records into (through BuildRegistry)
            Assert.Single(Regex.Matches(slice, @"var currentHost = NewCurrentHost\(\);"));
            Assert.Single(Regex.Matches(slice, @"\bcurrentHost: currentHost\b"));
            Assert.Single(construct.Matches(slice));
            Assert.Matches(@"UsageRefreshScheduler\s*\(\s*host:\s*currentHost\.Get\s*,", slice);
            // the pass stands back while the loader's scan runs: both go through the composition's one gate
            Assert.Single(Regex.Matches(slice, @"new Infrastructure\.Usage\.UsageScanGate\(\)"));
            Assert.Matches(@"pass: ct => usageScans\.RunIfFreeAsync\(\s*token => Infrastructure\.Usage\.UsageRefreshPass\.RunAsync\(", slice);
            Assert.Matches(@"OpenLocalLoaderWork\(cfg, resolvedDbPath, usageScans,", slice);
            // what the pass runs: the composition's database, and the queue flag the handles report
            Assert.Matches(@"UsageRefreshPass\.RunAsync\(\s*resolvedDbPath,[^;]*\bqueueForCortex\b", slice);
            Assert.Matches($@"const bool queueForCortex = {queueForCortex};", slice);
        }
    }

    [Fact]
    public void NeitherTheWebUiNorTheCliNamesTheRefresh()
    {
        var root = RepoRoot();
        // `.UsageRefresh` the handles' property, so an alias cannot start the timer from another surface
        var property = new Regex(@"\.UsageRefresh\b");
        foreach (var dir in new[] { "TotalRecall.Web", "TotalRecall.Cli" })
        {
            var files = Sources(Path.Combine(root, "src", dir)).ToArray();
            Assert.NotEmpty(files);
            foreach (var file in files)
            {
                var text = File.ReadAllText(file);
                Assert.False(
                    text.Contains("UsageRefreshScheduler", StringComparison.Ordinal),
                    $"{Rel(root, file)} names UsageRefreshScheduler");
                Assert.False(property.IsMatch(text), $"{Rel(root, file)} reads the handles' UsageRefresh");
            }
        }
    }
}

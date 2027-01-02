using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Milestone 1b-i-4, AC 17, tightened by milestone 1b-iii part 6 (D9) and milestone 2 part 1 (D12): the cycle is named
/// only by its own four files and its one composer, the git sync runner; the pusher only by its own six files and the
/// cycle's push step. The allow-lists are exact repository-relative paths, so a new file whose name merely starts with
/// the class name (a <c>GitSyncCycleFactory.cs</c>) is an offender. A source scan over the code files, in the style of
/// <c>StaleLineageReferenceTests</c>; the contributor guides are markdown and are not scanned.
/// </summary>
public sealed class GitSyncCycleCallerTests
{
    private const string Dir = "src/TotalRecall.Infrastructure/GitSync/";

    private static readonly string[] CycleFiles =
    [
        Dir + "GitSyncCycle.cs",
        Dir + "GitSyncCycle.Attempt.cs",
        Dir + "GitSyncCycle.Clone.cs",
        Dir + "GitSyncCycle.Push.cs",
    ];

    private const string Composer = Dir + "GitSyncRunner.cs";
    private const string NowService = Dir + "SyncNowService.cs";
    private const string NowCommand = "src/TotalRecall.Cli/Commands/Sync/NowCommand.cs";
    private const string FirstSync = "src/TotalRecall.Cli/Commands/Sync/FirstSync.cs";

    private static readonly string[] PusherFiles =
    [
        Dir + "GitSyncPusher.cs",
        Dir + "GitSyncPusher.Alias.cs",
        Dir + "GitSyncPusher.Finalize.cs",
        Dir + "GitSyncPusher.Plan.cs",
        Dir + "GitSyncPusher.Prepare.cs",
        Dir + "GitSyncPusher.Write.cs",
        Dir + "GitSyncCycle.Push.cs",
    ];

    private static readonly string[] SkippedDirectories = ["bin", "obj"];

    private static IEnumerable<(string FullPath, string Relative)> SourceFiles()
    {
        var root = FindRepoRoot();
        var directory = Path.Combine(root, "src");
        Assert.True(Directory.Exists(directory), $"expected directory {directory}");
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(file);
            if (!extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".fs", StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/')[..^1].Any(segment => SkippedDirectories.Contains(segment, StringComparer.Ordinal)))
                continue;
            yield return (file, relative);
        }
    }

    private static List<(string Relative, string Text)> ReadSources() =>
        [.. SourceFiles().Select(f => (f.Relative, File.ReadAllText(f.FullPath)))];

    /// <summary>The files that name <paramref name="word"/> (ordinal) and are not in <paramref name="allowed"/> (exact paths), sorted.</summary>
    internal static List<string> Offenders(IEnumerable<(string Relative, string Text)> files, string word, IReadOnlySet<string> allowed) =>
        [.. files
            .Where(f => f.Text.Contains(word, StringComparison.Ordinal) && !allowed.Contains(f.Relative))
            .Select(f => f.Relative)
            .Order(StringComparer.Ordinal)];

    private static void AssertExists(string relative) =>
        Assert.True(File.Exists(Path.Combine(FindRepoRoot(), relative)), $"listed file {relative} does not exist");

    [Fact]
    public void NothingOutsideTheCycleAndItsOneComposerNamesTheCycle()
    {
        var sources = ReadSources();
        Assert.NotEmpty(sources);
        foreach (var file in CycleFiles.Append(Composer))
            AssertExists(file);

        var allowed = new HashSet<string>(CycleFiles.Append(Composer), StringComparer.Ordinal);
        var offenders = Offenders(sources, "GitSyncCycle", allowed);
        Assert.True(offenders.Count == 0, "code outside the cycle and its one composer names the cycle:\n  " + string.Join("\n  ", offenders));

        var composer = sources.Single(f => f.Relative == Composer);
        Assert.Contains("GitSyncCycle", composer.Text, StringComparison.Ordinal);
        var nonCycleNaming = Offenders(sources, "GitSyncCycle", new HashSet<string>(CycleFiles, StringComparer.Ordinal));
        Assert.Equal([Composer], nonCycleNaming);
    }

    [Fact]
    public void NothingButThePushersFilesAndTheCyclePushNamesThePusher()
    {
        var sources = ReadSources();
        foreach (var file in PusherFiles)
            AssertExists(file);

        var offenders = Offenders(sources, "GitSyncPusher", new HashSet<string>(PusherFiles, StringComparer.Ordinal));
        Assert.True(offenders.Count == 0, "code outside the pusher and the cycle's push names the pusher:\n  " + string.Join("\n  ", offenders));
        Assert.Contains("GitSyncPusher", sources.Single(f => f.Relative == Dir + "GitSyncCycle.Push.cs").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingButTheSyncNowCommandNamesTheSyncNowService()
    {
        // Criterion 18: only the `sync now` command, and the first sync of `sync init` and `sync join` (#400), may name
        // the sync now service.
        var sources = ReadSources();
        AssertExists(NowCommand);
        AssertExists(FirstSync);

        var offenders = Offenders(sources, "SyncNowService", new HashSet<string>([NowService, NowCommand, FirstSync], StringComparer.Ordinal));
        Assert.True(offenders.Count == 0, "code outside the sync now command names the sync now service:\n  " + string.Join("\n  ", offenders));
        Assert.Contains("SyncNowService", sources.Single(f => f.Relative == NowCommand).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSyncNowMatcher_FindsAPlantedName()
    {
        var files = new[]
        {
            (NowCommand, "var s = new SyncNowService();"),
            ("src/TotalRecall.Cli/Commands/Sync/StatusCommand.cs", "var s = typeof(SyncNowService);"),
        };

        Assert.Equal(["src/TotalRecall.Cli/Commands/Sync/StatusCommand.cs"],
            Offenders(files, "SyncNowService", new HashSet<string>([NowService, NowCommand], StringComparer.Ordinal)));
    }

    [Fact]
    public void TheMatcher_FindsAPlantedName()
    {
        var files = new[]
        {
            (Dir + "GitSyncCycleFactory.cs", "internal static class F { public static object Make() => typeof(GitSyncCycle); }"),
            (Dir + "Other.cs", "internal static class O { }"),
        };
        var allowed = new HashSet<string>(CycleFiles.Append(Composer), StringComparer.Ordinal);

        Assert.Equal([Dir + "GitSyncCycleFactory.cs"], Offenders(files, "GitSyncCycle", allowed));
    }

    // Throws instead of returning null: a guard that cannot find the repository must fail, not skip.
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "repository root not found (looked for global.json next to a src directory above " + AppContext.BaseDirectory + ")");
    }
}

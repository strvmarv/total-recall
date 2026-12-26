using System.Collections.Concurrent;
using Tomlyn;
using TotalRecall.Infrastructure.Config;
using Xunit;

namespace TotalRecall.Infrastructure.Tests;

public sealed class ConfigWriterConcurrencyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-cfgw-" + Guid.NewGuid().ToString("N"));
    private string ConfigPath => Path.Combine(_root, "config.toml");

    public ConfigWriterConcurrencyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Runs each action on its own thread, released together, and returns what they threw.</summary>
    private static List<Exception> RunTogether(IReadOnlyList<Action> actions)
    {
        var errors = new ConcurrentBag<Exception>();
        using var start = new Barrier(actions.Count);
        var threads = actions.Select(action => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                action();
            }
            catch (Exception e)
            {
                errors.Add(e);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return [.. errors];
    }

    [Fact]
    public void ConcurrentWriters_LoseNoSetting()
    {
        const int writers = 8, keysEach = 15;
        var actions = Enumerable.Range(0, writers).Select(w => (Action)(() =>
        {
            for (var i = 0; i < keysEach; i++)
                ConfigWriter.SaveUserOverride(ConfigPath, $"t.w{w}_{i}", (long)i);
        })).ToList();

        Assert.Empty(RunTogether(actions));

        var table = Toml.Parse(File.ReadAllText(ConfigPath)).ToModel();
        var missing = (from w in Enumerable.Range(0, writers)
                       from i in Enumerable.Range(0, keysEach)
                       where ConfigWriter.GetNestedValue(table, $"t.w{w}_{i}") is null
                       select $"w{w}_{i}").ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void AReader_NeverSeesATruncatedFile()
    {
        // large enough that a write in place is visibly partial
        ConfigWriter.SaveUserOverride(ConfigPath, "t.filler", new string('x', 200_000));
        ConfigWriter.SaveUserOverride(ConfigPath, "z.sentinel", true);
        var fullLength = new FileInfo(ConfigPath).Length;
        var done = false;
        var shortReads = 0;

        var errors = RunTogether(
        [
            () =>
            {
                try
                {
                    for (var i = 0; i < 200; i++)
                        ConfigWriter.SaveUserOverride(ConfigPath, "z.counter", (long)i);
                }
                finally
                {
                    Volatile.Write(ref done, true);
                }
            },
            () =>
            {
                while (!Volatile.Read(ref done))
                {
                    if (File.ReadAllText(ConfigPath).Length < fullLength)
                        shortReads++;
                }
            },
        ]);

        Assert.Empty(errors);
        Assert.Equal(0, shortReads);
    }

    private FileStream HoldLock() =>
        new(ConfigPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public async Task AWriter_WaitsForTheLock_ThenReadsWhatItsHolderWrote()
    {
        var held = HoldLock();
        var writer = Task.Run(() => ConfigWriter.SaveUserOverride(ConfigPath, "t.second", true));
        await Task.Delay(300);
        Assert.False(writer.IsCompleted);

        File.WriteAllText(ConfigPath, "[t]\nfirst = true\n");
        held.Dispose();
        await writer;

        var text = File.ReadAllText(ConfigPath);
        Assert.Contains("first = true", text);
        Assert.Contains("second = true", text);
    }

    [Fact]
    public void ALockThatStaysHeld_FailsTheWrite_AndLeavesTheFile()
    {
        File.WriteAllText(ConfigPath, "[t]\nfirst = true\n");
        using var held = HoldLock();

        var e = Assert.Throws<IOException>(() =>
            ConfigWriter.SaveUserOverrides(ConfigPath, [("t.second", true)], TimeSpan.FromMilliseconds(100)));

        Assert.Contains("another total-recall process", e.Message);
        Assert.Equal("[t]\nfirst = true\n", File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void AWrite_LeavesNoTemporaryFile()
    {
        ConfigWriter.SaveUserOverride(ConfigPath, "t.a", true);
        ConfigWriter.SaveUserOverride(ConfigPath, "t.b", true);

        Assert.Equal(
            ["config.toml", "config.toml.lock"],
            Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AWrite_KeepsTheFilesUnixMode()
    {
        if (OperatingSystem.IsWindows())
            return;
        File.WriteAllText(ConfigPath, "");
        File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        ConfigWriter.SaveUserOverride(ConfigPath, "t.a", true);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(ConfigPath));
    }

    [Fact]
    public void AWrite_ThroughASymlink_ChangesTheTarget_AndKeepsTheLink()
    {
        if (OperatingSystem.IsWindows())
            return; // creating a link needs a privilege there
        var target = Path.Combine(_root, "dotfiles", "total-recall.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "[t]\nfirst = true\n");
        File.CreateSymbolicLink(ConfigPath, target);

        ConfigWriter.SaveUserOverride(ConfigPath, "t.second", true);

        Assert.Equal(target, new FileInfo(ConfigPath).LinkTarget);
        Assert.Contains("second = true", File.ReadAllText(target));
    }

    [Fact]
    public void AReadOnlyFile_IsNotReplaced()
    {
        if (OperatingSystem.IsWindows())
            return; // the rename itself refuses there
        File.WriteAllText(ConfigPath, "[t]\nfirst = true\n");
        File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead);

        Assert.Throws<UnauthorizedAccessException>(() => ConfigWriter.SaveUserOverride(ConfigPath, "t.second", true));

        Assert.Equal("[t]\nfirst = true\n", File.ReadAllText(ConfigPath));
    }
}

using Xunit;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>The two-equal-looks rule of <see cref="ConfigFileWatch"/> (#354). No clock: last-write times are set.</summary>
public sealed class ConfigFileWatchTests : IDisposable
{
    private readonly TempConfig _file = new();

    public void Dispose() => _file.Dispose();

    [Fact]
    public void Watch_NeedsTwoEqualLooks()
    {
        _file.Write("a");
        var watch = new ConfigFileWatch(_file.Path);
        _file.Write("b");

        Assert.False(watch.TryTake(out _));
        Assert.True(watch.TryTake(out var content));
        Assert.Equal("b", content);
        Assert.False(watch.TryTake(out _));
    }

    [Fact]
    public void Watch_RewriteWithSameContent_TakenAgain()
    {
        _file.Write("a");
        var watch = new ConfigFileWatch(_file.Path);
        _file.Write("a");

        Assert.False(watch.TryTake(out _));
        Assert.True(watch.TryTake(out var content));
        Assert.Equal("a", content);
    }

    [Fact]
    public void Watch_ChangingFile_NotTaken()
    {
        var watch = new ConfigFileWatch(_file.Path);
        foreach (var text in new[] { "a", "ab", "abc" })
        {
            _file.Write(text);
            Assert.False(watch.TryTake(out _));
        }
    }

    [Fact]
    public void Watch_MissingFile_GivesNull()
    {
        _file.Write("a");
        var watch = new ConfigFileWatch(_file.Path);
        File.Delete(_file.Path);

        Assert.False(watch.TryTake(out _));
        Assert.True(watch.TryTake(out var content));
        Assert.Null(content);
        Assert.Null(watch.TakeReadFailure());
    }

    [Fact]
    public void Watch_ReadError_TakesNothing_AndIsReportedOnce()
    {
        _file.Write("a");
        var watch = new ConfigFileWatch(_file.Path);
        _file.MakeUnreadable();

        Assert.False(watch.TryTake(out _));
        Assert.NotNull(watch.TakeReadFailure());
        Assert.False(watch.TryTake(out _));
        Assert.Null(watch.TakeReadFailure());
    }
}

/// <summary>A config file in its own temporary directory. Every write gets a later last-write time.</summary>
internal sealed class TempConfig : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tr-follow-").FullName;
    private DateTime _time = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public string Path => System.IO.Path.Combine(_dir, "config.toml");

    public void Write(string text)
    {
        File.WriteAllText(Path, text);
        _time = _time.AddSeconds(1);
        File.SetLastWriteTimeUtc(Path, _time);
    }

    /// <summary>A directory in the file's place: reading it fails on every platform.</summary>
    public void MakeUnreadable()
    {
        File.Delete(Path);
        Directory.CreateDirectory(Path);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}

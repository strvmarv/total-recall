using System;
using System.IO;
using TotalRecall.Infrastructure.Config;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Config;

/// <summary>
/// A path whose ".." the system reads one way (follow the symlink, then go up) and .NET another (collapse the text).
/// <c>link</c> points at <c>real/inner</c>, so <c>link/../store</c> is <c>real/store</c> to the system and <c>store</c>
/// as text.
/// </summary>
[Collection("process-environment")]
public sealed class TwoWayPathTests : IDisposable
{
    private readonly string _tmp;
    private readonly string? _home = Environment.GetEnvironmentVariable("TOTAL_RECALL_HOME");
    private readonly string? _dbPath = Environment.GetEnvironmentVariable("TOTAL_RECALL_DB_PATH");

    public TwoWayPathTests()
    {
        _tmp = Directory.CreateTempSubdirectory("tr-two-way-").FullName;
        Directory.CreateDirectory(Path.Combine(_tmp, "real", "inner"));
        if (!OperatingSystem.IsWindows())
            Directory.CreateSymbolicLink(Path.Combine(_tmp, "link"), Path.Combine(_tmp, "real", "inner"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", _home);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_DB_PATH", _dbPath);
        Directory.Delete(_tmp, recursive: true);
    }

    private string At(string relative) => _tmp + "/" + relative;

    [Fact]
    public void DotDotAfterALink_NamesBothPlaces()
    {
        var places = TwoWayPath.Find(At("link/../store"));

        if (OperatingSystem.IsWindows()) { Assert.Null(places); return; }
        Assert.NotNull(places);
        Assert.EndsWith("/real/store", places!.Value.Followed);
        Assert.EndsWith("/store", places.Value.Collapsed);
        Assert.DoesNotContain("/real/", places.Value.Collapsed);
    }

    [Theory]
    [InlineData("real/inner/../store")] // no link is passed
    [InlineData("link/store")]          // a link, no ".."
    [InlineData("real/missing/deeper/../store")]
    public void OnePlace_IsNull(string relative) => Assert.Null(TwoWayPath.Find(At(relative)));

    [Fact]
    public void RelativeAndDanglingTargets_AreFollowed()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateSymbolicLink(At("rel"), "real/inner");
        Directory.CreateSymbolicLink(At("dangling"), At("real/nowhere/below"));

        Assert.EndsWith("/real/store", TwoWayPath.Find(At("rel/../store"))!.Value.Followed);
        Assert.EndsWith("/real/nowhere/store", TwoWayPath.Find(At("dangling/../store"))!.Value.Followed);
    }

    [Fact]
    public void ALinkLoop_CountsAsTwoPlaces()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateSymbolicLink(At("loop"), At("loop"));

        Assert.NotNull(TwoWayPath.Find(At("loop/../store")));
    }

    [Fact]
    public void ATargetSpelledInAnotherCase_IsOnePlaceWhereTheDiskIgnoresCase()
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(At("REAL"))) return; // a case-sensitive disk
        Directory.CreateSymbolicLink(At("upper"), At("REAL/inner"));
        Directory.CreateSymbolicLink(At("real/back"), At("REAL/inner"));

        Assert.Null(TwoWayPath.Find(At("real/back/../x")));
    }

    [Fact]
    public void DataDir_TwoWayHome_ThrowsNamingTheSettingAndBothPlaces()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", At("link/../store"));
        Environment.SetEnvironmentVariable("TOTAL_RECALL_DB_PATH", null);

        var ex = Assert.Throws<SqliteDbPathException>(() => ConfigLoader.GetDataDir());
        Assert.Contains("TOTAL_RECALL_HOME", ex.Message);
        Assert.Contains("/real/store", ex.Message);
        Assert.Throws<SqliteDbPathException>(() => ConfigLoader.GetDbPath());
    }

    [Fact]
    public void DbPaths_TwoWay_ThrowNamingTheSetting()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("TOTAL_RECALL_DB_PATH", At("link/../x.db"));

        var env = Assert.Throws<SqliteDbPathException>(() => ConfigLoader.GetDbPath());
        Assert.Contains("TOTAL_RECALL_DB_PATH", env.Message);
        var archive = Assert.Throws<SqliteDbPathException>(
            () => ConfigLoader.ValidateDbPath(At("link/../a.db"), "transcripts.db_path"));
        Assert.Contains("transcripts.db_path", archive.Message);
    }
}

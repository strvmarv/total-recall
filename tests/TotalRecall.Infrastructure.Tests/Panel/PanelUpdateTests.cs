using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Tests.GitSync;
using TotalRecall.Infrastructure.WhatsNew;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Panel;

public sealed class PanelUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panelupd-" + Guid.NewGuid().ToString("N"));
    private readonly string _state;

    public PanelUpdateTests()
    {
        _state = Path.Combine(_root, "whats-new");
        Directory.CreateDirectory(_state);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Record(string channel, string version) =>
        LatestReleaseState.Write(_state, channel, new LatestReleaseFile(version, "a summary", null, null));

    private string? Read(
        string running = "4.9.0", bool notice = true, bool check = true, string? env = null) =>
        PanelUpdate.Read(_state, running, notice, check, env);

    [Theory]
    [InlineData("4.10.0", "4.10.0")]
    [InlineData("4.9.0", null)]
    [InlineData("4.8.0", null)]
    [InlineData("4.10.0-beta.1", null)] // a stable engine is never offered a prerelease
    public void OnlyAHigherRelease_IsReturned(string recorded, string? expected)
    {
        Record(UpdateChannel.Stable, recorded);

        Assert.Equal(expected, Read());
    }

    [Fact]
    public void BuildMetadataOfTheRunningVersion_IsIgnored()
    {
        Record(UpdateChannel.Stable, "4.9.0");
        Assert.Null(Read("4.9.0+abc123"));

        Record(UpdateChannel.Stable, "4.10.0");
        Assert.Equal("4.10.0", Read("4.9.0+abc123"));
    }

    [Fact]
    public void APrereleaseEngine_ReadsThePrereleaseRecord()
    {
        Record(UpdateChannel.Stable, "5.0.0");
        Record(UpdateChannel.Pre, "4.10.0-beta.2");

        Assert.Equal("4.10.0-beta.2", Read("4.10.0-beta.1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("{\"version\":\"latest\"}")]
    [InlineData("{\"summary\":\"no version\"}")]
    public void AMissingOrUnreadableRecord_IsNull(string? content)
    {
        if (content is not null)
            File.WriteAllText(Path.Combine(_state, "latest-stable.json"), content);

        Assert.Null(Read());
    }

    [Theory]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, "1")]
    public void SwitchedOff_IsNull(bool notice, bool check, string? env)
    {
        Record(UpdateChannel.Stable, "4.10.0");

        Assert.Null(Read(notice: notice, check: check, env: env));
    }

    [Fact]
    public void ADevBuild_IsNull()
    {
        Record(UpdateChannel.Stable, "4.10.0");

        Assert.Null(Read("1.0.0"));
    }

    [Fact]
    public void AReleaseAlreadyToldAbout_IsStillReturned_AndNothingIsWritten()
    {
        Record(UpdateChannel.Stable, "4.10.0");
        WhatsNewState.WriteAvailableSeen(_state, "claude-code", UpdateChannel.Stable, "4.10.0");
        var before = SyncDb.Snapshot(_root);

        Assert.Equal("4.10.0", Read());
        Assert.Equal(before, SyncDb.Snapshot(_root));
    }

    [Fact]
    public void NoStateDirectory_IsNull_AndNoneIsCreated()
    {
        var missing = Path.Combine(_root, "absent");

        Assert.Null(PanelUpdate.Read(missing, "4.9.0", true, true, null));
        Assert.False(Directory.Exists(missing));
    }
}

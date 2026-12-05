using System;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>The age syntax of <c>transcripts prune --older-than</c> and the retention floor (sub-spec calls 4 and 5).</summary>
public sealed class TranscriptRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("1d", 1)]
    [InlineData("2w", 14)]
    [InlineData("3m", 90)]
    [InlineData("1y", 365)]
    [InlineData("9999y", 9999 * 365)]
    [InlineData("0001d", 1)]
    public void TryParseAge_Valid(string text, int days)
    {
        Assert.True(TranscriptRetention.TryParseAge(text, out var age));
        Assert.Equal(TimeSpan.FromDays(days), age);
    }

    [Theory]
    [InlineData("")]
    [InlineData("d")]
    [InlineData("0d")]
    [InlineData("00d")]
    [InlineData("10000d")]
    [InlineData("1h")]
    [InlineData("1D")]
    [InlineData("-1d")]
    [InlineData("+1d")]
    [InlineData(" 1d")]
    [InlineData("1d ")]
    [InlineData("1d\n")]
    [InlineData("1.5d")]
    [InlineData("1dd")]
    [InlineData("\u0661d")]
    [InlineData(null)]
    public void TryParseAge_Invalid(string? text)
    {
        Assert.False(TranscriptRetention.TryParseAge(text, out var age));
        Assert.Equal(TimeSpan.Zero, age);
    }

    [Fact]
    public void OlderThan_HugeAge_ClampsToMinValue()
    {
        Assert.True(TranscriptRetention.TryParseAge("9999y", out var age));
        Assert.Equal(DateTimeOffset.MinValue, TranscriptRetention.OlderThan(Now, age));
        Assert.Equal(DateTimeOffset.MinValue, TranscriptRetention.OlderThan(Now, TimeSpan.MaxValue));
        Assert.Equal(Now - TimeSpan.FromDays(14), TranscriptRetention.OlderThan(Now, TimeSpan.FromDays(14)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Floor_ZeroOrNegative_Null(int days) =>
        Assert.Null(TranscriptRetention.Floor(Now, days));

    [Fact]
    public void Floor_IntMaxValue_MinValue_NoThrow() =>
        Assert.Equal(DateTimeOffset.MinValue, TranscriptRetention.Floor(Now, int.MaxValue));

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(3650)]
    public void Floor_Days_IsNowMinusDays(int days) =>
        Assert.Equal(Now - TimeSpan.FromDays(days), TranscriptRetention.Floor(Now, days));

    [Fact]
    public void Effective_LaterWins_TieKeepsGlobal_UnparseableSessionIsMinValue()
    {
        var early = new IngestCutoff(Now.AddDays(-2), TranscriptTime.Iso(Now.AddDays(-2)));
        var lateRaw = TranscriptTime.Iso(Now.AddDays(-1));

        Assert.Null(TranscriptIngester.Effective(null, null));
        Assert.Same(early, TranscriptIngester.Effective(early, null));
        Assert.Equal(lateRaw, TranscriptIngester.Effective(early, lateRaw)!.Raw);
        Assert.Equal(lateRaw, TranscriptIngester.Effective(null, lateRaw)!.Raw);

        var late = new IngestCutoff(Now.AddDays(-1), lateRaw);
        Assert.Same(late, TranscriptIngester.Effective(late, TranscriptTime.Iso(Now.AddDays(-2))));

        // A tie keeps the global, even when the texts differ.
        var tieGlobal = new IngestCutoff(Now.AddDays(-1), "global-text");
        Assert.Same(tieGlobal, TranscriptIngester.Effective(tieGlobal, lateRaw));

        var unreadable = TranscriptIngester.Effective(null, "not a time")!;
        Assert.Equal(DateTimeOffset.MinValue, unreadable.At);
        Assert.Equal("not a time", unreadable.Raw);
        Assert.Same(early, TranscriptIngester.Effective(early, "not a time"));
    }
}

using System;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Storage;

/// <summary>The value both leases store: the transcript embed lease and the docs lock.</summary>
public sealed class LeaseValueTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("host")]
    [InlineData("a:b:1")]
    public void FormatAndParse_RoundTrip_AlsoWithColonsInTheMachineName(string machine)
    {
        var lease = new LeaseValue(machine, 42, "token", 1234567890123);

        Assert.Equal(machine + ":42:token:1234567890123", lease.Format());
        Assert.True(LeaseValue.TryParse(lease.Format(), out var parsed));
        Assert.Equal(lease, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("42:token:1")]
    [InlineData(":42:token:1")]
    [InlineData("host:pid:token:1")]
    [InlineData("host:42:token:then")]
    [InlineData("host:-1:token:1")]
    public void TryParse_RefusesWhatFormatDoesNotWrite(string value) =>
        Assert.False(LeaseValue.TryParse(value, out _));

    [Theory]
    [InlineData(-600_000, false)]
    [InlineData(-600_001, true)]
    [InlineData(60_000, false)]
    [InlineData(60_001, true)]
    public void IsStale_AfterTenMinutes_OrMoreThanAMinuteAhead(long offsetMs, bool stale) =>
        Assert.Equal(stale, new LeaseValue("host", 1, "t", Now.ToUnixTimeMilliseconds() + offsetMs).IsStale(Now));
}

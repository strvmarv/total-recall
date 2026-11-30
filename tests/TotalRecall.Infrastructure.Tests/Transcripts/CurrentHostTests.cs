using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Infrastructure.WhatsNew;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// <see cref="CurrentHost"/> (spec 2026-11-27, call 7): before any <c>session_start</c> the host is the environment's,
/// else unknown; <c>session_start</c> records <see cref="HostIds.Resolve"/>; <c>other</c> reads as unknown. The env
/// value comes through a delegate, so no test touches the process environment.
/// </summary>
public sealed class CurrentHostTests
{
    [Theory]
    [InlineData("pi", "pi")]
    [InlineData(" Pi ", "pi")]
    [InlineData("claude-code", "claude-code")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    [InlineData("pi-cli", null)]
    [InlineData("other", null)]
    public void Get_BeforeRecord_IsTheEnvHost_OrNull(string? env, string? expected)
    {
        Assert.Equal(expected, new CurrentHost(() => env).Get());
    }

    [Fact]
    public void Get_BeforeRecord_ReadsTheEnvEachTime()
    {
        string? env = null;
        var host = new CurrentHost(() => env);
        Assert.Null(host.Get());
        env = "pi";
        Assert.Equal("pi", host.Get());
    }

    [Theory]
    [InlineData(null, "pi", "pi")]          // a client name wins over nothing
    [InlineData("", " Pi ", "pi")]          // an empty env is nothing
    [InlineData("claude-code", "pi", "claude-code")]   // the env wins over the client name
    [InlineData("pi", "claude-code", "pi")]
    [InlineData(null, "hermes-mcp-client", "hermes")]
    public void Record_ClientName_WinsOverNothing_EnvWinsOverClientName(string? env, string? client, string expected)
    {
        var host = new CurrentHost(() => env);
        host.Record(client);
        Assert.Equal(expected, host.Get());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("pi-cli")]
    [InlineData("other")]
    public void Record_Other_IsUnknown(string? client)
    {
        var host = new CurrentHost(() => null);
        host.Record(client);
        Assert.Null(host.Get());
    }

    [Fact]
    public void Record_IsKept_AfterTheEnvChanges()
    {
        string? env = null;
        var host = new CurrentHost(() => env);
        host.Record("pi");
        env = "claude-code";
        Assert.Equal("pi", host.Get());

        // A later record replaces it.
        host.Record("claude-code");
        Assert.Equal("claude-code", host.Get());
    }

    [Fact]
    public void Record_Unknown_AfterAKnownHost_IsUnknown_NotTheEnv()
    {
        var host = new CurrentHost(() => null);
        host.Record("pi");
        host.Record("something-else");
        Assert.Null(host.Get());
    }
}

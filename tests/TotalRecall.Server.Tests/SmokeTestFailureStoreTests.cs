using System.Collections.Generic;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Server.Tests;

/// <summary>A failed self-test waits in <c>_meta</c> for the next <c>session_start</c>.</summary>
public sealed class SmokeTestFailureStoreTests
{
    private const string Key = "smoke_test_failure";

    private sealed class DictMetaStore : IMetaStore
    {
        public readonly Dictionary<string, string> Values = new();
        public string? GetMeta(string key) => Values.GetValueOrDefault(key);
        public void SetMeta(string key, string value) => Values[key] = value;
        public void DeleteMeta(string key) => Values.Remove(key);
    }

    private readonly DictMetaStore _meta = new();

    [Fact]
    public void AFailingSelfTest_IsTakenOnce_AndNotByAnotherVersion()
    {
        var store = new SmokeTestFailureStore(_meta, "4.6.0");
        store.Keep(new SmokeTestResult(false, "exact match rate \"low\""));

        Assert.Equal(new SmokeTestResult(false, "exact match rate \"low\""), store.Take());
        Assert.Null(store.Take());

        store.Keep(new SmokeTestResult(false, "low"));
        Assert.Null(new SmokeTestFailureStore(_meta, "4.7.0").Take());
        Assert.Empty(_meta.Values);
    }

    [Fact]
    public void TheRow_IsJson()
    {
        new SmokeTestFailureStore(_meta, "4.6.0").Keep(new SmokeTestResult(false, "low"));

        Assert.Equal("""{"version":"4.6.0","notes":"low"}""", _meta.Values[Key]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void AnUnreadableValue_IsDropped(string value)
    {
        _meta.Values[Key] = value;

        Assert.Null(new SmokeTestFailureStore(_meta, "4.6.0").Take());
        Assert.Empty(_meta.Values);
    }

    [Fact]
    public void Clear_RemovesTheRow()
    {
        var store = new SmokeTestFailureStore(_meta, "4.6.0");
        store.Keep(new SmokeTestResult(false, "low"));

        store.Clear();

        Assert.Null(store.Take());
    }

    [Fact]
    public void ItsOwnKey_KeepsMachinesApart()
    {
        new SmokeTestFailureStore(_meta, "4.6.0", "smoke_test_failure:box-a").Keep(new SmokeTestResult(false, "low"));

        Assert.Null(new SmokeTestFailureStore(_meta, "4.6.0", "smoke_test_failure:box-b").Take());
        Assert.NotNull(new SmokeTestFailureStore(_meta, "4.6.0", "smoke_test_failure:box-a").Take());
    }
}

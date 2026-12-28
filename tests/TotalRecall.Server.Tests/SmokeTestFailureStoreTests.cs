using System;
using System.Collections.Generic;
using System.IO;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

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
        public bool DeleteMeta(string key, string value) =>
            ((ICollection<KeyValuePair<string, string>>)Values).Remove(KeyValuePair.Create(key, value));
    }

    /// <summary>Another connection's write, right after each read.</summary>
    private sealed class WriteAfterRead(IMetaStore inner, Action write) : IMetaStore
    {
        public string? GetMeta(string key)
        {
            var value = inner.GetMeta(key);
            write();
            return value;
        }
        public void SetMeta(string key, string value) => inner.SetMeta(key, value);
        public void DeleteMeta(string key) => inner.DeleteMeta(key);
        public bool DeleteMeta(string key, string value) => inner.DeleteMeta(key, value);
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
    public void AFailureStoredBetweenTheReadAndTheDelete_Survives()
    {
        var root = Directory.CreateTempSubdirectory("tr-smoke-failure-").FullName;
        try
        {
            var db = Path.Combine(root, "total-recall.db");
            using var conn = SqliteConnection.Open(db, pooling: false);
            MigrationRunner.RunMigrations(conn);
            using var otherConn = SqliteConnection.Open(db, pooling: false);
            var other = new SmokeTestFailureStore(new SqliteStore(otherConn), "4.6.0");
            var mine = new SqliteStore(conn);
            mine.SetMeta("unrelated", "kept");
            other.Keep(new SmokeTestResult(false, "old"));
            var interrupted = new SmokeTestFailureStore(
                new WriteAfterRead(mine, () => other.Keep(new SmokeTestResult(false, "new"))), "4.6.0");

            Assert.Null(interrupted.Take());

            Assert.Equal(new SmokeTestResult(false, "new"), other.Take());
            Assert.Null(other.Take());
            Assert.Equal("kept", mine.GetMeta("unrelated"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AFailureAnotherSessionTookFirst_IsNotReportedTwice()
    {
        var store = new SmokeTestFailureStore(_meta, "4.6.0");
        store.Keep(new SmokeTestResult(false, "low"));
        var late = new SmokeTestFailureStore(new WriteAfterRead(_meta, () => store.Clear()), "4.6.0");

        Assert.Null(late.Take());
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

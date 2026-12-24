using System;
using Npgsql;
using TotalRecall.Infrastructure.Config;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Config;

public sealed class ConfigRedactorTests
{
    private const string ConnKey = "storage.connection_string";

    private static string Redact(string key, string value) =>
        Assert.IsType<string>(ConfigRedactor.RedactValue(key, value));

    [Theory]
    [InlineData("Host=db;Database=tr;Username=me;Password=hunter2")]
    [InlineData("Host=db;Database=tr;Username=me;PWD=hunter2")]
    [InlineData("Host=db;Database=tr;Username=me;PSW=hunter2")]
    [InlineData("Host=db;Database=tr;Username=me;password='hun;ter2'")]
    public void ConnectionString_MasksPasswordAndKeepsTheRest(string input)
    {
        var shown = Redact(ConnKey, input);

        Assert.DoesNotContain("hun", shown);
        var parsed = new NpgsqlConnectionStringBuilder(shown);
        Assert.Equal("db", parsed.Host);
        Assert.Equal("tr", parsed.Database);
        Assert.Equal("me", parsed.Username);
        Assert.Equal("***", parsed.Password);
    }

    [Fact]
    public void ConnectionString_MasksSslPassword()
    {
        var shown = Redact(ConnKey, "Host=db;SSL Password=hunter2");

        Assert.DoesNotContain("hunter2", shown);
        Assert.Contains("***", shown);
    }

    [Theory]
    [InlineData("postgresql://me:hunter2@db/tr")]
    [InlineData("postgresql://me:hunter2@db/tr?sslmode=require")]
    [InlineData("Host=db;Pasword=hunter2")]
    [InlineData("hunter2")]
    public void ConnectionString_ThatDoesNotParse_IsHiddenWhole(string input) =>
        Assert.Equal("***", Redact(ConnKey, input));

    [Theory]
    [InlineData("")]
    [InlineData("Host=db;Database=tr")]
    public void ConnectionString_WithoutPassword_IsShownAsWritten(string input) =>
        Assert.Equal(input, Redact(ConnKey, input));

    [Theory]
    [InlineData("postgresql://me:hunter2@db/tr?sslmode=require")]
    [InlineData("Host=db;Pasword=hunter2")]
    public void EnsureParses_Rejects_WithoutRepeatingTheString(string input)
    {
        var ex = Assert.Throws<ArgumentException>(() => PostgresConnectionString.EnsureParses(input));

        Assert.Null(ex.InnerException);
        Assert.DoesNotContain("hunter2", ex.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnsureParses_AcceptsAValidString() =>
        PostgresConnectionString.EnsureParses("Host=db;Username=me;Password=hunter2");
}

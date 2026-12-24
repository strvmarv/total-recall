using System;
using Npgsql;
using Tomlyn;
using Tomlyn.Model;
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

    [Theory]
    [InlineData("cortex.pat")]
    [InlineData("embedding.api_key")]
    [InlineData("Cortex.PAT")]
    [InlineData("embedding. Api_Key ")]
    public void Secret_IsMasked(string key) => Assert.Equal("***", Redact(key, "tr_hunter2"));

    [Theory]
    [InlineData("cortex.pat")]
    [InlineData("embedding.api_key")]
    public void Secret_ThatIsNotSet_StaysEmpty(string key) => Assert.Equal("", Redact(key, ""));

    [Theory]
    [InlineData("git_sync.remote", "https://me:hunter2@host/repo.git", "https://***@host/repo.git")]
    [InlineData("cortex.url", "https://hunter2@cortex.example.com", "https://***@cortex.example.com")]
    [InlineData("embedding.endpoint", "https://me:hun/ter2@api.example.com/v1", "https://***")]
    [InlineData("embedding.endpoint", "https://api.example.com/v1?key=hunter2", "https://api.example.com/v1?***")]
    [InlineData("git_sync.remote", "git@github.com:me/sync.git", "git@github.com:me/sync.git")]
    [InlineData("cortex.url", " https://me:hunter2@host", "https://***@host")]
    [InlineData("embedding.endpoint", "\t\nhttps://api.example.com/v1?key=hunter2", "https://api.example.com/v1?***")]
    [InlineData("cortex.url", "https://me:12/hunter2@host", "https://***")]
    [InlineData("cortex.url", "https://me:2024?hunter2@host", "https://***")]
    [InlineData("embedding.endpoint", "me:hunter2@host/v1", "***")]
    [InlineData("cortex.url", " https://cortex.example.com:8443/a ", " https://cortex.example.com:8443/a ")]
    [InlineData("cortex.url", "https://me:p@ss/hunter2@host", "https://***")]
    [InlineData("git_sync.remote", @"C:\Users\me@corp\sync.git", @"C:\Users\me@corp\sync.git")]
    [InlineData("embedding.endpoint", "x:hunter2@host/v1", "***")]
    public void Address_HidesItsCredential(string key, string value, string shown) =>
        Assert.Equal(shown, Redact(key, value));

    [Theory]
    [InlineData("storage.connection_string")]
    [InlineData("cortex.pat")]
    [InlineData("cortex.pat.nested")]
    [InlineData("git_sync.remote")]
    public void Secret_HoldingAnotherType_IsMasked(string key)
    {
        Assert.Equal("***", ConfigRedactor.RedactValue(key, 42L));
        Assert.Equal("***", ConfigRedactor.RedactValue(key, new TomlArray { "hunter2" }));
    }

    [Fact]
    public void Table_IsRedactedInACopy()
    {
        var table = Toml.ToModel("""
            [storage]
            Connection_String = "Host=db;Password=hunter2"
            mode = "postgres"
            [cortex]
            url = "https://cortex.example.com"
            pat = "tr_hunter2"
            [tiers.hot]
            token_budget = 4000
            """);

        var shown = ConfigRedactor.Redact(table);

        Assert.DoesNotContain("hunter2", Toml.FromModel(shown));
        var storage = (TomlTable)shown["storage"];
        Assert.Equal("postgres", storage["mode"]);
        Assert.Equal("https://cortex.example.com", ((TomlTable)shown["cortex"])["url"]);
        Assert.Equal(4000L, ((TomlTable)((TomlTable)shown["tiers"])["hot"])["token_budget"]);
        Assert.Equal("tr_hunter2", ((TomlTable)table["cortex"])["pat"]);
        Assert.Contains("hunter2", (string)((TomlTable)table["storage"])["Connection_String"]);
    }

    [Fact]
    public void TableValue_UnderAKey_IsRedacted()
    {
        var cortex = new TomlTable { ["pat"] = "tr_hunter2" };

        var shown = Assert.IsType<TomlTable>(ConfigRedactor.RedactValue("cortex", cortex));

        Assert.Equal("***", shown["pat"]);
    }
}

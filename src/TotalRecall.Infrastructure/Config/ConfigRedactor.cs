using System;

namespace TotalRecall.Infrastructure.Config;

/// <summary>
/// Hides secrets in config values before they are shown (MCP tools, CLI, web UI). It never changes the loaded
/// table or <c>config.toml</c>.
/// </summary>
public static class ConfigRedactor
{
    private const string Mask = "***";

    /// <summary>The value of <paramref name="dottedKey"/> as it may be shown.</summary>
    public static object? RedactValue(string dottedKey, object? value)
    {
        var key = Normalize(dottedKey);
        return key switch
        {
            "storage.connection_string" => value is string s ? RedactConnectionString(s) : Mask,
            _ => value,
        };
    }

    private static string Normalize(string dottedKey) =>
        string.Join('.', dottedKey.Split('.', StringSplitOptions.TrimEntries)).ToLowerInvariant();

    private static string RedactConnectionString(string value)
    {
        if (value.Length == 0) return value;

        var parsed = PostgresConnectionString.TryParse(value);
        if (parsed is null) return Mask;

        var hasPassword = !string.IsNullOrEmpty(parsed.Password);
        var hasSslPassword = !string.IsNullOrEmpty(parsed.SslPassword);
        if (!hasPassword && !hasSslPassword) return value;

        if (hasPassword) parsed.Password = Mask;
        if (hasSslPassword) parsed.SslPassword = Mask;
        return parsed.ConnectionString;
    }
}

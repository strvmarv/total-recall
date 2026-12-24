using System;
using System.Collections.Generic;
using Tomlyn.Model;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.Config;

/// <summary>
/// Hides secrets in config values before they are shown (MCP tools, CLI, web UI). It never changes the loaded
/// table or <c>config.toml</c>.
/// </summary>
public static class ConfigRedactor
{
    private const string Mask = "***";

    /// <summary>
    /// The settings that can hold a secret, each with how a non-empty string of it is shown. An explicit list:
    /// guessing from names would hide <c>tiers.hot.token_budget</c>. An address is shown the way
    /// <c>sync status</c> shows one.
    /// </summary>
    private static readonly KeyValuePair<string, Func<string, string>>[] Secrets =
    [
        new("storage.connection_string", RedactConnectionString),
        new("cortex.pat", _ => Mask),
        new("embedding.api_key", _ => Mask),
        new("cortex.url", RedactAddress),
        new("embedding.endpoint", RedactAddress),
        new("git_sync.remote", RedactAddress),
    ];

    /// <summary>A copy of <paramref name="table"/> as it may be shown.</summary>
    public static TomlTable Redact(TomlTable table) => RedactTable(string.Empty, table);

    /// <summary>The value of <paramref name="dottedKey"/> as it may be shown.</summary>
    public static object? RedactValue(string dottedKey, object? value) => Walk(Normalize(dottedKey), value);

    private static object? Walk(string key, object? value)
    {
        if (value is null) return null;

        // A secret key, or anything found beneath one.
        foreach (var secret in Secrets)
        {
            if (key == secret.Key)
                return value is string s ? (s.Length == 0 ? s : secret.Value(s)) : Mask;
            if (key.StartsWith(secret.Key + ".", StringComparison.Ordinal))
                return Mask;
        }

        switch (value)
        {
            case TomlTable table:
                return RedactTable(key, table);
            case TomlArray array:
                var copy = new TomlArray();
                foreach (var item in array) copy.Add(Walk(key, item));
                return copy;
            case TomlTableArray tables:
                var tablesCopy = new TomlTableArray();
                foreach (var item in tables) tablesCopy.Add(RedactTable(key, item));
                return tablesCopy;
            default:
                return value;
        }
    }

    private static TomlTable RedactTable(string key, TomlTable table)
    {
        var copy = new TomlTable();
        foreach (var pair in table)
        {
            var name = Normalize(pair.Key);
            copy[pair.Key] = Walk(key.Length == 0 ? name : key + "." + name, pair.Value)!;
        }
        return copy;
    }

    private static string Normalize(string dottedKey) =>
        string.Join('.', dottedKey.Split('.', StringSplitOptions.TrimEntries)).ToLowerInvariant();

    /// <summary>
    /// An address as <c>sync status</c> shows one, but stricter: here a value that may hold a password is hidden
    /// whole, also when it starts with whitespace (the HTTP client still accepts it) or has no <c>scheme://</c>.
    /// </summary>
    private static string RedactAddress(string value)
    {
        var address = value.Trim();
        var at = address.IndexOf('@');
        var schemeEnd = address.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            var colon = address.IndexOf(':');
            // "C:\..." is a drive path. A one-letter user name ("x:password@host") has no separator after the colon.
            var isDrive = colon == 1 && char.IsAsciiLetter(address[0])
                && address.Length > 2 && (address[2] is '\\' or '/');
            return !isDrive && colon >= 0 && colon < at ? Mask : value;
        }

        // A password holding '/', '?' or '#' ends the authority early: "user:12" is then all there is before it.
        var rest = address[(schemeEnd + 3)..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        if (end >= 0 && authority.AsSpan().IndexOfAny(':', '@') >= 0 && rest.IndexOf('@', end) >= 0)
            return address[..schemeEnd] + "://" + Mask;

        var shown = SyncSetup.displayRemote(address);
        return shown == address ? value : shown;
    }

    private static string RedactConnectionString(string value)
    {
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

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Server;

/// <summary>
/// Keeps a failed self-test in <c>_meta</c> until a <c>session_start</c> reports it. The self-test runs in the
/// background and its version is recorded once it completes, so a failure would otherwise never be seen.
/// </summary>
/// <param name="version">The running version. A failure of another one says nothing about this engine.</param>
/// <param name="key">One per machine where the database is shared.</param>
public sealed class SmokeTestFailureStore(IMetaStore meta, string version, string key = SmokeTestFailureStore.MetaKey)
{
    public const string MetaKey = "smoke_test_failure";

    private readonly IMetaStore _meta = meta ?? throw new ArgumentNullException(nameof(meta));
    private readonly string _version = version ?? throw new ArgumentNullException(nameof(version));

    public void Keep(SmokeTestResult failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        _meta.SetMeta(key, JsonSerializer.Serialize(
            new SmokeTestFailureRow(_version, failure.Notes), JsonContext.Default.SmokeTestFailureRow));
    }

    public void Clear() => _meta.DeleteMeta(key);

    /// <summary>
    /// Returns the kept failure and removes it, so it is reported once. Null when there is none; one of another
    /// version, or one that cannot be read, is removed all the same. Null also when another session took or replaced
    /// it since it was read: a newer one stays for the next call.
    /// </summary>
    public SmokeTestResult? Take()
    {
        if (_meta.GetMeta(key) is not { } value) return null;
        if (!_meta.DeleteMeta(key, value)) return null;
        SmokeTestFailureRow? row;
        try
        {
            row = JsonSerializer.Deserialize(value, JsonContext.Default.SmokeTestFailureRow);
        }
        catch (JsonException)
        {
            return null;
        }
        return row is not null && string.Equals(row.Version, _version, StringComparison.Ordinal)
            ? new SmokeTestResult(false, row.Notes)
            : null;
    }
}

/// <summary>The <c>_meta</c> value of <see cref="SmokeTestFailureStore"/>.</summary>
public sealed record SmokeTestFailureRow(
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("notes")] string? Notes);

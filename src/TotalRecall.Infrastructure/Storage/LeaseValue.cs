using System;
using System.Globalization;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// The stored form of a lease: who holds it, and when it was last renewed. Shared by the transcript archive's embed
/// lease and the docs lock, so that both read, write and expire it alike. Ownership is the <paramref name="Token"/>
/// alone; the machine and the process only tell whether the holder can still be alive.
/// </summary>
internal readonly record struct LeaseValue(string Machine, int Pid, string Token, long AtMs)
{
    private const long StaleMs = 10L * 60 * 1000;

    /// <summary>How far after now a lease may be dated and still count: clocks differ a little between machines.</summary>
    private const long SkewMs = 60L * 1000;

    /// <summary><c>"&lt;machine&gt;:&lt;pid&gt;:&lt;token&gt;:&lt;unix ms&gt;"</c>.</summary>
    public string Format() =>
        string.Create(CultureInfo.InvariantCulture, $"{Machine}:{Pid}:{Token}:{AtMs}");

    /// <summary>Parses from the right, so a machine name that holds a colon still works.</summary>
    public static bool TryParse(string value, out LeaseValue lease)
    {
        lease = default;
        var i3 = value.LastIndexOf(':');
        if (i3 <= 0) return false;
        var i2 = value.LastIndexOf(':', i3 - 1);
        if (i2 <= 0) return false;
        var i1 = value.LastIndexOf(':', i2 - 1);
        if (i1 <= 0) return false;
        if (!long.TryParse(value.AsSpan(i3 + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var atMs)) return false;
        if (!int.TryParse(value.AsSpan(i1 + 1, i2 - i1 - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return false;
        lease = new LeaseValue(value[..i1], pid, value.Substring(i2 + 1, i3 - i2 - 1), atMs);
        return true;
    }

    /// <summary>Too old, or dated further in the future than the clocks can explain (a clock was set back).</summary>
    public bool IsStale(DateTimeOffset now)
    {
        var ageMs = now.ToUnixTimeMilliseconds() - AtMs;
        return ageMs > StaleMs || ageMs < -SkewMs;
    }
}

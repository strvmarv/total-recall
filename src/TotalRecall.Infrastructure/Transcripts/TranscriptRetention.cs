using System;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// The age syntax of <c>transcripts prune --older-than</c> and the retention floor of <c>[transcripts] retention_days</c>
/// (sub-spec calls 4 and 5). Every result is clamped to <see cref="DateTimeOffset.MinValue"/>, so a huge age or a huge
/// <c>retention_days</c> prunes nothing and never overflows.
/// </summary>
public static class TranscriptRetention
{
    /// <summary>The most digits an age may have.</summary>
    public const int MaxAgeDigits = 4;

    /// <summary>
    /// Parses <c>&lt;n&gt;d</c>, <c>&lt;n&gt;w</c>, <c>&lt;n&gt;m</c> (30 days) or <c>&lt;n&gt;y</c> (365 days): 1 to 4
    /// ASCII digits with a value above 0, then exactly one lower-case unit letter, and nothing else.
    /// </summary>
    public static bool TryParseAge(string? text, out TimeSpan age)
    {
        age = TimeSpan.Zero;
        if (text is null || text.Length < 2 || text.Length > MaxAgeDigits + 1)
            return false;

        var value = 0;
        for (var i = 0; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (c < '0' || c > '9')
                return false;
            value = value * 10 + (c - '0');
        }
        if (value <= 0)
            return false;

        int unitDays;
        switch (text[^1])
        {
            case 'd': unitDays = 1; break;
            case 'w': unitDays = 7; break;
            case 'm': unitDays = 30; break;
            case 'y': unitDays = 365; break;
            default: return false;
        }

        age = TimeSpan.FromDays((double)value * unitDays);   // at most 9999 * 365 days: no overflow
        return true;
    }

    /// <summary><paramref name="now"/> minus <paramref name="age"/>, or <see cref="DateTimeOffset.MinValue"/> when that would be earlier.</summary>
    public static DateTimeOffset OlderThan(DateTimeOffset now, TimeSpan age)
    {
        if (age >= now - DateTimeOffset.MinValue)
            return DateTimeOffset.MinValue;
        return now - age;
    }

    /// <summary>
    /// The retention floor: null when <paramref name="retentionDays"/> is 0 or less (retention off),
    /// <see cref="DateTimeOffset.MinValue"/> when the days reach back before it, else <paramref name="now"/> minus the days.
    /// </summary>
    public static DateTimeOffset? Floor(DateTimeOffset now, int retentionDays)
    {
        if (retentionDays <= 0)
            return null;
        if (retentionDays > (now - DateTimeOffset.MinValue).TotalDays)
            return DateTimeOffset.MinValue;
        return OlderThan(now, TimeSpan.FromDays(retentionDays));
    }
}

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>The session id rule shared by the hosts: 1 to 128 characters of <c>A-Z a-z 0-9 . _ -</c>.</summary>
internal static class TranscriptSessionId
{
    public const int MaxLength = 128;

    /// <summary>A character loop, not a regex: <c>$</c> would accept a trailing newline.</summary>
    public static bool IsValid(string id)
    {
        if (id is null || id.Length is < 1 or > MaxLength) return false;
        foreach (var c in id)
        {
            var ok = c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-';
            if (!ok) return false;
        }
        return true;
    }
}

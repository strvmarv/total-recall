using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// Decides whether a session is <c>interactive</c> or <c>automated</c> from its kept records (spec section 6). The first
/// rule that applies wins: an <c>sdk*</c> entrypoint; then, for a session with exactly one real user turn, a known
/// automation opening or a very long prompt; otherwise interactive. A host with a child signal (pi) is decided by that
/// signal and the turn count alone.
/// </summary>
internal static class SessionKindRule
{
    public const string Interactive = "interactive";
    public const string Automated = "automated";

    /// <summary>A single prompt longer than this (redacted, trimmed) marks the session automated.</summary>
    public const int LongPromptLimit = 1_500;

    /// <summary>A child session (pi) with at most this many real user turns is automated (sub-spec call 2).</summary>
    public const int ChildTurnLimit = 2;

    /// <summary>Known automation openings, matched case-insensitively after trimming. <c>Round &lt;n&gt;</c> is a pattern, below.</summary>
    public static readonly IReadOnlyList<string> Openings = new[]
    {
        "Review this change for security",
        "You previously flagged",
        "Scope:",
        "You are reviewing",
        "Read the full review brief",
    };

    private static readonly Regex RoundOpening =
        new(@"^Round \d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <param name="entrypoint">The head's <c>entrypoint</c>, if any.</param>
    /// <param name="settledUserTurns">Real user turns in the units before the watermark (kept on the session row).</param>
    /// <param name="passUserTurns">Real user turns in this pass.</param>
    /// <param name="passFirstUserText">The first real user turn of this pass (redacted); only the session's first turn when nothing is settled.</param>
    /// <param name="storedKind">The kind already stored, kept when a lone turn lies in the settled part and cannot be re-read.</param>
    /// <param name="isChild">
    /// The host's child signal (<see cref="ITranscriptAdapter.IsChild"/>). When not null it decides alone, with the turn
    /// count: a child with at most <see cref="ChildTurnLimit"/> real user turns is automated, anything else interactive.
    /// Null (a host with no such signal) keeps the rules above.
    /// </param>
    public static string Decide(
        string? entrypoint, int settledUserTurns, int passUserTurns, string? passFirstUserText, string? storedKind,
        bool? isChild = null)
    {
        if (isChild is { } child)
            return child && settledUserTurns + passUserTurns <= ChildTurnLimit ? Automated : Interactive;

        if (entrypoint is not null && entrypoint.StartsWith("sdk", StringComparison.OrdinalIgnoreCase))
            return Automated;

        if (settledUserTurns + passUserTurns != 1)
            return Interactive;

        if (settledUserTurns == 1)
            return string.IsNullOrEmpty(storedKind) ? Interactive : storedKind;

        if (passFirstUserText is null)
            return Interactive;

        var text = passFirstUserText.Trim();
        if (text.Length > LongPromptLimit)
            return Automated;
        foreach (var opening in Openings)
        {
            if (text.StartsWith(opening, StringComparison.OrdinalIgnoreCase))
                return Automated;
        }

        return RoundOpening.IsMatch(text) ? Automated : Interactive;
    }
}

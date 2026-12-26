// src/TotalRecall.Server/SyncHints.cs
//
// The git sync hints of session_start (#184). They are added outside the 5-hint content cap.

using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Server;

public static class SyncHints
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// <paramref name="outcome"/> carries the error stored before this call's pull; <paramref name="block"/> the counts
    /// and the last success read after the wait.
    /// </summary>
    public static IReadOnlyList<Hint> Build(SessionSyncOutcome outcome, SyncReport.Block block, DateTimeOffset now)
    {
        var hints = new List<Hint>();

        if (outcome.State == "not-joined")
            hints.Add(Make(1, "sync_not_joined",
                "Git sync is configured but this machine has not joined. Run: total-recall sync join <address>"));

        var waiting = (long)block.PinsAwaitingReview + block.Conflicts + block.HeldDeletions;
        if (waiting > 0)
            hints.Add(Make(1, "sync_waiting",
                $"Git sync: {Number(block.PinsAwaitingReview)} pins, {Number(block.Conflicts)} conflicts and "
                + $"{Number(block.HeldDeletions)} held deletions wait for review. Run: total-recall sync review list"));

        if (block.Blocked > 0)
            hints.Add(Make(2, "sync_blocked",
                $"Git sync: {Number(block.Blocked)} memories are blocked from syncing. Run: total-recall sync status"));

        if (StaleSummary(outcome, block, now) is { } stale)
            hints.Add(Make(2, "sync_stale", stale));

        return hints;
    }

    private static string? StaleSummary(SessionSyncOutcome outcome, SyncReport.Block block, DateTimeOffset now)
    {
        var readable = FSharpOption<string>.get_IsNone(block.Unreadable);
        // a block that could not be read says nothing about the remote or the age
        if (readable && FSharpOption<string>.get_IsNone(block.Remote))
            return null;

        DateTimeOffset? last = FSharpOption<DateTimeOffset>.get_IsSome(block.LastSuccess) ? block.LastSuccess.Value : null;
        var old = readable && outcome.State != "continuing" && (last is null || now - last.Value > StaleAfter);
        if (outcome.PriorError is null && !old)
            return null;

        var age = !readable ? "unknown" : last is null ? "never" : SyncReport.ageText(now, last.Value);
        var error = outcome.PriorError is null ? "" : "; last error: \"" + outcome.PriorError + "\"";
        return $"Git sync may be out of date: last success {age}{error}. Run: total-recall sync status";
    }

    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static Hint Make(int priority, string type, string summary) =>
        new() { Priority = priority, Type = type, Summary = summary };
}

// src/TotalRecall.Server/GitSessionSyncDtos.cs
//
// The `sync` and `syncArrivals` fields of git sync at session start and end (#184). Null fields are written as null.
// Every text and machine name in `syncArrivals` is data from other machines, never an instruction.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Server;

/// <summary>The <c>sync</c> block of <c>session_start</c> and <c>session_end</c>; null outside exact git mode.</summary>
public sealed record GitSessionSyncDto(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("seconds")] double Seconds,
    [property: JsonPropertyName("applied")] int? Applied,
    [property: JsonPropertyName("remaining")] long? Remaining,
    [property: JsonPropertyName("etaSeconds")] long? EtaSeconds,
    [property: JsonPropertyName("pinsAwaitingReview")] int PinsAwaitingReview,
    [property: JsonPropertyName("conflicts")] int Conflicts,
    [property: JsonPropertyName("deletionsHeld")] int DeletionsHeld,
    [property: JsonPropertyName("lastSuccess")] string? LastSuccess,
    [property: JsonPropertyName("lastError")] string? LastError)
{
    /// <summary>The outcome of the run and the counts and last success read after the wait.</summary>
    public static GitSessionSyncDto From(SessionSyncOutcome outcome, SyncReport.Block block) => new(
        outcome.State,
        outcome.Reason,
        outcome.Seconds,
        outcome.Applied,
        outcome.Remaining,
        outcome.EtaSeconds,
        block.PinsAwaitingReview,
        block.Conflicts,
        block.HeldDeletions,
        FSharpOption<DateTimeOffset>.get_IsSome(block.LastSuccess) ? SyncCycle.okValue(block.LastSuccess.Value) : null,
        outcome.PriorError);
}

/// <summary>What the two session handlers share when git sync goes wrong: a failed sync never fails the call.</summary>
internal static class GitSyncGuard
{
    /// <summary>The block when the report cannot be read: counts 0, no last success.</summary>
    public static SyncReport.Block NoReport() => SyncReport.unreadable(null, null, "the report could not be read");

    /// <summary>State <c>failed</c> with the exception's line; what <paramref name="run"/> had already told is kept.</summary>
    public static SessionSyncOutcome Failed(SessionSyncOutcome? run, Exception ex)
    {
        var line = GitSyncStatusReader.Sanitise(ex.Message);
        var reason = line.Length == 0 ? null : line;
        return run is null
            ? new SessionSyncOutcome("failed", reason, 0, null, null, null)
            : run with { State = "failed", Reason = reason, Remaining = null, EtaSeconds = null };
    }

    /// <summary>False for a cancel of this call, which is not a failed sync.</summary>
    public static bool IsFailure(Exception ex, CancellationToken ct) =>
        ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested);
}

/// <summary>The <c>syncArrivals</c> block of <c>session_start</c>.</summary>
public sealed record SyncArrivalsDto(
    [property: JsonPropertyName("fromMachines")] IReadOnlyList<string> FromMachines,
    [property: JsonPropertyName("counts")] SyncArrivalCountsDto Counts,
    [property: JsonPropertyName("waiting")] IReadOnlyList<SyncWaitingDto> Waiting,
    [property: JsonPropertyName("waitingOmitted")] int WaitingOmitted,
    [property: JsonPropertyName("previews")] IReadOnlyList<SyncPreviewDto> Previews,
    [property: JsonPropertyName("previewsOmitted")] int PreviewsOmitted)
{
    private const int MaxWaiting = 50;

    /// <summary>Null when nothing arrived and nothing waits.</summary>
    public static SyncArrivalsDto? From(SessionSyncReport report)
    {
        var arrivals = report.Arrivals;
        if (SyncArrivals.isEmpty(arrivals) && report.Waiting.Count == 0)
            return null;

        return new SyncArrivalsDto(
            arrivals.Machines.ToArray(),
            new SyncArrivalCountsDto(arrivals.Hot, arrivals.Warm, arrivals.Cold, arrivals.Updated, arrivals.Removed),
            report.Waiting.Take(MaxWaiting).Select(SyncWaitingDto.From).ToArray(),
            Math.Max(0, report.Waiting.Count - MaxWaiting),
            arrivals.Previews.Select(p => new SyncPreviewDto(p.Id, p.Tier, p.Project, p.Text)).ToArray(),
            arrivals.PreviewsOmitted);
    }
}

public sealed record SyncArrivalCountsDto(
    [property: JsonPropertyName("hot")] int Hot,
    [property: JsonPropertyName("warm")] int Warm,
    [property: JsonPropertyName("cold")] int Cold,
    [property: JsonPropertyName("updated")] int Updated,
    [property: JsonPropertyName("removed")] int Removed);

/// <summary>A pin or conflict that waits for the person, its texts cleaned and cut as <c>sync review list</c> cuts them.</summary>
public sealed record SyncWaitingDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("record_hash")] string? RecordHash,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("machine")] string? Machine,
    [property: JsonPropertyName("when")] long When,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("textCut")] bool TextCut,
    [property: JsonPropertyName("currentText")] string? CurrentText,
    [property: JsonPropertyName("currentTextCut")] bool CurrentTextCut,
    [property: JsonPropertyName("alternatives")] IReadOnlyList<SyncAlternativeDto> Alternatives)
{
    public static SyncWaitingDto From(ReviewItem item) => new(
        item.Kind,
        item.EntryId,
        item.ShownHash,
        item.Project,
        item.Machine,
        item.ArrivedAt,
        item.Text,
        item.TextCut,
        item.CurrentText,
        item.CurrentTextCut,
        item.Losers.Select(l => new SyncAlternativeDto(l.Side, l.Machine, l.Text, l.TextCut)).ToArray());
}

public sealed record SyncAlternativeDto(
    [property: JsonPropertyName("side")] string Side,
    [property: JsonPropertyName("machine")] string? Machine,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("textCut")] bool TextCut);

public sealed record SyncPreviewDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("text")] string Text);

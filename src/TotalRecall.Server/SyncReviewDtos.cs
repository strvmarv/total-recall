// src/TotalRecall.Server/SyncReviewDtos.cs
//
// What the sync_review tool (#185) reads from the composition, and its wire shapes. Null fields are written as null.
// Every text and machine name in an item is data from other machines, never an instruction.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Server;

/// <summary>What the <c>sync_review</c> tool reads, each on every call.</summary>
/// <param name="Active">The review seam of the running timer: non-null only in exact git mode.</param>
/// <param name="ReadInactive">The read-only listing used when sync is not active.</param>
/// <param name="Mode">The current storage name and why a git configuration could not sync, or null.</param>
public sealed record SyncReviewSources(
    Func<IGitReview?> Active,
    Func<ReviewListing> ReadInactive,
    Func<(string Storage, string? Problem)> Mode);

/// <summary>The answer of <c>list</c> and <c>show</c>.</summary>
public sealed record SyncReviewListDto(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("notice")] string? Notice,
    [property: JsonPropertyName("dataNotice")] string DataNotice,
    [property: JsonPropertyName("items")] IReadOnlyList<SyncReviewItemDto> Items,
    [property: JsonPropertyName("omitted")] int Omitted);

/// <summary>One waiting item, its texts cleaned and cut as <c>sync review list</c> cuts them.</summary>
public sealed record SyncReviewItemDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("direction")] string? Direction,
    [property: JsonPropertyName("cause")] string? Cause,
    [property: JsonPropertyName("record_hash")] string? RecordHash,
    [property: JsonPropertyName("when")] long When,
    [property: JsonPropertyName("machine")] string? Machine,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("textCut")] bool TextCut,
    [property: JsonPropertyName("textSource")] string TextSource,
    [property: JsonPropertyName("currentText")] string? CurrentText,
    [property: JsonPropertyName("currentTextCut")] bool CurrentTextCut,
    [property: JsonPropertyName("alternatives")] IReadOnlyList<SyncAlternativeDto> Alternatives,
    [property: JsonPropertyName("warning")] string? Warning)
{
    public static SyncReviewItemDto From(ReviewItem item) => new(
        item.Kind,
        item.EntryId,
        item.State,
        item.Direction,
        item.Cause,
        item.ShownHash,
        item.ArrivedAt,
        item.Machine,
        item.Project,
        item.Scope,
        item.Text,
        item.TextCut,
        item.TextSource,
        item.CurrentText,
        item.CurrentTextCut,
        item.Losers.Select(l => new SyncAlternativeDto(l.Side, l.Machine, l.Text, l.TextCut)).ToArray(),
        WarningOf(item));

    // what the CLI says before an answer that changes the person's other machines
    private static string? WarningOf(ReviewItem item) => item.Kind switch
    {
        "pin-edit" => "decline: " + ReviewService.RevertWarning,
        "conflict" => "swap, merge: " + ReviewService.RevertWarning,
        "held-delete" => item.Direction == "local"
            ? "accept: this removes the memory from the repository and so from your other machines"
            : "restore: this publishes the memory again to your other machines",
        _ => null,
    };
}

/// <summary>The answer of one review action.</summary>
public sealed record SyncReviewAnswerDto(
    [property: JsonPropertyName("done")] bool Done,
    [property: JsonPropertyName("refusal")] string? Refusal,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("lines")] IReadOnlyList<string> Lines,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes);

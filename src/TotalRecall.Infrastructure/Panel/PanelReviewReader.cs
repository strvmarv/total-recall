// src/TotalRecall.Infrastructure/Panel/PanelReviewReader.cs
//
// What git sync holds for the person, for the panel's Sync view: the review items (read by the review service, so its
// rules are not copied here) and the memories held back. Read without changing anything: no migration, no file
// created, no network, no lock. A read that fails is null, not empty. Every text is cleaned of what the panel strips
// when it draws, so what it shows is what the person answers. Memory text is never logged.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Json;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>One row of the list: a review item, or a memory held back (<see cref="Kind"/> <c>held-back</c>).</summary>
public sealed record PanelReviewItem(
    string Kind, string Id, string? State, string? Direction, long? ArrivedAt, string? Reason, string? Preview);

/// <summary>One text of a review item. <see cref="Loser"/> counts from 1, newest first, and is set only for a loser.</summary>
public sealed record PanelReviewText(string Source, int? Loser, string? Side, string? Machine, string? Stamp, string? Text);

/// <summary>A review item in full; with <see cref="TooLong"/> every text is null.</summary>
public sealed record PanelReview(
    string Kind, string State, string? Direction, string? Cause, string? Hash, string? Machine, string? Project, string? Scope,
    bool Unreadable, bool TooLong, IReadOnlyList<PanelReviewText> Texts);

/// <summary>
/// A held-back memory: <see cref="State"/> is <c>shown</c>, <c>not-shown</c>, <c>gone</c> or <c>unreadable</c>; the text,
/// tags, project, scope and <see cref="Hash"/> are given only when it is <c>shown</c>.
/// </summary>
public sealed record PanelHeldBack(
    string Reason, string State, string? Text, IReadOnlyList<string> Tags, string? Project, string? Scope, string? Hash);

/// <summary>Everything held for one id; <see cref="Reviews"/> is null when it could not be read.</summary>
public sealed record PanelReviewDetail(IReadOnlyList<PanelReview>? Reviews, PanelHeldBack? HeldBack);

public sealed class PanelReviewReader(ReviewEnvironment env)
{
    private const int PreviewCap = 60;

    /// <summary>The most UTF-16 units of one item's texts that are given: more cannot be drawn whole.</summary>
    private const int TextCap = 60_000;

    private const int DatabaseTimeoutSeconds = 2;

    private const string HeldDeletionSource = "held deletion";

    /// <summary>The review items in <c>sync review list</c> order, then the held-back memories by id. Never throws.</summary>
    public IReadOnlyList<PanelReviewItem>? List()
    {
        try
        {
            using var service = new ReviewService(env, DatabaseTimeoutSeconds);
            var listing = service.ListUncut();
            if (listing.Failed is not null)
                return Unread(listing.Failed);

            var items = listing.Items.Select(ListRow).ToList();
            var open = ReadOnlyDatabase.Open(env.Setup.DatabasePath, DatabaseTimeoutSeconds);
            if (open.Unknown is not null)
                return Unread(open.Unknown);
            if (open.Connection is null)
                return items;
            using var connection = open.Connection;
            var store = new SqliteStore(connection); // borrowed, over the read-only connection: only reads are made
            foreach (var (id, reason) in Blocked(connection, null))
                items.Add(new PanelReviewItem("held-back", id, null, null, null, Clean(reason), HeldPreview(Read(store, id))));
            return items;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel review: the list could not be read", ex);
            return null;
        }
    }

    /// <summary>Every review item of the id, and its held-back memory when it is one. Never throws.</summary>
    public PanelReviewDetail Show(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var unread = new PanelReviewDetail(null, null);
        try
        {
            using var service = new ReviewService(env, DatabaseTimeoutSeconds);
            var listing = service.Show(id);
            if (listing.Failed is not null)
            {
                Unread(listing.Failed);
                return unread;
            }

            var reviews = listing.Items.Select(Review).ToList();
            var open = ReadOnlyDatabase.Open(env.Setup.DatabasePath, DatabaseTimeoutSeconds);
            if (open.Unknown is not null)
            {
                Unread(open.Unknown);
                return unread;
            }
            if (open.Connection is null)
                return new PanelReviewDetail(reviews, null);
            using var connection = open.Connection;
            var store = new SqliteStore(connection);
            var held = Blocked(connection, id).Select(row => HeldBack(row.Reason, Read(store, row.Id))).FirstOrDefault();
            return new PanelReviewDetail(reviews, held);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel review: the item could not be read", ex);
            return unread;
        }
    }

    private static IReadOnlyList<PanelReviewItem>? Unread(string why)
    {
        Console.Error.WriteLine($"[total-recall] panel review: not read: {why}");
        return null;
    }

    /// <summary>The held-back rows as <c>sync status</c> counts them, by id (ordinal); none without the table.</summary>
    private static List<(string Id, string Reason)> Blocked(MsSqliteConnection connection, string? onlyId)
    {
        var rows = new List<(string Id, string Reason)>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'git_sync_entry'";
        if ((long)cmd.ExecuteScalar()! == 0)
            return rows;
        cmd.CommandText = "SELECT entry_id, blocked_reason FROM git_sync_entry WHERE state = 'active' AND blocked_reason IS NOT NULL";
        if (onlyId is not null)
        {
            cmd.CommandText += " AND entry_id = $id";
            cmd.Parameters.AddWithValue("$id", onlyId);
        }
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add((r.GetString(0), r.GetString(1)));
        rows.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return rows;
    }

    private static LocalRead Read(SqliteStore store, string id) =>
        LocalEntryReader.Read(t => store.Get(t, ContentType.Memory, id), () => store.IsSticky(ContentType.Memory, id));

    /// <summary>Whether a text <c>sync review show</c> would print as <c>(unreadable)</c> is missing.</summary>
    private static bool IsUnreadable(ReviewItem item) =>
        (item.Text is null && item.TextSource != HeldDeletionSource) || (item.Kind == "pin-edit" && item.CurrentText is null);

    private static PanelReviewItem ListRow(ReviewItem item) =>
        new(item.Kind, item.EntryId, item.State, item.Direction, item.ArrivedAt, null,
            IsUnreadable(item) || item.Text is null ? null : Preview(Clean(item.Text)));

    private static string? HeldPreview(LocalRead read) =>
        read is LocalRead.Present present ? Preview(Clean(present.View.Content.Text)) : null;

    /// <summary>The first non-empty line, cut at 60 UTF-16 units without splitting a surrogate pair; "" when there is none.</summary>
    private static string Preview(string cleaned)
    {
        var line = cleaned.Split('\n').FirstOrDefault(l => l.Length > 0) ?? "";
        if (line.Length <= PreviewCap)
            return line;
        return line[..(char.IsHighSurrogate(line[PreviewCap - 1]) ? PreviewCap - 1 : PreviewCap)];
    }

    /// <summary><see cref="ReviewService.ShownText"/> uncut, and then without the three directional marks the panel strips.</summary>
    private static string Clean(string text) =>
        ReviewService.ShownText(text, int.MaxValue).Text
            .Replace("\u061C", "", StringComparison.Ordinal)
            .Replace("\u200E", "", StringComparison.Ordinal)
            .Replace("\u200F", "", StringComparison.Ordinal);

    private static string? CleanOrNull(string? text) => text is null ? null : Clean(text);

    private static PanelReview Review(ReviewItem item)
    {
        var pinEdit = item.Kind == "pin-edit";
        var texts = new List<PanelReviewText>
        {
            new(item.TextSource, null, null, null, null, CleanOrNull(item.Text)),
        };
        if (pinEdit)
            texts.Add(new("pinned here", null, null, null, null, CleanOrNull(item.CurrentText)));
        for (var i = 0; i < item.Losers.Count; i++)
        {
            var loser = item.Losers[i];
            texts.Add(new("loser", i + 1, loser.Side, CleanOrNull(loser.Machine), CleanOrNull(loser.Stamp), CleanOrNull(loser.Text)));
        }

        var tooLong = texts.Sum(t => (long)(t.Text?.Length ?? 0)) > TextCap;
        if (tooLong)
            texts = texts.Select(t => t with { Text = null }).ToList();
        return new PanelReview(
            item.Kind, item.State, item.Direction, CleanOrNull(item.Cause), item.ShownHash, CleanOrNull(item.Machine),
            CleanOrNull(item.Project), CleanOrNull(item.Scope), IsUnreadable(item), tooLong, texts);
    }

    private static PanelHeldBack HeldBack(string reason, LocalRead read)
    {
        var none = new PanelHeldBack(Clean(reason), "not-shown", null, [], null, null, null);
        if (read is LocalRead.Absent)
            return none with { State = "gone" };
        if (read is not LocalRead.Present present)
            return none with { State = "unreadable" };

        var view = present.View;
        var fields = new List<string> { view.Content.Text };
        var tags = view.Tags.ToList();
        fields.AddRange(tags);
        var project = view.Content.Project is null ? null : view.Content.Project.Value;
        var scope = view.Content.Scope is null ? null : view.Content.Scope.Value;
        if (project is not null)
            fields.Add(project);
        if (scope is not null)
            fields.Add(scope);

        // a CRLF is a line break, not something the cleaning changes
        if (fields.Any(f => Clean(Lf(f)) != Lf(f)) || fields.Sum(f => (long)Lf(f).Length) > TextCap)
            return none;
        return none with
        {
            State = "shown",
            Text = Lf(view.Content.Text),
            Tags = tags.Select(Lf).ToList(),
            Project = project is null ? null : Lf(project),
            Scope = scope is null ? null : Lf(scope),
            Hash = SyncSecret.secretKey(view.Content, view.Tags),
        };
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary><c>{"items":[...]}</c> on one line; <c>null</c> items when they could not be read.</summary>
    public static string ToJson(IReadOnlyList<PanelReviewItem>? items)
    {
        var sb = new StringBuilder("{\"items\":");
        if (items is null)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            AppendArray(sb, items, static (sb, item) =>
            {
                sb.Append("{\"kind\":");
                JsonWriter.AppendString(sb, item.Kind);
                Field(sb, "id", item.Id);
                Field(sb, "state", item.State);
                Field(sb, "direction", item.Direction);
                sb.Append(",\"arrivedAt\":");
                if (item.ArrivedAt is { } at) JsonWriter.AppendNumber(sb, at);
                else JsonWriter.AppendNull(sb);
                Field(sb, "reason", item.Reason);
                Field(sb, "preview", item.Preview);
                sb.Append('}');
            });
        }
        return sb.Append('}').ToString();
    }

    /// <summary><c>{"reviews":[...],"heldBack":{...}}</c> on one line; either may be <c>null</c>.</summary>
    public static string ToJson(PanelReviewDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var sb = new StringBuilder("{\"reviews\":");
        if (detail.Reviews is null)
            JsonWriter.AppendNull(sb);
        else
            AppendArray(sb, detail.Reviews, AppendReview);

        sb.Append(",\"heldBack\":");
        if (detail.HeldBack is not { } held)
        {
            JsonWriter.AppendNull(sb);
        }
        else
        {
            sb.Append("{\"reason\":");
            JsonWriter.AppendString(sb, held.Reason);
            Field(sb, "state", held.State);
            Field(sb, "text", held.Text);
            sb.Append(",\"tags\":");
            AppendArray(sb, held.Tags, static (sb, tag) => JsonWriter.AppendString(sb, tag));
            Field(sb, "project", held.Project);
            Field(sb, "scope", held.Scope);
            Field(sb, "hash", held.Hash);
            sb.Append('}');
        }
        return sb.Append('}').ToString();
    }

    private static void AppendReview(StringBuilder sb, PanelReview review)
    {
        sb.Append("{\"kind\":");
        JsonWriter.AppendString(sb, review.Kind);
        Field(sb, "state", review.State);
        Field(sb, "direction", review.Direction);
        Field(sb, "cause", review.Cause);
        Field(sb, "hash", review.Hash);
        Field(sb, "machine", review.Machine);
        Field(sb, "project", review.Project);
        Field(sb, "scope", review.Scope);
        sb.Append(",\"unreadable\":");
        JsonWriter.AppendBool(sb, review.Unreadable);
        sb.Append(",\"tooLong\":");
        JsonWriter.AppendBool(sb, review.TooLong);
        sb.Append(",\"texts\":");
        AppendArray(sb, review.Texts, static (sb, text) =>
        {
            sb.Append("{\"source\":");
            JsonWriter.AppendString(sb, text.Source);
            sb.Append(",\"loser\":");
            if (text.Loser is { } n) JsonWriter.AppendNumber(sb, n);
            else JsonWriter.AppendNull(sb);
            Field(sb, "side", text.Side);
            Field(sb, "machine", text.Machine);
            Field(sb, "stamp", text.Stamp);
            Field(sb, "text", text.Text);
            sb.Append('}');
        });
        sb.Append('}');
    }

    private static void AppendArray<T>(StringBuilder sb, IReadOnlyList<T> items, Action<StringBuilder, T> append)
    {
        sb.Append('[');
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            append(sb, items[i]);
        }
        sb.Append(']');
    }

    /// <summary>A further member of an object: <c>,"name":</c> and the string or <c>null</c>. The name is a literal.</summary>
    private static void Field(StringBuilder sb, string name, string? value)
    {
        sb.Append(",\"").Append(name).Append("\":");
        if (value is null) JsonWriter.AppendNull(sb);
        else JsonWriter.AppendString(sb, value);
    }
}

// The objects of `sync ... --json` (#401, spec section 2): one record per row of its field table. Every field is always
// written; one a command could not learn is null. Source-generated serialisation only (NativeAOT).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

internal abstract record SyncJson
{
    [JsonPropertyOrder(-4)]
    public string Status { get; init; } = "";

    [JsonPropertyOrder(-3)]
    public string Command { get; init; } = "";

    [JsonPropertyOrder(-2)]
    public string? Next { get; init; }

    [JsonPropertyOrder(-1)]
    public string? Message { get; init; }

    /// <summary>The object of <paramref name="command"/> with every field null.</summary>
    public static SyncJson Empty(string command) => command switch
    {
        "init" or "join" => new SetupJson(),
        "now" => new NowJson(),
        "status" => new StatusJson(),
        "leave" => new LeaveJson(),
        "unblock" => new UnblockJson(),
        "review list" or "review show" => new ReviewItemsJson(),
        "review approve" or "review decline" or "review keep" or "review swap" or "review merge"
            or "review accept" or "review restore" => new ReviewAnswerJson(),
        "review accept-deletions" or "review restore-deletions" => new ReviewBulkJson(),
        _ => new CommonJson(),
    };

    /// <summary>The object of what a service learned; without facts, <see cref="Empty"/>.</summary>
    public static SyncJson From(string command, SyncFacts? facts) => facts switch
    {
        SetupFacts setup => SetupJson.Of(setup),
        LeaveFacts leave => new LeaveJson { Changed = leave.Changed },
        UnblockFacts unblock => new UnblockJson
        {
            Id = unblock.Id,
            SecretsFound = unblock.SecretsFound,
            Warnings = unblock.Warnings,
        },
        NowSyncFacts now => NowJson.Of(now.Now),
        StatusSyncFacts status => StatusJson.Of(status),
        ReviewFacts review => new ReviewAnswerJson
        {
            Id = review.Id,
            Kind = review.Kind,
            Outcome = review.AlreadyDone ? "already-done" : "applied",
            Warnings = review.Warnings,
        },
        _ => Empty(command),
    };

    /// <summary>UTC ISO 8601 to the second.</summary>
    public static string Time(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}

/// <summary>The four common fields alone: <c>review</c> before its subcommand is known.</summary>
internal sealed record CommonJson : SyncJson;

// ---- init and join ----

internal sealed record SetupJson : SyncJson
{
    public string? Account { get; init; }
    public RepositoryJson? Repository { get; init; }
    public string? Branch { get; init; }
    public string? MachineId { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }
    public FirstSyncJson? FirstSync { get; init; }

    /// <summary>What was learned stands after a refusal too.</summary>
    public static SetupJson Of(SetupFacts facts) => new()
    {
        Account = facts.Account,
        Repository = facts.Repository is { } repository ? RepositoryJson.Of(repository) : null,
        Branch = facts.Branch,
        MachineId = facts.MachineId,
        Warnings = facts.Warnings,
    };
}

internal sealed record RepositoryJson
{
    public string? Address { get; init; }
    public string? Owner { get; init; }
    public string? Name { get; init; }
    public bool? Created { get; init; }
    public string? Visibility { get; init; }
    public bool? Empty { get; init; }
    public ManifestJson? Manifest { get; init; }
    public string? LastCommit { get; init; }

    public static RepositoryJson Of(RepositoryFacts facts) => new()
    {
        Address = facts.Address,
        Owner = facts.Owner,
        Name = facts.Name,
        Created = facts.Created,
        Visibility = facts.Visibility ?? "unknown",
        Empty = facts.Empty,
        Manifest = facts.Manifest switch
        {
            null => null,
            SyncGitHub.ManifestFact.Readable readable => new ManifestJson(true, readable.Item),
            SyncGitHub.ManifestFact.Newer newer => new ManifestJson(true, newer.Item),
            var other => new ManifestJson(other.IsNoManifest ? false : null, null),
        },
        LastCommit = facts.LastCommit is { } at ? SyncJson.Time(at) : null,
    };
}

internal sealed record ManifestJson(bool? Present, int? Format);

// ---- now, and the first sync ----

internal sealed record NowJson : SyncJson
{
    public NowCountsJson? Counts { get; init; }
    public bool? Cloned { get; init; }
    public bool? NothingNew { get; init; }
    public string? Push { get; init; }
    public string? PushedCommit { get; init; }
    public bool? GuardTripped { get; init; }
    public bool? HistoryProven { get; init; }
    public bool? MayBePublished { get; init; }
    public string? ClonedAgain { get; init; }
    public WaitingJson? Waiting { get; init; }

    public static NowJson Of(SyncReport.NowFacts facts)
    {
        var summary = OptionModule.IsSome(facts.Summary) ? facts.Summary.Value : null;
        var block = OptionModule.IsSome(facts.Block) ? facts.Block.Value : null;
        var waiting = block is null || OptionModule.IsSome(block.Unreadable)
            ? null
            : new WaitingJson(block.PinsAwaitingReview, block.Conflicts, block.HeldDeletions);
        var push = summary?.Push;
        return new NowJson
        {
            Counts = summary is null ? null : NowCountsJson.Of(summary),
            Cloned = summary?.Cloned,
            NothingNew = summary?.NothingNew,
            Push = push is null ? null : push.IsPushedCommit ? "pushed" : push.IsNothingPushed ? "nothing" : "not-run",
            PushedCommit = push is SyncReport.PushReport.PushedCommit pushed ? pushed.commit : null,
            GuardTripped = summary?.GuardTripped,
            HistoryProven = summary?.Proven,
            // only a run that reached its cycle knows whether a commit may be out
            MayBePublished = block is null ? null : facts.MayBePublished,
            ClonedAgain = summary is not null && OptionModule.IsSome(summary.SidelinedClone) ? summary.SidelinedClone.Value : null,
            Waiting = waiting,
        };
    }
}

internal sealed record FirstSyncJson
{
    public string Status { get; init; } = "";
    public string? Message { get; init; }
    public NowCountsJson? Counts { get; init; }
    public bool? Cloned { get; init; }
    public bool? NothingNew { get; init; }
    public string? Push { get; init; }
    public string? PushedCommit { get; init; }
    public bool? GuardTripped { get; init; }
    public bool? HistoryProven { get; init; }
    public bool? MayBePublished { get; init; }
    public string? ClonedAgain { get; init; }
    public WaitingJson? Waiting { get; init; }

    public static FirstSyncJson Of(SetupResult result)
    {
        var now = result.Facts is NowSyncFacts facts ? NowJson.Of(facts.Now) : new NowJson();
        return new FirstSyncJson
        {
            Status = result.Status,
            Message = result.RefusalText,
            Counts = now.Counts,
            Cloned = now.Cloned,
            NothingNew = now.NothingNew,
            Push = now.Push,
            PushedCommit = now.PushedCommit,
            GuardTripped = now.GuardTripped,
            HistoryProven = now.HistoryProven,
            MayBePublished = now.MayBePublished,
            ClonedAgain = now.ClonedAgain,
            Waiting = now.Waiting,
        };
    }
}

internal sealed record NowCountsJson
{
    public int LocalNew { get; init; }
    public int LocalContent { get; init; }
    public int LocalTags { get; init; }
    public int LocalSticky { get; init; }
    public int LocalTier { get; init; }
    public int LocalDeleted { get; init; }
    public int NewlyBlocked { get; init; }
    public int PulledNew { get; init; }
    public int PulledUpdated { get; init; }
    public int PulledDeleted { get; init; }
    public int PulledColder { get; init; }
    public int Held { get; init; }
    public int ApplyFailed { get; init; }
    public int Rejected { get; init; }
    public int PullDeferred { get; init; }
    public int PushedNew { get; init; }
    public int PushedChanged { get; init; }
    public int PushedRemoved { get; init; }
    public int PushBlocked { get; init; }
    public int PushDeferred { get; init; }
    public int Attempts { get; init; }

    public static NowCountsJson Of(SyncReport.NowSummary s) => new()
    {
        LocalNew = s.LocalNew,
        LocalContent = s.LocalContent,
        LocalTags = s.LocalTags,
        LocalSticky = s.LocalSticky,
        LocalTier = s.LocalTier,
        LocalDeleted = s.LocalDeleted,
        NewlyBlocked = s.NewlyBlocked,
        PulledNew = s.PulledNew,
        PulledUpdated = s.PulledUpdated,
        PulledDeleted = s.PulledDeleted,
        PulledColder = s.PulledColder,
        Held = s.Held,
        ApplyFailed = s.ApplyFailed,
        Rejected = s.Rejected,
        PullDeferred = s.PullDeferred,
        PushedNew = s.PushedNew,
        PushedChanged = s.PushedChanged,
        PushedRemoved = s.PushedRemoved,
        PushBlocked = s.PushBlocked,
        PushDeferred = s.PushDeferred,
        Attempts = s.Attempts,
    };
}

internal sealed record WaitingJson(int Pins, int Conflicts, int HeldDeletions);

// ---- status ----

internal sealed record StatusJson : SyncJson
{
    public JsonFact? Mode { get; init; }
    public JsonFact? Git { get; init; }
    public JsonFact? ConfiguredRemote { get; init; }
    public JsonFact? ConfiguredBranch { get; init; }
    public JsonFact? RecordedRemote { get; init; }
    public JsonFact? RepositoryId { get; init; }
    public JsonFact? MachineId { get; init; }
    public JsonFact? HostCheck { get; init; }
    public JsonFact? JoinState { get; init; }
    // a record cannot have a member named Clone
    [JsonPropertyName("clone")]
    public JsonFact? LocalClone { get; init; }
    public BlockedSlot? Blocked { get; init; }
    public SyncSlot? Sync { get; init; }

    public static StatusJson Of(StatusSyncFacts facts)
    {
        var s = facts.Status;
        var host = s.Host;
        return new StatusJson
        {
            Mode = Fact(s.Mode),
            Git = s.Git is SyncSetup.GitFact.GitUnknown git ? new JsonFact(null, git.Item) : new JsonFact(SyncSetup.gitText(s.Git), null),
            ConfiguredRemote = Fact(s.ConfiguredRemote),
            ConfiguredBranch = Fact(s.ConfiguredBranch),
            RecordedRemote = Fact(s.StoredRemote),
            RepositoryId = Fact(s.RepoId),
            MachineId = Fact(s.MachineId),
            HostCheck = host is SyncSetup.HostCheck.HostUnknown unknown
                ? new JsonFact(null, unknown.Item)
                : new JsonFact(
                    host.IsMatches ? "matches" : host.IsDiffers ? "differs" : host.IsUnavailable ? "unavailable" : "not recorded",
                    null),
            JoinState = s.Join is SyncSetup.JoinFact.JoinUnknown join
                ? new JsonFact(null, join.Item)
                : new JsonFact(SyncSetup.joinText(s.Join), null),
            LocalClone = Fact(s.Clone),
            Blocked = BlockedOf(s.Blocked),
            Sync = SyncOf(facts.Block),
        };
    }

    private static JsonFact? Fact(SyncSetup.Fact fact) => fact switch
    {
        SyncSetup.Fact.Known known => new JsonFact(known.Item, null),
        SyncSetup.Fact.Unknown unknown => new JsonFact(null, unknown.Item),
        _ => null,
    };

    private static BlockedSlot BlockedOf(SyncSetup.BlockedFact blocked) => blocked switch
    {
        SyncSetup.BlockedFact.Listed listed => new BlockedSlot(
            new BlockedJson(listed.total, [.. listed.shown.Select(p => new BlockedItemJson(p.Item1, p.Item2))]), null),
        SyncSetup.BlockedFact.BlockedUnreadable unreadable => new BlockedSlot(null, unreadable.reason),
        _ => new BlockedSlot(null, "no database"),
    };

    private static SyncSlot SyncOf(SyncReport.Block block) =>
        OptionModule.IsSome(block.Unreadable)
            ? new SyncSlot(null, block.Unreadable.Value)
            : new SyncSlot(
                new SyncBlockJson
                {
                    LastSuccess = OptionModule.IsSome(block.LastSuccess) ? SyncJson.Time(block.LastSuccess.Value) : null,
                    LastError = OptionModule.IsSome(block.LastError) ? block.LastError.Value : null,
                    FormatTooNew = block.FormatTooNew,
                    Rejected = block.Rejected,
                    Ineligible = block.Ineligible,
                    ApplyFailed = block.ApplyFailed,
                    ApplyFailedMaxAttempts = block.ApplyFailedMaxAttempts,
                    PinsAwaitingReview = block.PinsAwaitingReview,
                    Conflicts = block.Conflicts,
                    HeldDeletions = block.HeldDeletions,
                    HeldDeletionsAccepted = block.HeldDeletionsAccepted,
                    ClockWarnings = [.. block.ClockWarnings],
                    SidelinedClones = block.SidelinedClones,
                    NewestSidelinedClone = OptionModule.IsSome(block.NewestSidelinedClone) ? block.NewestSidelinedClone.Value : null,
                },
                null);
}

/// <summary>A <c>status</c> fact: its value, or why it is unknown. An absent fact is a null field.</summary>
[JsonConverter(typeof(JsonFactConverter))]
internal sealed record JsonFact(string? Value, string? Unknown);

[JsonConverter(typeof(BlockedSlotConverter))]
internal sealed record BlockedSlot(BlockedJson? Value, string? Unknown);

[JsonConverter(typeof(SyncSlotConverter))]
internal sealed record SyncSlot(SyncBlockJson? Value, string? Unknown);

internal sealed record BlockedJson(int Count, IReadOnlyList<BlockedItemJson> Items);

internal sealed record BlockedItemJson(string Id, string Reason);

internal sealed record SyncBlockJson
{
    public string? LastSuccess { get; init; }
    public string? LastError { get; init; }
    public bool FormatTooNew { get; init; }
    public int Rejected { get; init; }
    public int Ineligible { get; init; }
    public int ApplyFailed { get; init; }
    public int ApplyFailedMaxAttempts { get; init; }
    public int PinsAwaitingReview { get; init; }
    public int Conflicts { get; init; }
    public int HeldDeletions { get; init; }
    public int HeldDeletionsAccepted { get; init; }
    public IReadOnlyList<string> ClockWarnings { get; init; } = [];
    public int SidelinedClones { get; init; }
    public string? NewestSidelinedClone { get; init; }
}

/// <summary>Writes a value of <typeparamref name="T"/>, or <c>{"unknown": reason}</c> in its place; never read.</summary>
internal abstract class UnknownConverter<T> : JsonConverter<T>
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    protected static void WriteUnknown(Utf8JsonWriter writer, string reason)
    {
        writer.WriteStartObject();
        writer.WriteString("unknown", reason);
        writer.WriteEndObject();
    }
}

internal sealed class JsonFactConverter : UnknownConverter<JsonFact>
{
    public override void Write(Utf8JsonWriter writer, JsonFact value, JsonSerializerOptions options)
    {
        if (value.Unknown is { } reason)
            WriteUnknown(writer, reason);
        else
            writer.WriteStringValue(value.Value);
    }
}

internal sealed class BlockedSlotConverter : UnknownConverter<BlockedSlot>
{
    public override void Write(Utf8JsonWriter writer, BlockedSlot value, JsonSerializerOptions options)
    {
        if (value.Unknown is { } reason)
            WriteUnknown(writer, reason);
        else
            JsonSerializer.Serialize(writer, value.Value!, SyncJsonContext.Default.BlockedJson);
    }
}

internal sealed class SyncSlotConverter : UnknownConverter<SyncSlot>
{
    public override void Write(Utf8JsonWriter writer, SyncSlot value, JsonSerializerOptions options)
    {
        if (value.Unknown is { } reason)
            WriteUnknown(writer, reason);
        else
            JsonSerializer.Serialize(writer, value.Value!, SyncJsonContext.Default.SyncBlockJson);
    }
}

// ---- leave, unblock, review ----

internal sealed record LeaveJson : SyncJson
{
    public bool? Changed { get; init; }
}

internal sealed record UnblockJson : SyncJson
{
    public string? Id { get; init; }
    public IReadOnlyList<string>? SecretsFound { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }
}

internal sealed record ReviewItemsJson : SyncJson
{
    public IReadOnlyList<ReviewItemJson>? Items { get; init; }
}

internal sealed record ReviewItemJson
{
    public string Kind { get; init; } = "";
    public string EntryId { get; init; } = "";
    public string State { get; init; } = "";
    public string? Direction { get; init; }
    public string? Cause { get; init; }
    public string? ShownHash { get; init; }
    public string? ArrivedAt { get; init; }
    public string? Machine { get; init; }
    public string? Project { get; init; }
    public string? Scope { get; init; }
    public string? Text { get; init; }
    public bool TextCut { get; init; }
    public string TextSource { get; init; } = "";
    public string? CurrentText { get; init; }
    public bool CurrentTextCut { get; init; }
    public IReadOnlyList<ReviewLoserJson> Losers { get; init; } = [];

    /// <summary>The item as the service shows it: its texts are already sanitised and capped.</summary>
    public static ReviewItemJson Of(ReviewItem item) => new()
    {
        Kind = item.Kind,
        EntryId = item.EntryId,
        State = item.State,
        Direction = item.Direction,
        Cause = item.Cause,
        ShownHash = item.ShownHash,
        ArrivedAt = TimeOf(item.ArrivedAt),
        Machine = item.Machine,
        Project = item.Project,
        Scope = item.Scope,
        Text = item.Text,
        TextCut = item.TextCut,
        TextSource = item.TextSource,
        CurrentText = item.CurrentText,
        CurrentTextCut = item.CurrentTextCut,
        Losers = [.. item.Losers.Select(l => new ReviewLoserJson(l.Side, l.Machine, l.Stamp, l.Text, l.TextCut))],
    };

    /// <summary>Unix milliseconds as <see cref="SyncJson.Time"/>; null outside the range of a date.</summary>
    public static string? TimeOf(long unixMs) =>
        unixMs is >= -62135596800000L and <= 253402300799999L
            ? SyncJson.Time(DateTimeOffset.FromUnixTimeMilliseconds(unixMs))
            : null;
}

internal sealed record ReviewLoserJson(string Side, string? Machine, string? Stamp, string? Text, bool TextCut);

internal sealed record ReviewAnswerJson : SyncJson
{
    public string? Id { get; init; }
    public string? Kind { get; init; }
    public string? Outcome { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }
}

internal sealed record ReviewBulkJson : SyncJson
{
    public IReadOnlyList<ReviewBulkItemJson>? Items { get; init; }
}

internal sealed record ReviewBulkItemJson(string Id, string Status, string? Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(CommonJson))]
[JsonSerializable(typeof(SetupJson))]
[JsonSerializable(typeof(NowJson))]
[JsonSerializable(typeof(StatusJson))]
[JsonSerializable(typeof(BlockedJson))]
[JsonSerializable(typeof(SyncBlockJson))]
[JsonSerializable(typeof(LeaveJson))]
[JsonSerializable(typeof(UnblockJson))]
[JsonSerializable(typeof(ReviewItemsJson))]
[JsonSerializable(typeof(ReviewAnswerJson))]
[JsonSerializable(typeof(ReviewBulkJson))]
internal partial class SyncJsonContext : JsonSerializerContext;

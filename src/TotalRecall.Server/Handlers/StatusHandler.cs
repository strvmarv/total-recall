// src/TotalRecall.Server/Handlers/StatusHandler.cs
//
// Plan 4 Task 4.11 — the structured portion of the `status` tool. The original TS handler does
// considerably more than what Plan 4 needs (activity telemetry, last
// compaction, last session age); those sections are either stubbed or
// intentionally omitted per the task scope and marked below.
//
// Design notes:
//
//   - Ctor dependencies are (IStore, ISessionLifecycle, StatusOptions).
//     StatusOptions carries DbPath, EmbeddingModel, EmbeddingDimensions —
//     values that live outside the store/lifecycle seams and would
//     otherwise have to be pulled from the process host configuration.
//
//   - tierSizes is 8 IStore.Count calls, one per (tier, type).
//
//   - knowledgeBase enumerates cold_knowledge rows whose metadata.type ==
//     "collection" via IStore.ListByMetadata (option b — collections
//     are already marked with that discriminator by HierarchicalIndex.cs,
//     see EncodeCollectionMetadata). totalChunks = Count(Cold, Knowledge) -
//     collections.Count, matching the TS semantics that treats every
//     non-collection cold_knowledge row as a chunk.
//
//   - Collection name extraction uses System.Text.Json JsonDocument on the
//     raw metadata blob. Not AOT-hostile: JsonDocument.Parse(string) does
//     not pull reflection-based serializers.
//
//   - db.sizeBytes is read via FileInfo.Length when the file exists, null
//     otherwise. Does NOT throw on missing file.
//
//   - activity is stubbed to zeros/null (TODO). Retrieval and outcome
//     telemetry IS persisted (RetrievalEventLog, memory_feedback) and
//     eval_report reads it, but this handler does not.
//
//   - lastCompaction is stubbed to null (TODO). The compaction log is
//     persisted (CompactionLog) but this handler does not read it.
//
//   - lastSessionAge from TS lives in the session_start domain and is
//     intentionally NOT surfaced here.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;

namespace TotalRecall.Server.Handlers;

/// <summary>
/// Options supplied by the server host to <see cref="StatusHandler"/>.
/// These are immutable process-level values that the handler echoes back
/// in the status response (db path/size, embedding model/dimensions).
/// </summary>
public sealed record StatusOptions(
    string DbPath,
    string EmbeddingModel,
    int EmbeddingDimensions,
    string StorageMode = "sqlite");

/// <summary>
/// MCP handler for the <c>status</c> tool. Returns a structured view of
/// the tier sizes, knowledge-base collections, database location/size,
/// embedding configuration, and (stubbed) activity/compaction metadata.
/// </summary>
public sealed class StatusHandler : IToolHandler
{
    // status takes no inputs.
    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {"type":"object","properties":{},"required":[]}
        """).RootElement.Clone();

    // The metadata.type discriminator that HierarchicalIndex writes for
    // collection rows. See Ingestion/HierarchicalIndex.cs:EncodeCollectionMetadata.
    private static readonly IReadOnlyDictionary<string, string> _collectionFilter =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["type"] = "collection" };

    private readonly IStore _store;
    private readonly ISessionLifecycle _sessionLifecycle;
    private readonly StatusOptions _options;
    private readonly SyncBacklogReader? _syncBacklog;
    private readonly ReindexProgress? _reindexProgress;
    private readonly Func<(string Storage, Func<SyncReport.Block>? Sync)>? _storage;
    private readonly Infrastructure.Transcripts.ITranscriptTasks? _transcriptTasks;
    private readonly Func<LoadSnapshot>? _loading;

    /// <param name="storage">The current storage name and git sync block reader, read once per call (#354: a running
    /// server follows the configuration). The reader is non-null only in the <c>git</c> storage mode (owner decision
    /// O2); a null one leaves <c>sync</c> a literal null. With no provider the name is the options' and there is no
    /// block.</param>
    /// <param name="loading">What the background loader is doing now, read once per call.</param>
    public StatusHandler(
        IStore store,
        ISessionLifecycle sessionLifecycle,
        StatusOptions options,
        SyncBacklogReader? syncBacklog = null,
        ReindexProgress? reindexProgress = null,
        Func<(string Storage, Func<SyncReport.Block>? Sync)>? storage = null,
        Infrastructure.Transcripts.ITranscriptTasks? transcriptTasks = null,
        Func<LoadSnapshot>? loading = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sessionLifecycle = sessionLifecycle
            ?? throw new ArgumentNullException(nameof(sessionLifecycle));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _syncBacklog = syncBacklog;
        _reindexProgress = reindexProgress;
        _storage = storage;
        _transcriptTasks = transcriptTasks;
        _loading = loading;
    }

    public string Name => "status";

    public string Description => "Get the status of the total-recall memory system";

    public JsonElement InputSchema => _inputSchema;

    public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        _ = arguments; // status takes no inputs.

        ct.ThrowIfCancellationRequested();

        var tierSizes = new TierSizesDto(
            // I1 (tier model v2): hot counts INCLUDE sticky (total hot occupancy).
            HotMemories: _store.Count(Tier.Hot, ContentType.Memory),
            HotKnowledge: _store.Count(Tier.Hot, ContentType.Knowledge),
            WarmMemories: _store.Count(Tier.Warm, ContentType.Memory),
            WarmKnowledge: _store.Count(Tier.Warm, ContentType.Knowledge),
            ColdMemories: _store.Count(Tier.Cold, ContentType.Memory),
            ColdKnowledge: _store.Count(Tier.Cold, ContentType.Knowledge),
            // I1: the Pinned fields now report the sticky-hot subset (the merged
            // replacement for the retired pinned tier; field name kept per Task 9).
            PinnedMemories: _store.List(Tier.Hot, ContentType.Memory,
                new ListEntriesOpts { StickyOnly = true }).Count,
            PinnedKnowledge: _store.List(Tier.Hot, ContentType.Knowledge,
                new ListEntriesOpts { StickyOnly = true }).Count);

        ct.ThrowIfCancellationRequested();

        // Option (b): enumerate KB collections via metadata filter. The
        // HierarchicalIndex writes {"type":"collection", ...} into the
        // cold_knowledge row metadata, so ListByMetadata with that single
        // filter is sufficient.
        var collectionRows = _store.ListByMetadata(
            Tier.Cold,
            ContentType.Knowledge,
            _collectionFilter);

        var collections = new KbCollectionSummaryDto[collectionRows.Count];
        for (var i = 0; i < collectionRows.Count; i++)
        {
            var entry = collectionRows[i];
            collections[i] = new KbCollectionSummaryDto(
                Id: entry.Id,
                Name: ExtractCollectionName(entry.MetadataJson));
        }

        // totalChunks = all cold_knowledge rows minus the collection rows.
        // Document + chunk rows both count as "chunks" from the TS status
        // perspective (system-tools.ts).
        var coldKnowledge = tierSizes.ColdKnowledge;
        var totalChunks = coldKnowledge - collectionRows.Count;
        if (totalChunks < 0) totalChunks = 0;
        var kb = new KbStatusDto(Collections: collections, TotalChunks: totalChunks);

        long? sizeBytes = null;
        try
        {
            var fi = new FileInfo(_options.DbPath);
            if (fi.Exists) sizeBytes = fi.Length;
        }
        catch (Exception ex) when (
            ex is IOException
            || ex is UnauthorizedAccessException
            || ex is System.Security.SecurityException
            || ex is ArgumentException
            || ex is PathTooLongException
            || ex is NotSupportedException)
        {
            // Size is best-effort. Leave null on any filesystem hiccup.
            sizeBytes = null;
        }

        var db = new DbStatusDto(
            Path: _options.DbPath,
            SizeBytes: sizeBytes,
            SessionId: _sessionLifecycle.SessionId);

        var embedding = new EmbeddingStatusDto(
            Model: _options.EmbeddingModel,
            Dimensions: _options.EmbeddingDimensions);

        // TODO: always zeros/null. Retrieval/outcome telemetry is persisted
        // (RetrievalEventLog) but not read here; eval_report has the real
        // numbers. Kept as a stub so the wire shape is stable.
        var activity = new ActivityStatusDto(
            Retrievals7d: 0,
            AvgTopScore7d: null,
            PositiveOutcomes7d: 0,
            NegativeOutcomes7d: 0);

        // TODO: always null. CompactionLog is persisted but not read here.
        // null = "no compactions recorded".
        LastCompactionDto? lastCompaction = null;

        // Sync backlog visibility. Best-effort: any read failure (locked DB,
        // missing tables in non-standard schemas) yields null rather than
        // taking the whole status call down.
        SyncBacklogDto? syncBacklog = null;
        if (_syncBacklog is not null)
        {
            try
            {
                var snap = _syncBacklog.Read();
                syncBacklog = new SyncBacklogDto(
                    MemoryUnsynced: snap.MemoryUnsynced,
                    UsageUnsynced: snap.UsageUnsynced,
                    RetrievalUnsynced: snap.RetrievalUnsynced,
                    CompactionUnsynced: snap.CompactionUnsynced,
                    SkillUsageUnsynced: snap.SkillUsageUnsynced,
                    Retrying: snap.Retrying,
                    OldestUnsyncedAt: snap.OldestUnsyncedAt);
            }
            catch
            {
                syncBacklog = null;
            }
        }

        // Background-task surfacing (v3.0.4). status MAY surface terminal states
        // too (running/completed/failed); only Idle (or no progress) yields null.
        // setup is null here — the provisioned notice is consumed by session_start.
        ReindexStatusDto? reindex = null;
        if (_reindexProgress is not null)
        {
            var snap = _reindexProgress.Snapshot();
            string? state = snap.State switch
            {
                ReindexProgress.Phase.Running => "running",
                ReindexProgress.Phase.Completed => "completed",
                ReindexProgress.Phase.Failed => "failed",
                _ => null, // Idle → not surfaced
            };
            if (state is not null)
                reindex = new ReindexStatusDto(state, snap.Done, snap.Total, snap.Model);
        }

        // transcripts — the archive's re-embed after an embedder change, read live (sub-spec 2026-11-30, section 7).
        var transcripts = TranscriptTasksReport.Read(_transcriptTasks);
        var loading = _loading is null ? null : LoadingReport.ForStatus(_loading());
        var backgroundTasks = reindex is null && transcripts is null && loading is null
            ? null
            : new BackgroundTasksDto(reindex, null, transcripts, loading);

        // one read, so the name and the block belong together
        var current = _storage?.Invoke();

        var dto = new StatusResultDto(
            TierSizes: tierSizes,
            KnowledgeBase: kb,
            Db: db,
            Embedding: embedding,
            Activity: activity,
            LastCompaction: lastCompaction,
            SyncBacklog: syncBacklog,
            BackgroundTasks: backgroundTasks,
            Storage: current?.Storage ?? _options.StorageMode,
            Sync: current?.Sync is { } read ? ReadGitSyncBlock(read) : null);

        var jsonText = JsonSerializer.Serialize(dto, JsonContext.Default.StatusResultDto);

        return Task.FromResult(new ToolCallResult
        {
            Content = new[] { new ToolContent { Type = "text", Text = jsonText } },
            IsError = false,
        });
    }

    /// <summary>
    /// The git sync block (D7): the reader's block mapped field by field (an unreadable block sets <c>error</c>, its
    /// counts are zero). A reader that throws gives zero counts and <c>error</c> = the exception message through the
    /// reader's own sanitiser; the status tool never fails because of it.
    /// </summary>
    private static SyncStatusDto ReadGitSyncBlock(Func<SyncReport.Block> read)
    {
        SyncReport.Block block;
        try
        {
            block = read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new SyncStatusDto(
                Remote: null, Branch: null, LastSuccess: null, LastError: null, FormatTooNew: false,
                Blocked: 0, Rejected: 0, Ineligible: 0, ApplyFailed: 0, ApplyFailedMaxAttempts: 0,
                PinsAwaitingReview: 0, Conflicts: 0, HeldDeletions: 0, HeldDeletionsAccepted: 0,
                ClockWarnings: Array.Empty<string>(), SidelinedClones: 0,
                Error: GitSyncStatusReader.Sanitise(ex.Message));
        }

        return new SyncStatusDto(
            Remote: OrNull(block.Remote),
            Branch: OrNull(block.Branch),
            LastSuccess: FSharpOption<DateTimeOffset>.get_IsSome(block.LastSuccess)
                ? SyncCycle.okValue(block.LastSuccess.Value)
                : null,
            LastError: OrNull(block.LastError),
            FormatTooNew: block.FormatTooNew,
            Blocked: block.Blocked,
            Rejected: block.Rejected,
            Ineligible: block.Ineligible,
            ApplyFailed: block.ApplyFailed,
            ApplyFailedMaxAttempts: block.ApplyFailedMaxAttempts,
            PinsAwaitingReview: block.PinsAwaitingReview,
            Conflicts: block.Conflicts,
            HeldDeletions: block.HeldDeletions,
            HeldDeletionsAccepted: block.HeldDeletionsAccepted,
            ClockWarnings: block.ClockWarnings is null ? Array.Empty<string>() : System.Linq.Enumerable.ToArray(block.ClockWarnings),
            SidelinedClones: block.SidelinedClones,
            Error: OrNull(block.Unreadable));
    }

    private static string? OrNull(FSharpOption<string>? option) =>
        FSharpOption<string>.get_IsSome(option) ? option!.Value : null;

    /// <summary>
    /// Extracts the <c>name</c> field from a collection metadata JSON blob.
    /// Returns null if the blob is missing, not an object, lacks a string
    /// <c>name</c> property, or fails to parse. Lenient by design: a
    /// malformed metadata row should not take down the status call.
    /// </summary>
    private static string? ExtractCollectionName(string metadataJson)
    {
        if (string.IsNullOrEmpty(metadataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("name", out var nameProp)) return null;
            return nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

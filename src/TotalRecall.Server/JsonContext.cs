// src/TotalRecall.Server/JsonContext.cs
//
// Source-generated System.Text.Json context for all MCP wire-protocol message
// shapes handled by TotalRecall.Server. Using [JsonSerializable] on a partial
// JsonSerializerContext produces AOT- and trim-safe (de)serializers, avoiding
// the reflection-based code paths that the spike's JsonNode-based McpServer
// relied on.
//
// Notes on shape choices:
//   - JSON-RPC `id` is `string | number | null` on the wire. We model it as
//     JsonElement? so either form round-trips without loss.
//   - Tool arguments and input schemas are arbitrary JSON. JsonElement is
//     AOT-friendly when reached through a source-gen context (unlike JsonNode,
//     which drags reflection-based serializers along).
//   - Task 4.12 flipped the context-wide DefaultIgnoreCondition from
//     WhenWritingNull to Never. Rationale: TS JSON.stringify emits literal
//     `null` for fields whose value is `null` (only `undefined` is omitted),
//     and TR's TS handlers return `null` — not `undefined` — for stubbed
//     optional fields (e.g. StatusHandler's lastCompaction, SessionInit's
//     smokeTest/regressionAlerts, and warmSweep/projectDocs/project when
//     there is nothing to report; smokeTest is null unless a kept
//     self-test failure is reported). Emitting literal
//     `null` keeps the .NET server byte-compatible with the TS wire shape.
//     Fields that TS deliberately leaves `undefined` (e.g. ModelNotReadyPayload.hint)
//     still need omission — they carry a per-field
//     [JsonIgnore(Condition = WhenWritingNull)] override.
//
// Task 4.0 does NOT rewire McpServer.cs to use this context — that is Task 4.1.
// This file only declares the types and the source-gen surface.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace TotalRecall.Server;

// ---------- JSON-RPC envelope ----------

// Per-field [JsonIgnore(WhenWritingNull)] on the envelope types preserves
// JSON-RPC 2.0 conformance under the Task 4.12 context-wide flip to
// DefaultIgnoreCondition = Never: a response must carry EITHER "result" OR
// "error", never both. If we let the new Never default through, every
// success response would emit "error":null and every error response would
// emit "result":null — non-compliant. The field-level overrides keep the
// envelope lean while allowing DTO payloads to emit literal nulls.
public sealed record JsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string Jsonrpc { get; init; } = "2.0";

    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = "";

    [JsonPropertyName("params"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; init; }
}

public sealed record JsonRpcResponse
{
    [JsonPropertyName("jsonrpc")]
    public string Jsonrpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("result"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Result { get; init; }

    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonRpcError? Error { get; init; }
}

public sealed record JsonRpcError
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("message")]
    public string Message { get; init; } = "";

    [JsonPropertyName("data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Data { get; init; }
}

public sealed record NotificationMessage
{
    [JsonPropertyName("jsonrpc")]
    public string Jsonrpc { get; init; } = "2.0";

    [JsonPropertyName("method")]
    public string Method { get; init; } = "";

    [JsonPropertyName("params"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; init; }
}

// ---------- initialize ----------

public sealed record InitializeResult
{
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; init; } = "";

    [JsonPropertyName("serverInfo")]
    public ServerInfo ServerInfo { get; init; } = new();

    [JsonPropertyName("capabilities")]
    public ServerCapabilities Capabilities { get; init; } = new();
}

public sealed record ServerInfo
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("version")]
    public string Version { get; init; } = "";
}

public sealed record ServerCapabilities
{
    [JsonPropertyName("tools")]
    public ToolsCapability? Tools { get; init; }
}

public sealed record ToolsCapability
{
    // TS emits `tools: {}` without listChanged when not supported; retain
    // omission under the Task 4.12 Never default via a per-field override.
    [JsonPropertyName("listChanged"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ListChanged { get; init; }
}

// ---------- tools/list ----------

public sealed record ToolsListResult
{
    [JsonPropertyName("tools")]
    public ToolSpec[] Tools { get; init; } = System.Array.Empty<ToolSpec>();
}

public sealed record ToolSpec
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("inputSchema")]
    public JsonElement InputSchema { get; init; }

    /// <summary>MCP <c>_meta</c>. The key is left out, never written as <c>null</c>, when unset.</summary>
    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Meta { get; init; }
}

// ---------- tools/call ----------

public sealed record ToolsCallParams
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("arguments")]
    public JsonElement? Arguments { get; init; }

    // Any JSON: only an object with a string or number progressToken is read.
    [JsonPropertyName("_meta")]
    public JsonElement? Meta { get; init; }
}

public sealed record ProgressParams
{
    [JsonPropertyName("progressToken")]
    public JsonElement ProgressToken { get; init; }

    [JsonPropertyName("progress")]
    public long Progress { get; init; }

    [JsonPropertyName("message")]
    public string Message { get; init; } = "";
}

public sealed record ToolCallResult
{
    [JsonPropertyName("content")]
    public ToolContent[] Content { get; init; } = System.Array.Empty<ToolContent>();

    // TS only sets isError when true; keep omission semantics under the
    // Task 4.12 Never default.
    [JsonPropertyName("isError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsError { get; init; }
}

public sealed record ToolContent
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "text";

    [JsonPropertyName("text")]
    public string Text { get; init; } = "";
}

// ---------- Task 4.5: ErrorTranslator payload ----------
//
// Wire shape for ModelNotReadyException → MCP tool error response. Mirrors
// the TS `error-translate.ts` payload one-for-one (error / modelName /
// reason / hint / message). TS builds the payload with `hint` assigned
// `undefined` when unset; `JSON.stringify` then OMITS undefined fields. So
// the .NET wire shape must also omit `hint` when null — which we achieve
// with a per-field [JsonIgnore(WhenWritingNull)] override against the
// context-wide DefaultIgnoreCondition = Never default (Task 4.12).
public sealed record ModelNotReadyPayload(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("modelName")] string ModelName,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("hint")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint,
    [property: JsonPropertyName("message")] string Message);

// ---------- Task 4.7: memory_search result payload ----------
//
// DTOs serialized by MemorySearchHandler. Field names match the original TS
// SearchResult shape exactly so the MCP wire output is byte-compatible: `entry`, `score`, `tier`,
// `content_type`, `rank`. The `entry` object mirrors the fields TS
// exposes on a memory/knowledge row.

public sealed record MemorySearchResultDto(
    [property: JsonPropertyName("entry")] EntryDto Entry,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("rank")] int Rank);

// Envelope returned by memory_search: the retrieval-event id (for memory_feedback)
// plus the result array. Empty retrievalId when no telemetry sink is wired.
public sealed record MemorySearchResponseDto(
    [property: JsonPropertyName("retrievalId")] string RetrievalId,
    [property: JsonPropertyName("results")] MemorySearchResultDto[] Results);

// ---------- panel_search result payload (#280) ----------
//
// Optional fields are left out, not written as null. `remote`, `content` and
// `cut` appear only on results from the remote knowledge base.
public sealed record PanelSearchResultDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("project")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Project,
    [property: JsonPropertyName("source")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("preview")] string Preview,
    [property: JsonPropertyName("remote")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Remote = null,
    [property: JsonPropertyName("content")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Content = null,
    [property: JsonPropertyName("cut")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Cut = null);

public sealed record PanelSearchResponseDto(
    [property: JsonPropertyName("results")] PanelSearchResultDto[] Results);

// ---------- Task 1.6: memory_feedback result payload ----------
//
// Wire shape returned by the assistant-only memory_feedback tool. `updated`
// is true when the retrievalId matched an existing event (outcome recorded),
// false for an unknown id (idempotent no-op).
public sealed record MemoryFeedbackResultDto(
    [property: JsonPropertyName("updated")] bool Updated);

// ---------- Task 4.8: memory_get result payload ----------
//
// Wire shape: `{tier, content_type, entry}`.
// Handler returns JSON `null` if no row matches across the 6 tables.
public sealed record MemoryGetResultDto(
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("entry")] EntryDto Entry);

// ---------- memory_get_all dump payload ----------
//
// Convenience tool that dumps all entries matching the requested tier
// (default warm) across both Memory and Knowledge content types, with
// optional source_tool / tags metadata filters. No pagination — full dump.
public sealed record MemoryGetAllResultDto(
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("entries")] EntryDto[] Entries,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("max_results")] int MaxResults);

// ---------- Task 4.9: kb_search / kb_ingest_file / kb_ingest_dir payloads ----------
//
// kb_search wire shape: `{results, hierarchicalMatch, needsSummary}`. KbSearchHandler
// hand-assembles this envelope (rather than using a source-gen DTO) so the
// `hierarchicalMatch: null` sentinel survives JsonContext's
// DefaultIgnoreCondition=WhenWritingNull and stays byte-compatible with
// TS's JSON.stringify output. The `results` array is still source-gen'd
// via MemorySearchResultDto[].

// kb_ingest_file wire shape. Mirrors the .NET IngestFileResult record
// (src/TotalRecall.Infrastructure/Ingestion/FileIngester.cs). Field names
// are snake_case to line up with the TS ingest.ts output as closely as the
// .NET record structure allows.
public sealed record IngestFileResultDto(
    [property: JsonPropertyName("document_id")] string DocumentId,
    [property: JsonPropertyName("chunk_count")] int ChunkCount,
    [property: JsonPropertyName("validation_passed")] bool ValidationPassed,
    [property: JsonPropertyName("validation")] ValidationResultDto Validation);

public sealed record ValidationResultDto(
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("probes")] ProbeResultDto[] Probes);

public sealed record ProbeResultDto(
    [property: JsonPropertyName("chunk_index")] int ChunkIndex,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("passed")] bool Passed);

// kb_ingest_dir wire shape. Mirrors IngestDirectoryResult.
public sealed record IngestDirectoryResultDto(
    [property: JsonPropertyName("collection_id")] string CollectionId,
    [property: JsonPropertyName("document_count")] int DocumentCount,
    [property: JsonPropertyName("total_chunks")] int TotalChunks,
    [property: JsonPropertyName("errors")] string[] Errors,
    [property: JsonPropertyName("validation_passed")] bool ValidationPassed,
    [property: JsonPropertyName("validation_failures")] string[] ValidationFailures);

public sealed record EntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("tags")] string[] Tags,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("updated_at")] long UpdatedAt,
    [property: JsonPropertyName("last_accessed_at")] long LastAccessedAt,
    [property: JsonPropertyName("access_count")] int AccessCount,
    [property: JsonPropertyName("decay_score")] double DecayScore,
    [property: JsonPropertyName("scope")] string Scope);

// ---------- Task 4.10: session_end / session_context payloads ----------
//
// session_end currently returns a stub: compactHotTier has not been ported
// to .NET Infrastructure (Plan 5+). The Details field from the TS shape is
// intentionally omitted because source-gen cannot handle `object?` payloads
// and the stub always has nothing to put there.
public sealed record SessionEndResultDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("carryForward")] int CarryForward,
    [property: JsonPropertyName("promoted")] int Promoted,
    [property: JsonPropertyName("discarded")] int Discarded)
{
    /// <summary>Git sync at session end (#184); null outside exact git mode.</summary>
    [JsonPropertyName("sync")]
    public GitSessionSyncDto? Sync { get; init; }
}

// session_context wire shape. Mirrors TS session-tools.ts:390-393:
// `{entryCount: int, context: string}`. The context string is the
// formatted hot-tier listing assembled by SessionContextHandler.
public sealed record SessionContextResultDto(
    [property: JsonPropertyName("entryCount")] int EntryCount,
    [property: JsonPropertyName("context")] string Context);

// ---------- Task 4.11: status payload ----------
//
// Structured status shape returned by StatusHandler (a scoped subset of the original
// TS shape). Plan 4 scope covers tierSizes, knowledgeBase, db, embedding, activity (stub), and
// lastCompaction (stub). Last-session-age lives in the session_start
// domain and is intentionally NOT surfaced here.
public sealed record StatusResultDto(
    [property: JsonPropertyName("tierSizes")] TierSizesDto TierSizes,
    [property: JsonPropertyName("knowledgeBase")] KbStatusDto KnowledgeBase,
    [property: JsonPropertyName("db")] DbStatusDto Db,
    [property: JsonPropertyName("embedding")] EmbeddingStatusDto Embedding,
    [property: JsonPropertyName("activity")] ActivityStatusDto Activity,
    [property: JsonPropertyName("lastCompaction")] LastCompactionDto? LastCompaction,
    [property: JsonPropertyName("syncBacklog")] SyncBacklogDto? SyncBacklog,
    [property: JsonPropertyName("backgroundTasks")] BackgroundTasksDto? BackgroundTasks = null,
    [property: JsonPropertyName("storage")] string Storage = "sqlite",
    [property: JsonPropertyName("sync")] SyncStatusDto? Sync = null);

// Git sync part 6 (D7): the git sync block of the status tool, present only when the engine runs in the `git` storage
// mode (null in every other mode, a literal null under DefaultIgnoreCondition = Never). Counts plus one sanitised
// line; the damaged clone's path is deliberately not carried. `lastSuccess` is the SyncCycle.okValue form of the
// instant; `error` says why the counts could not be read (they are then zero).
public sealed record SyncStatusDto(
    [property: JsonPropertyName("remote")] string? Remote,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("lastSuccess")] string? LastSuccess,
    [property: JsonPropertyName("lastError")] string? LastError,
    [property: JsonPropertyName("formatTooNew")] bool FormatTooNew,
    [property: JsonPropertyName("blocked")] int Blocked,
    [property: JsonPropertyName("rejected")] int Rejected,
    [property: JsonPropertyName("ineligible")] int Ineligible,
    [property: JsonPropertyName("applyFailed")] int ApplyFailed,
    [property: JsonPropertyName("applyFailedMaxAttempts")] int ApplyFailedMaxAttempts,
    [property: JsonPropertyName("pinsAwaitingReview")] int PinsAwaitingReview,
    [property: JsonPropertyName("conflicts")] int Conflicts,
    [property: JsonPropertyName("heldDeletions")] int HeldDeletions,
    [property: JsonPropertyName("heldDeletionsAccepted")] int HeldDeletionsAccepted,
    [property: JsonPropertyName("clockWarnings")] string[] ClockWarnings,
    [property: JsonPropertyName("sidelinedClones")] int SidelinedClones,
    [property: JsonPropertyName("error")] string? Error);

// Outbound sync queue + skill_usage_events backlog visibility. Null when the
// handler doesn't have a SQLite connection (e.g. tests, cortex-only modes).
// SyncQueue has no hard dead-letter gate — items back off exponentially
// (capped at 1h) but always retry. Non-zero `retrying` indicates items have
// failed at least once and may signal cortex-reachability problems.
public sealed record SyncBacklogDto(
    [property: JsonPropertyName("memoryUnsynced")] int MemoryUnsynced,
    [property: JsonPropertyName("usageUnsynced")] int UsageUnsynced,
    [property: JsonPropertyName("retrievalUnsynced")] int RetrievalUnsynced,
    [property: JsonPropertyName("compactionUnsynced")] int CompactionUnsynced,
    [property: JsonPropertyName("skillUsageUnsynced")] int SkillUsageUnsynced,
    [property: JsonPropertyName("retrying")] int Retrying,
    [property: JsonPropertyName("oldestUnsyncedAt")] DateTime? OldestUnsyncedAt);

public sealed record TierSizesDto(
    [property: JsonPropertyName("hot_memories")] int HotMemories,
    [property: JsonPropertyName("hot_knowledge")] int HotKnowledge,
    [property: JsonPropertyName("warm_memories")] int WarmMemories,
    [property: JsonPropertyName("warm_knowledge")] int WarmKnowledge,
    [property: JsonPropertyName("cold_memories")] int ColdMemories,
    [property: JsonPropertyName("cold_knowledge")] int ColdKnowledge,
    // pinned_* = sticky-hot (tier merged in v2); JSON names kept for wire back-compat.
    [property: JsonPropertyName("pinned_memories")] int PinnedMemories,
    [property: JsonPropertyName("pinned_knowledge")] int PinnedKnowledge);

public sealed record KbStatusDto(
    [property: JsonPropertyName("collections")] KbCollectionSummaryDto[] Collections,
    [property: JsonPropertyName("totalChunks")] int TotalChunks);

public sealed record KbCollectionSummaryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name);

public sealed record DbStatusDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sizeBytes")] long? SizeBytes,
    [property: JsonPropertyName("sessionId")] string SessionId);

public sealed record EmbeddingStatusDto(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("dimensions")] int Dimensions);

public sealed record ActivityStatusDto(
    [property: JsonPropertyName("retrievals7d")] int Retrievals7d,
    [property: JsonPropertyName("avgTopScore7d")] double? AvgTopScore7d,
    [property: JsonPropertyName("positiveOutcomes7d")] int PositiveOutcomes7d,
    [property: JsonPropertyName("negativeOutcomes7d")] int NegativeOutcomes7d);

public sealed record LastCompactionDto(
    [property: JsonPropertyName("timestamp")] long Timestamp,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("reason")] string Reason);

// ---------- v3.0.4: background-task surfacing ----------
//
// Host-agnostic, MCP-standard background-task progress relayed through
// session_start (SessionInitResult.BackgroundTasks) and status
// (StatusResultDto.BackgroundTasks). These tasks are surfaced:
//   - reindex — in-process embedding re-index progress (ReindexProgress).
//   - setup   — one-time "first-run binary download complete" notice, read
//               from the Node provisioner's `.provisioned.json` marker.
//   - transcripts — the transcript archive's re-embed after an embedder
//               change ("waiting" | "reembedding"); left out of the JSON when
//               null (the context's default writes nulls), so an idle archive
//               leaves backgroundTasks as it was.
//   - loading — the background loader's imports and self-test (LoadingReport);
//               left out of the JSON when there is nothing to say.
public sealed record BackgroundTasksDto(
    [property: JsonPropertyName("reindex")] ReindexStatusDto? Reindex,
    [property: JsonPropertyName("setup")]   SetupNoticeDto?   Setup,
    [property: JsonPropertyName("transcripts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    TranscriptTasksDto? Transcripts = null,
    [property: JsonPropertyName("loading"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    LoadingStatusDto? Loading = null);

public sealed record TranscriptTasksDto(
    [property: JsonPropertyName("state")] string State,   // "waiting" | "reembedding"
    [property: JsonPropertyName("done")] long Done,
    [property: JsonPropertyName("total")] long Total);

// step is the last step reached: with state "failed" it does not name the step that failed.
public sealed record LoadingStatusDto(
    [property: JsonPropertyName("state")] string State,   // "running" | "waiting" | "failed" | "completed" (status only)
    [property: JsonPropertyName("step")] string Step,     // "memories" | "usage" | "knowledge" | "selfTest"
    [property: JsonPropertyName("done")] int? Done,       // project-docs files looked at and found, once known
    [property: JsonPropertyName("total")] int? Total,
    [property: JsonPropertyName("errors")] int Errors);

public sealed record ReindexStatusDto(
    [property: JsonPropertyName("state")] string State,   // "running" | "completed" | "failed"
    [property: JsonPropertyName("done")] long Done,
    [property: JsonPropertyName("total")] long Total,
    [property: JsonPropertyName("model")] string Model);

public sealed record SetupNoticeDto(
    [property: JsonPropertyName("event")] string Event,        // "provisioned"
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("durationMs")] long DurationMs);

// ---- Task 6.0a: memory admin DTOs ----
//
// Wire shapes for the 7 new MCP handlers added in Plan 6 Task 6.0a
// (memory_promote, memory_demote, memory_inspect, memory_history,
// memory_lineage, memory_export, memory_import). These mirror the CLI
// command outputs but are serialized through source-gen JsonContext
// instead of the CLI's hand-rolled JSON writers, so AOT publish stays
// trim-clean.

public sealed record MemoryMoveResultDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("from_tier")] string FromTier,
    [property: JsonPropertyName("from_content_type")] string FromContentType,
    [property: JsonPropertyName("to_tier")] string ToTier,
    [property: JsonPropertyName("to_content_type")] string ToContentType,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("note"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

// Full-fat entry detail for memory_inspect. Extends EntryDto with the
// location (tier / content_type), source_tool / parent_id / collection_id /
// metadata that CLI `memory inspect` also shows, and an optional
// compaction_history entry sourced from CompactionLog.GetByTargetEntryId.
public sealed record MemoryInspectResultDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("source_tool")] string? SourceTool,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("tags")] string[] Tags,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("updated_at")] long UpdatedAt,
    [property: JsonPropertyName("last_accessed_at")] long LastAccessedAt,
    [property: JsonPropertyName("access_count")] int AccessCount,
    [property: JsonPropertyName("decay_score")] double DecayScore,
    [property: JsonPropertyName("parent_id")] string? ParentId,
    [property: JsonPropertyName("collection_id")] string? CollectionId,
    [property: JsonPropertyName("metadata")] string Metadata,
    [property: JsonPropertyName("compaction_history")] CompactionMovementDto? CompactionHistory);

// Wire projection of an Infrastructure.Telemetry.CompactionMovementRow.
// Used by both memory_history (array) and memory_inspect (single, optional).
public sealed record CompactionMovementDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("timestamp")] long Timestamp,
    [property: JsonPropertyName("session_id")] string? SessionId,
    [property: JsonPropertyName("source_tier")] string SourceTier,
    [property: JsonPropertyName("target_tier")] string? TargetTier,
    [property: JsonPropertyName("source_entry_ids")] string[] SourceEntryIds,
    [property: JsonPropertyName("target_entry_id")] string? TargetEntryId,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record MemoryHistoryResultDto(
    [property: JsonPropertyName("movements")] CompactionMovementDto[] Movements,
    [property: JsonPropertyName("count")] int Count);

// ---- recent command: memory_recent ----
//
// Compact, newest-first listing of memory entries across tiers. Preview is a
// whitespace-collapsed, length-capped slice of content (full text via
// memory_inspect). The result envelope echoes the applied order/filters.
public sealed record RecentEntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("entry_type")] string EntryType,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("updated_at")] long UpdatedAt,
    [property: JsonPropertyName("last_accessed_at")] long LastAccessedAt,
    [property: JsonPropertyName("preview")] string Preview);

public sealed record MemoryRecentResultDto(
    [property: JsonPropertyName("entries")] RecentEntryDto[] Entries,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("order")] string Order,
    [property: JsonPropertyName("tier")] string? Tier,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("project")] string? Project);

// Lineage tree node. Sources is null for leaf nodes so the field stays
// consistent with the CLI hand-rolled shape (which omits empty sources on
// leaves via conditional key emission).
public sealed record LineageNodeDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("compaction_log_id")] string? CompactionLogId,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("timestamp")] long? Timestamp,
    [property: JsonPropertyName("source_tier")] string? SourceTier,
    [property: JsonPropertyName("target_tier")] string? TargetTier,
    [property: JsonPropertyName("sources")] LineageNodeDto[]? Sources);

// memory_export entry — mirrors the export envelope row. Kept separate
// from EntryDto because the export shape carries (tier, content_type,
// source_tool, parent_id, collection_id, metadata) alongside the core
// Entry fields, and re-uses the same snake_case wire names the CLI's
// hand-rolled writer emits.
public sealed record ExportEntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("source_tool")] string? SourceTool,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("tags")] string[] Tags,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("updated_at")] long UpdatedAt,
    [property: JsonPropertyName("last_accessed_at")] long LastAccessedAt,
    [property: JsonPropertyName("access_count")] int AccessCount,
    [property: JsonPropertyName("decay_score")] double DecayScore,
    [property: JsonPropertyName("parent_id")] string? ParentId,
    [property: JsonPropertyName("collection_id")] string? CollectionId,
    [property: JsonPropertyName("metadata")] string Metadata,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("content_type")] string ContentType,
    // Tier model v2 (Task 9): sticky-hot is the merged replacement for the
    // retired pinned tier. `tier` serializes as "hot" for a pinned entry; this
    // flag carries the pin so export/import round-trips preserve it. Defaults
    // false; older exports without the field deserialize as non-sticky.
    [property: JsonPropertyName("sticky")] bool Sticky = false);

public sealed record MemoryExportResultDto(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("exported_at")] long ExportedAt,
    [property: JsonPropertyName("entries")] ExportEntryDto[] Entries);

public sealed record MemoryImportResultDto(
    [property: JsonPropertyName("imported_count")] int ImportedCount,
    [property: JsonPropertyName("skipped_count")] int SkippedCount,
    [property: JsonPropertyName("errors")] string[] Errors);

// ---- memory_list: paginated listing with filters ----
public sealed record MemoryListEntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("source_tool")] string? SourceTool,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("tags")] string[] Tags,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("updated_at")] long UpdatedAt,
    [property: JsonPropertyName("scope")] string Scope);

public sealed record MemoryListResultDto(
    [property: JsonPropertyName("entries")] MemoryListEntryDto[] Entries,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("limit")] int Limit,
    [property: JsonPropertyName("offset")] int Offset);

// ---- Task 6.0b: KB admin DTOs ----
//
// Wire shapes for the 4 KB-admin MCP handlers added in Plan 6 Task 6.0b
// (kb_list_collections, kb_refresh, kb_remove, kb_summarize). These mirror
// the corresponding CLI command outputs (and the original TS kb_summarize tool,
// which is a parity port that never landed in Plan 5).

public sealed record KbCollectionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("document_count")] int DocumentCount,
    [property: JsonPropertyName("chunk_count")] int ChunkCount,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("source_path")] string? SourcePath);

public sealed record KbListCollectionsResultDto(
    [property: JsonPropertyName("collections")] KbCollectionDto[] Collections,
    [property: JsonPropertyName("count")] int Count);

public sealed record KbRefreshResultDto(
    [property: JsonPropertyName("collection_id")] string CollectionId,
    [property: JsonPropertyName("files")] int Files,
    [property: JsonPropertyName("chunks")] int Chunks,
    [property: JsonPropertyName("refreshed")] bool Refreshed);

public sealed record KbRemoveResultDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("removed")] bool Removed,
    [property: JsonPropertyName("cascaded_count")] int CascadedCount);

public sealed record KbSummarizeResultDto(
    [property: JsonPropertyName("collection")] string Collection,
    [property: JsonPropertyName("summarized")] bool Summarized);

// kb_summarize not-found wire shape — matches the original TS error string
// exactly so MCP clients that key off
// the error text keep working post-port.
public sealed record KbErrorDto(
    [property: JsonPropertyName("error")] string Error);

// ---- Task 6.0c: Eval DTOs ----
//
// Wire shapes for the 5 new MCP handlers added in Plan 6 Task 6.0c
// (eval_report, eval_benchmark, eval_compare, eval_snapshot, eval_grow).
// These mirror the JSON emitted by the corresponding CLI commands
// (`total-recall eval …`), but are routed through source-gen JsonContext
// instead of the CLI's hand-rolled writers so the AOT publish path stays
// reflection-free. camelCase wire names preserve byte compatibility with
// the CLI's `--json` output where it exists.

public sealed record EvalReportTierDto(
    [property: JsonPropertyName("precision")] double Precision,
    [property: JsonPropertyName("hitRate")] double HitRate,
    [property: JsonPropertyName("avgScore")] double AvgScore,
    [property: JsonPropertyName("count")] int Count);

public sealed record EvalReportContentTypeDto(
    [property: JsonPropertyName("precision")] double Precision,
    [property: JsonPropertyName("hitRate")] double HitRate,
    [property: JsonPropertyName("count")] int Count);

public sealed record EvalReportMissDto(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("topScore")] double? TopScore,
    [property: JsonPropertyName("timestamp")] long Timestamp);

public sealed record EvalReportCompactionHealthDto(
    [property: JsonPropertyName("totalCompactions")] int TotalCompactions,
    [property: JsonPropertyName("avgPreservationRatio")] double? AvgPreservationRatio,
    [property: JsonPropertyName("entriesWithDrift")] int EntriesWithDrift);

public sealed record EvalReportResultDto(
    [property: JsonPropertyName("precision")] double Precision,
    [property: JsonPropertyName("hitRate")] double HitRate,
    [property: JsonPropertyName("missRate")] double MissRate,
    [property: JsonPropertyName("mrr")] double Mrr,
    [property: JsonPropertyName("avgLatencyMs")] double AvgLatencyMs,
    [property: JsonPropertyName("totalEvents")] int TotalEvents,
    // The events with a resolved outcome: the ones the rates are computed over.
    [property: JsonPropertyName("scoredEvents")] int ScoredEvents,
    [property: JsonPropertyName("byTier")] System.Collections.Generic.Dictionary<string, EvalReportTierDto> ByTier,
    [property: JsonPropertyName("byContentType")] System.Collections.Generic.Dictionary<string, EvalReportContentTypeDto> ByContentType,
    [property: JsonPropertyName("topMisses")] EvalReportMissDto[] TopMisses,
    [property: JsonPropertyName("falsePositives")] EvalReportMissDto[] FalsePositives,
    [property: JsonPropertyName("compactionHealth")] EvalReportCompactionHealthDto CompactionHealth);

// Benchmark result wire shape mirrors BenchmarkResult (see
// src/TotalRecall.Infrastructure/Eval/BenchmarkRunner.cs).
public sealed record EvalBenchmarkDetailDto(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("expectedContains")] string ExpectedContains,
    [property: JsonPropertyName("topResult")] string? TopResult,
    [property: JsonPropertyName("topScore")] double TopScore,
    [property: JsonPropertyName("matched")] bool Matched,
    [property: JsonPropertyName("fuzzyMatched")] bool FuzzyMatched,
    [property: JsonPropertyName("hasNegativeAssertion")] bool HasNegativeAssertion,
    [property: JsonPropertyName("negativePass")] bool NegativePass);

public sealed record EvalBenchmarkResultDto(
    [property: JsonPropertyName("totalQueries")] int TotalQueries,
    [property: JsonPropertyName("exactMatchRate")] double ExactMatchRate,
    [property: JsonPropertyName("fuzzyMatchRate")] double FuzzyMatchRate,
    [property: JsonPropertyName("tierRoutingRate")] double TierRoutingRate,
    [property: JsonPropertyName("negativePassRate")] double NegativePassRate,
    [property: JsonPropertyName("avgLatencyMs")] double AvgLatencyMs,
    [property: JsonPropertyName("details")] EvalBenchmarkDetailDto[] Details);

// eval_compare — mirrors ComparisonResult plus the resolved before/after ids.
public sealed record EvalCompareDeltasDto(
    [property: JsonPropertyName("precision")] double Precision,
    [property: JsonPropertyName("hitRate")] double HitRate,
    [property: JsonPropertyName("mrr")] double Mrr,
    [property: JsonPropertyName("missRate")] double MissRate,
    [property: JsonPropertyName("avgLatencyMs")] double AvgLatencyMs);

public sealed record EvalCompareQueryDiffDto(
    [property: JsonPropertyName("queryText")] string QueryText,
    [property: JsonPropertyName("beforeOutcome")] string BeforeOutcome,
    [property: JsonPropertyName("afterOutcome")] string AfterOutcome,
    [property: JsonPropertyName("beforeScore")] double? BeforeScore,
    [property: JsonPropertyName("afterScore")] double? AfterScore);

public sealed record EvalCompareResultDto(
    [property: JsonPropertyName("beforeId")] string BeforeId,
    [property: JsonPropertyName("afterId")] string AfterId,
    [property: JsonPropertyName("deltas")] EvalCompareDeltasDto Deltas,
    [property: JsonPropertyName("regressions")] EvalCompareQueryDiffDto[] Regressions,
    [property: JsonPropertyName("improvements")] EvalCompareQueryDiffDto[] Improvements,
    [property: JsonPropertyName("warning"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Warning);

// eval_snapshot
public sealed record EvalSnapshotResultDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("deduped")] bool Deduped);

// eval_grow — single tool covers list + resolve actions (dispatched on `action` arg).
public sealed record EvalGrowCandidateDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("queryText")] string QueryText,
    [property: JsonPropertyName("topScore")] double TopScore,
    [property: JsonPropertyName("topResultContent")] string? TopResultContent,
    [property: JsonPropertyName("topResultEntryId")] string? TopResultEntryId,
    [property: JsonPropertyName("firstSeen")] long FirstSeen,
    [property: JsonPropertyName("lastSeen")] long LastSeen,
    [property: JsonPropertyName("timesSeen")] int TimesSeen,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("sensitive")] bool Sensitive);

public sealed record EvalGrowListResultDto(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("candidates")] EvalGrowCandidateDto[] Candidates,
    [property: JsonPropertyName("count")] int Count);

public sealed record EvalGrowBlockedDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("reasons")] string[] Reasons);

public sealed record EvalGrowResolveResultDto(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("accepted")] int Accepted,
    [property: JsonPropertyName("rejected")] int Rejected,
    [property: JsonPropertyName("corpusEntries")] string[] CorpusEntries,
    [property: JsonPropertyName("benchmarkPath")] string BenchmarkPath,
    [property: JsonPropertyName("blocked")] EvalGrowBlockedDto[] Blocked);

// ---- Task 6.0d: Config + misc DTOs ----
//
// Wire shapes for the 4 final Plan 6 handlers: config_get, config_set,
// import_host, compact_now. ConfigGetHandler does NOT use a source-gen
// DTO for its return value — its result shape is a dynamic tree of
// TomlTable/TomlArray/scalar values and is written directly via
// Utf8JsonWriter. The other three handlers use the DTOs below.
//
// ConfigSetResultDto carries old_value/new_value as strings (not raw
// JsonElement) because the values we surface round-trip through TOML
// coercion (bool/long/double/string) and a uniform string representation
// keeps the wire shape trivially source-gen-friendly. Clients that need
// the typed value can call config_get after the set.

public sealed record ConfigSetResultDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("old_value")] string? OldValue,
    [property: JsonPropertyName("new_value")] string? NewValue,
    [property: JsonPropertyName("written")] bool Written);

public sealed record ImportHostSourceDto(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("detected")] bool Detected,
    [property: JsonPropertyName("memories_imported")] int MemoriesImported,
    [property: JsonPropertyName("knowledge_imported")] int KnowledgeImported,
    [property: JsonPropertyName("skipped")] int Skipped,
    [property: JsonPropertyName("errors")] string[] Errors);

public sealed record ImportHostResultDto(
    [property: JsonPropertyName("results")] ImportHostSourceDto[] Results,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("knowledgeSkipped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? KnowledgeSkipped = null);

public sealed record CompactNowResultDto(
    [property: JsonPropertyName("compacted")] int Compacted,
    [property: JsonPropertyName("message")] string Message);

// ---------- Phase 3 idea 2c: tool cache DTOs ----------

// Property-body style (not the file's usual positional-record style) because
// the optional hit-only fields need per-property [JsonIgnore(WhenWritingNull)]
// to drop their keys from miss responses under the context-wide
// DefaultIgnoreCondition = Never.
public sealed record CacheCheckResultDto
{
    [JsonPropertyName("hit")]
    public bool Hit { get; init; }

    [JsonPropertyName("content"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; init; }

    [JsonPropertyName("cachedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CachedAt { get; init; }

    [JsonPropertyName("tokenSavings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TokenSavings { get; init; }
}

public sealed record CacheStoreResultDto
{
    [JsonPropertyName("stored")]
    public bool Stored { get; init; }

    [JsonPropertyName("tokenEstimate")]
    public int TokenEstimate { get; init; }
}

// ---------- Phase 3 idea 2c: kb_resolve DTOs ----------

public sealed record KbResolveChunkDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("content")] string Content);

// Property-body style for the same reason as CacheCheckResultDto: optional
// fields need per-property [JsonIgnore(WhenWritingNull)] to drop their keys
// from miss responses under the context-wide DefaultIgnoreCondition = Never.
public sealed record KbResolveResultDto
{
    [JsonPropertyName("found")]
    public bool Found { get; init; }

    [JsonPropertyName("collectionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CollectionId { get; init; }

    [JsonPropertyName("documentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocumentId { get; init; }

    [JsonPropertyName("chunkCount")]
    public int ChunkCount { get; init; }

    [JsonPropertyName("chunks")]
    public KbResolveChunkDto[] Chunks { get; init; } = System.Array.Empty<KbResolveChunkDto>();

    [JsonPropertyName("tokenEstimate")]
    public int TokenEstimate { get; init; }

    [JsonPropertyName("rawFileTokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RawFileTokens { get; init; }

    [JsonPropertyName("savings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Savings { get; init; }
}

// ---------- Phase 3 idea 2e: memory_extract DTOs ----------

public sealed record MemoryExtractEntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("content")] string Content);

public sealed record MemoryExtractResultDto
{
    [JsonPropertyName("stored")]
    public int Stored { get; init; }

    [JsonPropertyName("entries")]
    public MemoryExtractEntryDto[] Entries { get; init; } = System.Array.Empty<MemoryExtractEntryDto>();

    [JsonPropertyName("duplicatesSkipped")]
    public int DuplicatesSkipped { get; init; }
}

// ---------- Task 15: migrate_to_remote ----------

public sealed record MigrateToRemoteResultDto(
    [property: JsonPropertyName("migrated")] int Migrated,
    [property: JsonPropertyName("skipped")] int Skipped,
    [property: JsonPropertyName("errors")] int Errors,
    [property: JsonPropertyName("dry_run")] bool DryRun);

// ---------- insights ----------
//
// Wire shapes for the `insights` MCP tool — entry-level analysis of the
// memory store. camelCase wire names (via the context-wide policy + explicit
// JsonPropertyName) mirror the SPA InsightsResult type. The four
// HealthComponentDto sub-scores sum to HealthScore.

public sealed record HealthComponentDto(
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("max")] int Max,
    [property: JsonPropertyName("detail")] string Detail);

public sealed record HealthBreakdownDto(
    [property: JsonPropertyName("retrieval")] HealthComponentDto Retrieval,
    [property: JsonPropertyName("capture")] HealthComponentDto Capture,
    // pinned = sticky-hot (tier merged in v2); JSON name kept for wire back-compat.
    [property: JsonPropertyName("pinned")] HealthComponentDto Pinned,
    [property: JsonPropertyName("kb")] HealthComponentDto Kb);

// createdAt (epoch-ms) lets the Phase 3 "keep newest, delete the rest" UI action
// pick the newest member of a near-duplicate cluster client-side; the server's
// GroupId anchor is highest-scoring, not newest.
public sealed record NearDuplicateMemberDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("preview")] string Preview,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("createdAt")] long CreatedAt);

public sealed record NearDuplicateGroupDto(
    [property: JsonPropertyName("groupId")] string GroupId,
    [property: JsonPropertyName("topScore")] double TopScore,
    [property: JsonPropertyName("members")] NearDuplicateMemberDto[] Members);

public sealed record PinCandidateDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("preview")] string Preview,
    [property: JsonPropertyName("accessCount")] int AccessCount);

public sealed record RetrievalGapDto(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("timesSeen")] int TimesSeen,
    [property: JsonPropertyName("topScore")] double? TopScore);

public sealed record ThresholdPointDto(
    [property: JsonPropertyName("threshold")] double Threshold,
    [property: JsonPropertyName("hitRate")] double HitRate,
    [property: JsonPropertyName("precision")] double Precision,
    [property: JsonPropertyName("mrr")] double Mrr);

public sealed record ThresholdCurveDto(
    [property: JsonPropertyName("current")] double Current,
    [property: JsonPropertyName("points")] ThresholdPointDto[] Points);

public sealed record InsightsResultDto(
    [property: JsonPropertyName("healthScore")] int HealthScore,
    [property: JsonPropertyName("healthBreakdown")] HealthBreakdownDto HealthBreakdown,
    [property: JsonPropertyName("nearDuplicates")] NearDuplicateGroupDto[] NearDuplicates,
    [property: JsonPropertyName("pinCandidates")] PinCandidateDto[] PinCandidates,
    [property: JsonPropertyName("retrievalGaps")] RetrievalGapDto[] RetrievalGaps,
    [property: JsonPropertyName("thresholdCurve")] ThresholdCurveDto ThresholdCurve,
    // The hot and warm memories the near-duplicate search read, and how many there are.
    [property: JsonPropertyName("scannedMemories")] int ScannedMemories,
    [property: JsonPropertyName("scannableMemories")] int ScannableMemories);

// ---------- source-gen context ----------

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(JsonRpcRequest))]
[JsonSerializable(typeof(JsonRpcResponse))]
[JsonSerializable(typeof(JsonRpcError))]
[JsonSerializable(typeof(NotificationMessage))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(ServerInfo))]
[JsonSerializable(typeof(ServerCapabilities))]
[JsonSerializable(typeof(ToolsCapability))]
[JsonSerializable(typeof(ToolsListResult))]
[JsonSerializable(typeof(ToolSpec))]
[JsonSerializable(typeof(ToolsCallParams))]
[JsonSerializable(typeof(ProgressParams))]
[JsonSerializable(typeof(ToolCallResult))]
[JsonSerializable(typeof(ToolContent))]
[JsonSerializable(typeof(ModelNotReadyPayload))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(MemorySearchResultDto))]
[JsonSerializable(typeof(MemorySearchResultDto[]))]
[JsonSerializable(typeof(MemorySearchResponseDto))]
[JsonSerializable(typeof(PanelSearchResponseDto))]
[JsonSerializable(typeof(TranscriptSearchResponseDto))]
[JsonSerializable(typeof(TranscriptSearchHitDto))]
[JsonSerializable(typeof(TranscriptSearchModeDto))]
[JsonSerializable(typeof(TranscriptGetResponseDto))]
[JsonSerializable(typeof(TranscriptExchangeDto))]
[JsonSerializable(typeof(TranscriptSessionsResponseDto))]
[JsonSerializable(typeof(TranscriptSessionDto))]
[JsonSerializable(typeof(MemoryFeedbackResultDto))]
[JsonSerializable(typeof(EntryDto))]
[JsonSerializable(typeof(MemoryGetResultDto))]
[JsonSerializable(typeof(MemoryGetAllResultDto))]
[JsonSerializable(typeof(EntryDto[]))]
[JsonSerializable(typeof(IngestFileResultDto))]
[JsonSerializable(typeof(ValidationResultDto))]
[JsonSerializable(typeof(ProbeResultDto))]
[JsonSerializable(typeof(ProbeResultDto[]))]
[JsonSerializable(typeof(IngestDirectoryResultDto))]
// ---- Task 4.3: SessionLifecycle wire shapes ----
// Source-gen needs each nested record AND each generic collection element
// type registered explicitly so the AOT publisher does not have to walk
// reflection metadata. The IReadOnlyList<T> properties on SessionInitResult
// are covered by registering List<T> for each element type below.
[JsonSerializable(typeof(SessionInitResult))]
[JsonSerializable(typeof(ImportSummaryRow))]
[JsonSerializable(typeof(TierSummary))]
[JsonSerializable(typeof(WarmSweepResult))]
[JsonSerializable(typeof(ProjectDocsResult))]
[JsonSerializable(typeof(SmokeTestResult))]
[JsonSerializable(typeof(SmokeTestFailureRow))]
[JsonSerializable(typeof(WhatsNewDto))]
[JsonSerializable(typeof(RegressionAlert))]
[JsonSerializable(typeof(System.Collections.Generic.List<ImportSummaryRow>))]
[JsonSerializable(typeof(System.Collections.Generic.List<RegressionAlert>))]
[JsonSerializable(typeof(System.Collections.Generic.List<string>))]
// ---- Phase 2 idea 1d: Hint DTO ----
[JsonSerializable(typeof(Hint))]
[JsonSerializable(typeof(System.Collections.Generic.List<Hint>))]
[JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, object>))]
// ---- Task 4.10: session_end / session_context DTOs ----
[JsonSerializable(typeof(GitSessionSyncDto))]
[JsonSerializable(typeof(SyncArrivalsDto))]
[JsonSerializable(typeof(SessionEndResultDto))]
[JsonSerializable(typeof(SessionContextResultDto))]
// ---- sync_review (#185) ----
[JsonSerializable(typeof(SyncReviewListDto))]
[JsonSerializable(typeof(SyncReviewAnswerDto))]
// ---- Task 4.11: status DTOs ----
[JsonSerializable(typeof(StatusResultDto))]
[JsonSerializable(typeof(SyncStatusDto))]
[JsonSerializable(typeof(SyncBacklogDto))]
[JsonSerializable(typeof(TierSizesDto))]
[JsonSerializable(typeof(KbStatusDto))]
[JsonSerializable(typeof(KbCollectionSummaryDto))]
[JsonSerializable(typeof(KbCollectionSummaryDto[]))]
[JsonSerializable(typeof(DbStatusDto))]
[JsonSerializable(typeof(EmbeddingStatusDto))]
[JsonSerializable(typeof(ActivityStatusDto))]
[JsonSerializable(typeof(LastCompactionDto))]
// ---- v3.0.4: background-task surfacing ----
[JsonSerializable(typeof(BackgroundTasksDto))]
[JsonSerializable(typeof(ReindexStatusDto))]
[JsonSerializable(typeof(TranscriptTasksDto))]
[JsonSerializable(typeof(LoadingStatusDto))]
[JsonSerializable(typeof(SetupNoticeDto))]
[JsonSerializable(typeof(ProvisionMarker))]
// ---- Task 6.0a: memory admin DTOs ----
[JsonSerializable(typeof(MemoryMoveResultDto))]
[JsonSerializable(typeof(MemoryInspectResultDto))]
[JsonSerializable(typeof(CompactionMovementDto))]
[JsonSerializable(typeof(CompactionMovementDto[]))]
[JsonSerializable(typeof(MemoryHistoryResultDto))]
[JsonSerializable(typeof(RecentEntryDto))]
[JsonSerializable(typeof(RecentEntryDto[]))]
[JsonSerializable(typeof(MemoryRecentResultDto))]
[JsonSerializable(typeof(LineageNodeDto))]
[JsonSerializable(typeof(LineageNodeDto[]))]
[JsonSerializable(typeof(ExportEntryDto))]
[JsonSerializable(typeof(ExportEntryDto[]))]
[JsonSerializable(typeof(MemoryExportResultDto))]
[JsonSerializable(typeof(MemoryImportResultDto))]
// ---- memory_list ----
[JsonSerializable(typeof(MemoryListEntryDto))]
[JsonSerializable(typeof(MemoryListEntryDto[]))]
[JsonSerializable(typeof(MemoryListResultDto))]
// ---- Task 6.0b: KB admin DTOs ----
[JsonSerializable(typeof(KbCollectionDto))]
[JsonSerializable(typeof(KbCollectionDto[]))]
[JsonSerializable(typeof(KbListCollectionsResultDto))]
[JsonSerializable(typeof(KbRefreshResultDto))]
[JsonSerializable(typeof(KbRemoveResultDto))]
[JsonSerializable(typeof(KbSummarizeResultDto))]
[JsonSerializable(typeof(KbErrorDto))]
// ---- Task 6.0c: Eval DTOs ----
[JsonSerializable(typeof(EvalReportTierDto))]
[JsonSerializable(typeof(EvalReportContentTypeDto))]
[JsonSerializable(typeof(EvalReportMissDto))]
[JsonSerializable(typeof(EvalReportMissDto[]))]
[JsonSerializable(typeof(EvalReportCompactionHealthDto))]
[JsonSerializable(typeof(EvalReportResultDto))]
[JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, EvalReportTierDto>))]
[JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, EvalReportContentTypeDto>))]
[JsonSerializable(typeof(EvalBenchmarkDetailDto))]
[JsonSerializable(typeof(EvalBenchmarkDetailDto[]))]
[JsonSerializable(typeof(EvalBenchmarkResultDto))]
[JsonSerializable(typeof(EvalCompareDeltasDto))]
[JsonSerializable(typeof(EvalCompareQueryDiffDto))]
[JsonSerializable(typeof(EvalCompareQueryDiffDto[]))]
[JsonSerializable(typeof(EvalCompareResultDto))]
[JsonSerializable(typeof(EvalSnapshotResultDto))]
[JsonSerializable(typeof(EvalGrowCandidateDto))]
[JsonSerializable(typeof(EvalGrowCandidateDto[]))]
[JsonSerializable(typeof(EvalGrowListResultDto))]
[JsonSerializable(typeof(EvalGrowResolveResultDto))]
[JsonSerializable(typeof(EvalGrowBlockedDto))]
[JsonSerializable(typeof(EvalGrowBlockedDto[]))]
// ---- Task 6.0d: Config + misc DTOs ----
[JsonSerializable(typeof(ConfigSetResultDto))]
[JsonSerializable(typeof(ImportHostSourceDto))]
[JsonSerializable(typeof(ImportHostSourceDto[]))]
[JsonSerializable(typeof(ImportHostResultDto))]
[JsonSerializable(typeof(CompactNowResultDto))]
// ---- Task 15: migrate_to_remote ----
[JsonSerializable(typeof(MigrateToRemoteResultDto))]
// ---- insights ----
[JsonSerializable(typeof(InsightsResultDto))]
[JsonSerializable(typeof(HealthBreakdownDto))]
[JsonSerializable(typeof(HealthComponentDto))]
[JsonSerializable(typeof(NearDuplicateGroupDto))]
[JsonSerializable(typeof(NearDuplicateGroupDto[]))]
[JsonSerializable(typeof(NearDuplicateMemberDto))]
[JsonSerializable(typeof(NearDuplicateMemberDto[]))]
[JsonSerializable(typeof(PinCandidateDto))]
[JsonSerializable(typeof(PinCandidateDto[]))]
[JsonSerializable(typeof(RetrievalGapDto))]
[JsonSerializable(typeof(RetrievalGapDto[]))]
[JsonSerializable(typeof(ThresholdCurveDto))]
[JsonSerializable(typeof(ThresholdPointDto))]
[JsonSerializable(typeof(ThresholdPointDto[]))]
// ---- Phase 3 idea 2e: memory_extract ----
[JsonSerializable(typeof(MemoryExtractResultDto))]
[JsonSerializable(typeof(MemoryExtractEntryDto))]
[JsonSerializable(typeof(MemoryExtractEntryDto[]))]
// ---- Phase 3 idea 2c: tool cache ----
[JsonSerializable(typeof(CacheCheckResultDto))]
[JsonSerializable(typeof(CacheStoreResultDto))]
// ---- Phase 3 idea 2c: kb_resolve ----
[JsonSerializable(typeof(KbResolveResultDto))]
[JsonSerializable(typeof(KbResolveChunkDto))]
[JsonSerializable(typeof(KbResolveChunkDto[]))]
// ---- Plan 2 Task 5: Skills DTOs (live in TotalRecall.Infrastructure.Skills) ----
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.ImportedSkill))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.ImportedSkill[]))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.ImportedSkillFile))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillDto))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillDto[]))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillBundleDto))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillFileDto))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillSearchHitDto))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillSearchHitDto[]))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillImportSummaryDto))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillImportSummaryDto[]))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillListResponseDto))]
[JsonSerializable(typeof(TotalRecall.Infrastructure.Skills.SkillImportRequestDto))]
// ---- Plan 2 Tasks 11/12: skill_list + skill_delete wire envelopes ----
// MCP-facing wire shapes local to the Server. These are NOT shared with
// cortex or the underlying ISkillClient — the handlers assemble them on
// the way out so the MCP payload carries the paging cursor (Task 11) and
// the {"deleted":true} acknowledgement (Task 12).
[JsonSerializable(typeof(SkillListWireResponse))]
[JsonSerializable(typeof(SkillDeleteWireResponse))]
// ---- Phase 1 Step 4: session_refresh DTOs ----
[JsonSerializable(typeof(RefreshResult))]
[JsonSerializable(typeof(ChangeSummary))]
[JsonSerializable(typeof(ChangeEntry))]
[JsonSerializable(typeof(ChangeEntry[]))]
[JsonSerializable(typeof(System.Collections.Generic.List<ChangeEntry>))]
[JsonSerializable(typeof(EfficiencyStats))]
[JsonSerializable(typeof(HotTierUtilization))]
[JsonSerializable(typeof(InjectionImpact))]
[JsonSerializable(typeof(SessionInfo))]
// ---- Phase 3 idea 2a: efficiency stats fold-in ----
[JsonSerializable(typeof(CacheStats))]
[JsonSerializable(typeof(Recommendation))]
[JsonSerializable(typeof(Recommendation[]))]
[JsonSerializable(typeof(System.Collections.Generic.List<Recommendation>))]
[JsonSerializable(typeof(System.Collections.Generic.IReadOnlyList<Recommendation>))]
public partial class JsonContext : JsonSerializerContext
{
}

// ---------- Plan 2 Task 11: skill_list wire envelope ----------
//
// Wire shape for the `skill_list` MCP handler. Wraps the cortex list
// response items with a base64-encoded `nextCursor` (decoded to a skip
// integer in the handler) so clients can paginate without knowing the
// cursor format. `NextCursor` is omitted when the last page is reached.
public sealed record SkillListWireResponse(
    [property: JsonPropertyName("items")] IReadOnlyList<TotalRecall.Infrastructure.Skills.SkillDto> Items,
    [property: JsonPropertyName("nextCursor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor);

// ---------- Plan 2 Task 12: skill_delete wire envelope ----------
//
// Trivial acknowledgement record so `skill_delete` can emit `{"deleted":true}`
// through source-gen rather than a hand-rolled writer.
public sealed record SkillDeleteWireResponse(
    [property: JsonPropertyName("deleted")] bool Deleted);

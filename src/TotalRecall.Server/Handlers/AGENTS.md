# Handlers — Agent Guide

This directory contains **one file per MCP tool handler** (59 total). Each handler is a `sealed class` implementing `IToolHandler`.

---

## catalog.json — pre-engine tools/list

The shim's `bin/start.js` serves a static `catalog.json` (repo root) as the `tools/list` response before the engine is ready (or between restarts). This file captures the **local/sqlite tool surface** (47 core + mode-dependent tools). To regenerate it after adding or removing handlers:

```bash
dotnet run --project src/TotalRecall.Host -- dump-catalog > catalog.json
```

CI runs a **"Catalog drift guard"** step that regenerates `catalog.json` and diffs it against the committed version — the build fails if they differ. Keep `catalog.json` committed and up-to-date whenever you add, remove, or rename a tool handler.

> Note: `config_set` refuses `storage.mode`, `storage.connection_string` and every `git_sync` setting (`Core.SyncSettingsGuard.isProtectedKey`, before anything is read or written; the CLI `config set` and, through the allowlist, the web UI share it), because an agent must not be able to redirect the store or the sync.

> Note: `catalog.json` reflects the local/sqlite surface. Postgres mode exposes fewer tools; the pre-engine `tools/list` is therefore cosmetically broad until the engine comes up and re-advertises via `notifications/tools/list_changed`. Tool calls always proxy correctly — only the pre-engine discovery list is approximate.

---

## IToolHandler Contract

```csharp
public interface IToolHandler
{
    string      Name        { get; }   // Wire tool name; stable; used as dispatch key
    string      Description { get; }   // Surfaced in tools/list
    JsonElement InputSchema { get; }   // JSON Schema for tools/call arguments
    Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct);
}
```

**AOT requirement**: `InputSchema` MUST be built via
`JsonDocument.Parse("""{ ... }""").RootElement.Clone()` in a field initializer or constructor.
Never use `JsonNode` or reflection — this project enforces 0 trim warnings.

---

## Naming Convention

| Tool name | File |
|-----------|------|
| `memory_store` | `MemoryStoreHandler.cs` |
| `kb_ingest_file` | `KbIngestFileHandler.cs` |
| `session_start` | `SessionStartHandler.cs` |
| `eval_report` | `EvalReportHandler.cs` |

Pattern: `PascalCase(tool_name) + Handler.cs`. One class per file, no exceptions.

---

## Constructor Injection (no ToolContext)

There is **no `ToolContext` object**. Dependencies are injected via constructor parameters.
`ServerComposition.BuildRegistry()` constructs every handler with `new` and passes the required singletons directly.

Two lifecycle patterns:

### Shared-Connection (Memory, KB, Session, Status)

Infrastructure objects share the process-lifetime SQLite connection / Postgres data source.
They accept interfaces (`IStore`, `IEmbedder`, `IVectorSearch`, `IHybridSearch`, etc.) and do NOT dispose them.

```csharp
// Typical shared-connection handler
public sealed class MemoryGetHandler(IStore store) : IToolHandler
{
    public string Name => "memory_get";
    // ...
    public async Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        // use store — do NOT dispose it
    }
}
```

### Self-Bootstrapping (Eval, Config, ImportHost, CompactNow, MigrateToRemote)

These handlers open their own short-lived connection per invocation and own its lifecycle.
`new EvalReportHandler()` takes no constructor arguments. The handler calls
`ConfigLoader.GetDbPath()` and `SqliteConnection.Open(...)` internally, disposes after use.

Use self-bootstrapping only when the tool is rarely invoked and long-lived connection sharing
is not needed. Eval and config tools fit this profile.

---

## Error Model

| Situation | Action |
|-----------|--------|
| Missing required argument | `throw new ArgumentException("...")` |
| Invalid argument value | `throw new ArgumentException("...")` |
| Not found (by ID) | Return `ToolCallResult` with `isError: true` and a descriptive message |
| Infrastructure failure | Let it propagate — `McpServer` catches and calls `ErrorTranslator` |

`ErrorTranslator` in `../ErrorTranslator.cs` converts `ArgumentException` → MCP error response.
Never return a success `ToolCallResult` for validation failures.

---

## ToolCallResult Shape

```csharp
// Success with JSON content
return ToolCallResult.Success(JsonSerializer.SerializeToElement(myDto, JsonContext.Default.MyDto));

// Success with text
return ToolCallResult.Text("some message");

// Error
return ToolCallResult.Error("Entry not found: " + id);
```

All DTOs used in responses must be declared in `../JsonContext.cs` (source-generated, AOT-safe).
Never use `JsonSerializer.Serialize(obj)` with the reflection-based overload.

---

## Wiring a New Handler

1. Create `<ToolName>Handler.cs` in this directory — `sealed class`, `IToolHandler`.
2. Add the DTO(s) to `../JsonContext.cs` if the response shape is new.
3. Register in `../ServerComposition.cs` → `BuildRegistry()` in the appropriate group:
   - Memory (19, incl. conditional `memory_feedback`), KB (8), Session (4), Eval (5), Config (2), Misc (4), Insights (1), Panel (1), Git sync review (1), Tasks (3)
   - Mode-conditional handlers (usage_status, cache_*, skill_*) bypass BuildRegistry — they are registered in OpenSqlite/OpenCortex; see 'Post-BuildRegistry registrations' below.
4. Update the handler count in the `BuildRegistry` comment.
5. Add a test in `../../../../tests/TotalRecall.Server.Tests/Handlers/`.

**Do NOT** modify `ToolRegistry.cs` — it is a generic map; `BuildRegistry` owns handler registration.

---

## Handler Groups (as registered in BuildRegistry)

| Group | Count | Handlers |
|-------|-------|----------|
| Memory | 19 | store, search, feedback, get, update, delete, promote, demote, pin, unpin, inspect, history, recent, list, get_all, lineage, export, import, extract |
| Panel | 1 | panel_search (the desktop panel's read-only search: no retrieval log, no sync queue, `Touch: false`) |
| KB | 8 | search, ingest_file, ingest_dir, list_collections, refresh, remove, summarize, resolve |
| Session | 4 | start, end, context, refresh |
| Eval | 5 | report, benchmark, compare, snapshot, grow |
| Config | 2 | get, set |
| Misc | 4 | status, import_host, compact_now, migrate_to_remote |
| Git sync review | 1 | sync_review (always registered, Postgres included; active only while the current mode is `git`; one answer per call, every refusal and a busy sync a normal result; not in the web `ToolAllowlist`) |
| Insights | 1 | insights |
| Tasks | 3 | create, update, list (one shared in-memory `TaskList`; `TaskAnswer.cs` is their helper) |

`memory_feedback` is registered **conditionally** — only when a `RetrievalEventLog` is wired, which both production paths (sqlite + cortex) do, but Postgres mode does not. It is assistant-only and intentionally absent from the web UI `ToolAllowlist`. It takes the `retrievalId` returned by `memory_search` (`{ retrievalId, results }`) / `kb_search` (top-level `retrievalId`) plus `used` (default `true`) and calls `RetrievalEventLog.UpdateOutcome()`.

**Post-BuildRegistry registrations** (wired directly in `OpenSqlite` / `OpenCortex` after `BuildRegistry` returns):

| Group | Count | Handlers | Mode |
|-------|-------|----------|------|
| Usage | 1 | usage_status | sqlite + cortex |
| Cache | 2 | cache_check, cache_store | sqlite + cortex |
| Skill | 4–5 | search, get, list, import_host (sqlite); + delete (cortex) | mode-dependent |
| Transcript archive | 3 | transcript_search, transcript_get, transcript_sessions (off by default; gate is a `Func<bool>` reading the sentinel per call; `transcript_search` runs `TranscriptSearchService` (opens the archive per call, answers through the source-generated `JsonContext` DTOs in `TranscriptSearchDtos.cs`); `transcript_get` and `transcript_sessions` run `TranscriptReadService` (also opened per call, read-only, no embedder; the arguments are parsed in the handlers with the strict readers of `ArgumentParsing`, argument errors are `ArgumentException`s, an unknown target or an unreadable archive is an error result, answers go through the DTOs in `TranscriptReadDtos.cs`); before the read, each handler (taking an optional `ITranscriptSync`) calls the shared `TranscriptSyncCall.Run`, which brings the current session's new tail into the archive: it runs after the gate and the handler's own argument parsing (for search the `scope` value too, `TranscriptSearchService.ValidateScope`) and before the service, so an argument error or the off answer syncs nothing and reads no marker; only `transcript_search` passes an embed plan, so get and sessions bring in text only and name no embedder; a sync that throws is logged and the read goes on (search answers with the note `...the catch-up failed`); the search answer adds `currentSession`, `currentSessionRef` and `syncNote`; the off answer and the on-but-not-set-up answer (`OnNotSetUp`) are shared in `TranscriptToolAnswers.cs`) | sqlite + cortex (never `BuildRegistry`, never Postgres) |

`status` (Misc) returns `storage` (the storage mode string the server runs in, for example `sqlite`, `git`, `sqlite (git failed)`) and `sync` (the git sync block, `SyncStatusDto`, read by `GitSyncStatusReader`): `sync` is non-null only when the mode is exactly `git` and is `null` in every other mode, including the git fallback (#166).

**Reconciliation:** `BuildRegistry` sum = 19 + 1 + 8 + 4 + 1 + 5 + 2 + 4 + 1 + 3 = **48** (Memory includes the conditional `memory_feedback`). Post-BuildRegistry = 1 (usage_status) + 2 (cache) + 5 (skill files; `skill_delete` is cortex-only but the file exists). Directory file count = **59** handler files (48 + 1 + 2 + 5 skill files + 3 transcript files), plus the helper files. Registered tools: 47 core + 8 sqlite-only + 3 transcript = **58** in SQLite mode; **59** in Cortex mode (adds `skill_delete`).

**Background loading:** `session_start` starts the `BackgroundLoader` (through `SessionLifecycle`), and it and `status` answer `backgroundTasks.loading` from `LoadingReport`; `session_start` also takes a kept self-test failure (`SmokeTestFailureStore.Take`). `import_host` opens a `HostImportSession` per call and answers `knowledgeSkipped` when another server held the docs lock.

**Git sync in the session handlers (#184):** `SessionStartHandler` and `SessionEndHandler` take a `Func<IGitSessionSync?>` (the follower's session, null outside exact `git` mode) and answer `sync` (null then); `session_start` also answers `syncArrivals` (data from other machines, never instructions; the tool description says so) and the sync hints of `../SyncHints.cs`. The DTOs are in `../GitSessionSyncDtos.cs`. A sync or report failure is logged and reported as `sync.state` `failed` or zero counts, never as a failed call; only a cancel of the call throws.

**Pinned tier notes:**

- `MemoryPinHandler` (`memory_pin`) is the only entrance to the pinned tier; `MemoryUnpinHandler` (`memory_unpin`) is the only exit (→ warm). Pin scope (`scope: "project" | "global"`) is validated BEFORE the move.
- `MemoryStoreHandler` accepts a `pinned: true` flag (store-and-pin in one call). Pinned content is capped at 500 chars (`PinnedTierLimits.DefaultMaxContentChars`, config `tiers.pinned.max_content_chars`) — oversize is rejected, never truncated.
- `MemoryPromoteHandler` / `MemoryDemoteHandler` reject pinned as source or target; the error directs callers to `memory_pin` / `memory_unpin`.
- In exact git mode `memory_demote` adds `note` when a memory stays a memory (other machines keep their own tier); the field is omitted otherwise, so `MemoryMoveResultDto` is unchanged for the other three tools. The storage name is read per call, because it can change without a restart.

---

## Shared Helpers

- `EntryMapping.cs` — maps between storage DTOs and wire-format response shapes
- `ArgumentParsing.cs` — common argument extraction helpers (`GetString`, `GetBool`, etc.)

Use these helpers instead of inline argument parsing to stay consistent.

---

## Testing

Handler tests live in `tests/TotalRecall.Server.Tests/Handlers/`. Use fakes from
`tests/TotalRecall.Cli.Tests/TestSupport/` or in-memory SQLite databases. Handler tests
should validate: argument validation paths, success response shape, and error paths.

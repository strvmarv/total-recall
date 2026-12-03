# Retention, repair and re-embedding (Part 8 of the transcript archive) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The archive can be bounded (`transcripts prune --older-than`, `[transcripts] retention_days`), repaired (`transcripts rescan`, `transcripts reproject`) and kept in step with the embedder (a background rebuild of its vectors after the memories, `transcripts embed --rebuild`, `backgroundTasks.transcripts`), all documented.

**Architecture:** A pruned session is a `tx_forgotten` session row with `pruned = 1` (archive migration 4) whose `at` is a per-session record cutoff; the ingester and `ApplyIngest` use the later of the global and the session cutoff. Retention is a prune at the start of each archive pass plus a file-mtime floor in the ingester. Rescan and reproject are store methods over `ChunkLayout`, the one parser of the chunk text `TranscriptChunker` writes. Re-embedding adds a pure `EmbedderMigration.DecideArchive`, a reset (`ResetVectorsForRebuild`) guarded by `tx_state` markers `reembed.target`/`reembed.maxid` that `CheckFingerprint` and `StoreEmbeddings` honour, a forced `ArchivePass.Kick(force: true)` fired by a new `ReindexCoordinator.Run(onCompleted)` hook, and an `ITranscriptTasks` provider that `session_start` and `status` read.

**Tech Stack:** C# 14 / .NET 10 NativeAOT (Infrastructure, Server, Cli), F# core untouched, Microsoft.Data.Sqlite + sqlite-vec (vec0), System.Text.Json source generation (`JsonContext`) and `JsonDocument`/`Utf8JsonWriter`, xunit.

**Spec:** `docs/superpowers/specs/2026-11-30-retention-repair-and-re-embedding-design.md` (read-only; parent `docs/superpowers/specs/2026-11-18-transcript-archive-design.md`). "Call n" and "section n" below are the sub-spec's; "test n" is its section 8 item n.

## Global Constraints

- Work only in this worktree; one-line commit messages; no `Co-Authored-By` or any trailer or AI attribution; never push; never edit `docs/superpowers/specs/`.
- NativeAOT: no reflection JSON (write `tx_state` JSON with `Utf8JsonWriter` and read it with `JsonDocument`, as `TranscriptStore.WriteEmbedRun` does; wire DTOs only through `src/TotalRecall.Server/JsonContext.cs`), regexes interpreted only (no `RegexOptions.Compiled`); parse ages and headers with character loops.
- stdout is the MCP channel: engine-side logs go to stderr through `ExceptionLogger.LogChain` or `Console.Error`; CLI results go to the command's `Out`, warnings and errors to `Err`.
- Archive migrations are append-only (`TranscriptMigrationRunner.Migrations`); the main `_schema_version` chain stays at 18; no archive table under `Sync/`, `GitSync/` or the Core sync modules.
- No new MCP tool and no input-schema change: `catalog.json` stays byte-identical (`RegistryAndCatalogAgree` in `tests/TotalRecall.Server.Tests/TranscriptReadAcceptanceTests.cs:786`).
- Fixed values (spec): prune batch 50 sessions; retention budget 3 s per pass; rescan batch 200 chunks; reproject batch 100 sessions; title limit 120 (`SessionTitle.Limit`); age units `d` 1, `w` 7, `m` 30, `y` 365 days, `n` 1 to 4 digits and positive; rebuild budget is the pass's existing `EmbedBudget(30 s, 256)` and 10-minute minimum interval; markers `reembed.target`, `reembed.maxid`; DTO `{"state":"waiting"|"reembedding","done":D,"total":T}` under `backgroundTasks.transcripts`, omitted when null; prompts `This cannot be undone. Continue?` (prune) and `This deletes the archive's vectors and embeds every chunk again. Continue?` (`embed --rebuild`).
- Pinned output substrings (spec): `would remove N sessions (M chunks) whose last activity is before <iso>`, `removed N sessions (M chunks)`, `nothing to prune`; `rescanned N chunks (M changed), K titles changed`, `M chunks will be embedded again in the background`; `reprojected N sessions (M moved, L left), K chunks will be embedded again in the background, E exclusions added`, `N sessions belong to a forgotten project and were left; forget them with 'transcripts forget --session'`; status `re-embedding after a model change: D of T chunks`, `waiting for the memories to finish re-embedding`, `pruned sessions: N`.
- Tests carry no `Integration` trait. Environment-changing tests use `[Collection("process-environment")]` (Infrastructure.Tests), `[Collection("ConsoleCapture")]` (Cli.Tests, the existing name: `tests/TotalRecall.Cli.Tests/Commands/ConsoleCaptureCollection.cs:14`) and `[Collection("process-environment-console")]` (Server.Tests). Server.Tests and Cli.Tests compile `tests/TotalRecall.Infrastructure.Tests/Transcripts/Support/*.cs` (`TotalRecall.*.Tests.csproj:27`): files there use the public API only. Any composition test that redirects `CLAUDE_CONFIG_DIR` also sets `PI_CODING_AGENT_DIR` and `PI_CODING_AGENT_SESSION_DIR` (`TranscriptToolHermeticGuardTests`).
- Every new `ITranscriptStore` member is implemented in all three implementers in the same task: `TranscriptStore`, `tests/TotalRecall.Infrastructure.Tests/TestSupport/DecoratingTranscriptStore.cs` (forwarding), `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptReadServiceGetTests.cs:709` `ThrowingReadsStore` (throw `NotSupportedException`).
- One `dotnet test` per project per command; the full verify is `.github/develop.md`'s `sh verify` at the end (Task 13).

## Rulings (where the spec leaves a choice or the code forces one)

1. `EmbedderFingerprint.Check` takes an `IEmbedder` (`EmbedderFingerprint.cs:89`); `memoriesMigrated` needs only a descriptor. Task 8 adds `ReadStamp(IMetaStore)` and `ReadStampReadOnly(string dbPath)` (via `GitSync.ReadOnlyDatabase`/`ReadOnlyMeta`, no lock, no migration) and compares with the archive's `ArchiveFingerprint`; an unreadable main store reads as "not migrated" (the safe answer: nothing is deleted).
2. Spec section 7 says the provider builds "no embedder"; the running fingerprint and readiness come only from an embedder's descriptor. `TranscriptTasks` uses `EmbedderInspection.InspectWithoutSideEffects` (constructs the lazy embedder object, loads no model, creates nothing on disk; `EmbedderFactory.cs:62`) and disposes it. Read "no embedder built" as "no model loaded".
3. `EmbedCommand` returns `nothing to embed` before any gate check when no chunk waits (`EmbedCommand.cs:120-127`), which would hide a mismatch on a fully embedded archive. Task 10 runs the gate first whenever `ReadEmbedFingerprint()` is non-null and nothing waits.
4. `transcripts embed --rebuild` on a matching or unstamped fingerprint: `ResetVectorsForRebuild` acts "only while the stored fingerprint still differs" (spec section 6), so `--rebuild` then prints `nothing to rebuild: the vectors were made by the running embedder` and exits 0.
5. `ArchivePassContext` gains trailing optional members whose null defaults mean "do not rebuild" (`MemoriesMigrated` null reads false, `ConfigCurrent` null reads false), so the two existing test constructions (`ArchivePassTests.cs:177`, `TranscriptRemoteEmbeddingTests.cs:88`) keep their behaviour.
6. `IArchivePass` keeps `Kick()` (its test double `SessionStartArchivePassTests.cs:25` is unchanged); `Kick(bool force)` is a member of the concrete `ArchivePass`, which the composition holds.
7. `session_start`'s result is cached by `SessionLifecycle.EnsureInitializedAsync` (`SessionStartHandler.cs:74`); the spec puts `transcripts` in `SessionLifecycle`, so a second `session_start` in one process repeats the first answer (as `reindex` does today). Kept; `status` reads it live.
8. A chunk that rescan cannot parse keeps its content and its `redaction_version` (so a later parser retries it) and is counted.

## Review Focus

1. **A session written right now whose last archived activity is before the retention floor**: it is pruned with cutoff `floor`, and the records written after the floor reach the archive on the next pass, none at or before it (Task 4 `Retention_ActiveSessionArchivedBeforeFloor_KeepsRecordsAfterFloor`).
2. **Prose that looks like structure** (`User: ` or `[x: y]` or `[error: ` at the start of a paragraph inside assistant text, a project key holding ` | `): rescan still redacts a planted token there and leaves every other byte; the header parser reads such a key (Task 5 `Spans_ProseThatLooksLikeStructure_TokenRedacted_RestIdentical`, `Header_KeyHoldingPipe_ParsesAndReplaces`).
3. **A server restarted mid-rebuild**: markers present, no stamp, some vectors; a restart with the same model resumes without a second reset, one with a third model resets only when the lease is free or stale (Task 8 `Reset_MarkersSameTarget_IsResume_NoDelete`, `Reset_OtherTarget_LeaseStale_ResetsToNewTarget`).
4. **A session with no timestamps and no stored mtime**: never pruned, never throws (Task 3 `Prune_NoActivityNoMtime_NeverPruned`).
5. **A forgotten directory reused by another repository**: reproject adds no key for it and the other repository's sessions elsewhere stay archived and unmoved (Task 7 `Exclusions_DifferentRepositoryInForgottenDirectory_AddsNothing`).

---

### Task 1: Archive migration 4 and the meaning of a pruned row

Spec: section 1, call 1, section 7 (the status counts), test 1. Relies on nothing new.

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Storage/TranscriptSchema.cs` (fourth `Migrations` entry `Migration4_Pruned`)
- Modify: `src/TotalRecall.Infrastructure/Transcripts/ITranscriptStore.cs` (`SessionCutoff`; `TranscriptStatus.PrunedSessions`)
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptStore.cs` (`IsExcludedCore`, `ForgetSession`, `Status`, `SessionCutoff`)
- Modify: `src/TotalRecall.Cli/Commands/Transcripts/StatusCommand.cs` (`Print`, after the forgotten-sessions block at :253-260)
- Modify (implementers): `DecoratingTranscriptStore.cs`, `TranscriptReadServiceGetTests.cs` (`ThrowingReadsStore`)
- Modify (version pins 3 to 4): `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptSchemaTests.cs:215` and its `tx_forgotten` column list, `TranscriptOpenTests.cs:177,194,235`, `tests/TotalRecall.Cli.Tests/Commands/Transcripts/BackfillCommandTests.cs:309,347,349`
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptSchemaV4Tests.cs` (create), `TranscriptPrunedRowTests.cs` (create), `tests/TotalRecall.Cli.Tests/Commands/Transcripts/StatusCommandTests.cs` (extend)

**Interfaces:**
- Produces:
  - Migration 4: `ALTER TABLE tx_forgotten ADD COLUMN pruned INTEGER NOT NULL DEFAULT 0` (no DDL for the `reembed.*` keys).
  - `string? ITranscriptStore.SessionCutoff(string host, string hostSessionId)`: `SELECT at FROM tx_forgotten WHERE kind = 'session' AND pruned = 1 AND host = $h AND host_session_id = $s`.
  - `TranscriptStatus`: `public long PrunedSessions { get; init; }` (`count(*) ... kind = 'session' AND pruned = 1`); `ForgottenSessions` adds `AND pruned = 0`.
  - `IsExcludedCore` session test adds `AND pruned = 0`; `ForgetSession`'s upsert becomes `... DO UPDATE SET at = excluded.at, pruned = 0` (call 1: forgetting is stronger); `UnforgetSession` already deletes either kind (no change).
  - `StatusCommand`: `pruned sessions: N` after the forgotten-sessions lines (printed always, `0` included).

- [ ] **Step 1: Write failing tests.** `TranscriptSchemaV4Tests` (no trait): `Migration4_AddsPrunedColumn_NotNullDefaultZero` (`Run(conn, 3)`, insert a session row and a project row into `tx_forgotten`, `Run(conn)`: `PRAGMA table_info(tx_forgotten)` has `pruned` NOT NULL default `0`, both rows read 0, `CurrentVersion` 4); `Migration4_Version3Archive_KeepsEverySessionAndChunk` (an archive at 3 with sessions and chunks, `ArchiveSnapshot.Read` equal before and after); `Migration4_RunTwice_OneRowPerVersion`; `NewerArchive_Version5_LeftAlone` (a row `version = 5` inserted: `Run` writes nothing). `TranscriptPrunedRowTests` (rows inserted by SQL with `TranscriptTestDb.Exec`): `IsExcluded_PrunedRow_False_ForgottenRow_True`; `SessionCutoff_PrunedRowOnly` (pruned gives `at`, forgotten gives null, none gives null); `ForgetSession_OverPrunedRow_SetsPrunedZero`; `UnforgetSession_RemovesPrunedRow`; `Status_ForgottenExcludesPruned_PrunedCounted`. Cli `Status_PrintsPrunedSessionsLine` (`pruned sessions: 1`, the forgotten list without it).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptSchemaV4Tests|FullyQualifiedName~TranscriptPrunedRowTests"`: FAIL (no column, no member).
- [ ] **Step 3: Implement** the migration, the store changes, the implementers, the status line; move the version pins to 4.
- [ ] **Step 4: Run** the Step 2 filter, then `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Transcript"` and `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~Transcripts"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: migration 4, pruned session rows"`.

### Task 2: The effective cutoff, the retention floor and the age rule

Spec: sections 2 ("What the cutoff does to ingestion") and 3 (the file rule), calls 3, 4 and 5, test 3 (ingest level). Relies on Task 1 (`pruned`, `SessionCutoff`).

**Files:**
- Create: `src/TotalRecall.Infrastructure/Transcripts/TranscriptRetention.cs`
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptIngester.cs` (constructor, `IngestSession`, `Pass` lines 111-121 and 150-155, `Effective`)
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptStore.cs` (`ApplyIngest`: the cutoff check at :587 compares the effective text)
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptBackfill.cs` (constructor)
- Modify: `tests/TotalRecall.Infrastructure.Tests/TestSupport/DecoratingTranscriptStore.cs` (`public Action<SessionIngest>? BeforeApplyIngest { get; set; }`, run before forwarding `ApplyIngest`)
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptRetentionTests.cs`, `TranscriptSessionCutoffTests.cs` (create)

**Interfaces:**
- Produces:
  - `public static class TranscriptRetention { public static bool TryParseAge(string? text, out TimeSpan age); public static DateTimeOffset OlderThan(DateTimeOffset now, TimeSpan age); public static DateTimeOffset? Floor(DateTimeOffset now, int retentionDays); }`. Age: 1 to 4 ASCII digits, value above 0, then exactly one of `d w m y` (lower case), nothing else (no space, sign, newline). `OlderThan`: `DateTimeOffset.MinValue` when `age >= now - MinValue`, else `now - age`. `Floor`: null for `retentionDays <= 0`; `MinValue` when `retentionDays > (now - MinValue).TotalDays` (so `int.MaxValue` never overflows `TimeSpan.FromDays`); else `now - TimeSpan.FromDays(retentionDays)`.
  - `internal static IngestCutoff? TranscriptIngester.Effective(IngestCutoff? global, string? sessionRaw)`: the later of the two by time (an unparseable session text counts as `MinValue` and keeps its text, as `IngestNotBefore` does); a tie keeps the global.
  - `TranscriptIngester(ITranscriptStore store, ITranscriptAdapter adapter, ProjectResolver resolver, string userHome, DateTimeOffset? retentionFloor = null)`; `IngestSession` returns `Excluded` when `retentionFloor` is set and `source.MtimeMs` is before it, right after step 1 and before any head read. `Pass` replaces `cutoff = _store.IngestNotBefore()` with `Effective(_store.IngestNotBefore(), _store.SessionCutoff(host, id))` for every later use (unchanged check, mtime skip, `Build`, rewrite test, `BuiltUnderCutoff`).
  - `TranscriptBackfill(ITranscriptStore store, ITranscriptAdapter adapter, ProjectResolver? resolver = null, string? userHome = null, DateTimeOffset? retentionFloor = null)` passes it on.
  - `TranscriptStore.ApplyIngest`: `EffectiveCutoffText(tx, host, id)` (the raw text `Effective` picks from `ReadCutoffText(tx)` and the pruned row's `at` read in the same transaction) must equal `ingest.BuiltUnderCutoff`, else `Stale`.

- [ ] **Step 1: Write failing tests.** `TranscriptRetentionTests`: `TryParseAge_Valid` (theory `1d`=1 day, `2w`=14, `3m`=90, `1y`=365, `9999y`); `TryParseAge_Invalid` (theory `""`, `d`, `0d`, `00d`, `10000d`, `1h`, `1D`, `-1d`, `+1d`, ` 1d`, `1d `, `"1d\n"`, `1.5d`, `1dd`, null); `OlderThan_HugeAge_ClampsToMinValue`; `Floor_ZeroOrNegative_Null`; `Floor_IntMaxValue_MinValue_NoThrow`; `Floor_Days_IsNowMinusDays`. `TranscriptSessionCutoffTests` (`IngestHarness` from `TranscriptIngesterTests.cs`, a pruned row written by SQL): `PrunedRow_FileUnchanged_StoresNothing` (no session row, status `Excluded`); `PrunedRow_TailAppended_StoresOnlyTail_EqualToFreshIngestOfTail` (records after the cutoff; chunk texts equal those of a fresh archive ingesting a file holding only the tail); `PrunedRow_RecordWithoutTimestamp_Dropped`; `GlobalAndSessionCutoff_LaterApplies` (theory: global later, session later); `Unforget_NextIngest_WholeFileBack` (`UnforgetSession`, then ingest: every exchange stored, `built_under_cutoff` null); `PruneRacingIngest_NoChunkAtOrBeforeCutoff` (`DecoratingTranscriptStore.BeforeApplyIngest` inserts a pruned row with a cutoff between two records on the first call only: the first write is `Stale`, the stored chunks' `ts` are all after the cutoff); `RetentionFloor_OlderFile_ExcludedWithoutReadingTheHead` (a `HookAdapter` counting `ReadHead`: 0 calls); `RetentionFloor_RecentFile_Ingested`; `RetentionFloor_Null_NothingSkipped`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptRetentionTests|FullyQualifiedName~TranscriptSessionCutoffTests"`: FAIL.
- [ ] **Step 3: Implement** `TranscriptRetention`, `Effective`, the floor, `EffectiveCutoffText`, the decorator hook.
- [ ] **Step 4: Run** the Step 2 filter, then `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Transcript"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript ingest: per-session record cutoff, retention floor, age rule"`.

### Task 3: `PruneOlderThan` and `transcripts prune`

Spec: section 2, calls 2, 3, 4 and 10, tests 2 and 4. Relies on Task 1 (rows) and Task 2 (`TranscriptRetention`, the cutoff in ingestion).

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Transcripts/ITranscriptStore.cs` (records and members below), `TranscriptStore.cs` (a `// Prune` region), implementers
- Create: `src/TotalRecall.Cli/Commands/Transcripts/PruneCommand.cs`
- Modify: `src/TotalRecall.Cli/CliApp.cs` (register `new Commands.Transcripts.PruneCommand()` after `ForgetCommand`, :245)
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptPruneTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/Transcripts/PruneCommandTests.cs` (create); `TranscriptsHarness.cs` gets `public PruneCommand Prune(TimeProvider? time = null)` like `Forget`

**Interfaces:**
- Produces:
  - `public sealed record PruneCount(long Sessions, long Chunks, long Interactive);`
  - `public sealed record PruneResult(long Sessions, long Chunks, long Left, int Batches, bool Checkpointed, bool WalTruncated, string? Warning);`
  - `PruneCount CountOlderThan(DateTimeOffset olderThan)`; `PruneResult PruneOlderThan(DateTimeOffset olderThan, TimeSpan? budget, TimeProvider? time = null)` on `ITranscriptStore`.
  - Selection (call 2; the ISO text compare is the one `TranscriptReads` uses for `--before`, `TranscriptReads.cs:85,213`):
    ```sql
    SELECT id, host, host_session_id FROM tx_session
    WHERE COALESCE(ended_at, started_at) < $iso
       OR (ended_at IS NULL AND started_at IS NULL AND source_mtime IS NOT NULL AND source_mtime < $ms)
    ORDER BY id LIMIT 50
    ```
    `$iso = TranscriptTime.Iso(olderThan)`, `$ms = olderThan.ToUnixTimeMilliseconds()`. `olderThan == MinValue` returns `(0,0,0,0,false,true,null)` at once.
  - Per batch one `BEGIN IMMEDIATE`: count, delete the chunks then the sessions (vectors and FTS go through the triggers), and per session the upsert `INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at, pruned) VALUES ('session', $h, $s, NULL, NULL, $at, 1) ON CONFLICT (host, host_session_id) DO UPDATE SET at = excluded.at, pruned = 1 WHERE tx_forgotten.pruned = 1` with `$at = TranscriptTime.Iso(olderThan)`. Loop until a batch finds nothing, or, with a budget, until `time.GetElapsedTime(start) >= budget` after a batch (a zero budget runs exactly one batch); `budget` null loops to the end. `Left` = sessions still matching. `Finish` (the truncating checkpoint) only when `Sessions > 0` (`Checkpointed` true); otherwise `WalTruncated` true and no checkpoint.
  - `PruneCommand : TranscriptsCommandBase`: production and seam constructors as `ForgetCommand`'s plus `TimeProvider? time`; `Name` `prune`; `Usage` `Usage: total-recall transcripts prune --older-than <age>`; flow: exactly `--older-than <age>` (anything else, or an age `TryParseAge` refuses: `UsageError`, exit 2, message `invalid age '<x>'; use <n>d, <n>w, <n>m or <n>y`), `RequireTerminal`, `ResolveLocation(ReadSettings())`, `OpenExisting(location, "there is nothing to prune", ...)`, `CountOlderThan`; zero sessions: `nothing to prune`, exit 0; else print `would remove N sessions (M chunks) whose last activity is before <iso>` and `K of them are interactive`, `Confirm("This cannot be undone. Continue?")` (no: `aborted; nothing was changed`, exit 0), `PruneOlderThan(olderThan, null)`, `removed N sessions (M chunks)`; `WalTruncated` false: `Fail("removed ..., but the write-ahead log could not be truncated: " + Warning)` (exit 1), as `ForgetCommand` does. Counts are raw numbers (`N(...)`), not `Plural`, so the pinned substrings hold for any count.

- [ ] **Step 1: Write failing tests.** `TranscriptPruneTests` (`TranscriptTestDb` with sessions written by `AddSession` and vectors through `TranscriptEmbedWorker` with a `RecordingEmbedder("local", 384)`): `Prune_ExactlyOlderSessions_ChunksFtsVectorsGo_OthersUnchanged` (`ArchiveSnapshot` of the survivors equal before and after; an FTS `MATCH` of a word unique to a pruned session finds 0; `tx_chunk_vec` has no rowid of a pruned chunk); `Prune_EqualToOlderThan_Stays`; `Prune_LastActivity_EndedElseStartedElseMtime` (theory); `Prune_NoActivityNoMtime_NeverPruned`; `Prune_MinValueAndIntMaxRetention_NothingNoThrow` (`OlderThan(now, 9999y)` and `Floor(now, int.MaxValue)`); `Prune_WritesPrunedRows_AtIsOlderThan`; `Prune_ExistingForgottenRow_NotDowngraded` (a `pruned = 0` row and a stored session of that id: after the prune the row is still `pruned = 0`); `Prune_ThenResume_ThenForgetSession_RowPrunedZero_BackfillStoresNothing` (prune, append a record after the cutoff, `ForgetSession`: `pruned = 0`; `TranscriptBackfill` stores nothing of it); `Prune_HostFilePresent_BackfillStoresNothing`; `Prune_ZeroBudget_OneBatch_LeftReported` (120 old sessions: `Sessions` 50, `Left` 70, `Batches` 1); `Prune_NothingOlder_NoCheckpoint` (`Checkpointed` false); `Prune_WalTruncated_PlantedTextGone` (`LeakScan.AssertNotStored` over the db and its `-wal`); `CountOlderThan_SessionsChunksInteractive`. `PruneCommandTests` (`[Collection("ConsoleCapture")]`): `NoTerminal_Exit2_NothingRemoved`; `Declined_Exit0_NothingRemoved`; `Confirmed_RemovesAndPrintsCounts` (`would remove 2 sessions (5 chunks) whose last activity is before `, `1 of them are interactive`, `removed 2 sessions (5 chunks)`); `InvalidAge_Exit2` (theory: no argument, `--older-than`, `--older-than 0d`, `--older-than 5h`, `--older-than 10000d`, an extra argument); `NothingOlder_SaysNothingToPrune_Exit0`; `MissingArchive_SaysNothingStored_Exit0`; `WalBlocked_WarnsAndExits1` (the reader pattern of `ForgetCommandTests.cs:160-176`).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptPruneTests"` and `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~PruneCommandTests"`: FAIL.
- [ ] **Step 3: Implement** the records, the store members (all implementers), `PruneCommand`, the registration.
- [ ] **Step 4: Run** the Step 2 commands, then `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~Transcripts"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: prune sessions by age"`.

### Task 4: Retention in the archive pass, backfill and the sync

Spec: sections 2 (the pass and the sync store nothing) and 3, call 5, tests 3 and 5 (all but the timings). Relies on Task 2 (`Floor`, the ingester floor, `TranscriptBackfill` parameter) and Task 3 (`PruneOlderThan`).

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Transcripts/ArchivePass.cs` (`PassAsync`: a retention step between opening the store and `Ingest`; `Ingest` passes the floor to `TranscriptBackfill`)
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptSyncService.cs` (:248, the floor from `SyncContext.Settings.RetentionDays` and the service clock)
- Modify: `src/TotalRecall.Cli/Commands/Transcripts/BackfillCommand.cs` (:201, the floor from `ReadSettings()`)
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/ArchivePassRetentionTests.cs` (create; reuses the `ArchivePassTests` construction: copy its `Context`/`Pass` helpers), `TranscriptSyncServiceTests.cs` (extend), `tests/TotalRecall.Cli.Tests/Commands/Transcripts/BackfillCommandTests.cs` (extend)

**Interfaces:**
- Produces: `public static readonly TimeSpan ArchivePass.RetentionBudget = TimeSpan.FromSeconds(3);`; `ArchivePassOptions(..., TranscriptSyncOptions? Sync = null, TimeSpan? RetentionBudget = null)` (trailing, null = the default); `ArchivePassResult` gains `public PruneResult? LastPrune { get; init; }` (null when retention is off or the prune threw). In `PassAsync`, with `floor = TranscriptRetention.Floor(at, context.Settings.RetentionDays)` (the settings read at the start of the pass) non-null: `store.PruneOlderThan(floor.Value, RetentionBudget, _time)` inside try/catch (`Log("pruning for retention", ex)`; never fails the pass; a `WalTruncated` false result is logged, not thrown), then `Ingest(context, store, ct, floor)`. Nothing is logged when nothing was pruned.
- Consumes: `TranscriptRetention.Floor` (Task 2), `TranscriptBackfill(..., retentionFloor)` (Task 2), `ITranscriptStore.PruneOlderThan`, `PruneResult` (Task 3).

- [ ] **Step 1: Write failing tests.** `ArchivePassRetentionTests`: `RetentionZero_PrunesAndSkipsNothing`; `NothingToPrune_NoCheckpoint` (`Last.LastPrune.Checkpointed` false); `Backlog120_PrunedInOnePass_ThreeBatchesOneCheckpoint` (`Batches` 3, `Checkpointed` true, `Left` 0); `BudgetRunsOut_RestLeftToNextPass` (`ArchivePassOptions.RetentionBudget = TimeSpan.Zero`: `Left` 70 after the first pass, the next pass, past the minimum interval on the test clock, prunes 50 more); `OldFile_NotIngested_RecentSessionUntouched`; `Retention_ActiveSessionArchivedBeforeFloor_KeepsRecordsAfterFloor` (Review Focus 1: a session archived with `ended_at` before the floor, then records after the floor appended: one pass prunes it with `at = floor` and ingests exactly the records after the floor); `Retention_WritesPrunedRows`; `PruneThrows_PassStillIngests` (a trigger `BEFORE DELETE ON tx_session BEGIN SELECT RAISE(ABORT, 'test'); END` added by SQL makes the prune throw while ingestion, which never deletes a session row, still works: `Outcome == OutcomeDone`, `LastPrune` null, a new session stored); `PrunedSession_HostFilePresent_PassStoresNothing`. `TranscriptSyncServiceTests`: `Sync_RetentionFloor_OldCurrentFile_NotIngested`; `Sync_PrunedSession_StoresNothing`. Cli `BackfillCommandTests`: `Backfill_RetentionDays_OldFileSkipped_CountedExcluded`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ArchivePassRetentionTests|FullyQualifiedName~TranscriptSyncServiceTests"` and `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~BackfillCommandTests"`: FAIL.
- [ ] **Step 3: Implement** the pass step, `ArchivePassOptions.RetentionBudget` (trailing optional, default `ArchivePass.RetentionBudget`), `ArchivePassResult.LastPrune`, the sync and backfill floors.
- [ ] **Step 4: Run** the Step 2 commands and `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ArchivePass"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: retention_days prunes at session start and skips old files"`.

### Task 5: Idempotent redaction and the chunk layout

Spec: section 4 (the layout, the span rule, idempotence), section 5 (the header replacement), test 6 (layout and idempotence parts). Relies on nothing earlier.

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Eval/SensitiveContentScanner.cs` (`FindSecretAssignments`, `FindAuthHeaders`, `FindBareBearers`, `FindUrlCredentials`: a value that is exactly `[redacted:<category>]`, `<category>` one of `CategoryNames` or `unprocessable`, adds no span)
- Create: `src/TotalRecall.Infrastructure/Transcripts/ChunkLayout.cs`
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptChunker.cs` (`Header` becomes `internal static string Header(string host, string hostSessionId8, string projectKey, string date, string kind, string type, int start, int end)` used by both the chunker and `ChunkLayout`; output unchanged)
- Test: `tests/TotalRecall.Infrastructure.Tests/Eval/SensitiveContentScannerRedactTests.cs` (extend), `tests/TotalRecall.Infrastructure.Tests/Transcripts/ChunkLayoutTests.cs` (create)

**Interfaces:**
- Produces:
  - `internal sealed record ChunkHeader(string Host, string Session, string ProjectKey, string Date, string Kind, string Type, int Start, int End);`
  - `internal static class ChunkLayout`:
    - `public static bool TryParseHeader(string firstLine, out ChunkHeader header)`: prefix `<host> session <id> | project ` (the first ` | project `), suffix the last four ` | `-separated fields: a date `yyyy-MM-dd` or `unknown`, `interactive|automated`, `dialogue|compaction-summary`, `exchanges <a>-<b>` (digits); the key is everything between (it may hold ` | `).
    - `public static IReadOnlyList<string>? Spans(string content)`: null when the first line does not parse or is not followed by `"\n\n"`; else the spans of section 4, in order.
    - `public static bool TryRedact(string content, Func<string, string> redact, out string result)`: false (result = content) when unparsable; else the content rebuilt with each span replaced by `redact(span)` and every structural byte (header, separators, `User: `, `Assistant: `, `User (continued): `, stub brackets and `: `, `[error: ` and its closing `]`) untouched.
    - `public static bool TryReplaceProject(string content, string newKey, out string result)`: false when the header does not parse; else the first line re-rendered through `TranscriptChunker.Header` with `newKey`, the rest unchanged.
  - Paragraph classes (section 4, verbatim): body = paragraphs split on exactly one blank line (`"\n\n"`); labelled = starts with `User: `, `Assistant: ` or `User (continued): ` (span = the text after the label); stub = a single line `[<name>: <detail>]` or `[<name>]` (name and detail are two spans); error = starts with `[error: ` (or is exactly `[error]`, no span) and runs to the first `]` that ends a line or the part, across blank lines (span = text after the prefix, before that `]`); a span is a labelled paragraph's text joined (`"\n\n"`) with every following unlabelled paragraph up to the next structural one; an unlabelled paragraph with no labelled one before it starts its own span.

- [ ] **Step 1: Write failing tests.** `SensitiveContentScannerRedactTests`: `Redact_Idempotent_OnMarkers` (theory: `GITHUB_TOKEN=[redacted:token]`, `Authorization: Bearer [redacted:bearer]`, `bearer [redacted:bearer]`, `https://[redacted:url-credentials]@host`, `password = "[redacted:secret-assignment]"`: unchanged, count 0); `Redact_Twice_EqualsOnce_OverCorpus` (every line of the Claude and pi fixture files rendered with `FakeSecrets`); `Redact_MarkerLookAlike_WithMoreText_StillRedacted` (`token=[redacted:token]x1234567890abcdef` is redacted). `ChunkLayoutTests`: `Header_ParsesEveryChunkerHeader` (chunks of `TranscriptChunker.Chunk` over the fixture corpus: `TryParseHeader` true, fields equal the facts); `Header_KeyHoldingPipe_ParsesAndReplaces`; `Corpus_EveryChunkParses_ZeroUnparsed` (Claude fixtures and pi fixtures through `TranscriptBackfill`: a split long message, a continuation part, a compaction summary, an error text with blank lines, a stub; `Spans` non-null for all); `Corpus_RedactSpans_UnderCurrentVersion_ChangesNothing` (including a fixture session with tools named `get_token`, `read_secret`, `set_api_key` written for this test: `TryRedact(content, s => SensitiveContentScanner.Redact(s).Text)` is byte-identical); `PlantedToken_InEachShape_Redacted` (theory over labelled, continuation, summary, stub name, stub detail, error with blank lines: only the token becomes a marker); `PrivateKeys_WithBlankLine_OneMarker` (a PGP armoured key and an encrypted PEM key, each holding a blank line, inside a long assistant message split over parts by the chunker: each part's span holding the key ends as one `[redacted:private-key]`); `Spans_ProseThatLooksLikeStructure_TokenRedacted_RestIdentical` (Review Focus 2); `NoHeader_Unparsable` (`Spans` null, `TryRedact` false, `TryReplaceProject` false); `ReplaceProject_OnlyFirstLineChanges`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~SensitiveContentScannerRedactTests|FullyQualifiedName~ChunkLayoutTests"`: FAIL.
- [ ] **Step 3: Implement** the marker exemption and `ChunkLayout`.
- [ ] **Step 4: Run** the Step 2 filter, then `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~SensitiveContentScanner|FullyQualifiedName~TranscriptChunker|FullyQualifiedName~GitSync"` (the scanner is shared with git sync): PASS.
- [ ] **Step 5: Commit** `git commit -m "Redaction leaves its own markers alone; ChunkLayout parses the archive's chunk text"`.

### Task 6: `Rescan` and `transcripts rescan`

Spec: section 4, test 6 (store and command parts). Relies on Task 5 (`ChunkLayout.TryRedact`, idempotent `Redact`).

**Files:**
- Modify: `ITranscriptStore.cs`, `TranscriptStore.cs` (a `// Rescan` region; `Finish`-style checkpoint), implementers
- Create: `src/TotalRecall.Cli/Commands/Transcripts/RescanCommand.cs`; modify `CliApp.cs` (register after `PruneCommand`)
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptRescanTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/Transcripts/RescanCommandTests.cs` (create); `TranscriptsHarness.Rescan()`

**Interfaces:**
- Produces:
  - `public sealed record RescanResult(long Chunks, long Changed, long Unparsed, long TitlesChanged, bool WalTruncated, string? Warning);`
  - `RescanResult ITranscriptStore.Rescan()`: chunks in batches of 200 by id (`SELECT id, content FROM tx_chunk WHERE redaction_version < $v AND id > $last ORDER BY id LIMIT 200`, `$v = SensitiveContentScanner.RedactionVersion`), one `BEGIN IMMEDIATE` per batch; per chunk `ChunkLayout.TryRedact(content, s => SensitiveContentScanner.Redact(s).Text, out var text)`: false counts `Unparsed` and writes nothing (Ruling 8); a differing text `UPDATE tx_chunk SET content = $c WHERE id = $id` (the triggers re-index FTS, drop the vector, reset `embedded`/`embed_attempts`); then `UPDATE tx_chunk SET redaction_version = $v WHERE id = $id` (fires no content trigger). Titles: every non-null `tx_session.title`, new title = `SessionTitle.From(SensitiveContentScanner.Redact(title).Text)` (folds and cuts to 120 marker-safe); update when it differs. Always ends with the truncating checkpoint (`CheckpointTruncate`, the `WalWarning` text).
  - `RescanCommand`: `Usage: total-recall transcripts rescan`; `RejectArguments`; no terminal; `ResolveLocation`, `OpenExisting(location, "there is nothing to rescan", ...)`; prints `rescanned N chunks (M changed), K titles changed`, then `M chunks will be embedded again in the background` when M > 0, then `U chunks could not be read and were left as they are` when U > 0; `WalTruncated` false: `Fail("... the write-ahead log could not be truncated: " + Warning)`, exit 1.

- [ ] **Step 1: Write failing tests.** `TranscriptRescanTests`: `PlantedToken_Version0_Redacted_FtsVectorEmbeddedVersion` (a chunk built by the chunker with a `FakeSecrets` token the detectors catch, inserted with `redaction_version = 0` and a vector: content holds the marker, FTS `MATCH` of the token's word finds nothing, its `tx_chunk_vec` row is gone, `embedded = 0`, `redaction_version = 1`); `FixtureChunks_Version0_ByteIdentical_VectorsKept` (tools `get_token`, `read_secret`, `set_api_key` included); `CleanText_KeepsItsVector`; `PlantedToken_InTitle_Redacted`; `SecondRun_ChangesNothing_NoContentTouched` (`Chunks` 0, `TitlesChanged` 0, FTS and vector rows unchanged); `NoHeaderChunk_LeftAndCounted`; `WalTruncated_TokenNotInDbOrWal` (`LeakScan.AssertNotStored`); `BlockedCheckpoint_ReportsWarning`. `RescanCommandTests`: `Output_CountsAndReembedLine`; `NothingBelowVersion_StillChecksTitles`; `BlockedCheckpoint_Exit1`; `UnexpectedArgument_Exit2`; `MissingArchive_Exit0`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptRescanTests"` and `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~RescanCommandTests"`: FAIL.
- [ ] **Step 3: Implement** `Rescan`, the implementers, `RescanCommand`, the registration.
- [ ] **Step 4: Run** the Step 2 commands: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: rescan applies the current redaction to stored text and titles"`.

### Task 7: `Reproject` and `transcripts reproject`

Spec: section 5, call 7, deviations 3 and 6, test 7. Relies on Task 5 (`ChunkLayout.TryReplaceProject`) and the existing `ProjectIdentityRule.Derive`, `TranscriptIngester.FolderNameFor`, `TranscriptAdapters.Create`.

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Transcripts/ProjectIdentityRule.cs` (`SameRepository`)
- Modify: `ITranscriptStore.cs`, `TranscriptStore.cs` (a `// Reproject` region; `IsProjectExcludedCore(tx, key, cwd)` split out of `IsExcludedCore`), implementers
- Create: `src/TotalRecall.Cli/Commands/Transcripts/ReprojectCommand.cs`; modify `CliApp.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/ProjectIdentityRuleTests.cs` (extend), `TranscriptReprojectTests.cs` (create), `tests/TotalRecall.Cli.Tests/Commands/Transcripts/ReprojectCommandTests.cs` (create)

**Interfaces:**
- Produces:
  - `internal static bool ProjectIdentityRule.SameRepository(string a, string b)`: split at `/`; per segment lower-case, a trailing `.git` removed, every char that is not `char.IsLetterOrDigit` removed; drop empty segments; equal lists, or one list is the whole trailing part of the other.
  - `public sealed record ReprojectResult(long Sessions, long Moved, long Left, long Skipped, long Unparsed, long ChunksReembed, long ExclusionsAdded, bool WalTruncated, string? Warning);`
  - `ReprojectResult ITranscriptStore.Reproject(ProjectResolver resolver, Func<string, ITranscriptAdapter> adapterFor)` and the test seam `internal ReprojectResult TranscriptStore.Reproject(Func<string?, string, ProjectIdentity> derive, Func<string, ITranscriptAdapter> adapterFor)` (the public one calls it with `(cwd, folder) => ProjectIdentityRule.Derive(cwd, folder, resolver, _userHome)`). Production passes `new ProjectResolver()` (fresh: it memoises) and `TranscriptAdapters.Create`.
  - Step 0 (one transaction, first): for each `kind = 'project'` row, each root through `derive(root, "")`; a result with `KeySource == "remote"`, `Key != row key` and `SameRepository(Key, row key)` is added: no row for that key, insert `('project', NULL, NULL, $key, ["<root>"], $rowAt, 0)`; a row exists, append the root to its `roots` when absent. Each insert or append counts one in `ExclusionsAdded`. Nothing is ever removed or emptied; session rows untouched.
  - Steps 1 and 2 (batches of 100 sessions by id, one `BEGIN IMMEDIATE` each): `adapterFor(host)` throwing or `derive` throwing counts `Skipped`; `derive(cwd, TranscriptIngester.FolderNameFor(adapter, source_path ?? ""))`; stored `remote` + derived `path` keeps the stored key, source and root; then `IsProjectExcludedCore(tx, newKey, cwd)` true counts `Left` and moves nothing; else when key, source or root differ `UPDATE tx_session SET project_key, project_key_source, project_root` and, only when the key changed, every chunk of the session through `TryReplaceProject` (false counts `Unparsed`; a changed text is one `UPDATE ... SET content`, counted in `ChunksReembed`). Ends with the truncating checkpoint.
  - `ReprojectCommand`: `Usage: total-recall transcripts reproject`; no terminal; prints `reprojected N sessions (M moved, L left), K chunks will be embedded again in the background, E exclusions added`, then the `left` line when L > 0, `S sessions were skipped (unknown host or a failed derivation)` when S > 0; blocked checkpoint: exit 1 as `forget`.

- [ ] **Step 1: Write failing tests.** `ProjectIdentityRuleTests`: `SameRepository_Table` (theory: `owner/my-repo`~`owner/myrepo` true, `Owner/Repo.git`~`owner/repo` true, `sub/app`~`grp/sub/app` true, `a/bc`~`ab/c` false, `owner/repo`~`owner/other` false). `TranscriptReprojectTests` (the `derive` seam, `IngestHarness.MakeRepo` for real repositories): `KeyChanges_SessionMoved_VectorsProjectFollows_HeadersSayNewKey` (`tx_chunk_vec.project` read back equals the new key; every chunk's first line says `project <new>`); `StoredCwdNowARepository_GetsRemoteKeyAndRoot`; `MovedChunks_FoundByWordsAtOnce_ByMeaningAfterReembed` (a `TranscriptSearchService` project-scope search with a `RecordingEmbedder` before and after a `TranscriptEmbedWorker` run); `StoredRemote_NotReplacedByPath`; `UnknownHost_Or_ThrowingDerive_SkippedAndCounted`; `NewKeyOrCwdUnderForgottenProject_LeftAndCounted`; `UnchangedKeyForgotten_LeftReported`; `Exclusions_RecomputedBeforeMoves` (a session whose new key is a spelling step 0 adds is left, not moved); `Exclusions_NormalisationChange_AddsNewSpelling`; `Exclusions_DeletedDirectory_AddsNothing`; `Exclusions_DifferentRepositoryInForgottenDirectory_AddsNothing` (Review Focus 5: and a session of that other repository elsewhere stays archived and unmoved); `Exclusions_UnrelatedProjectSameFolderName_StillArchived`; `Exclusions_EmptyRootsRow_Untouched`; `Exclusions_NeverRemoved`; `BlockedCheckpoint_Warning`; `ForgottenProject_KeyRuleChange_BackfillAndReproject_ReingestNothing` (forget a project, switch `derive` to a new spelling, run `Reproject` then `TranscriptBackfill` with an ingester whose resolver gives the new spelling (the repository's `origin` URL changed on disk): nothing of it is stored). `ReprojectCommandTests`: `Output_Counts`; `LeftLine`; `BlockedCheckpoint_Exit1`; `UnexpectedArgument_Exit2`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ProjectIdentityRuleTests|FullyQualifiedName~TranscriptReprojectTests"` and `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~ReprojectCommandTests"`: FAIL.
- [ ] **Step 3: Implement** `SameRepository`, `Reproject`, the implementers, the command, the registration.
- [ ] **Step 4: Run** the Step 2 commands and `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Transcript"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: reproject recomputes project keys, headers and exclusions"`.

### Task 8: The archive's rebuild decision and the rebuild markers

Spec: section 6 ("The decision", "The reset"), calls 9 and 10, tests 8 and 9 (store part). Relies on Task 3 (`PruneOlderThan` gets the marker clearing) and the existing embed store.

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Embedding/EmbedderMigration.cs` (`DecideArchive`, `ArchiveRebuild`)
- Modify: `src/TotalRecall.Infrastructure/Embedding/EmbedderFingerprint.cs` (`ReadStamp`, `ReadStampReadOnly`)
- Modify: `src/TotalRecall.Infrastructure/Transcripts/EmbedTypes.cs` (records below), `ITranscriptStore.cs`, `TranscriptStore.Embed.cs` (markers, `CheckFingerprint`, `ReadEmbedFingerprint`, `StoreEmbeddings`), `TranscriptStore.cs` (`ForgetAll`, `PruneOlderThan` call `ClearRebuildMarkersIfDone(tx)` in their transactions), implementers
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptEmbedWorker.cs` (`Run`'s `finally`, before the lease release: `_store.ClearRebuildMarkersIfDone()` in try/catch)
- Test: `tests/TotalRecall.Infrastructure.Tests/Embedding/EmbedderMigrationArchiveTests.cs`, `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptRebuildStoreTests.cs` (create)

**Interfaces:**
- Produces:
  - `public enum ArchiveRebuild { NotNeeded, WordsOnly, WaitForMemories, Rebuild }`; `public static ArchiveRebuild EmbedderMigration.DecideArchive(Transcripts.FingerprintState state, OnModelChange mode, bool modelReady, bool configCurrent, bool memoriesMigrated)`: not `Mismatch` gives `NotNeeded`; `mode != Auto || !modelReady || !configCurrent` gives `WordsOnly`; `!memoriesMigrated` gives `WaitForMemories`; else `Rebuild`. `public static string EmbedderMigration.ArchiveWordsOnlyReason(OnModelChange mode, bool modelReady, bool configCurrent)`: `on_model_change is warn` / `block`, `the embedding model is not ready`, `the configuration changed after the server started; restart it`. (Qualify `Transcripts.FingerprintState`: the file already uses `EmbedderFingerprint.FingerprintState`.)
  - `public static EmbedderDescriptor? EmbedderFingerprint.ReadStamp(IMetaStore meta)` (the existing private `ReadStored`); `public static EmbedderDescriptor? EmbedderFingerprint.ReadStampReadOnly(string dbPath)` (`ReadOnlyDatabase.Open` + `ReadOnlyMeta`; null on `Unknown`, no file or any exception).
  - `public enum RebuildResetKind { Reset, Resumed, NotNeeded, Refused }`; `public sealed record RebuildMarkers(ArchiveFingerprint Target, long MaxId);`; `public sealed record RebuildProgress(ArchiveFingerprint Target, long Done, long Total, long Waiting);`
  - `ITranscriptStore`: `RebuildResetKind ResetVectorsForRebuild(ArchiveFingerprint current, DateTimeOffset now, Func<string, int, bool> holderIsAlive)`; `RebuildMarkers? ReadRebuildMarkers()`; `RebuildProgress? ReadRebuildProgress()` (null without markers; `Total` = chunks `id <= maxid`, `Done` = those `embedded = 1 OR embed_attempts >= 3`, `Waiting` = `embedded = 0 AND embed_attempts < 3`); `bool ClearRebuildMarkersIfDone()`.
  - `ResetVectorsForRebuild` in one `BEGIN IMMEDIATE`: markers with target `== current`: `Resumed`, nothing written; markers with another target: `Refused` when the lease parses, its run is not stale (10 min) and its holder is alive (same machine) or on another machine, else reset; no markers: stamp null or `== current`: `NotNeeded`; lease held as above: `Refused`; else reset: `DELETE FROM tx_chunk_vec`, `UPDATE tx_chunk SET embedded = 0, embed_attempts = 0 WHERE embedded <> 0 OR embed_attempts <> 0`, delete the four `embed.*` stamp keys, write `reembed.target` (`{"provider","model","revision","dimensions"}` by `Utf8JsonWriter`) and `reembed.maxid` (`COALESCE(MAX(id), 0)` as text); returns `Reset`.
  - Target rules: `CheckFingerprint(current)`: markers present gives `Match` when target `== current`, else `Mismatch`, whether or not vectors exist; else today's rule. `ReadEmbedFingerprint()` returns the target when markers exist, else the stamp. `StoreEmbeddings`: markers present and target `!= current` gives `FingerprintMismatch`; markers present and equal: stamp `current` when the raw stamp is missing; then `ClearRebuildMarkersIfDone(tx)` before commit; no markers: today's rule. An unreadable `reembed.target` reads as markers for an unknown target (`Mismatch`, reset allowed when the lease is free).
  - `ClearRebuildMarkersIfDone`: `DELETE FROM tx_state WHERE key IN ('reembed.target','reembed.maxid') AND NOT EXISTS (SELECT 1 FROM tx_chunk WHERE id <= $maxid AND embedded = 0 AND embed_attempts < 3)`.

- [ ] **Step 1: Write failing tests.** `EmbedderMigrationArchiveTests`: `DecideArchive_EveryCombination` (theory over the 3 states x 3 modes x 2^3 booleans against the precedence above); `WordsOnlyReason_Texts`; `ReadStamp_And_ReadStampReadOnly` (a main db stamped through `EmbedderFingerprint.Restamp`; read-only open while a write connection is open; a missing file gives null). `TranscriptRebuildStoreTests`: `Reset_DeletesVectors_ResetsFlags_RemovesStamp_WritesMarkers`; `Reset_SecondCall_SameTarget_IsResume_NoDelete` (Review Focus 3); `Reset_FingerprintMatches_NotNeeded`; `Reset_Unstamped_NotNeeded`; `Reset_LeaseHeldByLiveHolder_Refused`; `Reset_OtherTarget_LeaseFresh_Refused`; `Reset_OtherTarget_LeaseStale_ResetsToNewTarget`; `CheckFingerprint_WithMarkers_MatchOrMismatch_NoVectorsNeeded`; `StoreEmbeddings_OtherFingerprintThanTarget_Refused_NothingWritten`; `StoreEmbeddings_LastChunk_ClearsMarkers_AndStamps`; `Markers_ClearedWhenLastChunksGiveUp` (three `RecordEmbedFailure` per remaining chunk, then a worker run with a throwing embedder ends with no markers); `Markers_ClearedByForgetAll`; `Markers_ClearedByPruneEmptyingTheRange`; `ReadRebuildProgress_DoneLeTotal`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~EmbedderMigrationArchiveTests|FullyQualifiedName~TranscriptRebuildStoreTests"`: FAIL.
- [ ] **Step 3: Implement** the decision, the stamp readers, the store members (all implementers), the target rules, the clearing calls.
- [ ] **Step 4: Run** the Step 2 filter, `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Transcript|FullyQualifiedName~Embedding"`: PASS (the existing embed store and worker tests unchanged).
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: rebuild decision, vector reset and rebuild markers"`.

### Task 9: The rebuild in the archive pass, the forced kick and the coordinator hook

Spec: section 6 ("Where it runs", "Ordering and promptness"), call 8, deviation 1, test 9 (pass, ordering, hook and kick parts). Relies on Task 8 (`DecideArchive`, `ResetVectorsForRebuild`, `ReadStampReadOnly`) and Task 4 (the pass's retention step stays first).

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Transcripts/ArchivePass.cs` (`ArchivePassContext` trailing members, `EmbedHere`, `Kick(bool force)`, the re-run flag in `RunAsync`)
- Modify: `src/TotalRecall.Infrastructure/Embedding/ReindexCoordinator.cs` (`Run(..., TextWriter? log, Action? onCompleted = null)`)
- Modify: `src/TotalRecall.Server/ServerComposition.cs` (`MaybeStartBackgroundReindex(..., Func<IEmbedder>? embedderFactory = null, Action? onCompleted = null)`; `OpenSqlite` and `OpenCortexCore`: a `StrongBox<ArchivePass?>` filled after `BuildArchivePass`, `onCompleted: () => box.Value?.Kick(force: true)`; `BuildArchivePass` passes the new context members)
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/ArchivePassRebuildTests.cs` (create), `tests/TotalRecall.Infrastructure.Tests/Embedding/ReindexCoordinatorTests.cs` (extend), `tests/TotalRecall.Server.Tests/ArchiveRebuildCompositionTests.cs` (create)

**Interfaces:**
- Produces:
  - `ArchivePassContext(..., Func<IReadOnlyList<ITranscriptAdapter>> Adapters, OnModelChange OnModelChange = OnModelChange.Auto, Func<ArchiveFingerprint, bool>? MemoriesMigrated = null, Func<bool>? ConfigCurrent = null)` (Ruling 5).
  - `EmbedHere`: when the full gate says `FingerprintMismatch`, `DecideArchive(Mismatch, ctx.OnModelChange, inspected.Readiness.Ready && inspected.Embedder is not null, ctx.ConfigCurrent?.Invoke() ?? false, ctx.MemoriesMigrated?.Invoke(current) ?? false)`; `Rebuild`: `store.ResetVectorsForRebuild(current, _time.GetUtcNow(), TranscriptEmbedWorker.ProcessIsAlive)` (the worker's private check at `TranscriptEmbedWorker.cs:487` becomes `public static bool ProcessIsAlive(string machine, int pid)`, also used by Task 10), then on `Reset` or `Resumed` evaluate the gate again (now `Match`) and run the worker as today; `Refused`, `WaitForMemories`, `WordsOnly`: the gate run as today (words only). Each delegate call is in try/catch (a throw counts as false and is logged).
  - `public void ArchivePass.Kick(bool force)`; `Kick()` calls `Kick(false)`. `force` skips `TooSoon`; a forced kick while a pass runs sets `_rerunRequested = 1`; `RunAsync`'s `finally`, after clearing `_running`, starts one more pass (bypassing the interval, not disposed, `isEnabled` true) when it exchanges the flag from 1.
  - `ReindexCoordinator.Run(MsSqliteConnection conn, IStore store, IVectorSearch vec, IEmbedder embedder, ReindexProgress progress, CancellationToken ct, TextWriter? log, Action? onCompleted = null)`: after `progress.Complete()` and the completion log line, `try { onCompleted?.Invoke(); } catch (Exception ex) { log?.WriteLine(...) }`; not on failure, cancellation or a skipped lock.
  - Composition context: `OnModelChange = ResolveOnModelChange(cfg)`; `MemoriesMigrated = c => EmbedderFingerprint.ReadStampReadOnly(resolvedDbPath) is { } s && s == new EmbedderDescriptor(c.Provider, c.Model, c.Revision, c.Dimensions)`; `ConfigCurrent = () => EmbeddingConfigIsCurrent(cfg)` where `internal static bool EmbeddingConfigIsCurrent(Core.Config.TotalRecallConfig loaded)` is `new ConfigLoader().LoadEffectiveConfig().Embedding.Equals(loaded.Embedding)` (F# record equality), false on any exception.

- [ ] **Step 1: Write failing tests.** `ArchivePassRebuildTests` (an archive embedded by a `RecordingEmbedder` model `a`, then a pass whose `Inspect` gives model `b`): `ModelChanged_MemoriesMigrated_Auto_ResetsEmbedsAllClearsMarkers_SearchByMeaning` (every chunk embedded with fingerprint `b`, no markers, a `TranscriptSearchService` meaning query hits); `MemoriesNotMigrated_EmbedsNothing_VectorsKept_WordsWork`; `Warn_WordsOnly_NothingDeleted`; `ModelNotReady_WordsOnly`; `StaleConfig_NeverDeletes` (two passes, `b` with `ConfigCurrent` false and `c` with true and memories migrated to `c`: one reset, never a second); `TwoRevisionsRunningTogether_NoMutualDeletion` (stamp of the main store is `rev1`; passes with `rev1` and `rev2`: only the `rev1` one resets, once); `NullContextMembers_NoRebuild` (Ruling 5); `ForcedKick_WithinInterval_StartsAPass`; `ForcedKick_DuringPass_RunsOneMore`; `PlainKick_WithinInterval_StillSkipped`. `ReindexCoordinatorTests`: `OnCompleted_CalledOnceOnSuccess`; `OnCompleted_NotOnFailure`; `OnCompleted_NotOnCancellation`; `OnCompleted_Throws_CoordinatorStillCompletes`. `ArchiveRebuildCompositionTests` (`[Collection("process-environment-console")]`, `ArchivePassOptions.Inspect` seam, the `PI_*` and `CLAUDE_CONFIG_DIR` redirects): `MaybeStartBackgroundReindex_OnCompleted_KicksTheArchivePass` (an `embedderFactory` seam and a fake re-embed of one memory row; the callback runs after `ReindexProgress` is `Completed`); `CoordinatorLockHeldElsewhere_ArchiveEmbedsNothing` (main `_meta` stamped with another model, one memory row, `embed.reindex.lock` held by a live child process the test starts; a pass after `session_start` leaves the archive's vectors and stamp untouched and words search works); `SyncOnRead_NeverResets` (a `transcript_search` call through the registry on a mismatched archive deletes no vector).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ArchivePassRebuildTests|FullyQualifiedName~ReindexCoordinatorTests"` and `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~ArchiveRebuildCompositionTests"`: FAIL.
- [ ] **Step 3: Implement** the context members, `EmbedHere`, the forced kick, the hook and the wiring.
- [ ] **Step 4: Run** the Step 2 commands, then `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~ArchivePass|FullyQualifiedName~Transcript"` and `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~SessionStart|FullyQualifiedName~Transcript"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: rebuild the vectors after the memories, forced pass on re-embed completion"`.

### Task 10: `transcripts embed` decides, `embed --rebuild`, and the remote rule end to end

Spec: section 6 ("Where it runs", `--rebuild`, "The remote rule"), deviation 4, test 9 (`warn` and `--rebuild`, remote provider). Relies on Task 8 (`DecideArchive`, `ResetVectorsForRebuild`, `ReadStampReadOnly`, `ArchiveWordsOnlyReason`) and Task 9 (the pass rebuild, for the remote pass test).

**Files:**
- Modify: `src/TotalRecall.Cli/Commands/Transcripts/EmbedCommand.cs` (`--rebuild`, the decision, Ruling 3), `TranscriptsCommandBase.cs` (`protected ArchiveRebuild DecideForCli(EmbedCheck check)`: mode from `ReadEmbeddingConfig().OnModelChange`, `configCurrent` true, `memoriesMigrated` from `EmbedderFingerprint.ReadStampReadOnly(MainDbPath())`)
- Test: `tests/TotalRecall.Cli.Tests/Commands/Transcripts/EmbedCommandTests.cs`, `TranscriptsRemoteEmbeddingCliTests.cs` (extend), `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptRemoteEmbeddingTests.cs` (extend)

**Interfaces:**
- Produces:
  - `Usage: total-recall transcripts embed [--retry-failed] [--rebuild]`. Without `--rebuild`: when `counts.Waiting == 0` and `store.ReadEmbedFingerprint()` is null, `nothing to embed` as today; otherwise `CheckEmbedGate`; a `FingerprintMismatch` gate goes through `DecideForCli`: `Rebuild` resets and runs the worker (printing `rebuilding the archive's vectors for <provider> <model>` first); `WaitForMemories` fails with the gate text and the line `waiting for the memories to finish re-embedding; start total-recall or run 'total-recall reindex-embeddings'`; `WordsOnly` fails with the gate text and `words only after a model change (<reason>); run 'total-recall transcripts embed --rebuild'`. The existing `FingerprintMismatch_Exit1_PrintsTheState` substring is kept.
  - `--rebuild`: `RequireTerminal` (exit 2); the gate's rules 1 to 3 from config first (a remote provider without the opt-in: fail with the gate text, no embedder built, no store write); `Inspect`; model not ready: fail; `Confirm("This deletes the archive's vectors and embeds every chunk again. Continue?")` (no: `aborted; nothing was changed`); `ResetVectorsForRebuild(current, now, TranscriptEmbedWorker.ProcessIsAlive)`: `NotNeeded` gives `nothing to rebuild: the vectors were made by the running embedder` exit 0 (Ruling 4), `Refused` fails `another embed run is active; try again later`, `Reset`/`Resumed` re-check the gate and run the worker with no budget (the `embed` progress lines and closing line).
- Consumes: `EmbedCheck`, `RunWorker`, `WithCancelKey` (existing), Task 8 members, `TranscriptEmbedWorker.ProcessIsAlive` (made public in Task 9).

- [ ] **Step 1: Write failing tests.** `EmbedCommandTests`: `Mismatch_AutoMemoriesMigrated_Rebuilds` (the harness's main `_meta` stamped by SQL with the new `FakeEmbedder` descriptor); `Mismatch_AutoMemoriesNotMigrated_Waits_NothingDeleted`; `Mismatch_Warn_WordsOnly_SaysRebuild`; `FullyEmbedded_Mismatch_NotNothingToEmbed` (Ruling 3); `Rebuild_NoTerminal_Exit2`; `Rebuild_Declined_NothingDeleted`; `Rebuild_Warn_RebuildsEveryChunk` (all chunks embedded with the new fingerprint, markers gone); `Rebuild_FingerprintMatches_NothingToRebuild_Exit0`; `Rebuild_LeaseHeld_Exit1`. `TranscriptsRemoteEmbeddingCliTests`: `RemoteWithoutOptIn_Embed_And_Rebuild_ZeroCalls_VectorsUntouched` (`RecordingEmbedder("openai", 384)`: `Calls` empty, `tx_chunk_vec` and the stamp unchanged); `RemoteWithOptIn_Rebuild_EmbedsThroughProvider`. `TranscriptRemoteEmbeddingTests`: `RemoteWithoutOptIn_PassAndSync_ZeroCalls_NoReset` (a mismatched archive, `MemoriesMigrated` and `ConfigCurrent` true, the pass and a `TranscriptSyncService` embed step: zero calls, vectors and stamp unchanged, no markers); `RemoteWithOptIn_PassRebuildsThroughProvider`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~EmbedCommandTests|FullyQualifiedName~TranscriptsRemoteEmbeddingCliTests"` and `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptRemoteEmbeddingTests"`: FAIL.
- [ ] **Step 3: Implement** the decision in `embed`, `--rebuild`, `DecideForCli`.
- [ ] **Step 4: Run** the Step 2 commands and `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~Transcripts"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "transcripts embed rebuilds after a model change; embed --rebuild for warn and block"`.

### Task 11: `backgroundTasks.transcripts` and the status lines

Spec: section 7, test 10. Relies on Task 8 (`DecideArchive`, `ReadRebuildMarkers`, `ReadRebuildProgress`, `ReadStamp`, `ArchiveWordsOnlyReason`) and Task 9 (`EmbeddingConfigIsCurrent`).

**Files:**
- Create: `src/TotalRecall.Infrastructure/Transcripts/TranscriptTasks.cs`
- Modify: `src/TotalRecall.Server/JsonContext.cs` (`BackgroundTasksDto` third member, `TranscriptTasksDto`, `[JsonSerializable(typeof(TranscriptTasksDto))]` beside :1028)
- Modify: `src/TotalRecall.Server/SessionLifecycle.cs` (constructor `Infrastructure.Transcripts.ITranscriptTasks? transcriptTasks = null`; the block at :423-440)
- Modify: `src/TotalRecall.Server/Handlers/StatusHandler.cs` (constructor parameter; the block at :232-247)
- Modify: `src/TotalRecall.Server/ServerComposition.cs` (`BuildRegistry(..., ITranscriptTasks? transcriptTasks = null)` to `StatusHandler`; `OpenSqlite`/`OpenCortexCore` build one `TranscriptTasks` and pass it to `SessionLifecycle` and `BuildRegistry`)
- Modify: `src/TotalRecall.Cli/Commands/Transcripts/StatusCommand.cs` (`ReadEmbedding`: one more line)
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptTasksTests.cs` (create), `tests/TotalRecall.Server.Tests/TranscriptTasksReportingTests.cs` (create), `tests/TotalRecall.Cli.Tests/Commands/Transcripts/StatusCommandTests.cs` (extend)

**Interfaces:**
- Produces:
  - `public sealed record TranscriptTaskState(string State, long Done, long Total);` `public interface ITranscriptTasks { TranscriptTaskState? Read(); }`
  - `public sealed record TranscriptTaskInputs(TranscriptsSettings Settings, string StorageMode, string Provider, ArchiveFingerprint? Current, bool ModelReady, OnModelChange Mode, bool ConfigCurrent, Func<ArchiveFingerprint, bool> MemoriesMigrated);`
  - `public static TranscriptTaskState? TranscriptTasks.Compute(ITranscriptStore store, TranscriptTaskInputs i)`: null unless enabled, not postgres, provider local or opted in, `Current` non-null with 384 dimensions; markers with target `== Current`: `reembedding` with `ReadRebuildProgress()` `Done`/`Total` while `Waiting > 0`, else null; markers for another target: `waiting` (Done 0, Total `CountEmbedding().Total`) when `DecideArchive(Mismatch, ...)` is `WaitForMemories`, else null; no markers: `CheckFingerprint(Current)` `Mismatch` and `WaitForMemories` gives `waiting`, `Rebuild` gives `reembedding` (Done 0, Total `CountEmbedding().Total`), else null.
  - `public sealed class TranscriptTasks : ITranscriptTasks` with `TranscriptTasks(Func<TranscriptsSettings> settings, Func<TranscriptLocation?> location, string storageMode, Core.Config.EmbeddingConfig loaded, Func<bool> configCurrent, Func<EmbedderDescriptor?> memoryStamp)`: `Read()` inspects through `EmbedderInspection.InspectWithoutSideEffects(loaded)` (Ruling 2; disposed), opens `TranscriptStore.Open(location, create: false)`, calls `Compute`; any exception, `Absent` or unresolvable location gives null (logged once to stderr for exceptions). Composition: `memoryStamp = () => EmbedderFingerprint.ReadStamp((IMetaStore)store)` (the server's store; `localStore` in cortex), `location` from `ConfigLoader.LoadTranscriptsSettings()` per call (follows `db_path`).
  - `public sealed record TranscriptTasksDto([property: JsonPropertyName("state")] string State, [property: JsonPropertyName("done")] long Done, [property: JsonPropertyName("total")] long Total);` `BackgroundTasksDto(ReindexStatusDto? Reindex, SetupNoticeDto? Setup, [property: JsonPropertyName("transcripts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TranscriptTasksDto? Transcripts = null)`. `SessionLifecycle` and `StatusHandler` read `Read()` in try/catch; `backgroundTasks` stays null when all three members are null (unchanged output when idle).
  - `StatusCommand`: in the embedding block, `re-embedding after a model change: D of T chunks`, or `waiting for the memories to finish re-embedding`, or for a mismatch with `WordsOnly` `words only after a model change: <reason>; run 'total-recall transcripts embed --rebuild'` (Compute's inputs with `ConfigCurrent` true and `memoriesMigrated` from `ReadStampReadOnly(MainDbPath())`).

- [ ] **Step 1: Write failing tests.** `TranscriptTasksTests` (`Compute` over `TranscriptTestDb`): `Idle_Null`; `Warn_Mismatch_Null`; `ModelNotReady_Null`; `StaleConfig_Null`; `AutoUnmigrated_Waiting`; `AutoMigrated_NoMarkers_ReembeddingZeroOfTotal`; `Markers_SameTarget_ReembeddingDoneLeTotal`; `Markers_SameTarget_AllDone_Null`; `Markers_OtherTarget_Warn_Null` (the policy changed to `warn` and a new model after a half-finished rebuild); `RemoteWithoutOptIn_Suspended_MarkersKept`; `Dimensions768_Null`. `TranscriptTasksReportingTests` (`[Collection("process-environment-console")]`, a fake `ITranscriptTasks` passed to `SessionLifecycle` and `StatusHandler`): `SessionStart_Transcripts_JsonShape` (`"transcripts":{"state":"waiting","done":0,"total":5}`); `SessionStart_Idle_NoTranscriptsKey_BackgroundTasksAsBefore`; `Status_Reembedding_Shape`; `Status_ProviderThrows_NoTranscripts` (the catalog is checked by the existing `RegistryAndCatalogAgree` in Step 4). Cli `StatusCommandTests`: `Status_ReembeddingLine`; `Status_WaitingLine`; `Status_WarnMismatch_SaysWhyWordsOnly`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptTasksTests"`, `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~TranscriptTasksReportingTests"`, `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~StatusCommandTests"`: FAIL.
- [ ] **Step 3: Implement** `TranscriptTasks`, the DTOs, the lifecycle, handler, composition and status changes.
- [ ] **Step 4: Run** the Step 2 commands, then `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~StatusHandler|FullyQualifiedName~SessionStart|FullyQualifiedName~RegistryAndCatalogAgree|FullyQualifiedName~DumpCatalog"`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Report the archive re-embed as backgroundTasks.transcripts and in transcripts status"`.

### Task 12: Speed checks and measurements

Spec: test 5 (timings), test 11, acceptance 13. Relies on Tasks 4 (retention), 8 and 9 (markers, rebuild) and 11 (the provider in the composition).

**Files:**
- Modify: `tests/TotalRecall.Server.Tests/SessionStartArchiveSpeedTests.cs` (new cases beside `SessionStart_ArchiveOnAndPopulated_PassBusy_MedianWithinTenPercentOfArchiveOff` :181 and `MemorySearch_IdenticalResults_ArchiveOff_OnEmpty_OnPopulated` :311)
- Create: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptMaintenanceMeasurement.cs` (`[Fact(Skip = "measurement")]`, as `TranscriptSearchMeasurement.cs`)

**Interfaces:**
- Consumes: the large fixture of the speed tests, `[transcripts] retention_days` written into the test `config.toml`, `ResetVectorsForRebuild` (Task 8) to put the archive mid-rebuild, a main `_meta` stamp of another model to make it `waiting`.

- [ ] **Step 1: Write the tests.** `SessionStart_RetentionOn_NothingToPrune_WithinBound` and `SessionStart_RetentionBacklogToPrune_WithinBound` (the same median rule and bound as :181; the backlog case prints the pass's prune time and checkpoint to the output helper); `SessionStart_ArchiveReembedInProgress_WithinBound`, `SessionStart_ArchiveWaiting_WithinBound`; `MemorySearch_RetentionOnAndReembedInProgress_IdenticalResults` (`[BgeModelFact]`, as :311). Measurements: `Prune_2000Sessions`, `Rescan_20000Chunks` (print elapsed; no assertion; record the numbers in the PR).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~SessionStartArchiveSpeedTests"`: the new cases PASS (they test code the earlier tasks built; a failure is a regression to fix in the task's code, not by loosening the bound).
- [ ] **Step 3: Run the measurements by hand** (remove the `Skip` locally, `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~TranscriptMaintenanceMeasurement"`, restore the `Skip`) and note the numbers for the PR.
- [ ] **Step 4: Commit** `git commit -m "Transcript archive: speed checks with retention and a re-embed, maintenance measurements"`.

### Task 13: Documentation, AGENTS rows, CHANGELOG and the full verify

Spec: section 9, call 11 (residual risks), acceptance 14. Relies on Tasks 1 to 12 (the texts quote their output).

**Files:**
- Modify: `docs/transcripts.md` (new sections "Pruning and retention" and "Repairing the archive: rescan and reproject"; "The model fingerprint and changing the model" (:166) rewritten for the rebuild, `embed --rebuild`, `backgroundTasks.transcripts` and the residual risks of call 11; "Status" (:389) gains the three lines and `pruned sessions`; "Forgetting and unforgetting" (:407) the pruned rows and `unforget --session` on them; the settings table row at :453 describes `retention_days`; the limitation of a forgotten project with no existing root; retention counts a session's last activity, not each message's age; rescan works on chunks below the current redaction version, titles always)
- Modify: `docs/commands.md` (rows after :56 for `prune --older-than <age>`, `rescan`, `reproject`, `embed --rebuild`), `docs/configuration.md:61`, `PRIVACY.md:92`
- Modify: `AGENTS.md` (WHERE TO LOOK rows: prune/retention, rescan/`ChunkLayout`, reproject, the rebuild decision and markers, `TranscriptTasks`), `src/TotalRecall.Infrastructure/AGENTS.md:188` (migration 4 and the `reembed.*` keys in the archive paragraph), `CHANGELOG.md` (`## Unreleased` `### Added`: one entry for Part 8)
- Check: `docs/hosts/*.md` and `src/TotalRecall.Server/Handlers/ConfigGetHandler.cs` (the grep below finds nothing there today)

- [ ] **Step 1:** Write the documentation from the spec and the pinned output of the Global Constraints.
- [ ] **Step 2:** `grep -rn -i "no effect yet\|Reserved for a later release\|reserved" docs/transcripts.md docs/commands.md docs/configuration.md PRIVACY.md docs/hosts AGENTS.md src/TotalRecall.Infrastructure/AGENTS.md src/TotalRecall.Infrastructure/Config/TranscriptsSettings.cs src/TotalRecall.Server/Handlers/ConfigGetHandler.cs`: every hit about the archive is fixed; the final run prints no stale line (released `CHANGELOG.md` entries, such as :13, are history and are left).
- [ ] **Step 3:** `node scripts/run-shim-tests.js` (`scripts/host-docs.test.js` checks the docs) and the catalog drift check (`dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj --configuration Release -nologo -v q`, then `dotnet run --project src/TotalRecall.Host --configuration Release --no-build -- dump-catalog | diff -u catalog.json -`): clean.
- [ ] **Step 4:** The `sh verify` blocks of `.github/develop.md`: PASS.
- [ ] **Step 5: Commit** `git commit -m "Transcript archive: document prune, retention, rescan, reproject and the rebuild"`.

## Spec coverage

| Spec section | Task |
|---|---|
| 1 Migration 4 | 1 |
| 2 `prune` (store, command, cutoff in ingestion) | 3; 2 |
| 3 Retention (pass prune, file floor) | 4; 2 |
| 4 Rescan (layout, idempotence, store, command) | 5, 6 |
| 5 Reproject | 7 (header replacement: 5) |
| 6 Re-embedding (decision, reset, markers, where it runs, ordering, remote rule) | 8, 9, 10 |
| 7 `backgroundTasks.transcripts` and `status` | 11 (pruned count: 1) |
| 8 Tests 1 to 11 | 1; 3; 2, 3, 4; 3; 4, 12; 5, 6; 7; 8; 8, 9, 10; 11; 12 |
| 9 Documentation | 13 |

| Ticket criterion | Task and test |
|---|---|
| 1. prune by age in a terminal; declined, no terminal, invalid age remove nothing | 3 `TranscriptPruneTests`, `PruneCommandTests` |
| 2. retention at session start, bounded batches, old files not archived, 0 does nothing | 4 `ArchivePassRetentionTests`; 2 `RetentionFloor_*` |
| 3. a pruned session stays out while the file exists; resumed, only newer records | 2 `TranscriptSessionCutoffTests`; 3 `Prune_HostFilePresent_BackfillStoresNothing`; 4 `PrunedSession_HostFilePresent_PassStoresNothing`, `Sync_PrunedSession_StoresNothing` |
| 4. removing the prune record brings the whole file back | 2 `Unforget_NextIngest_WholeFileBack`; 1 `UnforgetSession_RemovesPrunedRow` |
| 5. rescan: text and titles, index, database and WAL, re-embed; nothing to do changes nothing | 6 `TranscriptRescanTests`, `RescanCommandTests`; 5 idempotence |
| 6. reproject: keys, headers, vectors' scope, search finds moved chunks, exclusions, no weaker name, unrelated project kept | 7 `TranscriptReprojectTests` |
| 7. a forgotten project stays forgotten after a key-rule change | 7 `ForgottenProject_KeyRuleChange_BackfillAndReproject_ReingestNothing` |
| 8. re-embed after an embedder change, after the memories, words meanwhile | 8 `DecideArchive_EveryCombination`; 9 `ArchivePassRebuildTests`, `ArchiveRebuildCompositionTests` |
| 9. `warn`/`block` words only; `embed --rebuild` | 9 `Warn_WordsOnly_NothingDeleted`; 10 `Rebuild_Warn_RebuildsEveryChunk` |
| 10. remote without opt-in: no text, no vector deleted; with opt-in the rebuild uses it | 10 remote tests (pass, sync, embed, `--rebuild`) |
| 11. `backgroundTasks.transcripts` in `session_start` and `status` | 11 `TranscriptTasksReportingTests`, `TranscriptTasksTests` |
| 12. migration in place keeps everything | 1 `Migration4_Version3Archive_KeepsEverySessionAndChunk` |
| 13. speed bounds hold | 12 |
| 14. documentation, no "no effect" text | 13 Steps 1 to 3 |

## Spec points not mapped one to one, or that the code contradicts

None of these blocks a task; each is settled by a Ruling above and should be confirmed (or overruled) before building.

1. **"No embedder built" for `ITranscriptTasks` (section 7)**: the running fingerprint exists only as an embedder's descriptor (`EmbedderInspection.cs:57-60` builds the embedder to read `Descriptor`; `EmbedderFactory.cs:62` is the side-effect-free constructor). Ruling 2 builds the lazy object and loads no model.
2. **`EmbedderFingerprint.Check` needs an `IEmbedder`** (`EmbedderFingerprint.cs:89`), while the spec reads the main stamp with it from places that have only an `ArchiveFingerprint`. Ruling 1 adds `ReadStamp`/`ReadStampReadOnly`; the equality is the same four fields.
3. **`embed --rebuild` "regardless of the policy" versus the reset's "only while the stored fingerprint still differs"** (section 6): with a matching fingerprint there is nothing the reset may do. Ruling 4 prints `nothing to rebuild ...` and exits 0.
4. **`embed` exits on "nothing to embed" before any gate** (`EmbedCommand.cs:120-127`), so the spec's "`transcripts embed` asks `DecideArchive` after the gate says `FingerprintMismatch`" never happens on a fully embedded archive. Ruling 3 changes the order.
5. **`session_start`'s cached init result** (`SessionStartHandler.cs:74`, `SessionLifecycle.EnsureInitializedAsync`): `transcripts`, built in `SessionLifecycle` as the spec says, is computed once per process. Ruling 7 keeps it.
6. **Rescan on production data**: every chunk is written at `SensitiveContentScanner.RedactionVersion = 1` (`SensitiveContentScanner.cs:162`, `TranscriptChunker.cs:112`) and the spec does not bump it, so `rescan` re-scans chunks only after a later detector change bumps the version (titles every time). The tests plant `redaction_version = 0` as the spec says. Documented in Task 13.
7. **Spec section 9 lists `docs/hosts/*.md`, the `TranscriptsSettings` doc comment and the `config_get` text** as places that say retention has no effect: none of them does today (grep of `retention` in `docs/hosts`, `TranscriptsSettings.cs` and `ConfigGetHandler.cs`); only `docs/transcripts.md:453`, `docs/configuration.md:61` and `PRIVACY.md:92` need the change, and the historical `CHANGELOG.md:13` entry stays.
8. **Cli.Tests collection name**: the console-capturing collection in `tests/TotalRecall.Cli.Tests` is `ConsoleCapture` (`ConsoleCaptureCollection.cs:14`), not `process-environment-console` (which is Server.Tests', `ServerCompositionGitTests.cs:15`); the plan uses the names the projects define.
9. **Rescan of an unparsable chunk** (section 4 says it is "left as it is and counted" and also that rescan "in every case" sets `redaction_version`): Ruling 8 reads "left as it is" as including the version.

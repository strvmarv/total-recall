# Memory entry type Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `memory_store` saves the given entry type, stored rows are repaired once, and git sync carries the repair without losing anyone's text edit.

**Architecture:** A one-line handler fix, one migration per backend, and two rules in the pure merge core (`SyncMerge.contentGroup`) that merge the entry type separately from the body.

**Tech Stack:** .NET 10, C# (Server, Infrastructure), F# (Core), SQLite, Postgres, xUnit, Expecto.

**Spec:** `docs/superpowers/specs/2026-12-23-memory-entry-type-design.md` (read it first; it is read-only).

## Global Constraints

- No `sprintf`, interpolated strings or `%A` in F# under `src/` (NativeAOT).
- No AI attribution in commits.
- Existing migrations are frozen; only add.
- Tests that start git carry `[GitFact]`/`[GitTheory]` and run with `TR_GITSYNC_TESTS=1`.
- "Body" means text, project and scope.

## Review Focus

- `metadata` is valid JSON but `entry_type` is a number, null or capitalised (`"Decision"`): row unchanged, start succeeds (Task 2).
- A store that already dropped `pinned_*`: migration 19 succeeds (Task 2).
- A hot, non-pinned entry whose record text is over the hot limit under `TakeTheirsKeepType`: moved to warm (Task 4).
- A pinned entry with its own pending edit meeting a newer type-only record: the edit is kept and pushed, not offered for review (Task 4).
- A second sync after both machines converge: nothing restamped, nothing pushed (Task 6).

---

### Task 1: memory_store writes the given type

**Files:**
- Modify: `src/TotalRecall.Server/Handlers/MemoryStoreHandler.cs`
- Test: `tests/TotalRecall.Server.Tests/MemoryStoreHandlerTests.cs`

**Interfaces:** Consumes `TierNames.ParseEntryType` (`src/TotalRecall.Infrastructure/Memory/TierNames.cs`).

- [ ] **Step 1:** Add a `[Theory]` over `correction`→`EntryType.Correction`, `preference`, `decision`, `surfaced`, `imported`, `compacted`, `ingested`: the `InsertEntryOpts.EntryType` the fake store receives equals the expected case. Add a `[Fact]`: no `entryType` argument gives `EntryType.Preference`.
- [ ] **Step 2:** Run the class; expect the non-preference cases to FAIL.
- [ ] **Step 3:** Pass the parsed type into `InsertEntryOpts` (`Preference` when absent). Remove the "PRE-EXISTING behavior" comment and correct any other comment that says the column is always `Preference` (`grep -rn "EntryType.Preference\|entry_type=Preference" src`). Update any existing test that asserted the old behaviour.
- [ ] **Step 4:** Run `dotnet test tests/TotalRecall.Server.Tests`; expect PASS.
- [ ] **Step 5:** Commit `fix: memory_store saves the given entry type (#256)`.

### Task 2: SQLite migration 19

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Storage/Schema.cs`
- Create: `tests/TotalRecall.Infrastructure.Tests/Storage/EntryTypeRepairMigrationTests.cs` (no `Integration` trait)
- Modify: `SchemaTests.cs`, `Transcripts/TranscriptSchemaTests.cs`, `Transcripts/TranscriptOpenTests.cs`, `GitSync/GitSyncSchemaTests.cs`, `GitSync/SyncSetupUnblockTests.cs` (18 → 19; where a test deletes `version = 18` to re-run that migration, delete `version >= 18` and expect 19 afterwards), `AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`

**Interfaces:** Produces `Migration19_EntryTypeRepair(MsSqliteConnection, SqliteTransaction)`, last in `Migrations`.

- [ ] **Step 1:** Tests. Set up a migrated database, delete the version-19 row from `_schema_version` (the pattern in `GitSyncSchemaTests.cs:179-183`), insert rows, run `MigrationRunner.RunMigrations` again.
  - `Repairs_every_content_table`: all six tables, plus `pinned_memories`/`pinned_knowledge`; metadata `{"entry_type":"correction"}` with column `Preference` → `Correction`; same for `decision`, `surfaced`, `imported`, `compacted`, `ingested`.
  - `Leaves_other_rows`: column already `Imported` with metadata `correction`; metadata NULL; `not json`; `{}`; `{"entry_type":"preference"}`; `{"entry_type":"bogus"}`; `{"entry_type":"Decision"}`; `{"entry_type":3}`: every row unchanged, no exception.
  - `Keeps_updated_at_and_decay_score`.
  - `Succeeds_without_pinned_tables`: drop `pinned_*` (and their `_vec`, `_fts`) first.
  - `Git_sync_skips`: a sticky hot row with a `git_sync_entry` row → unchanged; any row whose id has a `git_sync_review` row of kind `pin-edit` (one `open`, one `approved`) → unchanged; a sticky hot row with no `git_sync_entry` row → repaired; a warm row with a `git_sync_entry` row → repaired; a `pinned_*` row with a `git_sync_entry` row → unchanged.
- [ ] **Step 2:** Run; expect FAIL (column still `Preference`).
- [ ] **Step 3:** Implement. Guard metadata as `CASE WHEN json_valid(metadata) THEN json_extract(metadata,'$.entry_type') END`; match the lowercase strings exactly; skip tables absent from `sqlite_master`; `sticky` exists only on `hot_*`. Write no column but `entry_type`, and nothing in any `git_sync_*` table.
- [ ] **Step 4:** Update the version-count assertions and the two docs. Run `dotnet test tests/TotalRecall.Infrastructure.Tests`; expect PASS.
- [ ] **Step 5:** Commit `fix: repair stored entry types (SQLite migration 19) (#256)`.

### Task 3: Postgres schema version 6

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Storage/PostgresMigrationRunner.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/EndToEnd/PostgresSmokeTests.cs`

- [ ] **Step 1:** Integration test following the file's existing skip/trait pattern: migrate, delete schema version 6, insert one `Preference` row with `{"entry_type":"decision"}` and one with `{"entry_type":"preference"}`, migrate, expect `Decision` and `Preference`, `updated_at` unchanged.
- [ ] **Step 2:** `SchemaVersion = 6`; a `currentVersion < 6` block running one `UPDATE` per `ContentTableNames` table, `metadata->>'entry_type'`, same six values as Task 2.
- [ ] **Step 3:** Build and run the test project's Postgres tests if a server is configured; otherwise report them as not run.
- [ ] **Step 4:** Commit `fix: repair stored entry types on Postgres (#256)`.

### Task 4: Merge rules

**Files:**
- Modify: `src/TotalRecall.Core/SyncMerge.fs`, `src/TotalRecall.Core/SyncApply.fs` (`demotesToWarm`), `src/TotalRecall.Infrastructure/GitSync/ApplyPlanning.cs` (`PlanStore`)
- Test: `tests/TotalRecall.Core.Tests/SyncMergeTests.fs`, `SyncApplyTests.fs`

**Interfaces:** Produces `ContentApply.TakeTheirsKeepType` (record's text, project, scope, source, `created_at`; local entry type) and `ContentApply.TakeTheirsType` (local content; record's entry type only).

The rules (spec section 3), applied in `contentGroup` only when the group is not `settled`:

1. Pin hold: `effSticky && pinDiffers` and either there is no base, or no body edit is pending (`p` none, or local body = base body), or the record's stamp is newer than `p` and the record is not type-only → `HeldAsPinEdit, ClearPending`.
2. Body winner: with a base, a pending `p`, and exactly one side type-only while the other changed the body → the side that changed the body; otherwise as FC1 to FC5 and NC1 to NC4 decide today.
3. Type: the body winner's, except that when it is `Preference` and the other side's is not, the other's.
4. Outcome, chosen by which side won the body and which supplied the type, not by comparing values ("record body" includes its source and `created_at`): record body + record type → `TakeTheirs`; record body + local type → `TakeTheirsKeepType, RestampPending`; local body + record type where the types differ → `TakeTheirsType`; local body + local type → `LeaveContent` (`AdoptCreatedAt` where NC1 applies). `TakeTheirsKeepType` and `TakeTheirsType` always restamp. FC4's `LeaveContent` stays `KeepPending`; a kept local body or type that differs from the record's, outside rule 1's hold, is restamped when its pending stamp is not newer than the record's. Conflicts are filed as today, except none where rule 2 decided the body.

- [ ] **Step 1:** Tests in `SyncMergeTests.fs`, using its `record`/`fields`/`input` helpers (record type `Decision`; set `Preference` where needed):
  - local type-only (base `Preference`, local `Decision`) vs record changed body: `TakeTheirsKeepType, RestampPending`, no review; both stamp orders.
  - record type-only vs local changed body: `TakeTheirsType, RestampPending`; both stamp orders.
  - local type-only vs record changed body and type `Correction`: `TakeTheirs, ClearPending`.
  - no base, same text, local `Correction`, record `Preference`: `TakeTheirsKeepType, RestampPending`, no review.
  - no base, different text, local `Correction`, record `Preference`: `TakeTheirsKeepType, RestampPending`, and the `Conflict` today's NC4 files.
  - `p` none, record `Preference` with new text, local `Correction`: `TakeTheirsKeepType, RestampPending`.
  - two specific types, different: the body winner's type.
  - pinned, body edit pending, newer record whose body and type equal the base's: `HeldAsPinEdit`.
  - settled groups (`Own`, `Older`, `Unchanged`) with a `Preference` or type-only difference: today's outcome.
  - pinned, type-only pending, record changed body: `HeldAsPinEdit, ClearPending`, both stamp orders.
  - pinned, body edit pending (also the declined-pin case: base = record's new text, local = old pinned text, `p` pending), newer type-only record: not held; `TakeTheirsType, RestampPending` or `LeaveContent`, never `HeldAsPinEdit`. For the declined case note the record's body equals the base's.
  The property tests' reference interpreter in the same file (near line 1100) matches on `ContentApply`: add the two new cases with `PlanStore`'s field mapping.
- [ ] **Step 2:** `SyncApplyTests.fs`: `demotesToWarm` is true for `TakeTheirsKeepType` with over-limit record text on a hot non-sticky entry, false for `TakeTheirsType`.
- [ ] **Step 3:** Run `dotnet test tests/TotalRecall.Core.Tests`; expect FAIL to compile (new cases).
- [ ] **Step 4:** Implement. In `PlanStore`, `TakeTheirsKeepType` writes what `TakeTheirs` writes without `EntryType` (and re-embeds on changed text); `TakeTheirsType` writes `EntryType` only. `ExpectedEntry` follows from the plan. Check `git grep -n "TakeTheirs"` for any other consumer.
- [ ] **Step 5:** Run Core tests, then `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "Category!=Integration"`; expect PASS. An existing test that pinned the old `Preference` outcome is updated only where the spec's rules require it, and named in the report.
- [ ] **Step 6:** Update the merge description in `docs/` if one describes the content group (`grep -rn "content group\|conflict" docs/*.md`). Commit `fix: git sync merges the entry type separately from the text (#256)`.

### Task 5: Held content applied later keeps a specific type

**Files:**
- Modify: `GitSync/ApplyPlanning.cs` (`ApplyBaseContent`), `GitSync/ReviewService.Pins.cs` (`ApprovePinEdit`), `GitSync/GitSyncApplier.Entry.cs` (the pin-edit rule 4 step)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/ReviewServicePinTests.cs`, `GitSyncApplierPinReviewTests.cs`

**Interfaces:** Consumes `ApplyPlanning.IssueStamp(conn, tx, nowMs, floor)`. `ApplyBaseContent` keeps its signature.

- [ ] **Step 1:** Tests: approve a pin-edit whose base type is `Preference` on an entry typed `Correction`: text is the base's, type stays `Correction`, a content stamp above the base's is pending, and the message does not say "nothing is pushed". The same for the unpin path (rule 4). With a specific base type: the base's type is applied and no stamp is issued (today).
- [ ] **Step 2:** Run; expect FAIL.
- [ ] **Step 3:** In `ApplyBaseContent`, use `TakeTheirsKeepType` when the base type is `Preference` and the local type is not. Both callers issue a stamp above the base's content stamp in that case (as `DeclinePinEdit` does; no stamp available → the same failure as there, or `Deferred` in the applier). Approve message in that case: `approved <id>: the held edit is now the pinned text here; the next sync pushes its type`.
- [ ] **Step 4:** Run those classes with `TR_GITSYNC_TESTS=1`; expect PASS.
- [ ] **Step 5:** Commit `fix: approving held content keeps the specific entry type (#256)`.

### Task 6: Two-machine proof

**Files:**
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/EntryTypeRepairSyncTests.cs` (uses `TwoMachineRig`)

To "repair" on a rig machine, set the row's metadata and `Preference` column, remove the version-19 schema row and run the migrations.

- [ ] **Step 1:** `[GitFact]` tests, each ending with both machines and the repository holding the stated text and type:
  - an unpulled remote text edit survives the local repair; type repaired on both.
  - an unpushed local text edit survives a pulled repair; type repaired on both.
  - both repair; a further sync on each pushes nothing.
  - a held pin edit on machine M: after M's repair and a sync, the repository still has the remote text and the review item is still open.
  - `join` against unrepaired records keeps the joining machine's repaired types and publishes them.
- [ ] **Step 2:** Run with `TR_GITSYNC_TESTS=1`. A failure is a defect in Task 2, 4 or 5: fix it there, within the spec.
- [ ] **Step 3:** Commit `test: entry type repair over two machines (#256)`.

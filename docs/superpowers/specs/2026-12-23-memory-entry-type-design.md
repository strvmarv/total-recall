# memory_store saves the given entry type, and stored memories are repaired

Issue: #256.

## Intent

`memory_store` validates `entryType` but writes `EntryType.Preference` to the `entry_type` column
(`MemoryStoreHandler.cs`); the given type survives only in `metadata.entry_type`. Decay scoring, context-line
tags and `memory_recent`'s type filter read the column, so corrections and decisions are treated as
preferences. New entries must get their type, and stored entries must be repaired, on git sync stores too,
without losing anyone's text edit.

## Goals and non-goals

Goals: the column equals the given type; a one-time automatic repair on SQLite and Postgres; the repair
reaches other machines through git sync; no text, project or scope edit is lost because of it.

Not goals: changing decay weights or time constants; re-sending repaired entries to Cortex; changing what
storing already-stored content does; guarding machines that still run an older version.

## Approaches

For existing rows: (a) automatic migration, (b) new writes only, (c) an opt-in command. Picked (a): everyone
is fixed without acting. (b) leaves corrections wrong forever; (c) is more code and rarely run.

For git sync stores: (a) repair locally and hide it from the scanner (safe, but the repository keeps
`Preference` and a later pull reverts it), (b) teach the merge that the type and the text are merged
separately, (c) skip synced entries. Picked (b).

## 1. New writes

`MemoryStoreHandler` maps the validated `entryType` string to `Core.EntryType` and passes it in
`InsertEntryOpts`. No `entryType`: `Preference`, as today. The "PRE-EXISTING behavior" comment goes. The
metadata JSON is unchanged. The duplicate-content path is unchanged.

## 2. Repair of stored rows

A row is repaired when its `entry_type` is `Preference` and its `metadata.entry_type` is one of `correction`,
`decision`, `surfaced`, `imported`, `compacted`, `ingested` (lowercase, matched exactly). It gets the
corresponding column value (`Correction`, `Decision`, ...). Nothing else changes; `updated_at` and
`decay_score` are not written (scores are recomputed by the next scoring pass).

- **SQLite, migration 19** (`Schema.cs`). Every content table that exists: hot, warm and cold, and
  `pinned_memories` / `pinned_knowledge` when present. They are dropped by `TierV2DataMigration`, so most
  stores do not have them, and an unguarded statement would stop the start. Unreadable metadata must not
  raise: read it as `CASE WHEN json_valid(metadata) THEN json_extract(metadata, '$.entry_type') END`.
- **Postgres, schema version 6** (`PostgresMigrationRunner.cs`). The same rule over `ContentTableNames`, with
  `metadata->>'entry_type'`.

The migration touches no sync state. On a git sync store the next scan sees the content hash change (the
hash includes the entry type) and stamps the content group, so the repair is pushed once per entry.

## 3. Merge rule (`SyncMerge.fs`, `contentGroup`)

Today the content group (text, project, scope, entry type, source, `created_at`) is won as a whole by the
newer stamp. A repair therefore takes a new stamp while its text is old, and would beat another machine's
unpulled or unpushed text edit, with no conflict item.

Terms, against the row's base: a side **changed the body** when its text, project or scope differ from the
base's; it is **type-only** when the body equals the base's and the entry type differs.

The rule applies when there is a base, the record's content stamp is `Newer` (after `settled`), a local
content stamp is pending, and one side is type-only while the other changed the body. It is checked before
FC1 to FC5 (so before the pin-edit branch). No conflict item is filed in any of these cases.

| Local | Record | Result |
|---|---|---|
| type-only | changed the body, type = base | Take the record's content but keep the local type. `RestampPending`, so it is pushed. |
| type-only | changed the body, type also differs from base | `TakeTheirs`, `ClearPending`. |
| changed the body, type = base | type-only | Keep the local content but take the record's type. `RestampPending`. |
| changed the body, type also differs from base | type-only | `LeaveContent`, `RestampPending`: the local content is pushed above the record. |

One exception: a pinned entry (`effSticky`) whose local side is type-only and whose record's body differs
from the local one is `HeldAsPinEdit` with `ClearPending`, whatever the stamps: another machine's text never
replaces a pin without review, and the repair's newer stamp must not push the old pinned text over it.

Two new `ContentApply` cases carry the mixed results (names are the builder's call), and every place that
matches on `ContentApply` handles them: `ApplyPlanning.plan` (which fields are written; the first mixed case
changes the text, so it re-embeds), `SyncApply.demotesToWarm` (the first mixed case takes the record's text)
and any predicted-entry code that reads `TakeTheirs`. The row's base becomes the record, as for any `Newer`
group; the pushed record then carries the merged content.

Both sides type-only, both changed the body, or neither: unchanged behaviour.

## 4. Tests

- Handler: each valid type reaches the column; none gives `Preference`.
- Migration 19: repaired types; untouched rows (other column value, no metadata, unreadable metadata,
  unknown or `preference` metadata type); every table; a store without the `pinned_*` tables. Not tagged
  `Integration`, so the standard verify runs it.
- Postgres version 6: integration test.
- Tests that assert 18 schema versions move to 19: `SchemaTests.cs`, `Transcripts/TranscriptSchemaTests.cs`,
  `Transcripts/TranscriptOpenTests.cs`, `GitSync/GitSyncSchemaTests.cs`.
- `SyncMergeTests.fs`: each table row in both stamp orders, the pinned exception, and the unchanged cases.
- Two-machine git sync tests (`TR_GITSYNC_TESTS=1`): an unpulled remote text edit survives the local repair
  and ends with the repaired type on both machines; an unpushed local text edit survives a pulled repair.

Docs: the migration count in `AGENTS.md`, the migration table in
`src/TotalRecall.Infrastructure/AGENTS.md`, and the merge rule wherever `docs/` describes git sync conflicts.

## Known limits

- A machine still on an older version that pulls a repaired record while it holds an unpushed text edit of
  that entry loses the edit, without a conflict item. Upgrade all machines, or sync before upgrading.
- A pinned entry held by the exception keeps the repaired type locally until the review is answered;
  approving takes the other machine's type.
- Entries that arrive as `Preference` after the migration stay so (older versions writing to a shared
  Postgres store, records from a not-yet-upgraded machine that change no body, rows copied by the
  TypeScript-format data migration).
- Repaired entries are not re-sent to Cortex.

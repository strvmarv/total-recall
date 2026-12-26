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

**Pinned memories on a git sync store are skipped (SQLite).** A row is not repaired when a `git_sync_entry`
row exists for its id and it is pinned (`sticky = 1` in the `hot_*` tables, which alone have the column;
every row of a `pinned_*` table; warm and cold rows are never pinned), or when a `git_sync_review` row of kind `pin-edit`
exists for its id (any state). A held pin edit leaves the entry's text different from its base with no
pending stamp; a repair would make the scan stamp it and the push would write the old pinned text over the
other machine's edit, for an entry the merge never visits. Pins never decay, so little is lost.

The migration writes no sync state. On a git sync store the next scan sees the content hash change (the
hash includes the entry type) and stamps the content group, so the repair is pushed once per entry.

## 3. Merge rules (`SyncMerge.fs`, `contentGroup`)

Today the content group (text, project, scope, entry type, source, `created_at`) is won as a whole by the
newer stamp. A repair therefore takes a new stamp while its text is old, and would beat another machine's
unpulled or unpushed text edit, with no conflict item.

Terms: the **body** is text, project and scope. Against the row's base a side **changed the body** when its
body differs from the base's, and is **type-only** when its body equals the base's and its entry type differs.

**Rule A, the body (needs a base).** Applies when the record's content stamp is `Newer` (after `settled`), a
local content stamp is pending, and one side is type-only while the other changed the body. No conflict item.

- Local type-only, record changed the body: the record's content wins.
- Record type-only, local changed the body: the local content wins and is pushed (`RestampPending`).

**Rule B, the type (with or without a base).** `Preference` never replaces a specific type. Whichever content
wins, when one side's type is `Preference` and the other's is not, the result has the other one. No command
changes an existing entry's type to `Preference`; a `Preference` that meets a specific type is the old
default. So a first sync (`join`, rejoin, alias convergence), or a later edit from a machine that has not been
repaired, cannot revert a repair. Two different specific types: the type goes with the winning body.

**Carrying it out.** When the merged content differs from the record in type or body, the content stamp is
restamped (`RestampPending`) so it is pushed; when it equals the record it is `ClearPending`/`KeepPending` as
today. Under Rule B a `Conflict` is filed exactly where it is today (on body text).

**Pin exception.** Rule A is decided first. A pinned entry (`effSticky`) whose record's body differs from the
local one is `HeldAsPinEdit` when the record changed the body against the base, or there is no base, or no
body edit is pending here (today's held state). In those cases a type-only local stamp never counts as newer,
so the repair cannot push old pinned text over another machine's edit.
Where a real local body edit is pending, it is held only when the record's stamp is newer, as today. A pinned entry with a real pending body
edit (or a declined pin edit waiting to push) that meets a type-only record keeps its content under Rule A
and pushes it. `SyncMergeTests.fs` covers both of those against a newer type-only record.

**Held content applied later.** Approving or unpinning applies the base's content through
`ApplyPlanning.ApplyBaseContent`. It follows Rule B too: a base type of `Preference` keeps a specific local
type. `ApplyBaseContent` cannot write the row, so its two callers issue the content stamp as Rule B's restamp
would: `ReviewService.ApprovePinEdit` (whose "nothing is pushed" message becomes conditional) and the pin-edit
step in `GitSyncApplier.Entry.cs`. Tests cover approve and unpin against a `Preference` base.

`settled` groups (`Own`, `Older`, `Unchanged`) are not changed by either rule.

Two new `ContentApply` cases carry the mixed results (names are the builder's call): the record's content with
the local type, and the local content with the record's type. Every place that matches on `ContentApply`
handles them: `ApplyPlanning.plan` (which fields are written; the first changes the text, so it re-embeds),
`SyncApply.demotesToWarm` (the first takes the record's text) and any predicted-entry code that reads
`TakeTheirs`. The row's base becomes the record, as for any `Newer` group.

## 4. Tests

- Handler: each valid type reaches the column; none gives `Preference`.
- Migration 19: repaired types; untouched rows (other column value, no metadata, unreadable metadata,
  unknown or `preference` metadata type); every table; a store without the `pinned_*` tables; the two git
  sync skips (pinned synced entry, open pin-edit item) and an unsynced pinned entry that is repaired. Not tagged
  `Integration`, so the standard verify runs it.
- Postgres version 6: integration test.
- Tests that assert 18 schema versions move to 19: `SchemaTests.cs`, `Transcripts/TranscriptSchemaTests.cs`,
  `Transcripts/TranscriptOpenTests.cs`, `GitSync/GitSyncSchemaTests.cs`.
- `SyncMergeTests.fs`: Rule A both directions and both stamp orders; Rule B with and without a base; two
  specific types; the pin exception; the unchanged cases.
- Two-machine git sync tests (`TR_GITSYNC_TESTS=1`): an unpulled remote text edit survives the local repair
  and ends with the repaired type on both machines; an unpushed local text edit survives a pulled repair; a
  held pin edit stays held and in the repository after the repair and a sync; `join` against unrepaired
  records keeps the repaired types.

Docs: the migration count in `AGENTS.md`, the migration table in
`src/TotalRecall.Infrastructure/AGENTS.md`, and the merge rule wherever `docs/` describes git sync conflicts.

## Known limits

- A machine still on an older version that pulls a repaired record while it holds an unpushed edit of that
  entry loses the edit, without a conflict item. Upgrade all machines, or sync before upgrading.
- Pinned memories on a git sync store are not repaired. Approving another machine's pin edit takes that
  record's type, unless it is `Preference` and the local type is specific.
- Entries that arrive as `Preference` after the migration and were never repaired here stay so (older
  versions writing to a shared Postgres store, rows copied by the TypeScript-format data migration).
- Repaired entries are not re-sent to Cortex.

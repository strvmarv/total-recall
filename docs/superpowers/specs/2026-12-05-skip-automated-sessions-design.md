# Skip automated sessions by default: design

Follow-up to the transcript archive (#145, parent spec `docs/superpowers/specs/2026-11-18-transcript-archive-design.md`). Not a part of it.

## Goal

The archive stores every session it finds and hides the automated ones (subagent children, `claude -p` one-shots) from search unless `include_automated` is passed. On the author's real history 1,060 of 1,094 sessions were automated and they held 70% of the 13.4k chunks, so most of a 30-minute, 260 CPU-minute first import went to text that is rarely searched. This change makes the archive **not store automated sessions by default**, says so plainly when the archive is turned on and wherever it reports, and keeps one setting to store them as before.

Success: with default settings a backfill stores only interactive sessions and says how many automated ones it left out and how to change that; with `automated = "keep"` the archive behaves exactly as it does today; nothing already stored is lost by either.

## What this changes in the parent design

The parent design (Shared decisions: kind) stores automated sessions and hides them by default. This change moves the default from "store and hide" to "do not store", behind a setting. The archive has not been released, so no existing user's data is affected by the new default; the behaviour for data already stored is stated below (decision 5).

## Calls made here (the person can overrule them at sign-off)

1. **One setting, two values:** `[transcripts] automated = "skip" | "keep"`, default `"skip"`. Hand-edited only, like every `[transcripts]` key (`config_set` and `config set` already refuse the whole table). A value that is not a string equal to `skip` or `keep` (case-folded) reads as `skip` and `status` says so. A third value, `words` (store and index by words, never embed), was considered and left out: it needs a filter on every embedding queue and count (the status counts, the rebuild progress, `pendingEmbedding`) to avoid permanent "waiting" numbers, for a smaller saving than skipping. It can be added later without changing these two values.
2. **"Automated" is today's rule, unchanged:** `SessionKindRule.Decide` (a pi child by its header; a Claude Code entrypoint starting `sdk`; a lone first prompt that is over 1,500 characters, starts with one of the known openings or matches `Round <n>`). A session that is automated when first seen but grows to a second user turn is interactive from then on, and the ingester already re-decides on every change.
3. **Skip applies only to a session with no stored row.** A session already in the archive keeps being updated whatever its kind and the setting. This keeps the rule free of deletions and makes `keep` then `skip` safe.
4. **A skipped session leaves a cheap record, so its file is not read again.** A new archive table `tx_skipped` (migration 5, `CREATE TABLE IF NOT EXISTS`) holds `host`, `host_session_id`, `source_size`, `source_mtime` and `at`, primary key `(host, host_session_id)`. It holds no text and no project key. The ingester checks it before it opens the file: when a row matches the file's size and modification time and the setting is `skip`, the result is `SkippedAutomated` with no read. A changed file is read and decided again; if it is now interactive (or the setting is `keep`) it is ingested whole and the row is deleted, if it is still automated the row is updated. A row never makes a session excluded: `forget` and the retention floor run before it, and `keep` ignores it. (A stub `tx_session` row was rejected: it would show in `status` as an automated session with no chunks and be counted by `forget` and `prune`.)
5. **Data already stored is left alone.** Switching to `skip` does not remove stored automated sessions (call 3), and no command to remove them all is added here; `forget --session`, `forget --project` and `forget --all` cover the cases that need it. This is stated in the documentation.
6. **Said plainly, in five places:** the `transcripts enable` confirmation and its closing message, the `backfill` summary, `status`, the tool descriptions of `transcript_search` (its `include_automated` parameter) and `transcript_sessions`, and the documentation (`docs/transcripts.md`, `docs/configuration.md`, `PRIVACY.md`). The wording is fixed below.
7. **A live automated session is not an error.** The sync-on-read of the current session ends as `SkippedAutomated` and `transcript_search` with scope `session` says that the current session is an automated one the archive skips and how to keep them, instead of searching nothing silently.

## 1. The setting

`TranscriptsSettings` gains a trailing member `Automated` (`"skip"` or `"keep"`, default `"skip"`) and, for the status line only, `AutomatedInvalid` (the raw text of a value that was not accepted, else null). `ConfigLoader.LoadTranscriptsSettings` reads `[transcripts] automated`: a string equal to `keep` (case-folded, trimmed) gives `keep`; `skip` gives `skip`; anything else (another string, a number, a table) gives `skip` with `AutomatedInvalid` set to the value's text (at most 40 characters, control characters removed). The positional record keeps its existing callers by taking both new members with defaults. `defaults.toml` documents the key. `SyncSettingsGuard` needs no change (the whole `transcripts` table is refused).

## 2. Ingestion

`TranscriptIngester` takes `skipAutomated` (a bool, from `settings.Automated == "skip"`) through its constructor beside the retention floor; `TranscriptBackfill`, `ArchivePass.Ingest` and `TranscriptSyncService` pass it from the settings they already hold. In `Pass`, in this order:

1. Existing steps up to and including the unchanged check and the retention floor are as they are.
2. New, when `skipAutomated` and no `tx_session` row exists: look up `tx_skipped` by `(host, id)`; a match on `source_size` and `source_mtime` returns `SkippedAutomated` without opening the file. A row that does not match is left for step 4.
3. The head, project check, records and build run as today.
4. After `SessionKindRule.Decide`: when `skipAutomated`, there is no stored row and the kind is `automated`, nothing is applied to `tx_session` or `tx_chunk`; the `tx_skipped` row is upserted with the file's size and modification time and the result is `SkippedAutomated`. When the kind is interactive (or the setting is `keep`) and a `tx_skipped` row exists, it is deleted in the same transaction as the ingest (`ApplyIngest`).
5. Embedding is untouched: skipped sessions have no chunks.

New status `SessionIngestStatus.SkippedAutomated`. It is counted in the backfill summary as `skipped automated` (the existing `Skipped` counter keeps its meaning) and the sync-on-read treats it as a complete, quiet result with the note of call 7.

`ITranscriptStore` gains `SkippedAutomated(host, id)` (the lookup of step 2), `RecordSkippedAutomated(host, id, size, mtime)` and `CountSkippedAutomated()`; the delete of step 4 is part of `ApplyIngest`'s transaction. `forget --session <host>:<id>` deletes that row with the exclusion record; `forget --all` deletes every row; `forget --project` leaves them (a row has no project; the exclusion applies before the lookup). `prune` ignores the table. `unforget` needs nothing.

## 3. Reporting

- **Enable confirmation** gains: `Automated sessions (subagent runs and one-shot runs such as "claude -p") are not archived by default; set automated = "keep" under [transcripts] in config.toml to archive them.` It goes after the sentence about secrets and before the sentence about vectors. The closing message gains the same fact as a final line: `Automated sessions are skipped; see [transcripts] automated.`
- **Backfill** prints, after its existing summary line, when the count is above zero and the setting is `skip`: `skipped N automated sessions (subagent and one-shot runs); set [transcripts] automated = "keep" to archive them.`
- **Status** prints `automated sessions: skipped (N seen, none stored)` or `... kept` (the stored count is the existing automated count) and, when `AutomatedInvalid` is set, `automated: "<value>" is not "skip" or "keep"; using skip`.
- **Tool texts:** `include_automated` on `transcript_search` and `transcript_sessions` say that automated sessions are present only when the archive was set to keep them (or stored before). `transcript_search` with scope `session` on a skipped current session returns its normal "nothing found" with `currentSession` and a note (`the current session is an automated one and the archive skips those; set [transcripts] automated = "keep"`). The catalog (`catalog.json`) changes only by these descriptions.
- **Docs:** `docs/transcripts.md` (the kind sections, the settings table, enable, status, backfill, the tools), `docs/configuration.md`, `PRIVACY.md`, `AGENTS.md` where it describes ingestion, `src/TotalRecall.Infrastructure/AGENTS.md` (migration 5), `CHANGELOG.md`.

## 4. Schema: migration 5

`TranscriptMigrationRunner.Migrations` gains a fifth entry: `CREATE TABLE IF NOT EXISTS tx_skipped (host TEXT NOT NULL, host_session_id TEXT NOT NULL, source_size INTEGER NOT NULL, source_mtime INTEGER NOT NULL, at TEXT NOT NULL, PRIMARY KEY (host, host_session_id)) WITHOUT ROWID`. Frozen like the others. Archives at version 4 migrate in place; every pin of version 4 moves to 5.

## 5. Tests

1. **Schema:** migration 5 pre and post state, idempotent, version 4 archives migrate and keep every row.
2. **Setting:** default `skip`; `keep`; case and whitespace; wrong types and strings read `skip` with `AutomatedInvalid` set; `config set transcripts.automated` refused (existing guard test extended).
3. **Ingestion, skip:** a Claude Code fixture with one interactive and one automated (`sdk` entrypoint) session and a pi fixture with a child: only the interactive ones are stored, automated ones return `SkippedAutomated` and leave a `tx_skipped` row and no `tx_session`/`tx_chunk` row; a second pass reads no file (head-read counter at zero) and returns the same status.
4. **Ingestion, flip:** a skipped lone-prompt session that gains a second turn is ingested whole at the next pass (equal to a fresh ingest) and its `tx_skipped` row is gone; a pi child that gains a third turn likewise.
5. **Ingestion, keep and stored:** with `keep` the same fixtures are stored as before (the existing ingestion tests pass unchanged with the setting `keep`); a session stored under `keep` keeps being updated under `skip`; `skip` then `keep` ingests previously skipped sessions at the next pass.
6. **Forget and the others:** `forget --session` of a skipped id removes the row and writes the exclusion; `forget --all` clears the table; retention floor and forgotten sessions are decided before the lookup; `prune` and `rescan` are unaffected.
7. **Sync-on-read:** a live automated current session ends as `SkippedAutomated`, `transcript_search` scope `session` carries the note and no error; an interactive current session is unchanged.
8. **Reporting:** the enable confirmation and closing message (the existing substring assertions extended, `Enable_TextsNameBothHosts` updated), the backfill line, the status lines (skipped and kept, invalid value), the tool descriptions and the catalog (`RegistryAndCatalogAgree`, catalog drift).
9. **Speed:** the existing session-start and `memory_search` checks pass with the default setting; a pass over 1,000 skipped files after the first reads none of them (counter) and costs one table lookup each.

## 6. Out of scope and deliberately not solved

- A `words` mode (store and search by words, never embed), a separate retention for automated sessions, and a command that removes already stored automated sessions in bulk.
- Changing what counts as automated.
- A lone, long, genuine first prompt in a one-turn session is classed automated today and is therefore skipped until it gets a second turn; this is the rule's existing guess and is documented.
- Text a host deletes while a session is skipped cannot be archived later; skipping is a choice made for the person, stated in the enable confirmation.

## Acceptance (mapped to the ticket)

| Criterion | Test |
|---|---|
| default backfill stores interactive sessions only and reports the skipped count and the remedy | 3, 8 |
| `keep` behaves as today | 5 |
| a skipped session that grows into an interactive one is archived whole | 4 |
| a skipped file is not read again until it changes | 3, 9 |
| sessions already stored keep updating; switching modes loses nothing | 5 |
| the enable confirmation, backfill, status and tools say it | 8 |
| a live automated session answers with a note, not silence | 7 |
| forgetting works for skipped sessions | 6 |
| invalid value reads as skip and status says so; the tool cannot change it | 2, 8 |
| in-place migration | 1 |
| documentation and existing checks | docs grep, verify |

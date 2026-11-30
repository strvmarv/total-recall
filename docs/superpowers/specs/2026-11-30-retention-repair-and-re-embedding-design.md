# Retention, repair and re-embedding (Part 8 of the transcript archive): design

Parent: #145, Part 8 (docs/superpowers/specs/2026-11-18-transcript-archive-design.md)

Date: 2026-11-30. Status: draft for review. This is the sub-spec of Part 8, the last part of the transcript archive. It follows the
parent's "Shared decisions" (above all decisions 6, 7, 8, 9 and 10) and adds the detail that belongs to this part. Parts 1 to 7 are
merged: the store and `forget` (1), `transcripts backfill` (2), `transcript_search` (3), `transcript_get` and `transcript_sessions` (4),
the live marker and sync-on-read (5), the compaction breadcrumb for Claude Code (6) and the pi adapter (7).

## Goal

The archive can be bounded, repaired and kept up to date with the embedder, all from the terminal:

- **Prune and retention.** `total-recall transcripts prune --older-than <age>` removes the sessions whose last activity is older than the
  age, with their chunks, index entries and vectors, after asking on a terminal. `[transcripts] retention_days` (default 0: keep
  forever) does the same without asking, at session start, and also keeps older sessions from being archived. Neither is undone by the
  next ingestion pass while the host file still exists; a pruned session that is resumed contributes only what comes after the prune.
- **Rescan.** `transcripts rescan` re-applies the current redaction to the stored chunk text and to the session titles, in place, so
  text archived under an older detector set loses a secret the older set missed, even after the host's file is gone.
- **Reproject.** `transcripts reproject` recomputes each session's project key from its stored directory, moves its vectors' scope with
  it, rewrites the project header line of its chunks and recomputes the keys of the forgotten-project records from their stored roots.
  A forgotten project stays forgotten when the key rule changes.
- **Re-embedding.** After the embedder changes (a new model, provider or revision) the archive's vectors are rebuilt in the background,
  after the memories, while search keeps working on text. A switch to a remote provider without `allow_remote_embedding` sends no
  archive text. `session_start` and `status` report the work as `backgroundTasks.transcripts`.
- **Documentation.** The overview page `docs/transcripts.md` and the command table document all of it.

Success is the parent's "Done when" for Part 8, mapped in the Acceptance section.

## What exists and what does not

Read from the code on `main` (2676cc3b):

| What | State |
|---|---|
| `retention_days` | parsed by `ConfigLoader.LoadTranscriptsSettings` (a positive integer, else 0) into `TranscriptsSettings.RetentionDays`; nothing reads it; documented as "no effect yet" in `docs/transcripts.md`, `docs/configuration.md`, `PRIVACY.md`, `CHANGELOG.md` |
| `prune`, `rescan`, `reproject` | do not exist (no command, no store method) |
| Exclusions | `tx_forgotten` (`kind` `session` or `project`, `host`, `host_session_id`, `project_key`, `roots` JSON, `at`; unique per session and per project key) and the global cutoff `tx_state['ingest_not_before']`. A `session` row excludes the session whole (`IsExcluded`); the cutoff is applied to records by `ExchangeBuilder.Build` (`record.Ts <= cutoff` or no timestamp is dropped) and to files by mtime in `TranscriptIngester.Pass` |
| Per-session record cutoff | does not exist |
| Forget | `TranscriptStore.ForgetSession/ForgetProject/ForgetAll` delete in one transaction (vectors go through the `tx_chunk_vec_ad` trigger) and end with a truncating WAL checkpoint (`Finish`); the FTS index has `secure-delete` on and each connection runs `secure_delete = ON` |
| Redaction | `SensitiveContentScanner.Redact` (`RedactionVersion = 1`) runs in `ExchangeBuilder` before cutting; chunks carry `redaction_version`; titles come from the redacted first turn (`SessionTitle.From`, 120 characters); sessions carry no redaction version |
| Project key | `ProjectIdentityRule.Derive(cwd, projectDirName, resolver, userHome)`; stored as `tx_session.project_key`, `project_key_source`, `project_root`, `cwd`; copied into `tx_chunk_vec.project` and `.kind` by the trigger `tx_session_vec_ku`; also printed in each chunk's header line (`TranscriptChunker.Header`: `<host> session <id8> \| project <key> \| <date> \| <kind> \| <type> \| exchanges <a>-<b>`); the ingester never replaces a stored `remote` key by a derived `path` key |
| Vectors | `tx_chunk_vec` (vec0, 384 dimensions); the archive's fingerprint is `tx_state` `embed.provider/model/revision/dimensions`, stamped by the first batch; `EmbedGate.Evaluate` returns `FingerprintMismatch` when the stored fingerprint differs from the running embedder's and the vectors exist, and `WaitingForReindex` while the memory re-embed runs; nothing rebuilds the vectors after a mismatch (the archive stays words-only until `forget --all`) |
| Memory re-embed | `EmbedderMigration.EnsureCompatibleSqlite` decides (`Compatible`, `Warned`, `ReindexInBackground`) from `embedding.on_model_change` (`auto` default, `warn`, `block`); `ServerComposition.MaybeStartBackgroundReindex` runs `ReindexCoordinator.Run` on its own task; neither knows the archive |
| Reporting | `session_start` and `status` carry `backgroundTasks` (`BackgroundTasksDto(Reindex, Setup)`, in `JsonContext.cs`); there is no `transcripts` member |

## Calls made here (the person can overrule them at sign-off)

1. **A pruned session is a `tx_forgotten` session row with a `pruned` flag** (migration 4 of the archive's own migration list:
   `ALTER TABLE tx_forgotten ADD COLUMN pruned INTEGER NOT NULL DEFAULT 0`). For a pruned row, `at` is the **record cutoff**: records
   timestamped at or before it are never ingested; the session is not excluded as a whole. `IsExcluded` ignores pruned rows. `forget` of
   a session overwrites the row with `pruned = 0` (forgetting is stronger). `unforget --session` removes either kind of row.
2. **A session's last activity is `COALESCE(ended_at, started_at)`**, the definition `transcript_sessions --before` already uses
   (Part 4); a session with neither falls back to its stored `source_mtime`. A session is older than an age when its last activity is
   strictly before `now - age`.
3. **The cutoff of a prune is the time of the prune.** A resumed pruned session contributes the records timestamped after it. A record
   with no timestamp is dropped while a cutoff exists, exactly as for the global cutoff today (the parent says it should take the
   timestamp of the record before it; that is a Part 2 behaviour and is left as it is here).
4. **Age syntax:** `<n>d`, `<n>w`, `<n>m` (30 days) and `<n>y` (365 days), `n` a positive integer of at most 4 digits; anything else is a
   usage error (exit 2).
5. **Retention is applied in two places**: a bounded prune at the start of each `session_start` archive pass (before ingestion, in
   batches of 50 sessions, within the pass's time budget, the rest on the next pass), and a file-level rule in the ingester: a source
   file last modified before `now - retention_days` is not ingested (counted as excluded). Both use the setting as read at the
   start of the pass; it needs no confirmation because only the user's hand edit of `config.toml` can set it (decision 10).
6. **`rescan` and `reproject` do not ask**: they change text and keys in place and remove nothing. `prune` asks (decision 10).
7. **`reproject` rewrites the header line of the moved chunks**, so the stored text says the new key. A content update fires the
   existing triggers, which drop the chunk's vector and mark it for embedding again; the command says how many chunks will be
   re-embedded in the background. A chunk whose session's key did not change is not touched.
8. **Memories first, then the archive**, through the existing gate: the archive embeds nothing while the memory re-embed runs
   (`WaitingForReindex`); when it ends, the archive's own re-embed starts at the next pass, or at once through a completion hook that
   kicks the pass.
9. **The archive's vectors are rebuilt only when they can be rebuilt**: `embedding.on_model_change = auto` (the default), the remote
   rule satisfied, the dimension 384, the model ready. With `warn` or `block` the archive stays words-only on a mismatch, as the
   memories stay unmigrated, and the user runs `transcripts embed --rebuild` (new, asks on a terminal).
10. **`backgroundTasks.transcripts`** is present only while an archive re-embed after an embedder change is waiting or running.

## 1. Schema: migration 4 of the archive

`TranscriptMigrationRunner.Migrations` gains a fourth entry (`tx_schema_version` 4): `ALTER TABLE tx_forgotten ADD COLUMN pruned
INTEGER NOT NULL DEFAULT 0`, and two `tx_state` keys that need no DDL: `reembed.started` (ISO time, written when the vectors were
reset) and `reembed.total` (the chunk count at that moment). Existing rows read `pruned = 0`. An archive that is already at version 4 or
higher on a newer binary is left alone, as the runner does today. `TranscriptSchemaTests` gain the pre and post state of migration 4
in a file without the `Integration` trait.

## 2. `transcripts prune --older-than <age>`

`PruneCommand` (`src/TotalRecall.Cli/Commands/Transcripts/`, registered in `CliApp.BuildRegistry` beside `forget`): usage
`total-recall transcripts prune --older-than <age>`. It requires a terminal (`RequireTerminal`, exit 2 otherwise), opens the existing
archive (`OpenExisting`), counts what would go (`CountOlderThan(cutoff)`: sessions and chunks, and how many of the sessions are
interactive), prints `would remove N sessions (M chunks) whose last activity is before <iso time>`, asks `This cannot be undone.
Continue?` (`Confirm`, default no), runs the prune, prints `removed N sessions (M chunks)` and warns and exits 1 when the WAL could not
be truncated, exactly as `forget` does. Nothing older: `nothing to prune` (exit 0). A missing archive: the message `forget` prints.

`ITranscriptStore.PruneOlderThan(DateTimeOffset olderThan, DateTimeOffset now, int maxSessions)` (the `maxSessions` bound is used by the
retention pass; the command passes `int.MaxValue`): in one transaction per batch of at most 50 sessions it selects the sessions whose
last activity (call 2) is before `olderThan`, deletes their chunks and rows (vectors go through the existing trigger), upserts for each
`INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at, pruned) VALUES ('session', $h, $s, NULL, NULL, $now, 1)
ON CONFLICT (host, host_session_id) DO UPDATE SET at = excluded.at, pruned = 1 WHERE tx_forgotten.pruned = 1` (an existing forgotten
row, `pruned = 0`, is kept: a session cannot be both in the archive and forgotten, but a race is resolved to the stronger record), and
ends with the truncating checkpoint (`Finish`). It returns the counts, the number left over and whether the WAL was truncated.

**What the cutoff does to ingestion.** A new `ITranscriptStore.SessionCutoff(host, hostSessionId)` returns the `at` of a pruned row (or
null). `TranscriptIngester.Pass` computes the **effective cutoff** as the later of the global cutoff and the session's (the raw text of
the later one, or null) and uses it where it uses the global cutoff today: the file-level mtime skip, the argument of
`ExchangeBuilder.Build`, the unchanged check against `built_under_cutoff`, the forced rewrite when `built_under_cutoff` differs, and the
value `ApplyIngest` re-checks inside its transaction (`ApplyIngest` computes the same effective cutoff from the store, so a prune that
lands between the read and the write makes the write `Stale`). A pruned session whose source file is read again after the prune and
holds records after the cutoff gets a new session row with only those exchanges; one whose file holds nothing newer is skipped by the
mtime rule (nothing is stored, no row). `unforget --session` deletes the pruned row; the next pass then ingests the whole file again
(the `built_under_cutoff` change forces the rewrite) unless retention or another record still excludes it.

## 3. Retention

`TranscriptsSettings.RetentionDays` (0: off) is read by the engine at the start of each `session_start` archive pass
(`ArchivePass`), by `transcripts backfill` and by the sync-on-read; the caller computes `retentionFloor = now - RetentionDays days` (null
when off) and hands it to `TranscriptIngester`, which returns `Excluded` for a source whose `MtimeMs` is before the floor (before it
reads the head). At the start of an archive pass, before ingestion, when retention is on the pass calls
`PruneOlderThan(retentionFloor, now, 50)`; sessions beyond the bound wait for the next pass; the pass's time budget is checked between
batches; a failure is logged to stderr and never fails the pass. The retention prune writes the same pruned rows as the command. The
current session of a running host is never older than the floor (its file's mtime and its last activity are recent), so retention cannot
remove what is being written. `docs/transcripts.md` states that retention counts a session's last activity, not each message's age.

## 4. `transcripts rescan`

`RescanCommand`: usage `total-recall transcripts rescan`; opens the existing archive; no terminal needed. `ITranscriptStore.Rescan(...)`
walks `tx_chunk` rows whose `redaction_version` is below `SensitiveContentScanner.RedactionVersion` in batches of 200 by id (one
transaction per batch): for each it computes `SensitiveContentScanner.Redact(content)`; when the text differs it updates `content` (the
existing triggers re-index the full-text entry with the old text scrubbed, drop the vector and mark the chunk for embedding), and in
every case it sets `redaction_version` to the current value (a column update, which fires none of the content triggers). The marker text
`[redacted:<category>]` is idempotent under redaction. It then redacts every `tx_session.title` (at most 120 characters; no version
column is needed, the scan is cheap and idempotent) and updates the ones that differ. It ends with the truncating checkpoint, so the old
text does not survive in the WAL. Output: `rescanned N chunks (M changed), K titles changed` and, when M > 0, `M chunks will be embedded
again in the background`. Re-running with nothing below the current version rescans no chunk and still checks the titles.

The next ingestion of a changed session rebuilds exchanges with the current detectors anyway; a rescan only brings stored text that is
never rebuilt (the host's file is gone or unchanged) up to date. A detector set that gets weaker is not handled (a rescan only ever
removes text).

## 5. `transcripts reproject`

`ReprojectCommand`: usage `total-recall transcripts reproject`; no terminal needed. `ITranscriptStore.Reproject(...)`, per session
(batches of 100 sessions, one transaction per batch):

1. **Recompute.** `ProjectIdentityRule.Derive(cwd, FolderNameFor(adapter, source_path), resolver, userHome)` with the session's stored
   `cwd`, the adapter of its host (`TranscriptAdapters.Create(host)`: its `UsesProjectFolderFallback` decides whether the folder name of
   the stored `source_path` is used) and the live `ProjectResolver`. The ingester's rule is kept: a derived `path` key never replaces a
   stored `remote` key (the stored key, source and root stay). A host with no adapter, or a derivation that throws, leaves the session
   alone and is counted as skipped.
2. **Move.** When key, source or root changed, `UPDATE tx_session SET project_key, project_key_source, project_root` (the trigger
   `tx_session_vec_ku` rewrites `tx_chunk_vec.project` for the session's vectors) and every chunk's header line is rewritten: the first
   line of `content` with `project <old key>` replaced by `project <new key>` through the header's own format (`TranscriptChunker`
   exposes the replacement so there is one place that knows the layout; a chunk whose first line does not parse as a header is left
   as it is and counted). The content update drops those chunks' vectors and marks them for embedding again.
3. **Exclusions.** For each `tx_forgotten` project row, every stored root is run through the same derivation (`Derive(root, "", ...)`);
   roots that now give another key are moved to the row of that key (created or merged: roots joined without duplicates, the earliest
   `at` kept); a row left with no roots is deleted; a root that cannot be derived stays with its row. Session rows are untouched.

Output: `reprojected N sessions (M moved), K chunks will be embedded again in the background, E exclusions updated`. Because every
ingestion path matches a session to a project exclusion by key **or** by its `cwd` lying under a stored root, a forgotten project stays
out both before and after `reproject` when the key rule changes; `reproject` itself ingests nothing.

## 6. Re-embedding after an embedder change

**The decision.** `EmbedderMigration` gains a pure decision for the archive, `DecideArchive(FingerprintState state, OnModelChange mode,
bool remoteAllowedOrLocal, bool dimensionsSupported, bool memoryReindexRunning)`, returning `NotNeeded` (state is not `Mismatch`),
`WaitForMemories` (mismatch while the memory re-embed runs), `WordsOnly` (mismatch, but the policy is `warn` or `block`, the provider is
remote without the opt-in, or the dimension is not 384) or `Rebuild`.

**The reset.** `ITranscriptStore.ResetVectorsForRebuild(ArchiveFingerprint current)` in one `BEGIN IMMEDIATE` transaction, only while
the stored fingerprint still differs from `current` and the embed lease carries no other live holder: deletes every row of
`tx_chunk_vec`, sets `embedded = 0` and `embed_attempts = 0` on every chunk, deletes the `embed.provider/model/revision/dimensions`
keys (the next batch stamps the new fingerprint) and writes `reembed.started` and `reembed.total`. A second caller finds the state
already reset and does nothing.

**Where it runs.** In `ArchivePass.EmbedHere` and in `transcripts embed`, after the full gate evaluation says `FingerprintMismatch`
(rules 1 to 3 of the gate come first, so a remote provider without the opt-in never gets here): the caller asks `DecideArchive`;
`Rebuild` runs the reset and then the existing embed worker with the new fingerprint, `WaitForMemories` leaves the archive words-only
for this pass, `WordsOnly` leaves it as it is (the status line says why). The sync-on-read never resets (its budget is small and it
must not delete vectors on a read path). `transcripts embed --rebuild` (asks `This deletes the archive's vectors and embeds every chunk
again. Continue?` on a terminal, exit 2 without one) does the reset whenever the gate is otherwise ready, regardless of the policy:
this is the way for `warn` and `block` users, as `reindex-embeddings` is for the memories.

**Ordering and promptness.** The memory re-embed keeps its place: while it runs the gate says `WaitingForReindex` or (on a mismatch)
`WaitForMemories`, and the archive embeds nothing. `ReindexCoordinator.Run` gains an optional `Action? onCompleted` (called after a
successful full pass, never throwing into the coordinator); `ServerComposition.MaybeStartBackgroundReindex` passes a closure that kicks
the archive pass (late bound, because the pass is built after the reindex starts), so the archive re-embed starts when the memories are
done and does not wait for the next session start.

**The remote rule.** A switch to a remote provider (`openai`, `bedrock`) without `allow_remote_embedding = true` makes the gate say
`RemoteNotAllowed` before the fingerprint is looked at: no reset, no vectors deleted, no text sent (the old local vectors stay and are
ignored by search, as before). With the opt-in, the rebuild sends archive text to the provider, as the opt-in says. The tests use a
recording fake provider that fails the test on any call without the opt-in.

## 7. `backgroundTasks.transcripts` and `status`

`BackgroundTasksDto` gains `Transcripts` (`TranscriptTasksDto(string State, long Done, long Total)`, JSON `"transcripts"`, source-generated
in `JsonContext.cs` for NativeAOT, omitted when null): `State` is `reembedding` while `reembed.started` exists and unembedded chunks
remain, and `waiting` while the decision is `WaitForMemories`; `Done` and `Total` are the embedded count and `reembed.total`. When the
last waiting chunk is embedded or has given up, `reembed.started` and `reembed.total` are deleted. `SessionLifecycle` (which builds
`backgroundTasks` for `session_start`) and `StatusHandler` read it through a small provider built by the composition (an `ITranscriptTasks`
that opens the archive read-only, looks up the two keys first and counts only when they exist; a missing or unreadable archive is null).
With nothing re-embedding, `transcripts` is absent and `backgroundTasks` is unchanged from today. `transcripts status` prints the same
state in its embedding block (`re-embedding after a model change: D of T chunks` or `waiting for the memories to finish re-embedding`)
and the new counts: `forgotten sessions` excludes pruned rows, and a `pruned sessions: N` line is added.

## 8. Tests

1. **Schema:** migration 4 pre and post state, the old and the new column default, an archive of version 3 migrates, version 4 is idempotent.
2. **Prune, store:** exactly the sessions with last activity before the cutoff go, with their chunks, FTS entries and vectors
   (`ArchiveSnapshot` before and after for the sessions that stay: unchanged); the boundary (equal to the cutoff stays); a session with no
   `ended_at` uses `started_at`, then `source_mtime`; pruned rows carry `pruned = 1` and `at` = now; a forgotten row is not downgraded;
   `maxSessions` leaves the rest and reports it; the WAL is truncated.
3. **Prune, ingestion:** after a prune with the host file still present, `backfill`, the pass and the sync-on-read store nothing; a session
   resumed after the prune (a record after the cutoff appended) stores only the records after it (and equals a fresh ingest of that tail);
   a record with no timestamp is dropped while a cutoff exists; the global cutoff and a session cutoff together use the later; `unforget
   --session` removes the pruned row and the next ingestion brings the whole file back; a prune racing an ingest (`DecoratingTranscriptStore`)
   leaves no stored chunk at or before the cutoff.
4. **Prune, command:** needs a terminal; declining removes nothing; the counts and messages; an invalid age is a usage error; `nothing to
   prune`; the WAL warning exit.
5. **Retention:** `retention_days` 0 prunes and skips nothing; with N, the pass prunes the sessions older than N days in batches of 50 and
   the rest next pass; a file older than the floor is not ingested by backfill, the pass or the sync; a recent session of an old file
   age is untouched; a retention prune writes pruned rows; the current session is never pruned; a failure in the prune does not fail the pass.
6. **Rescan:** a chunk stored with `redaction_version = 0` and a planted token that the detectors catch is redacted (content, FTS, vector
   dropped, `embedded = 0`), the version is bumped; a title with a planted token is redacted; a second run changes nothing and touches no
   content; text with no secret keeps its vector; the WAL is truncated (a scan of the database and WAL file bytes for the planted token
   finds none); the command output.
7. **Reproject:** sessions whose derivation changes (a resolver seam or a stored `cwd` whose repository now exists) get the new key and
   root, their vectors' `project` column follows (`tx_chunk_vec` read back), their chunk headers say the new key, a project-scope search
   finds the moved chunks by words immediately and by meaning after the re-embed; a stored `remote` key is not replaced by a `path` key;
   a session with an unknown host or a throwing derivation is skipped and counted; forgotten-project rows are recomputed from their
   roots (moved, merged, emptied row deleted); **after a project is forgotten and the key rule changes, `backfill` and `reproject`
   re-ingest nothing of it**.
8. **Re-embed decision:** the `DecideArchive` table over every input combination.
9. **Re-embed, store and pass:** `ResetVectorsForRebuild` deletes vectors, resets flags and stamps, writes the markers, is a no-op on a
   second call and when the fingerprint matches; after an embedder change (a recording fake local embedder with a new model name) the
   pass resets, embeds every chunk with the new fingerprint, clears the markers and search finds by meaning again; while the memory
   re-embed runs the archive embeds nothing and search works on words; `warn` leaves the archive words-only and `embed --rebuild` rebuilds
   it; **a switch to a remote provider without the opt-in sends no archive text** (a recording fake provider with zero calls through the
   pass, the sync, `embed` and `embed --rebuild`, and the vectors untouched); with the opt-in the rebuild embeds through it; the
   `ReindexCoordinator` hook runs once on success, not on failure or cancellation, and a throwing hook does not fail the coordinator.
10. **Reporting:** `backgroundTasks.transcripts` in `session_start` and `status` (JSON shape, absent when idle, `waiting` and
    `reembedding`), `transcripts status` lines, `RegistryAndCatalogAgree` (no catalog change: `backgroundTasks` is not part of a tool's
    input schema).
11. **Speed:** the Part 5 and Part 3 checks pass unchanged; the `session_start` archive pass with retention on and nothing to prune adds
    no measurable time (one indexed query); a prune of 2,000 sessions is measured once and recorded.

## 9. Documentation

`docs/transcripts.md` (sections "Pruning and retention", "Repairing the archive: rescan and reproject", a "Changing the embedding model"
update in Embedding, `status` lines, the settings table: `retention_days` no longer "reserved", the Forgetting section's pruned rows),
`docs/commands.md` (rows for `prune`, `rescan`, `reproject`, `embed --rebuild`), `docs/configuration.md` and `PRIVACY.md` (retention),
`docs/hosts/*.md` where they say retention has no effect, `AGENTS.md` and `src/TotalRecall.Infrastructure/AGENTS.md` (where-to-look rows,
the migration count), `CHANGELOG.md`, the `TranscriptsSettings` doc comment and the `config_get` text if it says "reserved". After the
edits a grep for "no effect yet", "Reserved for a later release" and "reserved" in these pages finds nothing stale.

## Deviation from the parent design

1. **The memory-first ordering is carried by the existing gate and a completion hook, not by the archive being driven inside
   `ReindexCoordinator.Run`.** The parent says the archive's vectors take part in `EmbedderMigration` and `ReindexCoordinator`: here
   `EmbedderMigration` holds the archive's decision (`DecideArchive`) and the coordinator gets the `onCompleted` hook; the reset and the
   embedding run in the archive's own worker (its lease, budgets and fingerprint checks), because the archive may live in a different
   database file (`[transcripts] db_path`) and has its own embed lease.
2. **A pruned session is a flag on `tx_forgotten`** (migration 4) instead of a separate record kind (the parent names "a per-session
   record cutoff" without a layout).
3. **`reproject` rewrites chunk header lines and so re-embeds the moved chunks** (the Part 5 note of the parent breakdown: header
   rebuild), and it keeps the ingester's rule that a derived `path` key never replaces a stored `remote` key.
4. **`transcripts embed --rebuild` is added** (not in the parent) for `warn` and `block` users.
5. **A record without a timestamp is still dropped while a cutoff exists** (the parent's "takes the timestamp of the record before it" is
   not built by Part 2 and is not built here).

## Acceptance (the parent's Done when, mapped)

| Parent's Done when | Test or deliverable |
|---|---|
| Prune removes exactly the sessions older than the age, with chunks and vectors | tests 2 and 4 |
| the retention setting does the same at start | test 5 |
| neither is undone by the next ingestion pass while the host file exists; a pruned session resumed contributes only the records after it | tests 3 and 5 |
| rescan redacts a planted token an older detector set missed, in a chunk and in a title | test 6 |
| reproject recomputes keys from stored directories and a project-scope search still finds the moved chunks | test 7 |
| after a project is forgotten and the key rule changes, backfill and reproject re-ingest nothing of it | test 7 |
| after an embedder change the archive re-embeds in the background while search keeps working on text | tests 8 and 9 |
| a switch to a remote provider without the opt-in sends no archive text (recording fake provider) | test 9 |
| the overview page documents these commands | section 9, the documentation grep |
| `backgroundTasks.transcripts` in `session_start` and `status` | test 10 |

## Left to the builder

File and type names beyond those above; the SQL of the counts and the batches; how `ArchiveSnapshot` and the test fakes are reused;
the exact wording of the command output (the tests pin the substrings quoted here); how `TranscriptChunker` exposes the header
replacement; whether `ITranscriptTasks` is an interface or a delegate.

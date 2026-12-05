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
  A forgotten project stays forgotten when the key rule changes, while a directory it was forgotten from still exists (section 5).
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
| Vectors | `tx_chunk_vec` (vec0, 384 dimensions); the archive's fingerprint is `tx_state` `embed.provider/model/revision/dimensions`, stamped by the first batch; `EmbedGate.Evaluate` returns `FingerprintMismatch` when the stored fingerprint differs from the running embedder's and the vectors exist, and `WaitingForReindex` while the memory re-embed runs (the server's pass only, `ServerPass`); nothing rebuilds the vectors after a mismatch (the archive stays words-only until `forget --all`) |
| Memory re-embed | `EmbedderMigration.EnsureCompatibleSqlite` decides (`Compatible`, `Warned`, `ReindexInBackground`) from `embedding.on_model_change` (`auto` default, `warn`, `block`); `ServerComposition.MaybeStartBackgroundReindex` runs `ReindexCoordinator.Run` on its own task; neither knows the archive |
| Reporting | `session_start` and `status` carry `backgroundTasks` (`BackgroundTasksDto(Reindex, Setup)`, in `JsonContext.cs`); there is no `transcripts` member |

## Calls made here (the person can overrule them at sign-off)

1. **A pruned session is a `tx_forgotten` session row with a `pruned` flag** (migration 4 of the archive's own migration list:
   `ALTER TABLE tx_forgotten ADD COLUMN pruned INTEGER NOT NULL DEFAULT 0`). For a pruned row, `at` is the **record cutoff**: records
   timestamped at or before it are never ingested; the session is not excluded as a whole. `IsExcluded` ignores pruned rows. `forget` of
   a session overwrites the row with `pruned = 0` (forgetting is stronger). `unforget --session` removes either kind of row.
2. **A session's last activity is `COALESCE(ended_at, started_at)`**, the definition `transcript_sessions --before` already uses
   (Part 4); a session with neither falls back to its stored `source_mtime`. A session is older than an age when its last activity is
   strictly before `olderThan = now - age`.
3. **The record cutoff of a prune is `olderThan`, not the time of the prune.** The parent says "up to the time of the prune"; the two
   differ only for records written after the stored last activity and before the prune, which a session resumed and not yet ingested
   holds. Using `olderThan` removes exactly the records that are older than the age (every stored record of a pruned session is before
   `olderThan`, because its stored last activity is), and a resumed session keeps everything after `olderThan`, so nothing within the
   retention period is ever lost. A record with no timestamp is dropped while a cutoff exists, exactly as for the global cutoff today
   (the parent says it should take the timestamp of the record before it; that is a Part 2 behaviour and is left as it is here).
4. **Age syntax:** `<n>d`, `<n>w`, `<n>m` (30 days) and `<n>y` (365 days), `n` a positive integer of at most 4 digits; anything else is a
   usage error (exit 2). `olderThan` is clamped to `DateTimeOffset.MinValue` so a huge age or a huge `retention_days` (up to
   `int.MaxValue`) cannot overflow and simply prunes nothing.
5. **Retention is applied in two places**: a prune at the start of each `session_start` archive pass (before ingestion, in batches of
   50 sessions, as many batches as fit in 3 seconds, the rest on the next pass), and a file-level rule in the ingester: a source file
   last modified before `now - retention_days` is not ingested (counted as excluded). Both use the setting as read at the start of
   the pass; it needs no confirmation because only the user's hand edit of `config.toml` can set it (decision 10).
6. **`rescan` and `reproject` do not ask**: they change text and keys in place and remove nothing. `prune` asks (decision 10).
7. **`reproject` rewrites the header line of the moved chunks**, so the stored text says the new key. A content update fires the
   existing triggers, which drop the chunk's vector and mark it for embedding again; the command says how many chunks will be
   re-embedded in the background. A chunk whose session's key did not change is not touched.
8. **Memories first, then the archive**, through the existing gate: the archive embeds nothing while the memory re-embed runs
   (`WaitingForReindex` in the server's pass); when it ends, the archive's own re-embed starts through a forced kick of the archive
   pass that bypasses its minimum interval.
9. **The archive's vectors are rebuilt only when they can be rebuilt**: `embedding.on_model_change = auto` (the default), the remote
   rule satisfied, the dimension 384, the model ready, and the running server's embedding configuration equal to the one on disk (a
   server started before a config edit never rebuilds towards its stale embedder). With `warn` or `block` the archive stays words-only
   on a mismatch, as the memories stay unmigrated, and the user runs `transcripts embed --rebuild` (new, asks on a terminal).
10. **`backgroundTasks.transcripts`** is present only while an archive re-embed after an embedder change is waiting for the memories or
    running and can proceed.
11. **Known residual risks** (stated in the documentation): two binaries of different model revisions that start in turn against one data
    directory restamp the memories and rebuild the archive each in turn (as the memories' own re-embed does today), and a large archive
    may then never finish; a pre-Part-8 binary started against an archive in the middle of a rebuild ignores the `reembed.*` markers and may stamp and embed with its own
    model (the next current binary's pass then rebuilds again), and its `forget --session` of a pruned session leaves the row pruned, so the
    session's later records are archived again; and a forgotten project whose stored roots no longer exist and whose sessions had no acceptable root is
    excluded by key only, so a key-rule change can let a clone elsewhere back in (the parent's "stays forgotten" holds for the stored locations while a stored root exists: a clone in another directory can come back
    after a key-rule change, until `reproject` adds the new spelling of the key, and not even then when the spelling is not the same
    repository by `SameRepository`). **Rescan:** a secret that an earlier pass cut through, by the title limit
    (120), a stub (160), an error text (500), the 300-character repeat of the user text at the start of a continuation part, or by splitting
    between the parts of one exchange, is not recognisable afterwards, so a
    later detector cannot find it; and a detector set that gets weaker is not undone.

## 1. Schema: migration 4 of the archive

`TranscriptMigrationRunner.Migrations` gains a fourth entry (`tx_schema_version` 4): `ALTER TABLE tx_forgotten ADD COLUMN pruned
INTEGER NOT NULL DEFAULT 0`, and two `tx_state` keys that need no DDL: `reembed.target` (the fingerprint the vectors are being rebuilt for) and `reembed.maxid` (the
largest chunk id when they were reset), described in section 6. Existing rows read `pruned = 0`. An archive that is already at version 4 or
higher on a newer binary is left alone, as the runner does today. `TranscriptSchemaTests` gain the pre and post state of migration 4
in a file without the `Integration` trait.

## 2. `transcripts prune --older-than <age>`

`PruneCommand` (`src/TotalRecall.Cli/Commands/Transcripts/`, registered in `CliApp.BuildRegistry` beside `forget`): usage
`total-recall transcripts prune --older-than <age>`. It requires a terminal (`RequireTerminal`, exit 2 otherwise), opens the existing
archive (`OpenExisting`), counts what would go (`CountOlderThan(cutoff)`: sessions and chunks, and how many of the sessions are
interactive), prints `would remove N sessions (M chunks) whose last activity is before <iso time>`, asks `This cannot be undone.
Continue?` (`Confirm`, default no), runs the prune, prints `removed N sessions (M chunks)` and warns and exits 1 when the WAL could not
be truncated, exactly as `forget` does. Nothing older: `nothing to prune` (exit 0). A missing archive: the message `forget` prints.

`ITranscriptStore.PruneOlderThan(DateTimeOffset olderThan, TimeSpan? budget)` (the retention pass passes 3 seconds; the command passes
null and loops until nothing is left): in one transaction per batch of 50 sessions (the batch size is fixed) it selects the sessions whose
last activity (call 2) is before `olderThan`, deletes their chunks and rows (vectors go through the existing trigger), upserts for each
`INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at, pruned) VALUES ('session', $h, $s, NULL, NULL, $olderThan, 1)
ON CONFLICT (host, host_session_id) DO UPDATE SET at = excluded.at, pruned = 1 WHERE tx_forgotten.pruned = 1` (an existing forgotten
row, `pruned = 0`, is kept: a session cannot be both in the archive and forgotten, but a race is resolved to the stronger record), and
ends with the truncating checkpoint (`Finish`) only when rows were removed (a retention pass with nothing to prune runs no
checkpoint). It returns the counts, the number left over (the sessions still older than `olderThan`, which a budget stopped short of) and whether the WAL was truncated.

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
(`ArchivePass`), by `transcripts backfill` and by the sync-on-read; the caller computes `retentionFloor = now - RetentionDays days`
(clamped, null when off) and hands it to `TranscriptIngester`, which returns `Excluded` for a source whose `MtimeMs` is before the floor
(before it reads the head). At the start of an archive pass, before ingestion, when retention is on the pass calls
`PruneOlderThan(retentionFloor, 3 s)`, which loops over batches of 50 inside the call until nothing is left or the budget has passed (the batch in progress finishes) and checkpoints once at the end (and only when rows were removed); sessions beyond that wait for the next
pass; a failure is logged to stderr and never fails the pass. The retention prune writes the same pruned rows as the command. A session
that is being written but was last archived before the floor is pruned with the cutoff `floor`, so the records written since the floor
are kept and ingested by the next pass (the case a cutoff at the time of the prune would lose). `docs/transcripts.md` states that
retention counts a session's last activity, not each message's age.

## 4. `transcripts rescan`

`RescanCommand`: usage `total-recall transcripts rescan`; opens the existing archive; no terminal needed. `ITranscriptStore.Rescan(...)`
walks `tx_chunk` rows whose `redaction_version` is below `SensitiveContentScanner.RedactionVersion` in batches of 200 by id (one
transaction per batch). **It redacts only the spans that ingestion redacted**, never the assembled chunk: ingestion redacts each piece
(user and assistant prose, a stub's tool name and detail, an error text, a summary) on its own and then adds structure (the header
line, role labels, a stub's `[name: ...]` brackets), and a redaction of the assembled text could treat structure as a secret (a tool
named `read_secret` makes `[read_secret: ...]` look like an assignment). `TranscriptChunker` therefore exposes the layout it writes
(`ChunkLayout.Spans(content)`), one place that knows it, and rescan applies `SensitiveContentScanner.Redact` to each span and rebuilds
the text around the untouched structure. The layout, stated here so the parser is not guessed: the first line is the header (the only thing that can make a chunk unparsable); the
body is paragraphs separated by one blank line. Three kinds of paragraph are structural: one that starts with `User: ` or `Assistant: ` (or
`User (continued): `, the only continuation label the chunker writes), whose prefix is not a span; one that is a single line of the form
`[<name>: <detail>]` or `[<name>]`, a stub (the name and the detail are separate spans, the brackets are not); and one that starts with
`[error: ` (or is the bare `[error]`, which holds no span), which runs to its closing `]` at the end of a line or of the part, whatever blank
lines it holds (the text after the prefix is one span).
**A span is the text of a labelled paragraph together with every unlabelled paragraph that follows it, up to the next structural
paragraph (an unlabelled paragraph with no labelled one before it, at the start of the body or after a stub or an error, starts its own span), joined with their blank lines, and is redacted as one text** (compaction summaries and unlabelled continuation parts are such
runs; a private key that holds a blank line, which `SensitiveContentScanner` recognises from its BEGIN line to its END line, is therefore
seen whole). A test pins this with a PGP armoured key and an encrypted PEM key planted at `redaction_version = 0` in the middle of a
long message: both end as one `[redacted:private-key]` marker. A chunk without a header line is left as it is and counted; nothing else is skipped, so the long pasted outputs
that are most likely to hold a secret are rescanned. When the text differs it updates `content` (the existing triggers re-index the full-text entry with the old
text scrubbed, drop the vector and mark the chunk for embedding), and in every case it sets `redaction_version` to the current value (a
column update, which fires none of the content triggers). `SensitiveContentScanner.Redact` is made idempotent for what it wrote: a value
that already is a `[redacted:<category>]` marker is exempt in the assignment, bearer and URL detectors (today
`GITHUB_TOKEN=[redacted:token]` is rewritten to `[redacted:secret-assignment]` by a second pass), so a rescan counts only real changes
and re-embeds nothing needlessly. It then redacts every `tx_session.title` (at most 120 characters; no version column is needed, the
scan is cheap and idempotent) and updates the ones that differ. It ends with the truncating checkpoint, so the old text does not survive
in the WAL; a checkpoint that is blocked (a reader holds the database) is reported as `forget` reports it: the warning, and exit 1.
Output: `rescanned N chunks (M changed), K titles changed` and, when M > 0, `M chunks will be embedded again in the background`.
Re-running with nothing below the current version rescans no chunk and still checks the titles.

The next ingestion of a changed session rebuilds exchanges with the current detectors anyway; a rescan only brings stored text that is
never rebuilt (the host's file is gone or unchanged) up to date. A detector set that gets weaker is not handled (a rescan only ever
removes text), and the residual risk of call 11 applies.

## 5. `transcripts reproject`

`ReprojectCommand`: usage `total-recall transcripts reproject`; no terminal needed. `ITranscriptStore.Reproject(...)`, per session
(batches of 100 sessions, one transaction per batch):

0. **Exclusions first** (so the moves see them). For each `tx_forgotten` project row, each stored root is run through the same
   derivation (`Derive(root, "", ...)`). A derived key is **added** (a row created with the row's `at` and the root, or the root joined
   to the existing row) only when it is the same repository as the row's key under a normalisation that the key rule may have changed:
   `SameRepository(a, b)` compares the keys segment by segment (split at `/`): lowercased, a trailing `.git` removed, every character
   that is not a letter or a digit removed inside each segment, and the segment lists must be equal or one must be the whole trailing part of
   the other (`sub/app` and `grp/sub/app`); `owner/my-repo` and `owner/myrepo` are the same, `a/bc` and `ab/c` are not. The derived
   key's source must be `remote`. The identity of whatever repository now sits at a stored root is never added
   (a different repository in a reused directory adds nothing: the root already excludes that location, and the other repository's
   sessions elsewhere stay archived), and a `path` key (a folder name) is never added. A row, a root or a key is never removed or
   emptied. Session rows are untouched.
1. **Recompute.** `ProjectIdentityRule.Derive(cwd, FolderNameFor(adapter, source_path), resolver, userHome)` with the session's stored
   `cwd`, the adapter of its host (`TranscriptAdapters.Create(host)`: its `UsesProjectFolderFallback` decides whether the folder name of
   the stored `source_path` is used) and the live `ProjectResolver`. The ingester's rule is kept: a derived `path` key never replaces a
   stored `remote` key (the stored key, source and root stay). A host with no adapter, or a derivation that throws, leaves the session
   alone and is counted as skipped. Titles are not touched.
2. **Move.** Before a session is moved, its new key and `cwd` are checked with `IsExcludedCore`; every session whose key (new or
   unchanged) or `cwd` falls under a forgotten project, after step 0, is **left unmoved** and counted (`N sessions belong to a forgotten
   project and were left; forget them with 'transcripts forget --session'`), so reproject never moves archived text under a key that
   ingestion would refuse and reports what is still there. Otherwise, when key, source or root changed, `UPDATE tx_session SET
   project_key, project_key_source, project_root` (the trigger `tx_session_vec_ku` rewrites `tx_chunk_vec.project` for the session's
   vectors) and every chunk's header line is rewritten: the first line of `content` with `project <old key>` replaced by `project <new
   key>` through the header's own format (`TranscriptChunker` exposes the replacement, as for the layout of rescan; a chunk whose first
   line does not parse as a header is left as it is and counted). The content update drops those chunks' vectors and marks them for
   embedding again.

The batches end with the truncating checkpoint (a blocked one warns and exits 1, as `forget` does: the old header text must not stay in the
WAL either). Output: `reprojected N sessions (M moved, L left), K chunks will be embedded again in the background, E exclusions added`. Because every
ingestion path matches a session to a project exclusion by key **or** by its `cwd` lying under a stored root, a forgotten project stays
out both before and after `reproject` when the key rule changes; `reproject` itself ingests nothing.

## 6. Re-embedding after an embedder change

**The decision.** `EmbedderMigration` gains a pure decision for the archive, `DecideArchive(FingerprintState state, OnModelChange mode,
bool modelReady, bool configCurrent, bool memoriesMigrated)`, called only after rules 1 to 3 of the gate (archive active, the remote
rule, the dimension) hold, returning, in this order of precedence: `NotNeeded` (state is not `Mismatch`); `WordsOnly` (mismatch, but the policy is `warn` or
`block`, or the model is not ready, or the server's configuration is stale: the embedding table of `config.toml` as it is now differs
from the one the running server loaded; nothing will rebuild the archive, so nothing is reported as pending); `WaitForMemories`
(policy `auto`, model ready, configuration current, but the memories are not yet migrated to this embedder); or `Rebuild`. `memoriesMigrated` is true when the main store's stamped fingerprint (`_meta` `embed.provider/model/revision/dimensions`, read with
`EmbedderFingerprint.Check`) equals the running embedder's: it does not depend on one process's `ReindexProgress`, so a second server that
skipped its coordinator because another holds the lock, a process between creating its progress and starting it, `transcripts embed`
and a server of another binary version (another model revision) all read the same truth, and only the embedder the memories were
migrated to ever rebuilds the archive (two binaries with different revisions running at the same time cannot take turns deleting each other's vectors).

**The reset.** `ITranscriptStore.ResetVectorsForRebuild(ArchiveFingerprint current)` in one `BEGIN IMMEDIATE` transaction, only while
the stored fingerprint still differs from `current` and the embed lease carries no other live holder: deletes every row of
`tx_chunk_vec`, sets `embedded = 0` and `embed_attempts = 0` on every chunk, deletes the `embed.provider/model/revision/dimensions`
keys and writes `reembed.target` (the fingerprint of `current`, as text) and `reembed.maxid` (the largest chunk id at that moment). A
second caller finds the markers already present with the same target and does nothing (a resume). While `reembed.target` exists
`CheckFingerprint` and `StoreEmbeddings` treat it as the stored fingerprint, whether or not any vector exists (today both are gated on
the vectors existing), so a batch from an embedder with another fingerprint is refused
(`FingerprintMismatch`), and the reset refuses when markers exist for another target and the lease is held or fresh, which ends the
ping-pong two differently configured servers would otherwise start (the stale-configuration rule of `DecideArchive` is the second guard).
The markers are deleted when no chunk with `id <= reembed.maxid` is waiting (a chunk that gave up after 3 tries counts as finished):
at the end of every embed worker run, in the transaction of a batch that stores the last chunk, and in `forget` of everything and
`prune` when they empty the range.

**Where it runs.** In `ArchivePass.EmbedHere` and in `transcripts embed`, after the full gate evaluation says `FingerprintMismatch`
(rules 1 to 3 of the gate come first, so a remote provider without the opt-in never gets here): the caller asks `DecideArchive`;
`Rebuild` runs the reset and then the existing embed worker with the new fingerprint, `WaitForMemories` leaves the archive words-only
for this pass, `WordsOnly` leaves it as it is (the status line says why). The sync-on-read never resets (its budget is small and it
must not delete vectors on a read path). `transcripts embed --rebuild` (asks `This deletes the archive's vectors and embeds every chunk
again. Continue?` on a terminal, exit 2 without one) does the reset whenever the gate is otherwise ready and the model is ready,
regardless of the policy: this is the way for `warn` and `block` users, as `reindex-embeddings` is for the memories. A rebuild runs
256 chunks and at most 30 seconds per archive pass and a pass starts at most every 10 minutes at session start, so a large archive
needs many starts; `transcripts embed` runs the rest in the foreground and the status line says so.

**Ordering and promptness.** The memory re-embed keeps its place, and `onCompleted` is called after the progress is marked complete: until the memories carry this embedder's stamp the decision says
`WaitForMemories` (on a mismatch the gate says `FingerprintMismatch` before it can say `WaitingForReindex`, so the wait is carried by this decision alone), and the archive embeds nothing. `ReindexCoordinator.Run` gains an optional
`Action? onCompleted` (called after a successful full pass, never throwing into the coordinator, not on failure or cancellation);
`ServerComposition.MaybeStartBackgroundReindex` passes a closure that calls `ArchivePass.Kick(force: true)` (late bound, because the
pass is built after the reindex starts). A forced kick bypasses the minimum interval (not the single-flight rule: when a pass is
running it sets a flag that runs one more pass right after), so the archive re-embed starts when the memories are done and does not
wait for the next session start.

**The remote rule.** A switch to a remote provider (`openai`, `bedrock`) without `allow_remote_embedding = true` makes the gate say
`RemoteNotAllowed` before the fingerprint is looked at: no reset, no vectors deleted, no text sent (the old local vectors stay and are
ignored by search, as before). With the opt-in, the rebuild sends archive text to the provider, as the opt-in says. The tests use a
recording fake provider that fails the test on any call without the opt-in.

## 7. `backgroundTasks.transcripts` and `status`

`BackgroundTasksDto` gains `Transcripts` (`TranscriptTasksDto(string State, long Done, long Total)`, JSON `"transcripts"`, source-generated
in `JsonContext.cs` for NativeAOT, omitted when null, which needs its own ignore-when-null attribute because the context's default for
nulls is `Never`). `State` is `waiting` exactly when `DecideArchive` says `WaitForMemories` (so never under `warn` or `block`, with a model that is not ready or
with a stale configuration, and not after the memory re-embed failed: a failed `auto` re-embed leaves the stamp, and the next start
retries it, so `waiting` then means the retry), and `reembedding` only while the markers `reembed.target` and `reembed.maxid` exist, `reembed.target` equals the configured fingerprint
and chunks with `id <= reembed.maxid` are waiting (markers for another target are stale and report nothing, or `waiting` when `DecideArchive`
says so); `Done` and `Total` count those chunks (`Done` counts those embedded or given up, so a finished rebuild ends at `Total`). Between `DecideArchive` saying `Rebuild` and the reset running there are no markers: the report is then `reembedding` with `Done` 0 and `Total` the chunk count. The report is given only while the
embedding can proceed (the archive active, the provider local or opted in, the dimension 384); a switch to a remote provider without the
opt-in suspends it, leaving the markers. `SessionLifecycle` (which builds `backgroundTasks` for `session_start`) and `StatusHandler` read
it through a small provider built by the composition (an `ITranscriptTasks` that opens the archive read-only, computes `waiting` from gate rules 1 to 3, `CheckFingerprint` and `DecideArchive` using the same side-effect-free inspection of the main store's `_meta`
stamp and the configuration (no model load, no embedder built), and looks up the `reembed.*` keys first, counting only when they exist; a missing or unreadable archive is null; it follows `[transcripts] db_path`). With nothing
re-embedding, `transcripts` is absent and `backgroundTasks` is unchanged from today. `transcripts status` prints the same state in its
embedding block (`re-embedding after a model change: D of T chunks` or `waiting for the memories to finish re-embedding`) and the new
counts: `forgotten sessions` excludes pruned rows, and a `pruned sessions: N` line is added.

## 8. Tests

1. **Schema:** migration 4 pre and post state, the old and the new column default, an archive of version 3 migrates and keeps every
   session and chunk, version 4 is idempotent.
2. **Prune, store:** exactly the sessions with last activity before `olderThan` go, with their chunks, FTS entries and vectors
   (`ArchiveSnapshot` before and after for the sessions that stay: unchanged); the boundary (equal stays); a session with no `ended_at`
   uses `started_at`, then `source_mtime`; a huge age and `retention_days = int.MaxValue` prune nothing and do not throw; pruned rows carry
   `pruned = 1` and `at` = `olderThan`; a forgotten row is not downgraded; **prune, resume, `forget --session`: the row reads `pruned = 0` and backfill, the pass and the sync store nothing**; a budget of zero leaves the rest after one batch and reports it; the WAL is truncated.
3. **Prune, ingestion:** after a prune with the host file still present, `backfill`, the pass and the sync-on-read store nothing; a session
   resumed after the prune (a record after the cutoff appended) stores only the records after it (and equals a fresh ingest of that tail);
   **a session last archived before `olderThan` that was resumed and not yet ingested keeps its records after `olderThan`**; a record with no
   timestamp is dropped while a cutoff exists; the global cutoff and a session cutoff together use the later; `unforget --session` removes
   the pruned row and the next ingestion brings the whole file back; a prune racing an ingest (`DecoratingTranscriptStore`) leaves no
   stored chunk at or before the cutoff.
4. **Prune, command:** needs a terminal; declining removes nothing; the counts and messages; an invalid age is a usage error; `nothing to
   prune`; the WAL warning exit.
5. **Retention:** `retention_days` 0 prunes and skips nothing; a pass with nothing to prune runs no checkpoint; with N, a backlog of 120 old sessions is pruned in one pass (batches of 50, one checkpoint), and a budget that runs out leaves the rest
   to the next pass; a file older than the floor is not ingested by backfill, the pass or the sync; a recent session is
   untouched; a session last archived before the floor but written since keeps the records after the floor; a retention prune writes pruned
   rows; a failure in the prune does not fail the pass; `session_start` and `memory_search` timings are measured with a retention backlog to prune on the large fixture (the 3 s prune and its checkpoint in the main database).
6. **Rescan:** **`Redact` applied to every span of every chunk built from the fixture sessions changes nothing under the current version, including tools named `get_token`, `read_secret`, `set_api_key`; a chunk of such a session rescanned from `redaction_version = 0` stays byte-identical**; a chunk stored with `redaction_version = 0` and a planted token that the detectors catch is redacted (content, FTS, vector
   dropped, `embedded = 0`), the version is bumped; a title with a planted token is redacted; a second run changes nothing and touches no
   content; text with no secret keeps its vector; the WAL is truncated (a scan of the database and WAL file bytes for the planted token
   finds none) and a blocked checkpoint warns and exits 1; `Redact` is idempotent (`Redact(Redact(x)) == Redact(x)` over the corpus, including `GITHUB_TOKEN=[redacted:token]`); a chunk without a header line is left as it is and counted; **every chunk of the fixture corpus parses (a split long message, a continuation part, a compaction summary, an error text with blank lines, a stub) with zero left unparsed**, and a planted token in each of those shapes is redacted; **a PGP armoured key and an encrypted PEM key (each holding a blank line) planted in a long message become one `[redacted:private-key]` marker**; the command output.
7. **Reproject:** sessions whose derivation changes (a resolver seam or a stored `cwd` whose repository now exists) get the new key and
   root, their vectors' `project` column follows (`tx_chunk_vec` read back), their chunk headers say the new key, a project-scope search
   finds the moved chunks by words immediately and by meaning after the re-embed; a stored `remote` key is not replaced by a `path` key; the exclusion rows are recomputed before the moves, and a session whose unchanged key is forgotten is reported;
   a session with an unknown host or a throwing derivation is skipped and counted; a session whose new key or `cwd` falls under a
   forgotten project is left unmoved and counted; forgotten-project rows only gain `remote` keys that are the same repository by `SameRepository` (a normalisation change adds the new spelling; a forgotten
   repository whose directory is deleted gains nothing, and **an unrelated project with the same folder name is still archived**; **a
   different repository cloned into a forgotten directory adds nothing and its sessions elsewhere are still archived**; `a/bc` and `ab/c` are
   not the same repository, `sub/app` and `grp/sub/app` are; a row with `[]` roots and a stored key are untouched; the documented limitation, a forgotten project with no existing root, is stated in `docs/transcripts.md`); a blocked checkpoint warns and exits 1; **after a project is forgotten and the key rule changes, `backfill` and
   `reproject` re-ingest nothing of it**.
8. **Re-embed decision:** the `DecideArchive` table over every input combination (including a not-ready model, a stale configuration and
   memories not yet migrated).
9. **Re-embed, store and pass:** `ResetVectorsForRebuild` deletes vectors, resets flags and stamps, writes the markers, is a no-op on a
   second call and when the fingerprint matches, and refuses a second target while the first is in progress; `StoreEmbeddings` refuses a
   fingerprint other than the target while the markers exist; the markers go with the last chunk; after an embedder change (a recording
   fake local embedder with a new model name) the pass resets, embeds every chunk with the new fingerprint, clears the markers and search
   finds by meaning again; two passes with different embedders (one stale configuration) never delete each other's vectors twice; while the
   memories are not migrated to this embedder (two compositions on one store, one holding the coordinator lock; a composition between creating
   and starting its progress) the archive embeds nothing and search works on words, and two server binaries with different registry
   revisions running together do not delete each other's vectors (sequential starts are the documented residual risk); the markers are removed when the last chunks give up and when `forget` or `prune` empties
   the range; `warn` leaves the archive words-only and `embed --rebuild`
   rebuilds it; **a switch to a remote provider without the opt-in sends no archive text** (a recording fake provider with zero calls
   through the pass, the sync, `embed` and `embed --rebuild`, and the vectors untouched); with the opt-in the rebuild embeds through it; the
   `ReindexCoordinator` hook runs once on success, not on failure or cancellation, and a throwing hook does not fail the coordinator; the
   forced kick starts an archive embed run within the minimum interval of the last kick, and one during a running pass runs one more.
10. **Reporting:** with `warn` and a mismatch, a not-ready model and a stale configuration `backgroundTasks.transcripts` is absent (and `transcripts status` says why the archive is words-only), and with `auto` and unmigrated memories it is `waiting`; markers left for another target (the policy changed to `warn` and a new model after a half-finished rebuild) report nothing; `backgroundTasks.transcripts` in `session_start` and `status` (JSON shape, absent when idle, `waiting` and
    `reembedding`, suspended on a remote provider without the opt-in, `Done <= Total`), `transcripts status` lines, `RegistryAndCatalogAgree`
    (no catalog change: `backgroundTasks` is not part of a tool's input schema).
11. **Speed:** the Part 5 and Part 3 checks (`session_start` with the archive on, `memory_search`) pass unchanged with retention on and
    nothing to prune, and with an archive re-embed in progress or `waiting` on the large fixture; a prune of 2,000 sessions and a rescan of 20,000 chunks are measured once and recorded in the PR (no bound).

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
5. **The record cutoff of a prune is `olderThan`, not the time of the prune** (call 3), so a session resumed but not yet ingested loses
   nothing that is inside the retention period.
6. **`reproject` only adds keys to forgotten-project rows and never adds a folder-name key** (the parent says it "rewrites the project keys
of the exclusions"): replacing keys could let a forgotten project back in, and a folder-name key would exclude every unrelated project of that
name; the stored roots already cover the location. A forgotten project whose stored roots are gone and which had no acceptable root is
not covered after a key-rule change (call 11).
7. **A record without a timestamp is still dropped while a cutoff exists** (the parent's "takes the timestamp of the record before it" is
   not built by Part 2 and is not built here).

## Acceptance (the ticket's criteria, mapped)

| Ticket criterion | Test or deliverable |
|---|---|
| 1. prune by age in a terminal, exactly the older sessions with chunks, search entries and vectors; declined, no terminal or invalid age removes nothing | tests 2 and 4 |
| 2. retention at session start, bounded batches, older files not archived; 0 does nothing | test 5 |
| 3. a pruned session stays out while the file exists; resumed, only newer records | tests 3 and 5 |
| 4. removing the prune record brings the whole file back | test 3 |
| 5. rescan redacts text and titles, the index and the WAL hold no copy, changed chunks re-embed | test 6 |
| 6. reproject moves keys, headers and vectors' scope, searches find the moved chunks, exclusions recomputed, a stored repository name is not replaced by a weaker one, an unrelated project is not excluded | test 7 |
| 7. a forgotten project stays forgotten after a key-rule change | test 7 |
| 8. re-embed after an embedder change, after the memories, words meanwhile | tests 8 and 9 |
| 9. `warn` and `block`: words only, `embed --rebuild` rebuilds | test 9 |
| 10. a remote provider without the opt-in sends no archive text and deletes no vectors | test 9 |
| 11. `backgroundTasks.transcripts` in `session_start` and `status` | test 10 |
| 12. migration in place keeps everything | test 1 |
| 13. speed bounds hold | test 11 |
| 14. documentation | section 9, the documentation grep |

## Left to the builder

File and type names beyond those above; the SQL of the counts and the batches; how `ArchiveSnapshot` and the test fakes are reused;
the exact wording of the command output (the tests pin the substrings quoted here); how `TranscriptChunker` exposes the header
replacement; whether `ITranscriptTasks` is an interface or a delegate.

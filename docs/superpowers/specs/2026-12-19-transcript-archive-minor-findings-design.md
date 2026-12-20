# Transcript archive: minor findings from parts 1 to 8 (design)

Parent spec for issue #187. It is delivered as a documentation-only pull request; its parts become
sub-issues after it is merged, and each part is built and reviewed on its own.

## Goal

The transcript archive (#145) shipped in eight parts (#148 to #155). Their reviews deferred minor
findings, which issue #187 collected as a checklist. This change turns the findings that are still true
and worth fixing into six small, independently shippable pieces, and records the rest as closed with a
reason, so that nothing in the checklist is left without an answer.

What success means:

- Every checklist item that is still open in #187 is in exactly one part below, or is listed under
  Non-goals with the reason it will not be worked.
- Each part, once delivered, leaves the archive behaving as its own item says, with a test that fails
  before the change and passes after it. A tidying part leaves behaviour byte-identical.
- No part weakens the redaction, makes the archive start on its own, or changes what is synced.

Who it is for: people who run the archive (`total-recall transcripts ...`, `session_start`, the
`transcript_*` tools) and maintainers of the archive code, who today carry 27 known rough
edges that each cost a reviewer a comment when someone touches the same code.

## Non-goals

This change does not add features, does not change the archive's schema, and does not touch git sync,
Cortex or the web UI. It does not re-open the design decisions of the eight parts.

Checklist items closed without work, with the reason (a part that finds one of these matters after all
says so in its pull request; the numbers are positions in the open checklist of #187 as it stood at
`origin/main` 4c90f061, in file order):

- Item 1, shell joins that leave a tail (#158): three of the four shapes are redacted now; the fourth,
  `"abc"'d e f'`, is pinned by a test on purpose, because redacting it would eat an enclosing string.
- Item 2, a paragraph that starts `[error: ` with no closing bracket (#178): documented fail-safe. It
  over-redacts and never under-redacts; a change risks the wrong direction.
- Item 6, the forced archive kick checks `enabled` before taking its lock (#178): harmless, the pass
  checks again under the lock.
- Item 8, a fingerprint stamped for a batch that only skipped chunks (#168): harmless by the item's own
  note, and the change would touch the stamp rule.
- Item 17, a second head read that could see a replaced file (#176): the next pass repairs it, and a
  fix needs a design for no observed gain.
- Item 19, prune costs about 0.75 ms per chunk (#178): the cause is unknown. It needs profiling and is
  its own investigation, not a tidy-up. Open a separate issue if it matters.
- Item 23, the redundant `ORDER BY part` (#169): cheap and a safety net; the unique index alone does not
  guarantee order.
- Item 24 (#156), only its vague remainder: the mixed Windows path separators and "a few untested
  messages" name nothing a part could check. The one concrete piece, the double config read in
  `transcripts status`, is in Part 1.

The 4 items already ticked in #187 are done and are not touched.

## Shared decisions

Every part follows these. Nothing here belongs to one part only.

1. **Fail-safe direction.** Where the archive can err toward keeping too little or too much, it keeps
   erring toward redacting and forgetting more (`SensitiveContentScanner`, the forget and exclusion
   rules). No part changes that direction.
2. **Behaviour parts are test-first.** A part that changes behaviour adds a test that fails on
   `origin/main` and passes after the change. The tests in this area are plain unit or integration
   tests of the archive; the git sync tests that start git are not involved.
3. **Tidying parts keep behaviour identical.** The existing tests pass unchanged, except where a part
   says that wording changes.
4. **Wording is pinned.** User-facing text in `transcripts` commands and tool notes is asserted by
   tests and quoted in `docs/transcripts.md`. A part that changes a message changes the test and the
   documentation in the same pull request, and keeps the existing `Contains` strings where it can.
5. **No new schema version.** The archive is at schema version 5 and stays there. A part that seems to
   need a migration stops and reports it.
6. **AOT rules hold.** No F# format strings under `src/` (see AGENTS.md), and the shim and hook files
   stay zero-dependency Node.
7. **A stale item is closed, not forced.** If a part finds that its item no longer holds, or that the
   fix would change a pinned design decision, it does not invent work: it says so in its pull request
   and in a comment on its sub-issue.
8. **Recommended defaults.** Where an item has two reasonable fixes, the part's text names a recommended
   default. The sub-spec of the part may choose the other and says why; neither choice changes the
   parent.
9. **Files that several parts touch.** `TranscriptStore.cs` (Parts 1, 4 and 5) and `StatusCommand.cs`
   (Part 1 only, after the wording item moved there) are the shared files; those parts are ordered by
   `Depends on` so each builds on the other's final code. `TranscriptStore.Embed.cs` is Part 2's alone.
   A part that wants to edit a file or function named in another part's Scope stops and says so.

## Breakdown

### Part 1: Archive status and configuration stay consistent
Scope: Make `transcripts status`, the tool notes and the marker file agree with the configuration. (a) After a hand-edited archive path, `status` also looks at the other location, and a path that differs only by case is not read as a second file (recommended default: compare file identity when both exist; fold case only where the filesystem is case-insensitive). (b) A malformed `config.toml` stops the engine before the host marker file is mirrored, so a stale marker can remain (recommended default: an unreadable configuration counts as archive off, so the marker is removed and the next start with a good configuration mirrors it again). (c) The background-task report reads the setting but not the marker (do (b) first; this may then need nothing). (d) Opening the archive without creating it still runs the migration runner (recommended default: a read-only open that never writes and never fails a tool call; what each caller shows is the sub-spec's decision). (e) `status` reads the configuration twice, and keeps the older "could not read the archive" wording: use the shared wording that names the location. Leaves out the other commands' wording and every tidying item.
Depends on: none
Done when: With the archive path edited by hand, `status` names the other file if it exists, and a case-only difference is one file. With a malformed `config.toml` no stale marker survives. `status` and the task report agree on whether the archive is on. Opening without creating changes nothing on disk. `status` reads the configuration once and uses the shared "could not read" wording. Each has a test.

### Part 2: Embed lease and process ancestry are bounded in time
Scope: Fix the time handling of the embed lease and the process walk. A lease dated in the future (clock skew) must stop counting as live after a bound (recommended default: older than now plus a small skew counts as stale). The lease release waits up to four seconds for the write lock and then only logs: shorten it or retry later. A failed ancestry walk is retried on every sync, up to three seconds each time, where `ps` always fails: remember the failure for a short while. One call of the process-listing helper can wait up to twice the time it was given: give both waits one deadline. All of this is in `TranscriptStore.Embed.cs` (the lease) and `ProcessAncestry.cs`. Leaves out the fingerprint-stamp item, which is harmless.
Depends on: none
Done when: A lease whose time is far in the future is taken over, shown by a test with a fake clock. A walk that fails once is not repeated on the next sync within the bound, shown by a test with a failing `ps`. One helper call never waits longer than the time it was given, shown by a test with a stub process. The release wait is shorter or deferred, with a test.

### Part 3: The live-session marker finds the same directory and reads less
Scope: Two host-side problems of the live-session marker. A `TOTAL_RECALL_HOME` that contains `..` through a symlink makes the shell wrapper (`run.sh`) and the Node writer (`write-marker.js`) resolve different directories, so the sentinel test and the marker land in different places (recommended default: the Node writer stops normalising, so it uses the value as the shell wrapper and the engine do, which take it as it is; no value is refused, the engine and `resolveDataDir` are unchanged, and a `..` case is added to the shared tables). And the pi marker module re-reads `mcp.json` at each `tool_call` and `turn_end` (recommended default: remember the answer per working directory, checked against the file's modified time). The files are `hooks/live-marker/`, `pi/liveMarker.js` and `pi/userServer.js`; their tests run in the shim suite and a .NET test reads the same shared case tables. Leaves out the engine side.
Depends on: none
Done when: The shared data-directory cases include a `..` through-symlink value, and the wrapper, the writer and the .NET engine give the same directory for every case. The pi extension reads `mcp.json` once per working directory until the file changes, shown by a test that counts reads. `npm run test:shim` and the shared-case test in the .NET suite pass.

### Part 4: Command output and exit codes are accurate
Scope: Wording and exit behaviour of four archive commands, with the pinned tests and `docs/transcripts.md` updated together. `rescan`: when the write-ahead log cannot be truncated it exits before printing the "embedded again" and "could not be read" lines, its warning says "their" with no referent, and it always runs the checkpoint, so a repeat can exit 1 while a reader holds a snapshot (recommended default: print the lines first, name the subject, and skip the checkpoint when nothing changed). `reproject`: a project key that holds a line break is counted as skipped with wording about an "unknown host or a failed derivation" (recommended default: its own count and line). `enable`: the prompt "the session files of your Claude Code and pi sessions" is reworded. The empty-archive note tells the person to run `backfill`, which refuses when a hand-edited configuration enabled the archive but created no tables: say `enable` or the real cause there. The `status` wording belongs to Part 1.
Depends on: Part 1
Done when: A `rescan` that cannot truncate the log prints every line it owes before it exits non-zero, and a repeat run with nothing to change exits 0. A `reproject` over a key with a line break says so in its own words. The `enable` prompt reads naturally for both hosts. The empty-archive note never points at a command that will refuse. Each is a test, and the documentation matches.

### Part 5: Tidy the archive code
Scope: Pure tidying, no behaviour change. Pooled read buffers are returned to the pool without being cleared (`JsonlLineReader`; recommended default: clear them). `EffectiveCutoffText` repeats the SQL and parsing of `SessionCutoff` and `IngestNotBefore`, and the store calls `TranscriptIngester.Effective`, which inverts the layering (recommended default: one shared cutoff read beside the store). `TranscriptTasks.IsLocal` is a copy of `EmbedGate.IsLocal`, and a third copy sits in `EmbedFailureClassifier`: keep one. The `FactoryError` field of the embedder inspection result also covers descriptor and readiness failures: rename it or fix its comment. An unreachable default branch in the finder's `PathShape`. The working-directory key computed for `transcript_get` and `transcript_sessions`, which discard it (recommended default: a flag on the sync call so they skip it). The double configuration parse in `TranscriptTasks.Read` stays out unless the same change fixes it.
Depends on: Part 1, Part 4
Done when: The listed duplicates and dead code are gone, there is one definition of each repeated rule, and `dotnet test` over the transcript tests passes with no test changed except those that name a renamed member or a changed seam (a flag on the sync call may change its interface and the fakes of its tests). The diff shows no change in behaviour.

### Part 6: Strengthen the archive tests
Scope: Test-only changes. A Cortex sync test with archive rows, or a note that the existing leak scan and git sync scanner test already cover it (decide first what "Cortex sync" means here: this item is unclear). The 500 ms bound on the pass-starting call in the speed test may flake on a loaded runner (recommended default: a median of runs). The "no embedding provider touched" test of the archive's original part 4 (#169) is shown by structure only (recommended default: a recording embedder if the composition has a seam). Test-helper tidying: SQL built by interpolation in `TranscriptPrunedRowTests`, a migration test that does not assert the pre-state, a duplicated median helper and a mislabelled prune time, and two extra skipped measurements. A direct test that a broken `tx_session_vec_ku` trigger is caught, and that `session_start` itself (not `ArchivePass.Kick`) drives the coordinator-lock case. The hermetic guard that matches only the quoted `"CLAUDE_CONFIG_DIR"`, the temporary-directory assumption, and one fixture's unrealistic tool-result order.
Depends on: none
Done when: Each listed weakness has a test that would fail if the thing it guards broke, or an explicit note in the pull request that it already is. No production code changes. The suite passes, and the speed test no longer depends on a single timing.

## Coverage

The 34 open items of #187, by position in file order, and where each goes. A part that disagrees with
its own row follows Shared decision 7.

| Item | Short title | Goes to |
|---|---|---|
| 1 | Exotic shell joins leave a tail | closed (Non-goals) |
| 2 | Unclosed `[error: ` paragraph over-redacts | closed (Non-goals) |
| 3 | `status` and the other `db_path` location, case-only paths | Part 1 |
| 4 | Malformed `config.toml` and the stale marker | Part 1 |
| 5 | Task report reads the setting, not the marker | Part 1 |
| 6 | Forced kick checks `enabled` before its lock | closed (Non-goals) |
| 7 | Future-dated embed lease | Part 2 |
| 8 | Fingerprint stamped for a skip-only batch | closed (Non-goals) |
| 9 | Lease release wait, repeated failed ancestry walk | Part 2 |
| 10 | Process helper waits up to twice its time | Part 2 |
| 11 | `TOTAL_RECALL_HOME` with `..` through a symlink | Part 3 |
| 12 | `rescan` exit, wording and checkpoint | Part 4 |
| 13 | `reproject` and a key with a line break | Part 4 |
| 14 | Pooled buffers returned uncleared | Part 5 |
| 15 | `enable` prompt wording | Part 4 |
| 16 | pi marker re-reads `mcp.json` | Part 3 |
| 17 | Second head read could see a replaced file | closed (Non-goals) |
| 18 | Open without create runs the migration runner | Part 1 |
| 19 | Prune cost per chunk | closed (Non-goals) |
| 20 | `EffectiveCutoffText` and the inverted layering | Part 5 |
| 21 | `IsLocal` copies | Part 5 |
| 22 | `FactoryError` covers more than the factory | Part 5 |
| 23 | Redundant `ORDER BY part` | closed (Non-goals) |
| 24 | Double config read, separators, untested messages | double read in Part 1, the rest closed |
| 25 | `status` "could not read" wording | Part 1 |
| 26 | Unreachable `PathShape` branch | Part 5 |
| 27 | Working-directory key for `transcript_get` and `transcript_sessions` | Part 5 |
| 28 | No Cortex sync test with archive rows | Part 6 |
| 29 | Empty-archive note points at `backfill` | Part 4 |
| 30 | Speed test bound may flake | Part 6 |
| 31 | Spec test 11 shown by structure | Part 6 |
| 32 | Test-helper tidying | Part 6 |
| 33 | Vectors-follow and coordinator-lock tests | Part 6 |
| 34 | Hermetic guard, temporary directory, fixture order | Part 6 |

## Approaches

Three ways to carry #187:

1. **One ticket for all 27 items.** Simple to track, but it is a 27-item pull request across the store, the CLI, the hooks and the tests, with no way to merge a part early and a review that cannot hold it all. Rejected: it fails the "small" test.
2. **Only the first piece.** Pick one theme and leave the rest on #187. Cheapest now, but it leaves most of the list with no owner, which is how it grew to 34 items. Rejected by the person.
3. **A parent with six parts (chosen by the person).** Each part is a few small fixes in one area, shippable alone, and ordered only where two parts edit the same file. The cost is six pull requests and one spec; the benefit is that a reviewer sees one area at a time.

The split follows the code, not the issue's three headings: the issue sorted items by kind (behaviour, tidying, tests), but a fix and its test belong in one pull request, and the tidying and test items share files with the behaviour ones.

How it was verified: the 34 open items were each checked against `origin/main` 4c90f061; 30 still hold, one is partly fixed, three were unclear. That check is the basis of the Non-goals list above.

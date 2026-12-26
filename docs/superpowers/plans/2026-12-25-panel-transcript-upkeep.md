# Transcript archive upkeep from the Sync tab: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** `Backfill`, `Embed` and `Turn off` in the Sync tab's `TRANSCRIPTS` section, with progress, already-running and cut-off states.

**Architecture:** `transcripts backfill` and `embed` gain `--progress json`; `panel sync` gains `archive.running`. The panel streams the command with `$.process.spawn`; the job and its state live in a new `hooks/panel/archive.ts`, the pure rules in `archive-logic.js`.

**Tech Stack:** C# (.NET 10 NativeAOT), Claude Code mod (TypeScript/TSX + plain JS rules), `node --test`, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-25-panel-transcript-upkeep-design.md` (read it first; it is read-only: never edit it).

## Global Constraints

- Claude Code 2.1.355 or later, as the Sync tab; no buttons where `$.process.spawn` is missing.
- AOT safe: no reflection serialization in C#. No format strings in F#.
- Without `--progress json`, output and exit codes of `backfill` and `embed` are unchanged; with it, exit codes are the same.
- Never a way past a terminal-only gate. Nothing reaches the model. Engine text is never logged.
- Any `reason` shown is cleaned of control and bidirectional characters and cut to 200 characters.
- A value that cannot be read is left out or called unknown, never shown as 0.
- Commits carry no AI attribution (no co-author trailer). Never push with force.

## Review Focus

- A stdout chunk that ends mid-line or mid-object, and a non-JSON line among the JSON: ignored or buffered, never a crash (Task 3).
- A process killed by a signal or a throwing stream (reload, session end): the marker stays, so the next load says cut off (Task 4).
- A double press of `Backfill`/`Embed` before the first redraw: one spawn (Task 4).
- `/clear` while a job runs: the job continues, its button stays away, the marker is written again (Task 4).
- An engine older than the panel (`--progress` unknown, exit 2, no `end`): reads "did not finish", no crash (Task 3).

---

### Task 1: `--progress json` on `backfill` and `embed`

**Files:**
- Modify: `src/TotalRecall.Cli/Commands/Transcripts/TranscriptsCommandBase.cs`, `BackfillCommand.cs`, `EmbedCommand.cs`
- Test: `tests/TotalRecall.Cli.Tests/Commands/Transcripts/BackfillCommandTests.cs`, `EmbedCommandTests.cs` (use `TranscriptsHarness`)

**Interfaces (produces, the JSON contract Tasks 3 and 4 read), one object per stdout line:**
```
{"type":"sessions","host":"claude-code","done":3,"total":12}
{"type":"embed","embedded":16,"total":40,"remaining":24}
{"type":"end","state":"done","reason":null,"failedFiles":0,"embedded":40,"remaining":0,"couldNotEmbed":0}
```
- `state`: `done` | `interrupted` | `busy` | `failed`. `embed`'s end has no `failedFiles`.
- Flag: `--progress json`; any other value, or a repeat, is a usage error (exit 2, text on stderr, no JSON). Add it to each `Usage` string.
- In JSON mode every text line normally written to `Out` is suppressed (stdout holds JSON only); `Err` text is unchanged. Every exit path after argument parsing writes exactly one `end`: a `Fail(message)` path gives `failed` with `reason` = that message (one line).
- `sessions` is written per session (from `BackfillProgress`), `embed` per worker batch (no 5 s throttle).
- backfill: `failed` only when the import could not run. An import that ran is `done` (or `interrupted` when cancelled), also with failed files (exit 1) and also when the embed step did not run: then `remaining` = waiting chunks and `reason` = the gate or error text; `busy` when the reason is the lease (`EmbedState.AnotherRunActive` / `EmbedStopReason.Lease`). A count the command could not read is `null`.
- embed: lease held elsewhere gives `busy` (exit 1 as today); gate refusals give `failed` with the gate text.

- [ ] **Step 1: Write failing tests** covering, for both commands: (a) a successful run: every stdout line parses as a JSON object, progress lines precede one `end` with `state=done` and the right counts; (b) without the flag the output equals today's (keep existing tests unchanged); (c) lease held by a live run: `state=busy`, embed exit 1, backfill exit 0 with sessions imported; (d) archive off: `state=failed`, `reason` contains `the transcript archive is off`, exit 1; (e) backfill with the embedder not ready: `state=done`, `remaining>0`, `reason` not null, exit 0; (f) cancelled token: `state=interrupted`; (g) `--progress xml`: exit 2, stdout empty.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~BackfillCommandTests|FullyQualifiedName~EmbedCommandTests"`; expect the new tests to fail.
- [ ] **Step 3: Implement.** Put the JSON writing in the base class (a `JsonProgress` switch that makes `Out` return `TextWriter.Null`, plus methods that write to the real output); write objects with `Utf8JsonWriter` or the repo's `TotalRecall.Infrastructure.Json.JsonWriter` if reachable. `RunWorker` takes the progress hook it needs.
- [ ] **Step 4: Run the same filter; expect all pass.**
- [ ] **Step 5: Commit** `feat: add --progress json to transcripts backfill and embed`

### Task 2: `archive.running` in `panel sync`

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Transcripts/ITranscriptStore.cs`, `TranscriptStore.Embed.cs`, `src/TotalRecall.Infrastructure/Panel/PanelSyncViewReader.cs` (and any other `ITranscriptStore` implementer, test fakes included)
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelSyncViewReaderTests.cs`

**Interfaces:**
- Produces: `bool ITranscriptStore.IsEmbedRunActive(string machine, DateTimeOffset now, Func<string, int, bool> holderIsAlive)`, a read transaction over the existing `LeaseHeldByLiveRun`.
- Produces: `PanelArchiveSection` gains `bool? Running`; JSON key `"running"` (`true`/`false`/`null`) after `"enabled"`/`"supported"`. `null` when the archive was not opened or the lease read throws. `Read` passes `Environment.MachineName`, `DateTimeOffset.UtcNow` and `TranscriptEmbedWorker.ProcessIsAlive`.

- [ ] **Step 1: Failing tests:** a lease of this machine and this test process → `running=true`; a lease with a dead pid → `false`; a stale lease (11 minutes old) → `false`; another machine's fresh lease → `true`; no lease → `false`; `postgres` → `null`. Reading leaves the files unchanged (use the file's existing `Snapshot` helper). Take the lease with `TryAcquireEmbedLease`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~PanelSyncViewReaderTests"`; expect failures.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run again; expect pass.**
- [ ] **Step 5: Commit** `feat: panel sync says whether an embed run is active`

### Task 3: the panel's pure rules

**Files:**
- Create: `hooks/panel/archive-logic.js`, `hooks/panel/archive-logic.test.js`
- Modify: `hooks/panel/sync-logic.js`, `sync-logic.test.js`; add the new test file to `scripts/run-shim-tests.js`'s `SHIM_TEST_TARGETS` if that list names files one by one

**Interfaces (produces, consumed by Task 4):**
- `splitLines(buffer, piece)` → `{ lines: string[], rest: string }`.
- `readProgressLine(line)` → `{type:'sessions',host,done,total}` | `{type:'embed',embedded,total,remaining}` | `{type:'end',state,reason,failedFiles,embedded,remaining,couldNotEmbed}` | `null` (anything else; counts that are not non-negative integers become `null`).
- `progressText(kind, progress)` → the job's verb (`backfilling…` / `embedding…`), then by the progress type, not the kind: `sessions` gives ` 3/12 sessions`, `embed` gives ` embedded 16 of 40` (a backfill in its embed phase reads `backfilling… embedded 16 of 40`); no progress yet gives the verb alone.
- `endingText(kind, end, exitCode)` → one line. `end` null → `<kind> did not finish; run it again`. Every state builds the same parts, joined by `, `, for what is above zero (`3 files failed`, `16 embedded`, `24 wait for embedding`, `2 could not be embedded`), appended as `: <parts>`, then ` (<reason>)` when a reason is given. The head is: `done` `<kind> finished`; `busy` `backfill imported; an embed run is already active` (embed: `an embed run is already active`); `interrupted` `<kind> was interrupted; run it again`; `failed` `<kind> failed`. `reason` is passed through `plain` (from sync-logic.js) and cut to 200 characters.
- `cutOffText(kind)` → `the last backfill was cut off; press Backfill to continue` (`embed` / `Embed`).
- `turnOffFailedText(enabled)` → `off; the next engine start finishes turning it off` only when `enabled === false`; for `true` or unknown (`archive` null), `did not fully turn off; press Turn off again`.
- `syncViewModel` gains an input `archiveRun: { job: {kind, progress} | null, ending: string | null, isConfirmingOff: boolean, isOffFailed: boolean, canSpawn: boolean }` (`register.tsx` computes `canSpawn` as `typeof $.process.spawn === 'function'`) and each section's `button: boolean` becomes `buttons: {key, label}[]`: git `[{key:'sync-now',label:'Sync now'}]` as today; transcripts keys `archive-backfill` `Backfill`, `archive-embed` `Embed`, `archive-off` `Turn off` (`Turn off (press again)` when confirming).
- Button and line rules for transcripts: none with `archive` null, unsupported, `enabled` false or `canSpawn` false. `uncounted` `absent`/`unreadable`: only `archive-off`. `upgrade` or counted: all three. With a job: no backfill/embed; line = `progressText`, plus `Turn off does not stop it: the running job will finish`. With `archive.running === true` and no job: line `embedding is already running`, no `archive-embed`. While `isConfirmingOff`: the line `what is stored is kept; press Turn off again`. While `isOffFailed`: the line `turnOffFailedText(archive.enabled)`, chosen at draw time so it follows whichever read lands (`enabled` undefined when `archive` is null). `ending` is a line, shown in the on and off states; a job line is shown in the off state too. On state ends with the lines `run in a terminal:`, `total-recall transcripts prune --older-than 90d`, `total-recall transcripts forget --session <host>:<id> (or --project <key>, or --all)`, `total-recall transcripts embed --rebuild`, `HINT`. The off state keeps today's lines.
- `archiveOf` reads `running` (`true`/`false`, else `null`).

- [ ] **Step 1: Failing tests** for each rule above, including a piece split inside a JSON object and two objects in one piece; `readProgressLine('not json')`, `('[1]')`, `('{"type":"end","state":"odd"}')` all `null`; a reason with `\u202e`, a newline and 300 characters comes out as one line of at most 200; the terminal command lines verbatim.
- [ ] **Step 2: Run** `node --test hooks/panel/archive-logic.test.js hooks/panel/sync-logic.test.js`; expect failures.
- [ ] **Step 3: Implement** (no I/O, no mod API).
- [ ] **Step 4: Run again; expect pass.**
- [ ] **Step 5: Commit** `feat: rules for the Sync tab's archive upkeep`

### Task 4: the job, the buttons and the docs

**Files:**
- Create: `hooks/panel/archive.ts`
- Modify: `hooks/panel/sync.ts` (pass `archiveRun` into `syncViewModel`), `sync-draw.tsx` (draw `buttons`; `press` gains `backfill`, `embed`, `off`), `register.tsx` (wire presses through `$.clock.after`, reset and recover), `types/index.d.ts` (the new state values), `docs/panel.md` (buttons, running states, terminal commands), `AGENTS.md` (the panel row for the Sync tab, briefly)
- Test: `hooks/panel/register.test.ts` (mod tests; mock the child with `on('process.spawn', async function* (_, e) { ... })` in `world()`)

**Interfaces:**
- Consumes: Task 3's functions; Task 1's JSON lines; Task 2's `running`.
- No import cycle: `register.tsx` passes the archive state into `syncDrawing` (as it passes `isSyncing`); `sync.ts` does not import `archive.ts`.
- `$.process.spawn` is in the mod API of 2.1.355 and later, the build `canDrawBars` already requires for this tab. Step 0: confirm it in the API notes of that version if available; if not, do not offer the buttons where `typeof $.process.spawn !== 'function'`, and record what was confirmed in your report.
- `archive.ts` declares and alone reads/writes its atoms (the loader refuses an imported atom): the running marker `{kind} | null` (key `archiveMarker`, never cleared by the panel's resets) and the drawn state (`archiveRun`: progress, ending, confirm). Module variables hold the live job.
- Produces: `runArchiveJob($, 'backfill'|'embed')`, `pressTurnOff($, at)`, `dropArchiveConfirm($)`, `resetArchive($)` (session start and end: clears ending, confirm and the failed flag; keeps a live job), `recoverArchive($)` (session start, after reset: a marker with no live job sets the ending to `cutOffText` and drops the marker), `archiveRunState($)` (`job` comes from the module variable, not from state).
- `$.state` is emptied after `session.end` has run, so writing the marker there is lost. Write it again from a `$.clock.after(NEXT_SESSION_MS, …)` scheduled at session end (as `readAgents` is) and with each progress piece while a job is live.
- `dropArchiveConfirm` is called where the other second presses are dropped: on a view change and on pane close (`register.tsx`, the places that reset the review confirm; in `pressView` call it before the early return for `overview`).

Behaviour:
- `runArchiveJob`: a module flag set before the first await (one job); starting a job clears the previous ending, the cut-off line included (as `startSyncRun` does). Spawn `[enginePath, 'transcripts', kind, '--progress', 'json']` with no `cwd`; read the stream, `splitLines` on stdout pieces only; redraw progress at most once a second (`$.clock.now()`), and keep the last `end`. After the stream, take the result. The job flag is released in `finally`. Without an `end` object, however the child ended, set `endingText(kind, null, code)` (`did not finish`) and toast it; with one, set and toast its ending; then call `refreshSyncTab`. Drop the marker unless the child was ended by a signal, had a null `code`, or the stream threw after it had started (a reload may be the cause; `recoverArchive` then replaces the ending). Drop it also when the child never started (the first pull rejects) or `findEngine` gives no engine (ending `<kind> did not finish; run it again`).
- `pressTurnOff`: first press only marks confirming; a press at least 500 ms later runs `[enginePath, 'transcripts', 'disable']` with `$.process.run` (timeout 15000), then calls `refreshSyncTab` whatever the exit code; a non-zero exit sets the `isOffFailed` flag (the view picks its words from the latest read); success sets nothing (the section reads off). The `isOffFailed` flag is cleared when a confirmed `disable` starts. A press under 500 ms restarts the wait, as the other second presses do.
- Engine text (stderr, stdout) is never logged.

- [ ] **Step 1: Failing mod tests:** with the archive on, the buttons are `Backfill`, `Embed`, `Turn off`; pressing Backfill twice spawns once, the section shows `backfilling… 3/12 sessions` after a progress piece and offers no `Backfill`/`Embed`; an `end` piece gives the ending line and a toast and a second `panel sync`; a child that exits without `end` reads `backfill did not finish; run it again`; a child ended by a signal keeps the marker, and after a session start with no live job the section reads `the last backfill was cut off; press Backfill to continue`; `/clear` during a job keeps the button away and, with the state emptied after `session.end` (`emptiableState` as the existing tests do), the marker comes back; a child ended by a signal also shows the `did not finish` line before any reload; a spawn that cannot start shows it and drops the marker; a backfill in its embed phase reads `backfilling… embedded 16 of 40`; the confirm line shows after one press and is gone after a view change through Overview; a failed Turn off followed by a successful one leaves no failure line; a new job removes the previous ending; `Turn off` once runs nothing, twice (≥500 ms apart) runs `transcripts disable` once, and while a job runs it is still offered; a failing disable reads the matching failure line; `running: true` shows `embedding is already running` and no `Embed`; `off` archive has no button; no `$.prompt.submit` happens.
- [ ] **Step 2: Run** the mod tests as AGENTS.md says (`node scripts/panel-mod-copy.js <dir>` then `claude plugin test <dir>`); expect failures.
- [ ] **Step 3: Implement**, following `sync.ts`/`review.ts` for resets, errors (`logError`) and `$.ui.invalidate`.
- [ ] **Step 4: Run again, plus** `claude plugin validate <dir>` and `npm run test:shim`; expect pass.
- [ ] **Step 5: Commit** `feat: back up, embed and turn off the transcript archive from the Sync tab`

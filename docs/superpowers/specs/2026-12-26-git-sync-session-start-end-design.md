# Git sync at session start and end (milestone 2 part 3, #184)

Parent: #180, Part 3 (docs/superpowers/specs/2026-12-03-git-sync-automatic-sync-design.md)

Date: 2026-12-26. Builds on part 1 (#182: runner, scheduler), part 2 (#183: pull-only mode, progress, pacing, arrivals) and
#354 (the server follows `config.toml`). Where this document says "the parent" it means the parent spec; "decision N" is one of
its Shared decisions.

## Intent

A person who works on two machines should start a session and already have what the other machine learned, be told what
arrived and what waits for them, and end a session knowing it was carried out. Today git sync runs only on the background timer
(first tick one interval after start) and by hand.

## Goals

- In exact git mode, `session_start` pulls before the importers, within the budget of decision 14, and reports `sync`,
  `syncArrivals` and sync hints. A full cycle follows the response.
- In exact git mode, `session_end` runs a full cycle within `session_end_seconds` and reports `sync`.
- No ending fails either call. Nothing changes outside exact git mode.

## Non-goals

- The `sync_review` tool (part 4) and the startup instructions and configuration docs (part 5).
- `session_refresh`, the `status` tool's `sync` block, MCP progress notifications, rates and ETAs.
- New settings, a schema migration, a change to the merge or review rules or to the record format.

## Approaches

Where the waiting logic lives:

- **A. A coordinator beside the runner (chosen).** A new Infrastructure class follows the run under way, applies the budget and
  holds a handed-over pull; the handlers call a small public interface that tests fake. One place for the timing; one new class.
- **B. In the handlers.** The runner exposes its current run, progress and pacing and `SessionStartHandler` and
  `SessionEndHandler` wait themselves. Less code, a wider public surface, and the timing rules split over two handlers.
- **C. Inside `GitSyncScheduler`.** No new class, but the timer loop and request budgets become one thing, and `interval_seconds = 0`
  would make the scheduler serve sessions while having no timer.

The person picked A.

## Design

### Coordinator

`GitSessionSync` (Infrastructure, `GitSync/`) implements a public `IGitSessionSync` over one long-lived `GitSyncRunner`. It is
built where the scheduler is built (`ServerComposition`'s git plan), owned by the scheduler and reached through
`IGitSyncScheduler.Session` (null by default). `GitSyncFollower.Session` returns the current scheduler's, so it is null outside exact git
mode and follows a `config.toml` change. Each handler reads it once per call and uses that object for the whole call.

Interface (names are the builder's):

- start of session: wait per mode and return the outcome; the returned object is disposable and its disposal is "the response is
  built" (release the hold, start the follow-up);
- end of session: run and wait within the end budget;
- read the report (counts, waiting items, arrivals) and clear reported arrivals.

The report is read on the composition's request connection, so those methods are called only from a handler (the dispatch
thread). Runs use the runner's own connection, as today.

### Joining a run

The runner gains "start a run, or return the one under way": under one lock, either take the gate and publish the new run's task,
or return the published task with its mode. `TryRunAsync` (the timer) and `RunAsync` publish through the same path, so any run can
be joined. A published task completes before the gate is released to the next run, and never faults.

Only one full cycle waits behind the run under way. A `session_end` or follow-up that needs one while one is already pending and
not started shares it, so Kiro's per-turn calls cannot pile up a backlog. A pending cycle that has started is not shared: a later
caller gets the next one. A follow-up runs only if the pull ends `done`, a `session_end` cycle however the earlier run ends; a
pending cycle that any `session_end` shares is unconditional.

The runner also gains a task that completes when no run is under way or pending. The scheduler's `Completion` includes it (also
with no timer), so shutdown waits for a session's run before the native libraries are torn down (root `AGENTS.md`, "Shutdown and
background work").

**Retiring a runner** (a `config.toml` change, `GitSyncFollower`). Cancel first, wait second: the runner gains a cancel that ends
its lifetime token (which every run, session runs included, is linked to) and refuses new starts, pending cycles included. The
follower calls it together with cancelling the timer loop, then awaits the loop and the idle task, then disposes, so the
connection closes. Without the order a pull or push begun for the old settings (after `sync leave`, say) would keep going.
`Dispose` of the handles does the same cancel. A caller waiting on a cancelled run gets `skipped`, reason "the sync settings
changed".

### The budget

A pure function in `TotalRecall.Core` (`SyncBudget`): given the elapsed wait, the time since the last progress, the progress
phase and the three settings, answer "keep waiting" or "hand over":

1. elapsed ≥ `session_start_max_seconds`: hand over;
2. phase is not `lock` and the time since progress ≥ `session_start_stall_seconds`: hand over;
3. otherwise keep waiting.

The time since progress counts from the later of the wait's start and `SyncProgress`'s last progress, because the runner's
preflight (lock, public check, embedder) reports none. `session_start_soft_seconds` decides only the smoke test (below): with no
rate projection until milestone 3, "past the soft limit, wait only while progress flows" is rule 2 (my call; with the stall
setting above the soft one, rule 2 still applies).

The coordinator polls with an injected delay and clock (at most 250 ms per step), so no test sleeps.

### `session_start`

Order in git mode:

1. Mode `off`: no run, no follow-up; `sync.state` is `off`.
2. Start or join a pull (`PullOnly`, run kind manual, so the timer's ten-minute pause does not skip it). A run under way is joined
   whatever its mode: its pull serves the call. If the joined run ends
   paused (a timer tick inside the network pause, which pulls nothing), start the manual pull.
3. `blocking`: wait under the budget. `background`, or a stored `Network`/`TimedOut` error under ten minutes old: hand over at
   once, unless the run has already ended.
4. On hand-over set the runner's `Pacing` to a hold that ends when the response is built, after 120 s, or on cancellation. The run
   is never cancelled.
5. `EnsureInitializedAsync`, told to defer the smoke test when the wait reached the soft limit (an input of the cached init; a
   later call in the process does not re-run init; nothing is recorded, so the next start runs it).
6. Build `sync`, `syncArrivals` and the hints outside the cached result.
7. After the response is serialized: clear the arrivals if unchanged, then dispose the start object (in a `finally`, so a failed
   call releases too). Disposal releases the hold and, when the mode is not `off`, asks for a full cycle after the pull: it starts only after
   the release, and only if the pull ends `done`.

Any exception from the sync steps is logged with `ExceptionLogger.LogChain` and reported as `sync.state = "failed"`; the rest of
`session_start` runs.

### `session_end`

After the compaction, when `session_end` is true: if a run is under way, await it; then run a full cycle of its own, so changes
made after that run started are carried. The wait for both together is `session_end_seconds` (a plain clock limit, no stall rule).
An exception is logged and reported as `failed`, as at `session_start`. When it runs out, report `continuing` and let the runs go on, not cancelled; the own cycle still starts after the held run. When
`session_end` is false, `sync.state` is `off`.

**Not waiting.** `session_end` starts the runs the same way but reports `continuing` at once, without waiting, in two cases:

- the current host is `kiro` (`CurrentHost`). Kiro has no session-end event, so its `Stop` hook calls `session_end` after every
  turn (`.kiro/hooks/total-recall-capture.json`) and the process stays alive afterwards. The person chose this over waiting on
  every turn and over not syncing at all;
- a stored `Network` or `TimedOut` error is under ten minutes old, as at `session_start`.

A run that is left going lives only as long as the server process: a host that closes the server right after `session_end`
cancels it (decision 2), and the changes go out at the next sync.

Kiro is recognised by host id `kiro`: `TOTAL_RECALL_HOST`, else the client name `session_start` passed. What Kiro sends as its
client name has not been observed, so the Kiro MCP entry carries `env: {"TOTAL_RECALL_HOST": "kiro"}`:

- the installer (`scripts/install-kiro-hooks.js`) writes it on a new entry and adds it to an existing script-form entry that
  lacks it, keeping the other `env` keys and never overwriting a value already set (`scripts/lib/merge-json-config.js` today
  refreshes only `args`), with a test;
- the manual entry in `docs/hosts/kiro.md`, `docs/npm-postinstall.md` and the repository's `.kiro/settings/mcp.json` show it. A
  hand-written entry is the person's to edit; without the variable or that client name Kiro waits like any host.

### Wire shape

`sync` (null outside exact git mode), a new field of `SessionInitResult` and `SessionEndResultDto`:

```
{ "state": "done|continuing|skipped|busy|not-joined|needs-auth|format-too-new|public-repo|no-git|failed|refused|off",
  "reason": string|null,        // the ending's sanitised line; for skipped, why
  "seconds": number,            // how long this call waited
  "applied": number|null,       // entries the awaited run inserted, updated or removed
  "remaining": number|null,     // continuing in the apply phase only: total - done
  "pinsAwaitingReview": number, "conflicts": number, "deletionsHeld": number,
  "lastSuccess": string|null,   // as stored after the wait
  "lastError": string|null }    // as stored before this call's run
```

`state` is `SyncRunner`'s ending name, plus `continuing` and `off`. The counts and `lastSuccess` come from the status reader after the wait, `lastError` from the reading before the run
(below). They are 0 and null when it cannot read. Nullable fields are written as null.

`syncArrivals` (`session_start` only; null when nothing arrived and nothing waits):

```
{ "fromMachines": [string],
  "counts": { "hot", "warm", "cold", "updated", "removed" },
  "waiting": [ { "kind": "new-pin|pin-edit|conflict", "id", "record_hash", "project", "machine", "when", "text",
                 "textCut", "currentText": string|null, "currentTextCut": boolean, "alternatives": [ { "side", "machine", "text", "textCut" } ] } ],
  "waitingOmitted": number,
  "previews": [ { "id", "tier", "project", "text" } ], "previewsOmitted": number }
```

For a `pin-edit`, `text` is the incoming text and `currentText` the text pinned on this machine, so the two can be compared; a
`new-pin` has no `currentText`; a conflict's `alternatives` are its kept losing texts.

`waiting` is `ReviewService.List()` filtered to pins and conflicts, so texts are cleaned and cut as the CLI's list cuts them; `when` is the item's
arrival time. At most 50 items are shown and the rest counted in `waitingOmitted` (my call, the same cap as previews). Held deletions are counted in `sync`, not listed. Every text and machine name
here is data from other machines. The list is read with a short read timeout (at most 3 s, not the default 30); if it cannot be
read, log it, report `waiting` empty and do not clear the arrivals.

Arrivals are cleared only if the stored `_meta git_sync_arrivals` value still equals the one read, in one immediate transaction,
so what a background pull adds in between is reported next time. A clear that fails is logged and the arrivals are reported again.

### Hints

Added outside the 5-hint cap, only in git mode:

| type | when | says |
|---|---|---|
| `sync_waiting` | pins, conflicts or held deletions wait | how many; `total-recall sync review list` |
| `sync_blocked` | blocked memories | how many; `total-recall sync status` |
| `sync_stale` | a remote is configured and either an error was stored **before this call's pull**, or the last success is, **after the wait**, still over an hour old or missing | the age and the error; with `sync.state` `continuing` the age alone raises nothing, as a sync is under way |
| `sync_not_joined` | state `not-joined` | `total-recall sync join <address>` |

A pull-only run that ends `Done` clears the stored error and refreshes the last success although nothing was pushed
(`GitSyncCycle.cs`, part 2). So the coordinator reads the error before it starts or joins a run, and `sync_stale` and
`sync.lastError` use that value; a push that keeps failing is then reported at every start. The age test and `sync.lastSuccess`
use the reading after the wait, so a start whose own pull succeeds is not called stale. Part 2's behaviour is unchanged.

Parts 4 and 5 change the wording to the `sync_review` tool when it exists.

## Constraints

- Decisions 4, 5, 6, 7 and 14 of the parent apply unchanged.
- NativeAOT: DTOs registered in `JsonContext`; no format strings in F#.
- Nothing new writes to standard output.

## Tests

With a fake `IGitSessionSync` in the Server tests and fake runs, clock and delay in the Infrastructure tests:

- the `SyncBudget` rules, each boundary;
- a hung run ends the wait within the stall limit plus 1 s; a progressing one within the ceiling plus 1 s with `continuing`; a
  lock held elsewhere ends `busy`, never `continuing`;
- a handed-over pull applies nothing until the response is built, then finishes; also released after 120 s; a timer cycle that is
  joined and handed over is held the same way, also with `background`;
- the pull precedes the importers, and a host file it received is not re-imported;
- `background` returns at once; `off` runs nothing while the timer still ticks; a recent network error does not wait;
- a wait past the soft limit defers the smoke test; with a slow remote and smoke test, sync adds at most the ceiling plus 1 s;
- each runner ending comes back in `sync` and the call succeeds; an exception gives `failed`;
- a second `session_start` during a run reports its ending or `continuing`; `session_end` awaits a held run and then syncs a
  change made after it started; it returns within `session_end_seconds`;
- arrivals are reported once; an add between read and clear survives; hints appear for each row above;
- a config change during a held session run cancels it, starts nothing more for the old settings and closes the old connection;
- several `session_end` calls during a slow run queue one cycle, not several; one shared with a follow-up runs even when the pull
  fails;
- a `continuing` start with no stored error raises no `sync_stale`;
- nothing of the follow-up cycle runs before the response is built;
- a start after a gap over an hour whose pull succeeds raises no `sync_stale`, and one whose pull fails does;
- the Kiro installer adds the variable to an old entry and keeps the other keys;
- `session_end` does not wait on host `kiro` or after a recent network error, and the run still happens;
- a push that fails after an earlier start's successful pull still raises `sync_stale` at the next start;
- shutdown waits for a session's run; outside git mode both results are as before plus `"sync": null` and `"syncArrivals": null`.

## Documentation

`docs/hosts/kiro.md` (the MCP entry), root `AGENTS.md` (WHERE TO LOOK and the session lifecycle), the contributor guides of Core, Infrastructure and Server handlers,
and the part's criteria in `2026-11-15-git-sync-acceptance-criteria.md` under `### 2 part 3. session_start and session_end (#184)`.

## Deviation from the parent design

- No hand-written `CHANGELOG.md` line (decision 12): release-please now writes it from the pull request title.
- The parent assumes one runner for the process; since #354 it can be replaced, so the handlers fetch the coordinator per call.
- `session_end` does not wait on Kiro, and no host waits there after a recent network failure; the parent waits everywhere.
- `sync_stale` also fires on an error stored before the pull.
- `syncArrivals` differs from the umbrella's "Arrivals": one `waiting` list (new pins, pin edits, conflicts) replaces
  `pinsAwaitingReview`; `counts.pinsAwaitingReview`, `counts.conflicts` (both are in `sync`) and `counts.restoredEdits` are not
  there; `counts.cold` and `waitingOmitted` are added.
- At most 50 waiting items are shown, although the parent's Goal says each.
- An extra hint, `sync_not_joined`.
- `sync` carries `seconds`, `applied`, `remaining`, the three counts, `lastSuccess` and `lastError`; `etaSeconds` waits for milestone 3.

## Left to the builder

Type and member names, the split of files, and how the fake seams are shaped.

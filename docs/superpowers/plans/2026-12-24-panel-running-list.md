# Desktop panel running list Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `RUNNING` section on the desktop `Overview` listing the session's agents and background tasks.

**Architecture:** Pure rules in `hooks/panel/agents-logic.js` (record, drops, rows); mod state and reads in `hooks/panel/agents.ts`, which declares its own atom as `now.ts` does; `register.tsx` only wires events to it. The section reaches `draw.tsx` as one more `sidebarModel` section.

**Tech Stack:** Claude Code mod API (TypeScript/JSX), plain ESM logic, `node --test`, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-24-panel-running-list-design.md`

## Global Constraints

- Claude Code 2.1.355 or later; on older builds nothing new is called and the section is absent.
- Desktop `Overview` only. Terminal sidebar, line bar and `Now` unchanged. No buttons or links on rows. No new setting.
- Nothing is added to the conversation; every hook returns what `next(e)` gave.
- An atom is read and written only in the file that declares it; no state is written while drawing; a failure logs its name only (`logError`), never a description.
- At most 8 rows, then `+<n> more`. Status words: `pending`, `running`, `waiting`, `idle`, `done`, `failed`, `stopped`, `ended`.
- Node tests run through `npm run test:shim`; mod tests through `node scripts/panel-mod-copy.js <dest>` then `claude plugin test <dest>`.
- Commits carry no AI attribution.

## Review Focus

- A description that is multi-line or 1,000 characters: one line, cut at the end, status and `*` intact (Task 2).
- `/clear` while agents run: they come back on the read after it, ended ones do not (Task 3).
- `$.agent.list()` rejecting: the record is unchanged and the rest of the sidebar draws (Task 3).
- A child whose parent is missing, hidden or in a parent cycle: listed at top level, never lost or looping (Task 2).
- A build below 2.1.355: no `$.agent.list()` call and no timer (Task 3).

---

### Task 1: Observe in the desktop app

**Files:**
- Create: a throwaway probe mod outside the repository (not committed)
- Create: `docs/superpowers/specs/2026-12-24-panel-running-list-notes.md` (what was seen)

**Interfaces:**
- Produces: the observed `type` strings of `background_tasks`, the `origin.kind` of a typed desktop prompt, and pass/fail for each source, which Tasks 2 and 3 use.

This task needs the person and is done by the main session, not a subagent.

- [ ] **Step 1: Write a probe mod** that logs (names, ids, types, statuses, origin kinds only; no prompt or command text) on `agent.spawn` (and `$.agent.list()` after `next`), `turn.start`, `turn.complete`, `prompt.submit`, `classic.Stop`, `classic.SubagentStop`, and lists agents every 5 s. Prefer loading it into the running desktop session through the plugin-authoring skill; else give the person the steps.
- [ ] **Step 2: Exercise it:** one subagent that ends, one nested subagent, one teammate if available, one background shell left running over a turn's end, one prompt typed by the person, a message sent to an ended or idle agent (does it read busy at its `turn.start`), and a `/clear` while an agent runs (log what `$.agent.list()` answers at `session.end` and afterwards). Log the list at each agent's `turn.complete` too, to see whether it already reads `completed`.
- [ ] **Step 3: Record** each of the spec's observations in the notes file, then remove the probe. If `$.agent.list()` or `background_tasks` does not work in the desktop app, stop: the design goes back for approval.
- [ ] **Step 4: Commit** `docs: Record what the running-list probe saw (#289)`.

### Task 2: The rules

**Files:**
- Create: `hooks/panel/agents-logic.js`, `hooks/panel/agents-logic.test.js`
- Modify: `hooks/panel/logic.js` (`sidebarModel`), `hooks/panel/logic.test.js`, `scripts/run-shim-tests.js` (only if the new test file is not picked up by the existing `hooks/panel` target)

**Interfaces:**
- Produces:
  - `recordAgents(record: Agent[], listed: AgentInfo[]): Agent[]` where `Agent = {id, parentId, description, type, status, isHidden, endedAs}`; `status` is the display word.
  - `recordTurnEnd(record: Agent[], agentId: string, reason: string): Agent[]`: sets `endedAs` (`answer` → `done`, `aborted` → `stopped`, `refusal`|`error` → `failed`) on a recorded agent. An agent absent from a list takes `endedAs`, else `ended`; a list that shows it busy clears `endedAs`; a listed agent always takes the list's status.
  - `hideEnded(record: Agent[]): Agent[]`
  - `isPersonPrompt(originKind: unknown): boolean` (`composer`, `sdk`, `bridge`, corrected by Task 1's notes)
  - `backgroundOf(tasks: unknown): Background[] | null` where `Background = {type, description, status}`; `null` when `tasks` is not an array; drops types `subagent` and `teammate`.
  - `isBusy(record)`, `isIdle(record): boolean`
  - `runningOf(record: Agent[], background: Background[]): {rows: string[], note: string | null} | null`; it picks the 8 rows first and builds the tree from those, so a child of a capped-out parent is at top level
  - `sidebarModel` takes `running` and adds `{key:'running', title:'RUNNING', note, rows, button:null}` directly above `tasks`.

- [ ] **Step 1: Write failing tests.** Cases, each asserting exact output:
  - `recordAgents`: new agent added; `completed|failed|killed` map to `done|failed|stopped`; live and absent from the next list gives `ended`; with a turn end of `answer`, `aborted`, `refusal` or `error` it gives `done`, `stopped`, `failed`, `failed`, whether the turn end comes before or after the read that misses it; listed `idle` after an `answer` stays `idle`; busy again then absent with no new turn end gives `ended`; `done` and absent stays `done`; hidden and live again is unhidden; hidden and absent is dropped.
  - `runningOf` rows: agent `running Explore Survey panel code` (`<status> <type> <description>`); child prefixed by two spaces per level; missing, hidden or cyclic parent gives top level; background `running* shell npm run test:shim`; footnote `* as of the last turn's end` present when a background row is listed or the note has `*`; note `2 running`, `2 running*` with background, `null` at 0 (idle not counted); multi-line 1,000-character description becomes one line with the prefix intact; 10 items give 8 rows plus `+2 more`, keeping live agents, then background, then ended; an ended parent cut by the cap leaves its live child at top level; nothing to list gives `null`.
  - `isPersonPrompt`: true for `composer`, `sdk`, `bridge`; false for `task-notification`, `scheduled-trigger`, `peer`, `undefined`.
  - `sidebarModel`: `running` absent gives the model unchanged; present sits directly above `tasks`.
- [ ] **Step 2: Run** `npm run test:shim`; expect the new tests to fail.
- [ ] **Step 3: Implement** in `agents-logic.js`, reusing `oneLine`/`plainTitle`/`cutToWidth` from `logic.js`.
- [ ] **Step 4: Run** `npm run test:shim`; expect pass.
- [ ] **Step 5: Commit** `feat: Add the rules for the panel's running list (#289)`.

### Task 3: Wire it into the mod

**Files:**
- Create: `hooks/panel/agents.ts`
- Modify: `hooks/panel/register.tsx`, `hooks/panel/draw.tsx` (`isRuled` includes `running`), `types/index.d.ts` (`PanelRunning = {agents, background}` state key `running`), `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: Task 2's functions.
- Produces, from `agents.ts`. Each catches its own errors and never rejects:
  - `readAgents($, isShown: () => Promise<boolean>)`: asked at this read and again on each 5 s tick, so an `off` or `line` picked elsewhere stops the reads. It answers false when the panel is off, in the line bar, without a desktop or below 2.1.355 (`register.tsx` decides, as `chosen()` and `seen` live there); a false call reads nothing and calls `markStretch()`.
  - `markStretch()`: cancels the 5 s timer; the next read hides the agents already ended. Also called from `choose`.
  - `hideAtPrompt($, isShown)` (the same callback): reads, records and then hides, as one step.
  - `tickAgents($, isShown)` (the same callback): the minute tick's read while an agent is idle.
  - `noteTurnEnd($, agentId, reason, isShown)`: applies `recordTurnEnd` and reads, on the same serialized path: a turn end is queued in call order behind any read in flight, so a list asked for before the end cannot clear or lose it. An end that arrives for an agent the last read already dropped still turns its `ended` into the reason's word.
  - `keepBackground($, tasks)`, `resetRunning($)`, `runningModel($)`.
- The record's source is a module variable in `agents.ts`; the atom only redraws, with the module copy as the fallback (as `lastServer` in `register.tsx`), because `/clear` and `/resume` empty `$.state` after `session.end` hooks run.
- One read is in flight at a time, with a run-again flag (as `isRefreshing`/`isForcedDue` in `register.tsx`), so an older answer is never applied after a newer one; an answer asked for before a reset is dropped (as `resets` in `now.ts`). A prompt's hide goes through the same path.

- [ ] **Step 1: Write failing mod tests** with the existing `world` helpers, `$.agent.list` answered by the test and the version set to 2.1.355:
  - a held, stale `agent.list` answer that arrives after a newer request never shows a running agent as `ended`, and one from before `/clear` refills nothing;
  - an agent that ends between the last read and a person's prompt is hidden by that prompt;
  - a desktop attaching to a session that already has a person reads;
  - an agent gone from the list at its `turn.complete` shows `done` for `answer` and `stopped` for `aborted`, also when a held `agent.list` answer showing it `running` arrives after its `turn.complete`;
  - a spawn lists the agent in a desktop `Overview`; its `turn.complete` then shows `done`, without reopening;
  - `turn.start` with an `agentId` shows a woken agent as `running`;
  - a person's prompt removes the ended row; a `task-notification` prompt does not;
  - `classic.Stop` with `background_tasks` lists a starred row, the next one without it removes it, one with no field keeps it;
  - the 5 s timer reads only while an agent is busy and the sidebar is shown; the minute tick reads while one is idle; an `off` written to the store while an agent is busy stops the reads;
  - opening the sidebar, choosing it again after `off`, and a desktop attach each read;
  - after `/clear` a running agent is listed again and an ended one is not, also when the state is emptied after that read (`emptiableState`);
  - a rejecting `$.agent.list()` leaves the rows as they were;
  - version 2.1.354: `$.agent.list` is never called and no section is drawn;
  - panel off, line bar, or a terminal-only session: not called; the terminal tree has no `RUNNING`.
- [ ] **Step 2: Run** `claude plugin test` on a fresh copy; expect failures.
- [ ] **Step 3: Implement** `agents.ts` and the wiring. The first read after a reset or after a stretch with the panel off, in the line bar or without a desktop applies `hideEnded`. Reads run outside drawings and are not awaited by hooks. `session.start`, `/clear` and `/resume` reset then read. `session.attach` reads for every desktop attach, not only the first. `register.tsx` passes `running` to `sidebarModel` only when `e.surface === 'desktop'` and the build draws bars.
- [ ] **Step 4: Run** `claude plugin validate`, `claude plugin test` on a fresh copy, and `npm run test:shim`; expect pass.
- [ ] **Step 5: Commit** `feat: List running agents and background tasks in the desktop panel (#289)`.

### Task 4: Docs

**Files:**
- Modify: `docs/panel.md`, `AGENTS.md` (panel rows of WHERE TO LOOK)

- [ ] **Step 1:** In `docs/panel.md` add the `RUNNING` row to the sidebar table and a section covering: desktop `Overview` only, 2.1.355, the two freshnesses and `*`, status words including `ended`, what drops when, the cap, and that workflow agents are not listed as agents.
- [ ] **Step 2:** In `AGENTS.md` add one row naming `agents-logic.js`, `agents.ts`, the tests and what Task 1 observed.
- [ ] **Step 3: Run** `npm run test:shim` (`host-docs.test.js` checks the docs); expect pass.
- [ ] **Step 4: Commit** `docs: Describe the panel's running list (#289)`.

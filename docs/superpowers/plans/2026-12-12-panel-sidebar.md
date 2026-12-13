# Panel Docked Sidebar Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A docked sidebar in the (switched-off) Claude Code panel mod: status line, This session, Memory, Pins, Knowledge and Tasks, with its docking rules, buttons and first-time card.

**Architecture:** `panel status --json` gains two read-only values. `hooks/panel/logic.js` (pure) decides which view shows and builds the sidebar as rows; `hooks/panel/register.tsx` draws it and talks to the mod API.

**Tech Stack:** C# .NET 10 NativeAOT, plain ESM on Node 20, a Claude Code hooks module (API 2.1.346).

**Spec:** `docs/superpowers/specs/2026-12-12-panel-sidebar-design.md` (read-only for this run). Mockup: `docs/superpowers/mockups/2026-12-12-claude-code-panel.md` (A, B, D, E, F).

## Global Constraints

- `hooks/hooks.json` and `.claude-plugin/plugin.json` are unchanged: no install loads the mod.
- The status command never writes to the database, migrates it, creates a file or uses the network; no reflection-based JSON.
- A value that cannot be read is `null` / left out, never 0.
- No hook waits on the engine or on a pane before letting a prompt or tool call through. Every hook catches its own errors, logs the error's name only, and blocks and rewrites nothing.
- Nothing is added to the model's context except the fixed `Compact` prompt, which carries no text from memory.
- With nobody at the prompt (`isInteractive` false) nothing is read, run, opened, stored or said.
- `logic.js` has no imports and runs on Node 20. A mod has no Node APIs.
- Commits carry no AI attribution of any kind.

## Review Focus

- A drawing while the pane is docked reports the transcript's width, not the terminal's: the mod must not close the pane because of it, or close and reopen in a loop.
- Two drawings in a row before `$.ui.open` resolves: one open, not several.
- A task call whose result is not the expected shape, or a `TaskUpdate` for a task never seen: ignored, nothing shown wrong.
- `$.state` emptied by `/clear` while the pane stays docked: counts and tasks reset, the status line and figures still drawn.
- A value stored by the Part 1 mod (counts without `used`, engine status without `memory`): drawn without `undefined` or `NaN`.

## Observed in Claude Code 2.1.346 (a throwaway probe, fullscreen, 2026-12-12)

- Docked, `e.viewport.columns` is the transcript's width: 125 on a 160-column terminal with a 34-column pane. Undocked it is the terminal's.
- Narrowed to 100, the pane's `placement` becomes `inline`; widened again, the engine docks it by itself.
- An unasked `$.ui.open` below 144 resolves `{isPlaced:false, reason}` and the pane waits; an asked one (a command) docks at 125.
- `/clear` leaves the pane open and docked. The close mark raises `ui.close` with `origin.kind` `person`.
- `tool.call` for `TaskCreate` resolves `{ref, result:{task:{id,subject}}, text}`. General-purpose subagents had no task tools.
- `$` may be passed only to functions declared at the top level of the module's file.

---

### Task 1: Memory and knowledge counts in `panel status`

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs`
- Modify: `src/TotalRecall.Cli/Commands/Panel/PanelStatusCommand.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelStatusReaderTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/PanelStatusCommandTests.cs`

**Interfaces:**
- Produces: `record PanelMemory(int Hot, int Warm, int Cold)`, `record PanelKnowledge(int Collections, int Chunks)`, `PanelStatus(string? Storage, PanelPins? Pins, PanelMemory? Memory, PanelKnowledge? Knowledge)`.
- Produces: JSON `{"storage":…,"pins":…,"memory":{"hot":H,"warm":W,"cold":C}|null,"knowledge":{"collections":N,"chunks":M}|null}`, keys in that order, always present.
- Produces: plain lines `memory: H hot, W warm, C cold` | `memory: unavailable`, and `knowledge: N collections, M chunks` | `knowledge: unavailable`, after the pins line.

- [ ] **Step 1: Failing tests** in the two test files, following their seeding helpers:
  - `Memory_HotLeavesOutPinned_AndSpansProjects`: 2 pinned hot memories (different projects), 1 ordinary hot, 3 warm, 1 cold, plus hot knowledge → `memory == (1, 3, 1)` for any `projectDir`.
  - `Knowledge_CountsCollectionsAndOtherColdRows`: 2 cold knowledge rows with metadata `{"type":"collection",…}` and 5 other cold knowledge rows → `(2, 5)`.
  - `Modes`: `postgres` → `memory` and `knowledge` null; `cortex` → `memory` read, `knowledge` null; `git` → both read.
  - `NoDatabase_AllNull`, `OldSchema_EachValueFailsAlone` (a database whose pins query fails still gives knowledge).
  - `ReadLeavesDatabaseUnchanged` still passes with the new values (byte-identical).
  - `ToJson_WritesNullsAndKeyOrder`; command output lines for read and unread values.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Panel"` and the Cli equivalent. Expected: FAIL (no such members).
- [ ] **Step 3: Implement.** Open the database once; each of pins, memory, knowledge in its own try so one failure drops only that value. `hot` = `Count(Hot, Memory)` − sticky memories listed with `new ListEntriesOpts { StickyOnly = true }` (no project scope). Collections as `StatusHandler` counts them (`ListByMetadata(Cold, Knowledge, {"type":"collection"})`), chunks = `Count(Cold, Knowledge)` − collections, not below 0.
- [ ] **Step 4: Run** the same filters. Expected: PASS.
- [ ] **Step 5: Commit** `feat: report memory and knowledge counts in panel status (#196)`

---

### Task 2: The sidebar's rules in `logic.js`

**Files:**
- Modify: `hooks/panel/logic.js`
- Test: `hooks/panel/logic.test.js`

**Interfaces:**
- Consumes: Task 1's JSON.
- Produces (all exported, pure; `choice` is `'sidebar'|'line'|'off'`):
  - `parseStatus(stdout)` → `{storage, pins, memory, knowledge}`, each value `null` unless every number in it is a non-negative integer.
  - `storageOf(text)` → the `storage` string of a `session_start` result text, else `null`.
  - `canDock(seen)` → true when `seen` is `{isFullscreen: true, columns}` with `columns >= 110`; `seen` may be null.
  - `paneWanted(choice, seen)` → `choice === 'sidebar' && canDock(seen)`.
  - `isBarShown(choice, isPaneShowing)` → `line`: true; `sidebar`: `!isPaneShowing`; `off`: false.
  - `hasSidebarButton(choice, seen)` → `choice === 'line' || (choice === 'sidebar' && canDock(seen))`. Asked only while the bar shows.
  - `counterOf(tool, input)` → `'searches'|'used'|'stored'|null`; `memory_feedback` counts as `used` unless `input.used === false`.
  - `countAfter(counts, tool, input, ran)` → counts with `searches`, `used`, `stored`, missing keys as 0.
  - `tasksAfter(tasks, call)` → the new list; `tasks` is `{id, subject, status}[]`; `call` is `{tool, input, ran, isSubagent}`.
  - `tasksText(tasks)` → `tasks <done>/<total>` or `null` when empty.
  - `barText({engine, status, counts, tasks})` → Part 1's text, with `tasksText` appended after `stored` when not null.
  - `agoText(at, now)` → `checked <n>m ago` in whole minutes (`checked 0m ago` under one).
  - `sidebarModel({engine, status, storage, at, now, counts, tasks})` → `{statusLine: {text, checked|null}, sections: [{key, title, note|null, rows: string[], button: 'compact'|'clear'|null}]}`, keys in the order `session`, `memory`, `pins`, `knowledge`, `tasks`.
  - `cardText(storage)` → the card's paragraphs, with ` on this machine` only when `storage === 'sqlite'`.

Exact strings (the mockup's):
- Status line: `● ready · <storage>` (session storage, else `status.storage`; without either `● ready`); `engine not installed yet` (engine `missing`); `status unavailable` (`failed`); `checking` (`pending`). `checked` only when ready.
- `session`, title `THIS SESSION`: rows `searches <n>   used <n>`, `stored <n>`.
- `memory`, `MEMORY`: `<h> hot · <w> warm · <c> cold`; button `compact` when `h > 0`.
- `pins`, `PINS`, note the count: `~<t> tokens each injection` (count 0: no row).
- `knowledge`, `KNOWLEDGE`: `<n> collections · <m> chunks`, `1 collection`/`1 chunk` singular, thousands separated by `,`.
- `tasks`, `TASKS`, note `<done> of <total>`: one row per task `<mark> <subject>`, marks `✓` completed, `●` in progress, `○` pending; button `clear`; absent when there are no tasks.
- A section whose value is null is absent; `session` is always present.
- Card: `total-recall is on`; `It remembers corrections you make and recalls them later[, on this machine].`; `This panel shows it working.`

- [ ] **Step 1: Failing tests** in `logic.test.js`, one `test` per export above, asserting the exact strings, and:
  - `tasksAfter`: `TaskCreate` with `ran.result.task.id` adds `{id, subject: input.subject, status: 'pending'}`; `TaskUpdate` sets `status` and `subject` of the named task; status `deleted` removes it; an unknown id, a denied or `isError` call, a `TaskUpdate` whose `ran.result.success === false`, and a result without an id change nothing; `TodoWrite` replaces the list from `input.todos` (`content` → subject); a subagent's `TaskCreate` and `TodoWrite` are ignored, its `TaskUpdate` of a listed task applies.
  - Old values: `countAfter({searches: 2, stored: 1}, …)` gives `used: 0`; `sidebarModel` with a status lacking `memory` has no `memory` section and no `undefined`.
- [ ] **Step 2: Run** `node --test hooks/panel/logic.test.js`. Expected: FAIL.
- [ ] **Step 3: Implement** in `logic.js`. `counterOf` and `countAfter` change signature: update `register.tsx` call sites so the module still loads.
- [ ] **Step 4: Run** `node --test hooks/panel/logic.test.js && npm run test:shim`, then on a copy `claude plugin test`. Expected: PASS.
- [ ] **Step 5: Commit** `feat: add the sidebar's rules to the panel logic (#196)`

---

### Task 3: Docking the pane

**Files:**
- Modify: `hooks/panel/register.tsx`, `types/index.d.ts`
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: `canDock`, `paneWanted`, `isBarShown`, `hasSidebarButton`, `barText`.
- Produces: pane id `total-recall`, title `total-recall`, `columns: 34`; top-level functions `isDocked($)` (our pane in `$.ui.panes()` with `isPlaced` true), `autoOpen($)` and `askedOpen($)`. No new `$.state` key. Task 4 fills the pane's body; here it is the header (`Bar`, `Hide`) and the status line's text.

**Drawing never writes.** `$.state.set` is refused while a `ui.render` hook draws. So:
- What a drawing learns lives in module variables: `seen` (`{isFullscreen, columns}` or null), `failedAt` (the width an open failed at, or null) and `isOpening`. A reload draws again and records them again.
- Whether the sidebar is showing is never stored: each `AbovePrompt` drawing asks `isDocked($)`.
- A write or a close that a drawing calls for runs outside it, through `$.clock.after(0, …)`.
- After an open resolves or fails, and after `ui.close`, `$.ui.invalidate('ui.render')` redraws; a width change redraws by itself.

Rules (spec "Which view shows"):
- `seen` is taken from `e.viewport` of the `AbovePrompt` drawing **only while `isDocked` is false**, and from `e.presentation` of the command.
- `autoOpen`: when `paneWanted(choice, seen)`, no pane of ours is listed, `isOpening` is false and `failedAt` is not `seen.columns`, call `$.ui.open` unasked. `isOpening` is taken before the first `await`. The drawing does not await it.
- When an unasked open resolves, read the choice again and close the pane if it is no longer `sidebar` (a `Hide` or a command may land while the open is pending). The minute timer (Task 4) is also started, if none runs, by any drawing that finds the pane docked, because a reload stops timers and keeps the pane.
- A rejected or thrown open sets `failedAt` to the width: no retry until the width changes or the person asks. A `{isPlaced:false}` result leaves the pane listed, so nothing retries.
- A `Pane` drawing with `placement` `inline` draws an empty box and closes the pane outside the drawing (choice unchanged).
- `ui.close` with `origin.kind` `person` saves the choice `line`; any other origin changes no choice.
- `off` / `line` close the pane if listed.
- `askedOpen` (command `sidebar`, bar button): save `sidebar`, clear `failedAt`, and when `canDock` call `$.ui.open` even if a pane is already listed (a waiting one is placed by the asked open); else answer (command) or `$.ui.toast` (button) `The sidebar needs the fullscreen layout and at least 110 columns.` Command answers: `Showing the sidebar.`, `Showing the line bar.`, `The panel is off.`
- A sidebar behind another pane's tab (`isShown` false, `isPlaced` true) counts as docked: no bar.
- Non-interactive: no open, no close, no store.

- [ ] **Step 1: Failing tests** in `register.test.ts` (extend `world` with `ui.open`, `ui.close`, `ui.panes`, `ui.toast` recorders):
  - `a wide fullscreen drawing opens the pane once and the bar leaves when it is placed`
  - `two drawings before the open resolves open one pane`
  - `the main screen, or under 110 columns, never opens a pane`
  - `a pane that waits for width leaves the bar, with a Sidebar button that opens it`
  - `a drawing while docked, reporting a narrow transcript, closes nothing`
  - `after a clear with the pane docked the bar stays away; a waiting pane that becomes placed takes the bar away`
  - `a sidebar behind another pane's tab counts as docked`
  - `a pane seated inline draws nothing and is closed, the choice kept`
  - `the pane header's Bar and Hide follow the choice`
  - `the close mark saves line; the mod's own close saves nothing`
  - `off and line close the pane; sidebar on the main screen says why it cannot dock`
  - `a failing open leaves the bar, is tried once across several drawings, and again after a width change`
  - `no drawing writes state` (the world's `state.set` recorder stays empty across drawings)
  - the non-interactive test extended: no open.
  - Update Part 1's expectations for the changed command answers.
- [ ] **Step 2: Run** on a fresh copy: `d=$(mktemp -d)/p && node scripts/panel-mod-copy.js "$d" && claude plugin test "$d"`. Expected: the new tests FAIL.
- [ ] **Step 3: Implement** in `register.tsx` and `types/index.d.ts`.
- [ ] **Step 4: Run** `claude plugin validate "$d"`, `claude plugin test "$d"` on a fresh copy and `npm run test:shim`. Expected: PASS.
- [ ] **Step 5: Commit** `feat: dock the panel's sidebar when the terminal has room (#196)`

---

### Task 4: The sidebar's content, buttons and card

**Files:**
- Modify: `hooks/panel/register.tsx`, `types/index.d.ts`
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: `sidebarModel`, `cardText`, `storageOf`, `counterOf`, `countAfter`, `tasksAfter`, `tasksText`; Task 3's pane.
- Produces: `$.state` keys `tasks` (`{id, subject, status}[]`) and `storage` (`string|null`); module variables `isCardUp` and the minute timer; `$.store` key `cardSeen`.

Rules (spec "The sidebar"):
- Layout: header row (`Button` `Bar`, `Button` `Hide`) and status line stay; sections in one `Box overflowY="scroll"` beneath. Section title, note right-aligned, rows with `wrap="truncate-end"`, then its button. A blank line between sections.
- `tool.call`: counters as before plus `used`; task calls folded with `isSubagent: e.agentId !== undefined`; a successful main-loop `session_start` under either tool prefix sets `storage` from `ran.text`. The result is returned unchanged, and nothing but `next(e)` is awaited before it except the state updates.
- `Compact` submits, once per press, `Compact the total-recall hot tier: run /total-recall:commands compact.` through `$.prompt.submit`, not awaited by the press.
- `Clear` empties `tasks`.
- `/clear` and `/resume` empty `tasks` and `storage` with the counts.
- `checked <n>m ago` is redrawn once a minute: `$.clock.every(60000, …)`, started by `autoOpen` / `askedOpen` (not by a drawing), at most one, whose tick invalidates and cancels itself once no pane of ours is listed.
- First dock ever: before opening, `autoOpen` / `askedOpen` read `$.store` `cardSeen` and set `isCardUp` when unset. The first `Pane` drawing seated `dock` with `isCardUp` marks `cardSeen` outside the drawing (`$.clock.after(0, …)`), so a pane the engine places later is counted too. While `isCardUp`, the pane draws only the card with `Got it` and `Bar`; either press clears it and invalidates, and `Bar` saves the choice `line`.
- The bar's line includes `tasksText`.
- `/total-recall-panel status` prints the engine's summary unchanged.

- [ ] **Step 1: Failing tests**:
  - `the pane draws the status line and the five sections from an engine answer`
  - `a value the engine could not read leaves its section out`
  - `engine missing and failed say so; before an answer it reads checking`
  - `session_start's storage wins over the configured mode`
  - `task calls build the list, a subagent adds none, Clear empties it, and the bar counts it`
  - `memory_feedback counts as used unless used is false`
  - `Compact shows only with hot memories and submits the fixed prompt once`
  - `clear and resume empty tasks, counts and storage and keep the pane`
  - `the first dock shows the card once; Got it shows the sections; Bar saves line; a later session shows none`
  - `a waiting pane that is placed later still shows the card and marks it`
  - `the card names this machine only for sqlite`
  - `the checked line advances with the clock, one timer, cancelled when the pane closes`
  - `a tool result of an unexpected shape changes nothing and is returned unchanged`
- [ ] **Step 2: Run** `claude plugin test` on a fresh copy. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** validate, `claude plugin test` on a fresh copy, `npm run test:shim`. Expected: PASS.
- [ ] **Step 5: Commit** `feat: show the session, memory, knowledge and tasks in the sidebar (#196)`

---

### Task 5: Live check and contributor notes

**Files:**
- Modify: `AGENTS.md` (the panel rows in "WHERE TO LOOK")

- [ ] **Step 1: Publish** the AOT engine into a fresh copy's `binaries/osx-arm64/` (`dotnet publish … -c Release -r osx-arm64 -p:PublishAot=true -o <copy>/binaries/osx-arm64`). Expected: no new trim or AOT warnings.
- [ ] **Step 2: Live check** in `tmux` with `CLAUDE_CODE_NO_FLICKER=1`, a scratch `TOTAL_RECALL_HOME` and `--plugin-dir <copy>`: 160 columns (card, then sections), 125 (bar with `Sidebar`, then docked), 100 (bar), widening again, the normal layout, the close mark, `Bar`/`Hide`/`Sidebar`, `Compact`, tasks and `Clear`, `/clear`, `/resume`, a second session (no card, choice kept). Also whether a subagent's task ids are the main loop's, with a subagent that has `TaskUpdate` (a `fork`): if they differ, ignore every subagent call, drop that test and record that the spec's deviation is dropped; if it cannot be driven, keep the rule (the API types say a subagent writes the session's task list) and list it as a check for the person. What cannot be driven is written down as a check for the person.
- [ ] **Step 3: `AGENTS.md`**: the sidebar, the two new status values, and the observed facts a later part needs (transcript width while docked; `$` only to top-level functions).
- [ ] **Step 4: Commit** `docs: note the panel's sidebar (#196)`

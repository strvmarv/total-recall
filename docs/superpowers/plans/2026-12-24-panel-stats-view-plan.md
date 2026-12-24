# Panel Stats View Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A third desktop panel view, `Stats`, with token use, recall use, tier counts and near-duplicates that can be opened and forgotten.

**Architecture:** Two additive engine fields give the panel what the reports lack. The panel's pure rules for the view go in a new `stats-logic.js`; its state sits with the `now` atom in `now.ts`, so `Now`'s open-row and two-press `Forget` serve duplicates too; `stats-draw.tsx` draws it.

**Tech Stack:** C# (.NET 10 NativeAOT), Claude Code mod (TSX + plain ESM), node:test, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-24-panel-stats-view-design.md` (read-only; never edit it)

## Global Constraints

- Desktop surface only. The terminal's tree is byte-identical to before.
- A figure nothing counted is left out: no zero, percentage or dash stands in for it.
- Memory text and previews are plain text, control characters other than newline and tab removed, never logged.
- No mod element or prop newer than the oldest build the panel supports, unless guarded (`isScrolling`, `isDrawingBars` as `drawNow` does).
- Engine changes only add fields. No format strings in F#; C# JSON goes through the source-generated `JsonContext`.
- `$.state` atoms are read and written only in the file that declares them; `$` is passed only to top-level functions of the mod's own files; `$.state` is never written while drawing.
- Commits carry no AI attribution and no co-author trailer.

## Review Focus

- A reset (`/clear`, `/resume`, reload) while a scan is out: a later press must start a new scan, and the late answer must not refill the view.
- A `memory_delete` by the assistant of a listed duplicate: it leaves its group and a group of one is not drawn.
- An eval report with events but `scoredEvents` 0: no percentage.
- A scan answer with no `scannedMemories` (an older engine): `could not look for duplicates`, never "none found".
- Two quick presses of `Look for duplicates`: one `insights` call.

---

### Task 1: The reports say what they counted

**Files:**
- Modify: `src/TotalRecall.Server/JsonContext.cs` (`EvalReportResultDto`, `InsightsResultDto`)
- Modify: `src/TotalRecall.Server/Handlers/EvalReportHandler.cs`, `InsightsHandler.cs`
- Modify: `src/TotalRecall.Server/ToolRegistry.cs:84-89`, `catalog.json`
- Test: `tests/TotalRecall.Server.Tests/EvalReportHandlerTests.cs`, `InsightsHandlerTests.cs`, `DumpCatalogTests.cs:55`, `McpServerTests.cs:208`, `bin/shim/catalog.test.js` (add `'insights'` to `LARGE_ANSWER_TOOLS`)

**Interfaces:**
- Produces: `eval_report` JSON gains `scoredEvents: int` (`MetricsReport.ScoredEvents`).
- Produces: `insights` JSON gains `scannedMemories: int` (live-set entries re-embedded or listed, also when fewer than 2) and `scannableMemories: int` (`Count(Tier.Hot, ContentType.Memory) + Count(Tier.Warm, ContentType.Memory)`).
- Produces: `insights` is listed with `_meta["anthropic/maxResultSizeChars"] = 500000`.

- [ ] **Step 1: Write the failing tests**, using each file's existing fixtures:
  - eval report: one event marked used and one un-marked event timestamped now gives `totalEvents == 2`, `scoredEvents == 1`, `hitRate == 1.0`; no events gives `scoredEvents == 0`.
  - insights: 3 hot/warm memories with `limit: 2` gives `scannedMemories == 2`, `scannableMemories == 3`; 1 memory gives `1`/`1` with no groups; cold memories are in neither count.
  - catalog and server tools list: `insights` carries the mark, like `memory_get`.
- [ ] **Step 2:** `dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj` — the new tests FAIL.
- [ ] **Step 3: Implement.** Add the record members, pass them in the handlers, add `"insights"` to the name pattern in `ToolRegistry.ListTools` and extend its comment, then regenerate the catalog: `dotnet run --project src/TotalRecall.Host -- dump-catalog > catalog.json`.
- [ ] **Step 4:** the same test command PASSES, and `dotnet run --project src/TotalRecall.Host -- dump-catalog | diff -u catalog.json -` is empty, and `npm run test:shim` PASSES.
- [ ] **Step 5: Commit** `feat: eval_report and insights say how much they counted`

### Task 2: The Stats view's pure rules

**Files:**
- Create: `hooks/panel/stats-logic.js`, `hooks/panel/stats-logic.test.js`
- Modify: `hooks/panel/now-logic.js` (and its test), `types/index.d.ts`
- Modify: `scripts/run-shim-tests.js` only if `SHIM_TEST_TARGETS` does not already match the new test file

**Interfaces:**
- Consumes: Task 1's three fields. `formatCount`, `syncAgeText`, `cutToWidth`, `jsonObject` from `logic.js`; `textOfAnswer`, `isFallbackStore`, `confirmLabel` from `now-logic.js`; the row shape `PanelRow`.
- Produces, in `types/index.d.ts`:
  - `PanelNow.view: 'overview' | 'now' | 'stats'`; `PanelNow.recall: PanelRecall | null`
  - a second state value, key `dups`: `PanelDups | null`, apart from `now` because one `$.state` value holds at most 100,000 characters
  - `PanelRecall = { state: 'ready'; scored: number; hitRate: number } | { state: 'failed' | 'unavailable' }`
  - `PanelDups = { state: 'scanning' } | { state: 'ready'; at: number; scanned: number; scannable: number; groups: PanelRow[][] } | { state: 'failed' | 'unavailable' }`
  - `ListKey` gains `'duplicates'`
- Produces, in `stats-logic.js`:
  - `readRecall(answer): PanelRecall` — `ready` only with a numeric `scoredEvents` and `hitRate`, else `failed`
  - `readScan(answer, at): PanelDups` — `ready` only with numeric `scannedMemories`, `scannableMemories` and a readable `nearDuplicates`; a member with no valid id or preview makes the whole answer `failed`; rows are `{ id, type: 'memory', project: null, preview, isRemote: false }`
  - `GROUPS_MAX = 10`, `MEMBERS_MAX = 5`
  - `statsModel({ now, dups, open, gone, width, storage, hasStatus, sync, tokens, memory, reembed, at }): StatsModel`
  - `StatsModel = { tokens: string[] | null; recall: string | null; memory: string | null; dups: { button: boolean; notices: string[]; groups: { rows: <the row model of now-logic's nowModel, plus isPinned: boolean>[]; more: string | null }[]; more: string | null } }` (`at` is the time now in ms; `recall` null means not read yet, drawn as `reading…`)
- Produces, in `now-logic.js`: `EMPTY_NOW` with `recall: null`; `withoutDup(dups, id)` and `withDupText(dups, id, content)` do for `PanelDups` what `withoutId` and `withText` do, returning it unchanged when the id is not listed; `rowOf(id, type, content, project)` and `labelWidthOf(width)` (the label width `nowModel` computes) are exported and reused by `stats-logic.js`; the row-open model (`meta`, `text`, `notice`, `buttons`, `confirmLabel`) is an exported `openModel(open, pins, store)`, where `buttons` for list `duplicates` is only `forget` or `confirm`.

**Exact copy and rules** (spec, "What the person sees" and "Where it is not available"):
- tokens rows: labels `today`, `7 days`, `30 days` padded to 8 as `logic.js` `tokenRows`; an uncounted side is omitted (`today   12k in`); a window with neither has no row; no rows or `tokens` null gives `null`.
- recall: `used in 40% of 30 searches` (rounded percent, `1 search` singular); `scored` 0 gives `no scored searches in the last 7 days`; `failed` gives `could not read the recall figures`; `unavailable`, storage `postgres` or a fallback storage gives `not available here`.
- memory: `4 hot · 131 warm · 14189 cold`; `memory` null gives `null`.
- dups: storage `postgres` or fallback: notice `not available here`, no button. State `unavailable` (a lost server or a missing tool): the same notice, with the button, for a retry. `reembed === true`: notice `not available until stored memories are re-embedded`, no button, no groups. `reembed === null` draws the button. `scanning`: notice `looking…`, no button. `failed`: `could not look for duplicates`, button.
- ready notices, in order: `checked 3 hot and warm memories` or, when `scannable > scanned`, `checked 200 of 512 hot and warm memories`, followed by ` · just now` under a minute, else ` · <syncAgeText> ago` (`2h ago`); `none found among those checked` with no group of 2 or more; `looked for within each tier: a hot copy and a warm copy are not grouped`; `pins are not marked` when `pins?.state !== 'ready'`; `no longer stored` when `gone === 'duplicates'`.
- groups with fewer than 2 members are not drawn; at most 10 groups and 5 members, each excess as `+<n> not shown`.

- [ ] **Step 1: Write failing tests** in `stats-logic.test.js`, one per rule above, plus: `readScan` of an answer without `scannedMemories` is `failed`; `readRecall` with `scoredEvents: 0, totalEvents: 4` is `ready` with `scored: 0` and its model text has no `%`; `withoutDup` on a 2-member group leaves a model with no groups; a preview holding `\u0007` is drawn without it; `openModel` for `duplicates` never offers `pin`/`unpin`.
- [ ] **Step 2:** `node --test hooks/panel/stats-logic.test.js hooks/panel/now-logic.test.js` — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4:** `npm run test:shim` PASSES.
- [ ] **Step 5: Commit** `feat: the panel's rules for a Stats view`

### Task 3: The view, its calls and its docs

**Files:**
- Create: `hooks/panel/stats-draw.tsx`
- Modify: `hooks/panel/now.ts`, `hooks/panel/register.tsx`, `hooks/panel/draw.tsx`, `hooks/panel/now-draw.tsx` (share the row drawing), `docs/panel.md`, `AGENTS.md` (the panel row)
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: Task 2's `readRecall`, `readScan`, `statsModel`, `openModel`, `StatsModel`, types.
- Produces, in `now.ts`: `refreshRecall($, storage): Promise<void>` (calls `eval_report` `{ days: 7 }`; no call unless the view is `stats`, the pane is placed and the storage is neither `postgres` nor a fallback); `scan($, storage): Promise<void>` (calls `insights` `{}`; one at a time; a reset gives it up and drops its answer); `statsDrawing($, width, store & { tokens, memory, reembed })`.
- `recordCall` is pure and sees `now` alone, so `recordNow` also applies `withoutDup` (a `memory_delete` answered with a boolean `deleted`) or `withDupText` (a `memory_update` answered `updated: true` with string content) to the `dups` atom; `register.test.ts` has a case where the assistant's `memory_delete` of a listed duplicate removes its group.
- Call failure mapping: `callServer` throws → `{ state: 'unavailable' }`; `isError` or unreadable → `{ state: 'failed' }`.
- `payPins` reads the pinned list when the view is `now`, or is `stats` with `dups.state === 'ready'`; a finished scan calls `owePins()` then `refreshPins`.
- `resetNow` also gives up the scan. The `dups` atom (`{ plugin: 'total-recall', key: 'dups' }`) is declared, read and written in `now.ts`, registered in `types/index.d.ts` beside `now`, emptied by `resetNow`, and updated wherever `withoutId`/`withText` run. `rowsOf` for `duplicates` is `dups.groups.flat()` when ready, else `null`, and `closeLost` covers it.
- `scan` calls `closeRow()` (which drops the confirm and `gone`) when `open?.list === 'duplicates'` or `gone === 'duplicates'`, before it writes `scanning`.
- In `register.tsx`: a `Stats` tab after `Now` (`VIEWS` in `draw.tsx`, `SidebarViews.current`/`press`); `pressView('stats')` shows it, calls `forceRead($)` and `refreshRecall`, and with a ready scan result calls `owePins()` and `readPinned($)`; `refreshRecall` also runs after a main-loop `turn.complete` and in `tickMinute`, beside `readPinned`; the scan button starts `scan` from `$.clock.after(0, …)`.
- `drawStats({ Box, Button, Text }, model: StatsModel, press: { scan(), row(list, id), act(name, id) }, { isScrolling, isStyled, isLined, width })`: headings `TOKENS USED`, `RECALL, LAST 7 DAYS`, `MEMORY`, `NEAR-DUPLICATES`, ruled and inset as `drawNow`; the scan button is `Look for duplicates`; a member row carries `pinned` below it like `Now`'s project line.

- [ ] **Step 1: Write failing tests** in `register.test.ts`, with the file's existing server mocks: the desktop has a `Stats` tab and the terminal tree is unchanged; opening it calls `eval_report` once with `{days:7}` and draws `used in …%`; `insights` is not called until the button; two presses make one call; the result lists rows, and a row opens with `memory_get` to `Forget` / `Confirm forget` and deletes on the second press after 500 ms, after which its group is gone; `/clear` during a scan leaves a fresh button and ignores the late answer; `postgres` and `(cortex failed)` draw no button and call neither tool; `reembed: true` draws no button; no `eval_report` call while the view is `overview` or `now`.
- [ ] **Step 2:** `node scripts/panel-mod-copy.js <empty dir outside the repo>` then `claude plugin test <dir>` — the new tests FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4:** copy again, `claude plugin validate <dir>` and `claude plugin test <dir>` PASS; `npm run test:shim` PASSES.
- [ ] **Step 5: Docs.** `docs/panel.md`: a `Stats` section (the four blocks, the 200 cap, within-tier grouping, the wait it causes other calls, that a remote embedding provider receives the memory texts, where it is not available); its text about the two tabs now says three, and "What it runs" lists `eval_report` and `insights`. `AGENTS.md`: the line near the top saying which tools alone carry the result-size mark adds `insights`; the panel row names the three views, the `dups` state value, `stats-logic.js`, `stats-draw.tsx` and the new report fields.
- [ ] **Step 6: Commit** `feat: show usage and duplicates in the desktop panel`

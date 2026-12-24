# The Panel's Now View Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** In the desktop sidebar a person sees which memories the session recalled, stored and has pinned, reads any of them in full, and pins, unpins or forgets them there.

**Architecture:** The panel's `tool.call` hook records rows into one new `$.state` value, `now`. Pure rules live in a new `now-logic.js`, everything that calls the server or holds the open row in a new `now.ts`, the drawing in a new `now-draw.tsx`; `register.tsx` only wires them. The panel reaches the session's own server with `$.mcp.call`. `memory_get` gains the result-size mark in the engine so that a long memory arrives whole.

**Tech Stack:** Claude Code mod API (TSX, TypeScript), plain JavaScript logic with `node:test`, `claude plugin test`; .NET 10 (C#), xUnit.

**Spec:** `docs/superpowers/specs/2026-12-23-panel-now-view-design.md` (read it first; it is read-only). Parent: `docs/superpowers/specs/2026-12-23-desktop-panel-views-design.md`, "Shared decisions".

## Global Constraints

- The view buttons and `Now` are drawn only where `e.surface === 'desktop'` and the placement is not `widget`. The terminal's tree stays exactly as it is, also with a desktop attached to the same session.
- Caps: 20 rows a list; pinned pages of `limit: 20`, read up to 200.
- Exact words: `Overview`, `Now`, `Pin`, `Unpin`, `Forget`, `Confirm forget`, `Confirm forget on every machine`, `too long to pin`, `could not pin`, `could not unpin`, `could not forget`, `no longer stored`, `could not show this memory`.
- Memory text is drawn in a plain `Text` or a `Button` label only, and is never logged. A failed call logs its tool name and nothing else.
- No call is made from drawing. No button submits a prompt. No new view adds anything to the model's context.
- Element props: only those `draw.tsx` already uses. No `plain`, `variant`, `maxLines`, `weight` or `size`: the oldest mod builds may refuse them, and a refused prop empties the pane.
- Mod loader rules: `$` is passed only to functions declared at the top level of a module file or imported from the mod's own files. An `atom` can be read or updated only in the file that declares it as a `const` (one imported from another file is refused at load), so the `now` atom is touched in `now.ts` alone. Each state key must be declared in `types/index.d.ts`. A `$.state` value holds at most 100,000 characters.
- `$.mcp.call(server, tool, args)` resolves `{ content, isError }` and rejects when the server or tool cannot be reached or a hook refuses.
- Node tests run on Node 20 without dependencies. No test reads the real `~/.claude` or `~/.total-recall`, or waits on real time.
- Commit messages carry no AI attribution and no co-author trailer. No version bump, no `CHANGELOG.md` edit.

**The mod test run**, used by every task from 2 on (called MODTEST below); the copy must be new each time:

```bash
d=$(mktemp -d)/p && node scripts/panel-mod-copy.js "$d" && claude plugin validate "$d" && claude plugin test "$d"
```

Expected on success: `Validation passed` (the existing icon and `bin/` warnings are fine), and `0 fail`.

## Review Focus

1. A double-click on `Forget`: the second press lands on the button as it was drawn, so nothing is deleted (Task 5).
2. The server answers `{"status":"not_ready",...}` without an error while the engine is still installing: a pin or a delete is not taken as done, and a recall adds no row (Tasks 2 and 5).
3. A memory of blank or invisible characters: its row still has a label, because an empty button would empty the whole pane (Task 2).
4. The assistant changes the memory that is open: the row closes, so nobody forgets a text they have not read (Task 3).
5. An answer that arrives after `/clear`, or after another row was opened, changes nothing (Tasks 3 and 4).

## File Structure

| File | Responsibility |
|---|---|
| `hooks/panel/now-logic.js` (new) | Pure: reading each tool's result, list order and caps, what the view draws |
| `hooks/panel/now-logic.test.js` (new) | Its Node tests (`hooks/panel/` is already in `SHIM_TEST_TARGETS`) |
| `hooks/panel/pane.ts` (new) | `PANE`, `ourPane`, `isDocked`, `logError`, moved unchanged from `register.tsx` so that both files can use them |
| `hooks/panel/now.ts` (new) | The `now` atom, the open row, the server calls |
| `hooks/panel/now-draw.tsx` (new) | Draws the model; touches no mod API |
| `hooks/panel/draw.tsx`, `register.tsx` | The view buttons and the wiring |

---

### Task 1: `memory_get` declares the large result limit

**Files:**
- Modify: `src/TotalRecall.Server/ToolRegistry.cs` (the comment and field at 33-37, `ListTools`), `catalog.json`, `AGENTS.md` (the sentence "`session_start` and `session_refresh` alone carry `_meta`...")
- Test: `tests/TotalRecall.Server.Tests/McpServerTests.cs`, `tests/TotalRecall.Server.Tests/DumpCatalogTests.cs`, `bin/shim/catalog.test.js`

**Interfaces:**
- Produces: `tools/list` and `catalog.json` carry `"_meta":{"anthropic/maxResultSizeChars":500000}` on `memory_get` too, and on no fourth tool.

- [ ] **Step 1: Change the three tests.** Each now expects the mark on exactly `session_start`, `session_refresh` and `memory_get`:
  - `McpServerTests`: rename to `ToolsList_DeclaresTheResultLimitOnTheLargeAnswerToolsOnly`; register `memory_get` as a fourth inline handler; `Assert.Equal(4, tools.GetArrayLength())`; `session_end` still has no `_meta`.
  - `DumpCatalogTests`: rename to `LocalCatalog_DeclaresTheResultLimitOnTheLargeAnswerToolsOnly`; `Assert.Equal(3, limited)`.
  - `catalog.test.js`: rename the constant to `LARGE_ANSWER_TOOLS = ['session_start', 'session_refresh', 'memory_get']` and the test title to match.
- [ ] **Step 2: Run them and see them fail**

```bash
npm ci --ignore-scripts
[ -f models/bge-small-en-v1.5/model.onnx ] || sh scripts/fetch-bge-small.sh
dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~DeclaresTheResultLimit"
node --test bin/shim/catalog.test.js
```

Expected: both C# tests and the Node test fail on `memory_get`.
- [ ] **Step 3: Implement.** Add `memory_get` to the pattern in `ListTools`, rename the field `LargeAnswerMeta`, and have the comment say why `memory_get` is there: the panel shows one memory whole, and one set aside in a file could not be shown. Regenerate the catalog, building first so that build output does not leak into it:

```bash
dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj --configuration Release -nologo -v q
dotnet run --project src/TotalRecall.Host --configuration Release --no-build -- dump-catalog > catalog.json
git diff --stat catalog.json
```

Expected: only the `memory_get` entry of `catalog.json` changed.
- [ ] **Step 4: Run the commands of Step 2 again.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(server): memory_get returns a long memory whole in Claude Code`

---

### Task 2: The view's rules, as pure logic

**Files:**
- Create: `hooks/panel/now-logic.js`, `hooks/panel/now-logic.test.js`
- Modify: `hooks/panel/logic.js` (export the existing `TOOL_PREFIXES`, `failed`, `isObject`, `jsonObject`, `textOf`, `plainTitle`; change nothing else), `types/index.d.ts`

**Interfaces:**
- Produces, in `types/index.d.ts`:

```ts
export type PanelRow = { id: string; type: 'memory' | 'knowledge'; project: string | null; preview: string; isRemote: boolean }
/** At most 20 rows, newest first, and the ids of the ones pushed out (rows and older together at most 200). */
export type PanelRows = { rows: PanelRow[]; older: string[] }
/** Null in `PanelNow` until it was read. `ids` holds every pin read, at most 200; `rows` the first 20. */
export type PanelPins =
  | { state: 'ready'; rows: PanelRow[]; ids: string[] }
  | { state: 'failed' | 'unavailable' }
export type PanelNow = { view: 'overview' | 'now'; recalled: PanelRows; stored: PanelRows; pins: PanelPins | null }
export type ListKey = 'recalled' | 'stored' | 'pinned'
/** The open row. `notice` is a line under its text or, in state 'message', in the text's place. */
export type OpenRow = {
  list: ListKey; id: string; state: 'reading' | 'shown' | 'message'
  type: 'memory' | 'knowledge'; project: string | null; text: string; notice: string | null; isConfirming: boolean
}
```

  and `now: PanelNow` under `PluginState['total-recall']`.
- Produces, exported from `now-logic.js`:

```js
EMPTY_NOW                                  // view 'overview', both lists empty, pins null
PAGE = 20; PINS_MAX = 200; TEXT_MAX = 90000
serverNameOf(tool)                         // 'plugin:total-recall:total-recall' | 'total-recall' | null, by the tool-name prefix
recordCall(now, tool, input, ran)          // PanelNow; the same object when nothing changed
withoutId(now, id)                         // PanelNow with the id gone from both lists, their `older`, and pins
changesPins(tool, input, ran)              // boolean: re-read the pinned list at the turn's end
textOfAnswer(answer)                       // the joined text blocks of a $.mcp.call answer, or null when isError
readEntry(answer, id)                      // {kind:'gone'} | {kind:'unreadable'} | {kind:'entry', type, project, text}
readPinsPage(answer)                       // PanelRow[] | null
pinsOf(pages)                              // the ready PanelPins of PanelRow[][]: ids once each, at most 200
isDone(tool, answer)                       // memory_pin / memory_unpin: `success === true`
readDeleted(answer)                        // true | false | null (not an answer of memory_delete)
pinNotice(answer)                          // 'too long to pin' | 'could not pin'
isFallbackStore(storage)                   // the name ends with ' failed)'
confirmLabel({ hasStatus, storage, sync }) // 'Confirm forget' | 'Confirm forget on every machine'
nowModel({ now, open, gone, width, storage, hasStatus, sync })  // NowModel; `gone` is a ListKey or null

// NowModel = { lists: { key: ListKey, title: string, notice: string | null,
//   rows: { key: string, id: string, label: string, open: null | {
//     meta: string | null, text: string | null, notice: string | null,
//     buttons: ('pin' | 'unpin' | 'forget' | 'confirm')[], confirmLabel: string } }[],
//   more: string | null }[] }
```

Decisions the tests pin down:
- **Rows.** An entry counts only with an `id` that is a string of 1 to 128 characters without control characters, a type of `memory` or `knowledge`, and string text. `preview` is `plainTitle` of the first 1,000 characters, cut with `cutToWidth` to 200 columns; an empty one becomes `(no text)`. `project` is a non-empty string or null.
- **Remote.** `isRemote` is true for a `kb_search` result whose `created_at` is 0: only the engine's cortex path writes that. A local result, and one of `sqlite (cortex failed)`, has a real time.
- **`recordCall`.** Both tool prefixes. A denied, errored or unreadable answer returns `now` itself. `memory_search` and `kb_search` read `results[].entry` and `results[].content_type`; `memory_get` reads `{content_type, entry}`; `memory_store` takes the id from the answer and `content`, `project`, `contentType` (default `memory`) from the call; `memory_extract` reads `entries[].{id, content}` as memories. New rows go on top in the answer's order; an id already there moves. A `memory_delete` whose answer has a boolean `deleted` applies `withoutId`.
- **`changesPins`** is `movesMemories(tool, ran)`, or a successful `memory_update`, or a successful `memory_store` with `pinned === true`. Leave `MOVING_TOOLS` alone: it also drives the status read.
- **`readEntry`.** The text `null` is `gone`. Anything that is not the asked entry is `unreadable`, and so is a text over `TEXT_MAX` characters: Claude Code draws only the first 100,000 characters of a tree, so a longer one could not be read whole. From `text` every control character but `\n` and `\t` is removed.
- **`confirmLabel`** is the long one when `!hasStatus`, `storage` is null or `cortex`, `sync?.joined === true`, or `storage === 'git'` and `sync` is null.
- **`nowModel`.** Titles `RECALLED THIS SESSION`, `STORED THIS SESSION`, `PINNED`. A row's key is `row:<list>:<id>`; its label is the preview, for pinned `<project or global> · <preview>`, cut to `Math.max(10, width - 4)` columns. `notice` of an empty list: `nothing recalled yet`, `nothing stored yet`, `nothing pinned`; of pins null `reading…`, failed `the pinned list could not be read`, unavailable `the pinned list is not available here`; in a fallback store `the pinned list and actions are not available`, whatever pins holds, and no pinned rows. `gone === key` puts `no longer stored` first, joined to another notice with ` · `. `more` is null up to 20, else `+<n> not shown`, and at 200 ids `20 of 200 or more shown`.
- **An open row** has `meta` `<type>` or `<type> · <project>`. State `reading` draws the notice `reading…`. Buttons are there only in state `shown`, for a memory, outside a fallback store: `unpin` or `pin` by `pins.ids` and only when pins are `ready`, then `forget`, or `confirm` while `isConfirming`.

- [ ] **Step 1: Write the failing tests** in `now-logic.test.js`, one per decision above, with real answer shapes. Among them:

```js
test('results go on top in their order, an id already listed moves, and 20 are kept', () => {
  let now = recordCall(EMPTY_NOW, `${PLUGIN}memory_search`, { query: 'q' }, answered(search(['a', 'b'])));
  now = recordCall(now, `${STANDALONE}memory_search`, { query: 'q' }, answered(search(['c', 'b'])));
  assert.deepEqual(now.recalled.rows.map((one) => one.id), ['c', 'b', 'a']);
  const ids = Array.from({ length: 25 }, (_, i) => `m${i}`);
  now = recordCall(EMPTY_NOW, `${PLUGIN}memory_search`, {}, answered(search(ids)));
  assert.equal(now.recalled.rows.length, 20);
  assert.deepEqual(now.recalled.older, ids.slice(20));
});

test('an answer that is not one adds nothing', () => {
  for (const text of ['{"status":"not_ready","phase":"provisioning"}', 'Cortex is unreachable.', 'null', '[]',
    'Error: result exceeds the limit. Output saved to /tmp/x.txt']) {
    assert.equal(recordCall(EMPTY_NOW, `${PLUGIN}memory_search`, {}, answered(text)), EMPTY_NOW, text);
  }
});

test('a not-ready answer is neither a pin nor a delete', () => {
  const notReady = reply('{"status":"not_ready","phase":"provisioning"}');
  assert.equal(isDone('memory_pin', notReady), false);
  assert.equal(readDeleted(notReady), null);
  assert.equal(readPinsPage(notReady), null);
  assert.deepEqual(readEntry(notReady, 'a'), { kind: 'unreadable' });
});

test('a memory of invisible characters still has a label', () => {
  const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_store`, { content: '\u200b \n\u001b' }, answered('{"id":"a"}'));
  assert.equal(now.stored.rows[0].preview, '(no text)');
});
```

  `answered(text)` is `{ result: text, text }`, `reply(text, isError = false)` is `{ content: [{ type: 'text', text }], isError }`, and `search(ids)` the JSON text of a `memory_search` answer with an `entry` (`id`, `content`, `project: null`, `created_at: 5`) and `content_type: 'memory'` for each id. Cover `confirmLabel` with one case per clause of its rule, plus `sqlite` with `sync: null` and `git` with `{ joined: false }`, which give the short label. Cover `readEntry` at 90,000 and 90,001 characters, and `pinNotice` with `Invalid arguments: hot entries are limited to 1200 characters (1300 given); ...`.
- [ ] **Step 2: Run** `node --test hooks/panel/now-logic.test.js`. Expected: FAIL, module not found.
- [ ] **Step 3: Implement** `now-logic.js`, the exports in `logic.js` and the types.
- [ ] **Step 4: Run** `npm run test:shim`. Expected: PASS.
- [ ] **Step 5: Commit** `feat(panel): rules for the Now view's lists`

---

### Task 3: Record, switch views, and open a row

**Files:**
- Create: `hooks/panel/pane.ts`, `hooks/panel/now.ts`, `hooks/panel/now-draw.tsx`
- Modify: `hooks/panel/register.tsx`, `hooks/panel/draw.tsx`, `docs/panel.md`
- Test: `hooks/panel/register.test.ts` (a new section at its end)

**Interfaces:**
- Consumes: Task 2's functions and types.
- Produces, in `pane.ts`: `PANE`, `logError($, error)`, `ourPane($)`, `isDocked($)`, moved as they are.
- Produces, in `now.ts`:

```ts
export type Store = { storage: string | null; hasStatus: boolean; sync: PanelSync | null }
export async function recordNow($, tool: string, input: unknown, ran: unknown): Promise<void>
export async function resetNow($): Promise<void>                     // EMPTY_NOW, no open row, late answers dropped; never rejects
export async function showView($, view: 'overview' | 'now'): Promise<void>   // also closes the open row
export async function pressRow($, list: ListKey, id: string): Promise<void>  // opens it, or closes it when open; never rejects
export async function viewOf($): Promise<'overview' | 'now'>
export async function nowDrawing($, width: number, store: Store): Promise<NowModel>
async function callServer($, tool: string, args: Record<string, unknown>): Promise<McpToolResult>  // used by Tasks 4 and 5
```

- Produces, in `now-draw.tsx`: `drawNow({ Box, Button, Text }, model: NowModel, press: NowPress, isScrolling: boolean)` with `NowPress = { row(list, id): unknown; act(name: 'pin' | 'unpin' | 'forget' | 'confirm', id: string): unknown }`.
- Changes `drawSidebar` by one last optional parameter, `views: { press: { overview: Press; now: Press }; body: JSX tree | null } | null = null`. Null draws today's tree. Otherwise the row of `Overview` and `Now` (keys `view-overview`, `view-now`) follows the top buttons, and a non-null `body` takes the place of the status line and the sections.

Decisions:
- The open row, its text and `gone` are module variables of `now.ts`, not `$.state` (a value may hold only 100,000 characters, and a reload must drop them); each change ends in `$.ui.invalidate('ui.render')`.
- `callServer`: `serverName` is a module variable set by `recordNow` from `serverNameOf`. While it is null try `plugin:total-recall:total-recall`, on a rejection `total-recall`, and keep the one that answered. Once a name is known no other is tried, so a write is never sent twice.
- `pressRow` puts the row in state `reading` before its first await. An `isRemote` row makes no call and gets the message `from the remote knowledge base; it cannot be opened here`. `gone` applies `withoutId`, closes the row and sets `gone` to the list. `unreadable` gives the message `could not show this memory`; a rejection the message `not available here`. `gone` is cleared by the next press on any row and by `showView`.
- An answer is dropped unless the open row is still the very object that asked for it (`resetNow`, `showView` and another press replace it).
- `recordNow` also closes the open row after a successful `memory_update` or `memory_delete` with its id.
- `resetNow` is awaited in `session.start` next to `dropWarnings`, and called in `session.end` for `clear` and `resume` next to the counts.
- Presses start through `$.clock.after(0, ...)`, as `sync` does: a call may outlive the press.
- `Store.storage` is what the status line names: the last `session_start`'s storage, else the status's. `hasStatus` is an engine state of `ready` with a status.

- [ ] **Step 1: Move** `PANE`, `logError`, `ourPane` and `isDocked` to `pane.ts`, import them, and run MODTEST. Expected: PASS with the 215 tests there are.
- [ ] **Step 2: Write the failing tests.** Give `world` an `on('mcp.call')` hook that records `{ server, tool, args }` in `the.mcp` and answers `surface.mcpAnswer?.(e)`, or `{ deny: 'no such server' }` without one. A helper `onNow` starts a desktop session, places the pane, makes one `memory_search` that recalls memory `a` with the text `first line\nsecond line`, mounts `DESK_PANE` and presses `view-now`. Tests:
  - `the desktop sidebar has the two views, Overview first and unchanged`: buttons without `Overview` and `Now` equal those of the terminal's `PANE`, and so do the texts.
  - `the terminal tree is the same whatever the session recalled, also with a desktop attached`: `JSON.stringify(await pane.drawn())` of `PANE` is equal before and after `view-now` is pressed on the desktop, with the rows recorded before the first drawing, since the counts do change (where `drawn()` holds ids that differ from one drawing to the next, compare its types, texts and props).
  - `a minimized pane has no view buttons`.
  - `Now lists what was recalled and stored, of subagents too, newest first`; `both lists say when nothing is there yet`.
  - `pressing a row shows the text the store has now, and pressing it again closes it`: the server answers another text than was recalled; that text is drawn, `the.mcp` holds one `memory_get` with `{ id: 'a' }`, no button follows it, and the searches count is unchanged.
  - `opening a second row closes the first`, and `an answer for a row no longer open changes nothing` (hold the first answer until the second row is shown).
  - `a memory that is gone says so and leaves the lists`; `an answer that cannot be read keeps the row`; `a remote knowledge row makes no call`.
  - `with no tool seen the plugin's server is tried first, then the standalone one` and `the prefix seen decides the server`.
  - `the assistant changing the open memory closes it`.
  - For `clear`, `resume` and a second `session.start`: view `Overview`, lists empty, no open row; and `an answer that lands after a clear is dropped`.
  - `no memory text is ever logged`: after the failures above, no entry of `the.logs` contains `first line`.
- [ ] **Step 3: Run MODTEST.** Expected: the new tests FAIL, the old ones pass.
- [ ] **Step 4: Implement.** Until Tasks 4 and 5 land, `nowDrawing` leaves the `pinned` list out of the model and empties each open row's `buttons`, so that no dead button is ever drawn; those tasks remove one line each.
- [ ] **Step 5: Document.** `docs/panel.md` gets a section `## The Now view (desktop)`: the two buttons, the recalled and stored lists and their caps, opening a row, when they are emptied, that an answer Claude Code sets aside in a file is not listed, that a text over 90,000 characters cannot be shown, and that the terminal has no such view. The section `What it runs` says the view calls the session's own total-recall server.
- [ ] **Step 6: Run MODTEST and `npm run test:shim`.** Expected: PASS.
- [ ] **Step 7: Commit** `feat(panel): a Now view of what the session recalled and stored`

---

### Task 4: The pinned list

**Files:**
- Modify: `hooks/panel/now.ts`, `hooks/panel/register.tsx`, `docs/panel.md`
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: `callServer`, `readPinsPage`, `pinsOf`, `changesPins`, `isFallbackStore`, `isDocked`.
- Produces, in `now.ts`: `owePins(): void` marks the list to be read; `refreshPins($, storage: string | null): Promise<void>` reads it when it is owed, the view is `now` and the pane is placed, and never rejects.

Decisions:
- One read at a time. It asks `memory_list` with `{ sticky: true, limit: 20, offset }` for offsets 0 to 180 and stops at the first page with fewer than 20 entries. Do not use the answer's `total`: the engine caps it at `limit + offset`. The previous list stays drawn during a re-read.
- An unreadable page makes the whole read `failed`; a rejection makes it `unavailable`. Both hide `Pin` and `Unpin`.
- In a fallback store no call is made; the model already says why.
- Owed by: a press on `Now` (also when it is the view already, which is the retry), `openPane`, and in the `tool.call` hook a call for which `changesPins` holds. Read: after that press, at the end of `openPane`, in `turn.complete` of the main loop, and in `tickMinute` once the pane is placed. The debt is taken when a read starts, so one that arises meanwhile starts another when it ends.
- An answer that lands after `resetNow` is dropped.

- [ ] **Step 1: Write the failing tests:**
  - `the pinned list names each project, global for none, in pages of twenty`: 45 pins give calls with offsets 0, 20, 40, twenty rows and `+25 not shown`; a pin without a project reads `global · ...`.
  - `two hundred pins or more are read in ten calls and say so`: `20 of 200 or more shown`.
  - `a page that cannot be read never says that nothing is pinned`: page two answers `isError`; the notice is `the pinned list could not be read`, and pressing `view-now` again reads anew.
  - `a server that cannot be reached says the list is not available here`.
  - `a fallback store asks nothing and says so`: after a `session_start` answering `sqlite (cortex failed)`, no `memory_list` call and the fallback notice.
  - `the pinned list is not read from drawing, in Overview, or while the pane is not placed`: redraws and minutes add no call.
  - `a turn that pinned, updated or stored a pinned memory reads the list once at its end`, looped over `memory_pin`, `memory_update` and `memory_store` with `pinned: true`; `memory_search` and a plain `memory_store` read nothing.
  - `a read that lands after a clear is dropped`.
- [ ] **Step 2: Run MODTEST.** Expected: the new tests FAIL.
- [ ] **Step 3: Implement**, and take the `pinned` line out of `nowDrawing`'s stopgap. In `docs/panel.md` describe the list, its cap, when it is read and the fallback case.
- [ ] **Step 4: Run MODTEST and `npm run test:shim`.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(panel): the Now view lists every pinned memory`

---

### Task 5: Pin, unpin and forget

**Files:**
- Modify: `hooks/panel/now.ts`, `hooks/panel/now-draw.tsx`, `hooks/panel/register.tsx`, `docs/panel.md`, `AGENTS.md` (the "Panel mod for Claude Code" row), `scripts/panel-mod-copy.test.js` (the list of copied panel files gains the four new ones)
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: everything above.
- Produces, in `now.ts`: `askForget(id: string): boolean` (sets `isConfirming`; true when it changed); `act($, name: 'pin' | 'unpin' | 'confirm', id: string, storage: string | null): Promise<boolean>`, true when the store changed; it never rejects. `register.tsx` calls `forceRead($)` after a true.

Decisions:
- `Forget` and the confirm are two buttons with keys `forget` and `confirm-forget`, each with its own handler. `act('confirm')` deletes only while the open row has that id, is `shown` and `isConfirming`; so a stale second press on `forget` cannot delete.
- Every action first checks that the open row has that id and state `shown`, then a module flag `isWriting`, taken before the first await. It is released after the pinned list was read again, so `Pin` cannot be pressed twice on an old list.
- Calls: `memory_pin { id }`, `memory_unpin { id }`, `memory_delete { id }`. No `scope`: the engine then keeps the memory's project, and one with none is pinned everywhere.
- Success is `isDone` or `readDeleted(answer) === true`, never merely the absence of an error. A delete applies `withoutId` and closes the row; `deleted: false` does the same and sets `gone` to the row's list, so it says `no longer stored`.
- A failure leaves the row open with its notice: `pinNotice(answer)`, `could not unpin` or `could not forget`, drops the confirm, and logs `total-recall panel: <tool> failed` to the debug log. A rejected call adds ` (not available here)` to the notice: a missing tool, a lost server and a refusing hook cannot be told apart.
- A row that leaves the pinned list while open there (it was unpinned) is closed.

- [ ] **Step 1: Write the failing tests:**
  - `Pin sends the id alone, then reads the pinned list and the status again, and the button becomes Unpin`; the same the other way round for `Unpin`, for a row in the recalled list.
  - `Pin and Unpin wait for the pinned list, Forget does not`: hold `memory_list`.
  - `the first press only asks`: after `forget` the button reads `Confirm forget` and `the.mcp` holds no `memory_delete`. `two presses on Forget delete nothing`: press `forget` twice through the drawing made before the first press.
  - `the confirm deletes, and the memory leaves every list`.
  - `closing the row, opening another or leaving the view drops the confirm`.
  - `the confirm names every machine` for a joined sync, `cortex` and no status; the short label for plain `sqlite`.
  - `a delete of a memory already gone says no longer stored`.
  - `a refused, failed or not-ready write leaves the row and says so`, looped over the three actions, with an `isError` answer, a rejection and the `not_ready` answer; the log names the tool and holds no memory text. `a memory over the hot limit is too long to pin`.
  - `one write at a time`: while `memory_pin` is held, presses on `Unpin`, `Forget` and the confirm make no call.
  - `knowledge has no buttons, pinned or not`; `a fallback store has no buttons`.
  - `the panel's own calls add to no count and no list, and submit no prompt`.
- [ ] **Step 2: Run MODTEST.** Expected: the new tests FAIL.
- [ ] **Step 3: Implement**, and remove the buttons line of `nowDrawing`'s stopgap.
- [ ] **Step 4: Document.** `docs/panel.md`: the buttons, where a pin applies, the two-step forget and when it reaches other machines, and `Buttons and what they send` (none of these reaches the model). The AGENTS.md row: the two views, the four new files and what each holds, the state value `now`, which server is called, when the pinned list is read, the atom-per-file rule and the 90,000-character limit with its reason.
- [ ] **Step 5: Run everything**

```bash
npm run test:shim
dotnet test src/TotalRecall.sln --filter "Category!=Integration"
```

  and MODTEST. Expected: PASS.
- [ ] **Step 6: Commit** `feat(panel): pin, unpin and forget from the Now view`
- [ ] **Step 7: Live check in the desktop app, before the pull request.** It needs a person at the app; an agent that cannot do it reports it as outstanding and does not claim it. Load a copy with an engine published into its `binaries/`, use a throwaway memory, and see that it: appears in `Now` after the assistant recalls it; opens with its whole text; pins and shows under `PINNED`; unpins; asks, then is forgotten. Then ask the assistant for it by id: `memory_get` answers `null`. Open one memory over 50,000 characters too, to see that the mark of Task 1 reaches a panel call.

## Plan review amendments

These override anything above that disagrees. Each belongs to the task named.

1. **Task 5, Forget cannot be confirmed by a double-click.** `Confirm forget` is drawn where `Forget` was, so a redraw between two clicks would delete. `askForget` records the time (`await $.clock.now()`, so it takes `$` and is async), and `act('confirm', ...)` does nothing when less than 500 ms have passed since. Test `a quick second click deletes nothing`: press `forget`, redraw, press `confirm-forget` at once: no `memory_delete`; advance the mock clock past 500 ms, press again: one `memory_delete`. Other delete tests advance the clock first. Review Focus 1 reads accordingly.
2. **Tasks 2 and 4, project names are cleaned.** `project` is free text and is drawn. Every place that keeps it (`recordCall`, `readEntry`, `readPinsPage`) stores `cutToWidth(plainTitle(project), 60)`, or null when that is empty. Test: a project with a newline and an ESC is drawn without them.
3. **Task 3, the test `pressing a row shows the text the store has now`** asserts the text, the one `memory_get` and the unchanged count. It asserts nothing about buttons, which Task 5 adds.
4. **Tasks 4 and 5, the pinned read after a write.** A successful write in `act` calls `owePins()`. `refreshPins`, called while a read is in flight, returns that read's promise, which resolves only after any follow-up read that is owed, so `isWriting` is released when the new list is in place.
5. **Task 2, the count past a cap.** For recalled and stored, `n` is `older.length`, shown as `+<n> not shown` only when above 0; when `rows.length + older.length` is 200 the line is `<rows.length> of 200 or more shown`.

## Deviations

- The delete warning `Confirm forget on every machine` also covers `postgres` storage, which is a shared database. The spec does not list it.
- Chosen at the live check: on the desktop the view tabs sit above the commands, the current one `primary`, and the commands are drawn `plain` (both styles only from 2.1.346).
- Chosen at the live check: the desktop's commands are at the bottom of Overview only, below a dim rule, as `Sync now`, `Compact hot tier`, `Review sync items`, `Show as bar` and `Hide panel`; Now has none. This replaces the earlier order under the tabs.
- Chosen at the live check: a pinned memory's project is on its own dim line under the row, and a global one names none. Rows are `plain`, marked `›` and cut to about the pane (at most 70 characters, so that sixty rows and an open text stay within what is drawn), and the PINNED heading counts the pins.

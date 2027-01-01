# Paseo Panel Part 5 (Sync tab) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A fourth tab in the Paseo panel that shows git sync's state, runs `Sync now`, and answers what waits.

**Architecture:** The daemon side does all the thinking: it runs the released `panel sync` / `panel review` commands,
turns their answers into what is drawn with the Claude Code panel's pure logic (copied by
`scripts/sync-paseo-logic.js`), and runs the `sync` commands after Part 4's read-only check. The app side only draws
what it is given and sends presses back.

**Tech Stack:** Paseo plugin API 0.22.4, React Native, react-query, zod, `node:test`.

**Spec:** `docs/superpowers/specs/2026-12-31-paseo-panel-sync-tab-design.md`

## Global Constraints

- No engine change. No new dependency.
- Every write (`sync now`, `sync review …`, `sync unblock`) runs only after the check (`actions.check()`) answers
  `ready`.
- `sync now` limit 600 000 ms; an answer 60 000 ms; `panel` reads 15 000 ms.
- One `sync now` at a time and one answer at a time, per daemon.
- Logs hold no memory text, repository address or engine output.
- Texts of review items are drawn as `Text`, and reach no prompt.
- Calls name no permission (owner only).
- The app side imports nothing from `shared/panel/` (its regexes use `\p{…}`, and phones run Hermes).
- Commands run in `paseo/`: `node --test 'server/*.test.js' 'shared/*.test.js'` and `npm run typecheck`. From the root:
  `npm run test:shim`. Conventional commits, no trailers. No push, no merge to `main`.

## Review Focus

- A second press of `Sync now` or an answer while one is out: nothing runs twice (tested in Task 4).
- An item that changed since it was opened: the engine's refusal text shows under the row, the old hash is never
  replaced by a newer one without the person seeing the text (Task 4, hash comes from the request).
- A failed read after a good one keeps what was shown (app side, react-query data kept on a thrown answer).
- An id starting with `-` is never given to a write command (Task 4).
- An engine that lacks `panel sync` or `panel review` says to update, and runs no write (Tasks 3 and 4).

---

### Task 1: Keep the shared panel logic out of the app bundle

`shared/actions.js` (from Part 4) imports `rowOf` from `./panel/now-logic.js`, so the Memory tab's bundle holds
`\p{…}` regexes, against the rule in `shared/view.js`.

**Files:** Modify `paseo/shared/actions.js`, `paseo/shared/actions.test.js`.

- [ ] **Step 1: Tests**

```js
test('the app bundle does not reach the shared panel logic', () => {
  const source = fs.readFileSync(new URL('./actions.js', import.meta.url), 'utf8');
  assert.doesNotMatch(source, /from '\.\/panel\//);
});

test('an edited preview is one clean line', () => {
  const changes = applyChange(NO_CHANGES, { do: 'edit', id: 'a', text: ' a\u0007\u202e b\n\tc ' }, 'old');
  assert.equal(changes.edited.a.to, 'a b c');
});
```

- [ ] **Step 2:** Run the tests; expected: the first fails.
- [ ] **Step 3:** Replace `previewOf` with a local one: take 200 characters without splitting a surrogate pair, turn
  control and direction characters into spaces, collapse runs of spaces, trim.
- [ ] **Step 4:** Tests pass. Commit `fix: keep unicode regexes out of the Paseo memory tab's bundle`.

### Task 2: Copy the sync logic into the plugin

**Files:** Modify `scripts/sync-paseo-logic.js` (`NAMES`), `scripts/sync-paseo-logic.test.js` (`NAMES`); generated
`paseo/shared/panel/{sync,review,archive}-logic.js`.

- [ ] **Step 1:** Add `'archive-logic.js', 'sync-logic.js', 'review-logic.js'` to the test's `NAMES`; run
  `npm run test:shim`; expected: the sync-paseo-logic tests fail.
- [ ] **Step 2:** Add the same names to the script's `NAMES`; run `node scripts/sync-paseo-logic.js`.
- [ ] **Step 3:** `npm run test:shim` passes. Commit `build: copy the panel's sync logic into the Paseo plugin`.

### Task 3: The daemon side reads

**Files:** Create `paseo/server/sync.js`, `paseo/server/sync.test.js`.

**Interfaces:**
- Consumes: `runPanel`, `storeOf` (`run-panel.js`); `folderOf` (`store.js`); `readPanelSync`, `syncViewModel`, `HINT`
  (`sync-logic.js`); `readReviewList`, `readReviewItem`, `reviewViewModel`, `needsConfirm`, `rowKey`
  (`review-logic.js`).
- Produces: `createSync({ find, run, exec, check, settings, now, home, env, log })` with
  - `view(): Promise<{ state: 'ready', isJoined, note: string|null, lines: string[], canSync: boolean, isRunning: boolean, ending: string|null, waiting: number|null, blocked: number|null } | { state: 'tooOld'|'missing'|'noFolder'|'failed' }>`
  - `list(pages: { waiting: number, held: number }): Promise<{ state: 'ready', sections: { key: 'waiting'|'held', title, rows: { key, kind, id, label, preview: string|null }[], range: string|null, hasBack, hasMore }[] } | { state: 'tooOld'|'missing'|'noFolder'|'failed' }>`
  - `item({ kind, id }): Promise<{ state: 'ready', lines: string[], hash: string|null, buttons: { key, label, confirm: { label, warning } | null }[] } | { state: 'tooOld'|'missing'|'noFolder'|'failed' }>`

Rules:
- Each read finds the engine and store as `store.js`'s `ask` does, and runs `panel sync --json`,
  `panel review --json` or `panel review show <id> --json`. `tooOld` and `failed` pass through; a failure logs
  `panel <command> failed: <reason>` only.
- `view` takes the `git` section of `syncViewModel({ read, ending, isSyncing: isRunning, now: now(), isDesktop: false })`:
  `note`, `lines`, and `canSync` when it has the `sync-now` button. `read.git === null` still answers `ready` (lines
  `['unknown']`).
- Lines equal to `HINT` read `run it in a terminal`, here and in `item`.
- `item` builds the detail with `reviewViewModel` over a list of that one row, open, with `confirming: null`; for each
  button with `needsConfirm`, once more with `confirming: button.key` to take the confirm button's label and the
  warning. `hash` is the held-back object's `hash` for `held-back`, else the hash of the review of that `kind`.

- [ ] **Step 1: Tests** (a `setup` helper as in `actions.test.js`; `run` answers by `args.join(' ')`):
  - `view` of a joined answer: note `synced 4m`, lines hold `owner/repo · main` and `2 waiting for you`,
    `canSync` true, counts given.
  - `view` of `notSetUp`: `canSync` false, lines hold `total-recall sync join <address>` and `run it in a terminal`,
    none holds `Claude`.
  - `view` when `run` answers `tooOld`, when the engine is missing, when no folder is named: that state, and nothing
    else runs.
  - `list`: a `new-pin` and a `held-back` row give the sections `WAITING FOR YOU (1)` and `HELD BACK (1)` with keys
    `new-pin:a`, `held-back:b`; 51 rows give `hasMore` and range `1-50 of 51`.
  - `item` of a conflict: buttons `keep` (`confirm` null) and `swap:1` (`confirm.label` `Confirm use loser 1`, a
    warning), `hash` of the review; of a held-back secret: `unblock` with the warning `the memory will be published`.
  - A failed run logs a line without the id's text or the command's output.
- [ ] **Step 2:** Tests fail (module missing).
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Tests pass. Commit `feat: read sync state and waiting items for the Paseo panel`.

### Task 4: The daemon side writes

**Files:** Modify `paseo/server/run-panel.js`, `run-panel.test.js`, `sync.js`, `sync.test.js`.

**Interfaces:**
- Produces in `run-panel.js`: `runEngine({ binary, args, env, timeoutMs }): Promise<{ exitCode: number|null, stderr: string }>`;
  never rejects; `exitCode` null when it did not run to an end (killed, not started). `createSync`'s `exec`.
- Produces in `sync.js`:
  - `syncNow(): Promise<{ state: 'started'|'running' } | { state: 'off', reason }>`
  - `answer({ kind, id, action, hash }): Promise<{ state: 'done' } | { state: 'refused', message } | { state: 'off', reason }>`
- `check` is `actions.check`.

Rules:
- `syncNow`: when one is out, `running`. The flag is taken before the first await. Check, find the engine and store;
  a refusal gives `off` with its reason. Then start `exec(['sync','now'], 600000)` without awaiting it, answer
  `started`; when it ends, `ending = syncEndText(exitCode === null ? null : result)` (`logic.js`), flag dropped. A new
  run clears `ending`.
- `answer`: an id starting with `-` is `refused` `cannot be answered: its id starts with -`, nothing runs. When one is
  out, `refused` `another answer is running`. Check, then `exec(answerArgv(action, { id, hash }), 60000)`. Exit 0 is
  `done`; else `refused` with `refusalOf(stderr) ?? 'the answer may not have happened'`.
- `kind` is only used to reject an `action` that kind does not have: `new-pin`/`pin-edit` → `approve`, `decline`;
  `conflict` → `keep`, `swap:<n>`; `held-delete` → `accept`, `restore`; `held-back` → `unblock`.

- [ ] **Step 1: Tests**
  - `runEngine` with `process.execPath`: exit 0; exit 1 with its stderr; a timeout gives `exitCode` null.
  - A check that answers `off` `version` → `off`, `exec` not called, for `syncNow` and `answer`.
  - `syncNow` twice at once → `started`, `running`, one `exec`; after it ends `view().isRunning` false and
    `ending` `total-recall: sync finished`; a null exit code gives the failed text; a `refused: busy:` stderr gives
    `a sync is already running`.
  - `answer` sends exactly `['sync','review','approve','a','--shown','h']`; `unblock` sends
    `['sync','unblock','a','--shown','h']`; a held deletion with `hash` null sends no `--shown`.
  - Refusal text comes from the `refused:` line; a second `answer` while one is out runs nothing; an id `-x` and an
    `accept` on a `new-pin` run nothing.
  - No logged line holds stderr.
- [ ] **Step 2:** Tests fail. **Step 3:** Implement. **Step 4:** Tests pass.
- [ ] **Step 5:** Commit `feat: run sync and answer waiting items from the Paseo panel`.

### Task 5: The tab

**Files:** Modify `paseo/shared/contracts.ts`, `paseo/index.server.ts`, `paseo/shared/view.js`, `view.test.js`,
`paseo/client/panel.tsx`, `agent.tsx`, `parts.tsx`; create `paseo/shared/sync.js`, `sync.test.js`,
`paseo/client/sync.tsx`.

**Interfaces:**
- Contracts `sync.view` (`{}`), `sync.list` (`{ waiting, held }`), `sync.item` (`{ kind, id }`), `sync.now` (`{}`),
  `sync.answer` (`{ kind, id, action, hash }`), outputs as Tasks 3 and 4 define them; `action` is
  `z.string().regex(/^(approve|decline|keep|accept|restore|unblock|swap:\d+)$/)`.
- `shared/sync.js`: `syncNotice(state: string): string` — `tooOld` `update total-recall to see sync here`, `missing`
  `total-recall was not found on this host`, `noFolder` `the data folder is not known on this host`, else
  `could not read the sync state`. `syncOffText(reason: string): string` — `offText(reason)` with this wording for
  `tooOld`: `update total-recall to sync or answer here`, and for `fallback`:
  `the configured store is not in use, so nothing can be synced or answered`.
- `overviewModel` chips gain `view: 'Sync' | null`: set on the sync chip and the review chip.

- [ ] **Step 1: Tests** for `syncNotice`, `syncOffText` (each reason of `offText` gives a non-empty line; the two
  rewordings) and the chips' `view`; see them fail; implement; pass.
- [ ] **Step 2:** Contracts and `server.handle` lines; `createSync({ ...engine, exec: runEngine, check: actions.check })`.
- [ ] **Step 3: `client/sync.tsx`** — `Sync({ styles, theme, turnEnds })`:
  - queries: `['sync.view']` (`refetchInterval` 3 000 while `isRunning`, else 60 000), `['memory.check']`,
    `['sync.list', pages, waiting, blocked]` (only when joined; the last data kept while refetching),
    `['sync.item', key]` (only for the open row). A non-`ready` answer of a list or item is thrown, so the last one
    stays.
  - `useWhenRaised(turnEnds, refetch)`.
  - GIT SYNC card: note, lines, `ending`, and `Sync now` when `canSync`, not running and the check is ready; the
    refusal of the check, in `syncOffText`, when it is not.
  - Sections with `Heading`, one card per row (as `memory.tsx`'s `Rows`), one open at a time; the open card shows the
    item's lines (`selectable`) and buttons while the check is ready. A button with `confirm` arms with
    `createConfirm()`, then shows the warning and `confirm.label`; opening another row disarms. While an answer is out
    the row says `working…` and no row has buttons. A refusal stays under its row until that row is answered again.
  - `Back` / `More` when the section has them.
  - After an answer, and when `isRunning` goes from true to false: invalidate `sync.view`, `sync.list`, `sync.item`,
    `memory.pins`, `memory.get`, `memory.search`.
- [ ] **Step 4:** `panel.tsx`: `VIEWS` gains `"Sync"`; render `Sync`; `Agent` gets `openSync()`. `parts.tsx`: `Chip`
  takes an optional `onPress` and is then a button.
- [ ] **Step 5:** All Paseo tests and typecheck pass; `paseo plugin reload total-recall` shows it running. Commit
  `feat: add the Sync tab to the Paseo panel`.

### Task 6: Documents, checks and the hand check

**Files:** Modify `paseo/README.md`, `PRIVACY.md`, `AGENTS.md` (the Paseo plugin's row, if it lists files).

- [ ] **Step 1:** README: the tab, what each button does, and that the buttons need the release that ships them.
  PRIVACY.md's git sync bullet: `Sync now` in the Paseo panel runs the same `sync now`, and an answer changes what the
  next sync sends.
- [ ] **Step 2:** `npm run test:shim`, Paseo tests and typecheck; all pass. Commit
  `docs: describe the Paseo Sync tab`.
- [ ] **Step 3: Throwaway setup for the hand check**, in a new directory outside the repository: a bare git
  repository, data folders `a` and `b` (each with `TOTAL_RECALL_HOME`), `sync init --url` in `a`, `sync join` in `b`,
  then through `panel act` and `sync now` produce: a new pin (pinned in `b`), a conflict (the same memory edited in
  both), a held deletion (forgotten in `b`), a held-back secret (stored in `a`). Verify with `panel review` in `a` that
  each is listed. Uses the engine published from this branch.
- [ ] **Step 4:** Ask the person to set Paseo's install folder to the worktree and data folder to `a`, try each
  answer, then clear the data folder setting and check the state and one `Sync now` on their own store. Afterwards:
  clear both settings and delete the throwaway directory.

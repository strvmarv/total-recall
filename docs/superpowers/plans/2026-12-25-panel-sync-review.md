# Answer review items in the panel's Sync tab: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. Steps use checkbox (`- [ ]`) syntax.

**Goal:** A person reads and answers git sync's waiting items and held-back memories in the panel's Sync tab.

**Architecture:** A read-only `panel review` command gives JSON; the panel answers through the existing `sync review` verbs and `sync unblock`, which gains `--shown`. Panel rules live in a pure `review-logic.js`; state and calls in `review.ts`; drawing in `review-draw.tsx`.

**Tech Stack:** C# (.NET 10, NativeAOT) for the engine, the Claude Code mod API (TypeScript) and plain JavaScript for the panel.

**Spec:** `docs/superpowers/specs/2026-12-25-panel-sync-review-design.md` (read-only; it governs wherever this plan is silent).

## Global Constraints

- `panel review` writes, creates and migrates nothing, takes no lock, uses no network, and exits 0 whatever it could read.
- AOT: no reflection JSON; write JSON as `PanelSyncViewReader.ToJson` does. No F# format strings or interpolation in F#; never `.ToString()` a Core union or record.
- What `sync review` and `sync unblock` print today does not change.
- Memory and item text is never logged, never sent to the model; nothing in this work calls `$.prompt.submit`.
- `$` is passed only to functions declared at the top level of a module file or imported from the mod's own files; an atom is read and written only in the file that declares it.
- Page size 50. Draw limit for one row's texts: 60,000 characters. Answer timeout 60,000 ms. Second press ignored within 500 ms.
- Commits carry no AI attribution and no `Co-Authored-By` trailer. Run no `gh` or network `git` command.
- The spec file is read-only.

## Review Focus

- One id with two rows of different kinds (a conflict and held back): opening one must not open or answer the other.
- An id that starts with `-`: the CLI reads it as an option, so the row draws why it cannot be answered and no button.
- The open row disappears from a re-read (answered elsewhere): it closes and no old confirm survives.
- An answer while a `sync now` runs: the `busy` refusal is shown and the row stays answerable.
- A text of only newlines or control characters: the row still has a preview placeholder (`(empty)`) and can be opened.

---

### Task 1: `sync unblock <id> --shown <hash>`

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.Unblock.cs`, `src/TotalRecall.Cli/Commands/Sync/UnblockCommand.cs`
- Test: the existing unblock tests (find with `grep -rn UnblockAsync tests/`) and `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs`
- Docs: add a sentence about `sync unblock <id> [--shown <hash>]` to the "Git sync (experimental)" paragraph of `docs/configuration.md`

**Interfaces — Produces:** `Task<SetupResult> UnblockAsync(string entryId, string? shownHash = null, CancellationToken ct = default)` (keep existing callers compiling); CLI `sync unblock <id> [--shown <hash>]`.

- [ ] **Step 1: Failing tests.** `UnblockWithTheCurrentKeyReleases`: exit 0, `allowed_hash` = `SyncSecret.secretKey(content, tags)`. `UnblockWithAnotherHashIsStaleAndWritesNothing`: refusal `StaleItem`, row unchanged. `UnblockWithoutShownBehavesAsBefore` (the existing tests). CLI: `--shown` without a value, a non-hex value and a repeated `--shown` are usage errors (exit 2) that echo no value.
- [ ] **Step 2:** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter Unblock` fails to compile.
- [ ] **Step 3:** Implement. The hash is compared inside `ReleaseEntry`'s transaction, after the `not-blocked` check: a `shownHash` other than the current key refuses `StaleItem` with `changed since it was shown; nothing changed`. The CLI lower-cases it and requires 64 hex digits.
- [ ] **Step 4:** Tests pass with `TR_GITSYNC_TESTS=1`; commit `feat: sync unblock takes the hash of what was shown`.

### Task 2: `total-recall panel review`

**Files:**
- Create: `src/TotalRecall.Infrastructure/Panel/PanelReviewReader.cs`, `src/TotalRecall.Cli/Commands/Panel/PanelReviewCommand.cs`
- Modify: `src/TotalRecall.Cli/CliApp.cs` (register beside `PanelSyncCommand`)
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelReviewReaderTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/PanelReviewCommandTests.cs`; seed the Infrastructure tests with `GitSync/ReviewTestSupport.cs` (internal to that project: the CLI test does not use it)

**Interfaces — Consumes:** `ReviewService.List()`, `ReviewService.Show(id)`; `PanelReviewReader` takes a `ReviewEnvironment`; the command takes an injectable `Func<ReviewEnvironment>` defaulting to `SyncSetupFactory.CreateReview`, and the CLI test builds one with `SyncEnvironmentFactory.CreateReview` over its own database; `LocalEntryReader`, `GitSyncRows`, `SyncSecret.secretKey`, `ReadOnlyDatabase`.

**Produces** (the panel depends on these exact shapes):

`panel review --json` prints `{"items": [...] | null}`; each item
`{"kind": "new-pin"|"pin-edit"|"conflict"|"held-delete"|"held-back", "id", "state", "direction", "arrivedAt", "reason", "preview"}`
(absent values are JSON null). Review items first, in `sync review list` order, then held-back rows by id. `reason` is set only for `held-back` (the row's `blocked_reason`). `preview` is the cleaned first non-empty line, at most 60 UTF-16 units without splitting a surrogate; null when `gone` or unreadable, and `""` when the text has no non-empty line. A held-back row is every `git_sync_entry` with `state = 'active' AND blocked_reason IS NOT NULL` (as `GitSyncStatusReader` counts).

`panel review show <id> --json` prints `{"reviews": [...], "heldBack": {...} | null}`, or `{"reviews": null, "heldBack": null}` when it could not be read.
- review: `{"kind", "state", "direction", "cause", "hash", "machine", "project", "scope", "unreadable": bool, "tooLong": bool, "texts": [{"source": "local entry"|"repository record"|"loser"|"pinned here"|"held deletion", "loser": int|null, "side", "machine", "stamp", "text": string|null}]}`. `tooLong` when the texts together exceed 60,000 characters; then every `text` is null.
- heldBack: `{"reason", "state": "shown"|"not-shown"|"gone"|"unreadable", "text", "tags": [], "project", "scope", "hash"}`; `text`, `project`, `scope` and `hash` are null and `tags` empty unless `shown`. `hash` = `secretKey(content, tags)`.

`unreadable` is true when a text `sync review show` would print as `(unreadable)` is null. A conflict whose memory is absent under a held deletion has the source `held deletion`, a null text and is not unreadable.

`show` takes the token after `show` as the id even when it starts with `-`. Plain (non-`--json`) output prints the same facts, one per line. Usage error exits 2.

Cleaning: `ReviewService.ShownText(text, int.MaxValue)` and then remove U+061C, U+200E, U+200F. `not-shown` when cleaning (after mapping CRLF to LF) changes the text, any tag, the project or the scope, or those together exceed 60,000 characters.

- [ ] **Step 1: Failing tests.** One per item kind for the list and for `show` (ids, order, hash equal to the one `ReviewService.List` gives); two rows for one id; held-back states `shown`, `not-shown` (a U+200E in a tag; a U+0007 in the text; 60,001 characters), `gone` (blocked row, no entry), `unreadable` (entry in two tiers); a CRLF text is `shown`; more than 20 held back are all listed; a missing database gives `{"items":[]}`; and no file is created or changed by either form (compare the data directory's file list and the database bytes).
- [ ] **Step 2:** Tests fail to compile.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Tests pass with `TR_GITSYNC_TESTS=1`; add one test that answers an item with `ReviewService` using the hash from `show` and sees it gone from `panel review`. Run `dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj -c Release` for AOT analyzer warnings. Commit `feat: panel review reads what sync holds for the person`.

### Task 3: the panel's review rules (`hooks/panel/review-logic.js`)

**Files:** Create `hooks/panel/review-logic.js`, `hooks/panel/review-logic.test.js` (add to `SHIM_TEST_TARGETS` in `scripts/run-shim-tests.js` if the list does not already take `hooks/panel/*.test.js`); Modify `types/index.d.ts`.

**Interfaces — Consumes:** Task 2's JSON. `drawable` from `now-logic.js`, `jsonObject` from `logic.js`.

**Produces:**
- `readReviewList(stdout)` → `{state:'ready', items}` | `{state:'failed'}`
- `readReviewItem(stdout)` → `{state:'ready', reviews, heldBack}` | `{state:'failed'}`
- `rowKey({kind, id})` → string
- The shared state, defined here and used by Task 4: `pages` = `{waiting: number, held: number}` (from 0); `open` = `null` or `{key, item: <readReviewItem result> | null, confirming: action | null, isWorking: boolean, notice: string | null}`, `notice` being a refusal's text or `the answer may not have happened`. A first press's button key is `<action>`; the second press's is `confirm-<action>`.
- `reviewViewModel({isJoined, list, open, pages, isSyncing})` → `{notice: string|null, sections: [{key:'waiting'|'held', title, rows: [{key, label, preview, isOpen, detail}], range: string|null, hasBack, hasMore}]}` where `detail` is `{lines: string[], buttons: [{key, label}], warning: string|null}` or null
- `answerArgv(action, item)` (`item` = `{id, hash}`) → `string[]` (without the engine path), `action` one of `approve|decline|keep|swap:<n>|accept|restore|unblock`
- `needsConfirm(action, kind)` → boolean; `refusalOf(stderr)` → string|null
- `pageOf(page, count)` → the page, clamped

Rules (spec "Panel" section is the authority; copy its wording):
`isJoined` false gives `{notice: null, sections: []}`. A list read that is `failed` or whose `items` is null gives the notice `could not read what is waiting`; a failed read after a good one keeps the good one. `{"items":null}` reads as `failed`, and so does `{"reviews":null}`.
`reason === 'secret-detected'` is the only reason with `Unblock` and with the `sync unblock` command; its row label is `Looks like a secret`. Use that literal in the tests.
While `isWorking` the detail says `working…` and has no button; while `confirming` it has the `confirm-<action>` button and its warning in place of the first-press buttons.
An empty preview `""` is drawn `(empty)`; an unreadable or `gone` row has no preview. A review text with source `held deletion` is drawn `entry deleted here, deletion held`.
titles `WAITING FOR YOU (n)`, `HELD BACK (n)`; `n` excludes an approved held deletion, which is drawn `accepted, removed at the next sync` with no button. Labels `New pin`, `Pinned edit`, `Conflict`, `Held deletion`, and for held-back the reason. Buttons `Approve`, `Decline`, `Keep current`, `Use loser <n>`, `Delete`, `Restore`, `Unblock`. Confirms: decline of `pin-edit` and every `swap` carry the revert warning text of `ReviewService.RevertWarning`; `accept` says it deletes; `restore` says it keeps and publishes; `unblock` says the memory will be published. The per-reason lines, `deleted here`, `cannot be read here`, and the commands `sync unblock <id>` / `sync review show <id>` with `not on your PATH on a plugin install: ask Claude for the command` are as the spec's tables. An id starting with `-` draws no button.
`answerArgv`: `['sync','review',verb,id,'--shown',hash]`, without `--shown` when `hash` is null (a remote held deletion); swap adds `'--loser', n`; unblock is `['sync','unblock',id,'--shown',hash]`.
All engine text is cleaned of control characters (`drawable`) and the bidirectional controls and line separators of `sync-logic.js`'s `BIDI`; share that regex from `sync-logic.js`. One-line fields also lose newlines and tabs (as `plain` does); a memory's full text keeps them and is one element of `detail.lines`, not one per text line.

- [ ] **Step 1: Failing tests** for: each kind's buttons; each confirm; approved held deletion; each held-back state and reason; command cases; an id starting with `-`; two kinds with one id have different keys; the working, refused, cut-off and confirming models; not joined; failed and null reads; a multi-line text stays one line element; paging at 50, 51 and a page past the end; `refusalOf('refused: busy: x\nnote: y')` = `'x'`, and null without a refused line; `answerArgv` for every action.
- [ ] **Step 2:** `node --test hooks/panel/review-logic.test.js` fails.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** `npm run test:shim` passes; commit `feat: the panel's rules for review rows`.

### Task 4: wire the Sync tab

**Files:** Create `hooks/panel/review.ts`, `hooks/panel/review-draw.tsx`; Modify `hooks/panel/sync.ts`, `sync-draw.tsx`, `register.tsx`, `types/index.d.ts`; Test `hooks/panel/register.test.ts`.

**Interfaces — Consumes:** Task 3's functions; `findEngine`, `viewOf`, `isDocked`, `logError`.

**Produces:** `refreshReview($, isJoined)`, `resetReview($)`, `reviewDrawing($, isJoined, isSyncing)`, `pressRow($, key)`, `pressPage($, section, step)`, `pressAnswer($, key, action, at)` (`action` is the button key, `confirm-<action>` being the second press), `isReviewUnavailable()`.

Rules:
- List and open item in module variables; the page numbers and open row key in a `review` atom declared and used only in `review.ts`.
- `isJoined` comes from `sync.ts` (the `ready` read of `panel sync` with `git.state === 'joined'`), passed in by the caller: `review.ts` never reads the `syncTab` atom (`sync.ts` exports `isJoinedRead($)` for the callers, and calls `refreshReview` after a `ready` read whose `waiting` or `blocked` differ from the last). When not joined the list is not read and nothing is drawn.
- `panel review --json` runs only with the view `sync`, the pane placed and `isJoined`: on selecting the tab, when the sidebar opens with it, when `panel sync`'s `waiting` or `blocked` changed, after an answer and after the panel's `sync now`. Not otherwise on the minute timer or at turn end. One at a time, one more when asked meanwhile; 15 s limit; exit 2 from the list read means the engine lacks it (a `show` that fails is only a failed read).
- A row whose id starts with `-` is opened without any answer button; it draws `cannot be answered: its id starts with -`.
- `panel review show <id> --json` on opening a row and after an answer.
- One answer at a time, taken before the first await; the row shows `working…`. Exit 0 closes the row; a `refused:` line is shown under it; anything else says `the answer may not have happened`. Every ending re-reads the list and the open item.
- A confirm is another button than the first, ignored within 500 ms (`DOUBLE_CLICK_MS` behaviour as `now.ts`), dropped when the sidebar closes or the row changes.
- `resetReview` wherever `resetSyncTab` is called; a read or answer begun before it is dropped.
- `Review` (the `review` action passed to `drawSidebar`): when the Sync tab is drawn and not `isReviewUnavailable()`, `pressView($, 'sync')`; else `submitReview($)`.

- [ ] **Step 1: Failing tests** in `register.test.ts`, following its Sync tab tests (the existing test `Review submits the fixed prompt` changes to the engine-without-the-command case): a not-joined `panel sync` with a non-empty review list draws no list; a cut-off answer; a second press within 500 ms does nothing; two presses run one answer; `/clear` while an answer is out drops it; the open row gone from a re-read closes; a `busy` refusal leaves the row answerable; the list is drawn; opening a row runs `panel review show`; `Approve` runs the exact argv; `Unblock` needs the second press; a refusal is shown and the list re-read; no read on a minute tick with unchanged counts; `Review` selects the tab and submits no prompt; with the command unknown `Review` submits the prompt as before.
- [ ] **Step 2:** Run `node scripts/panel-mod-copy.js "$(mktemp -d)/copy"` then `claude plugin test <that dir>`; the new tests fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** `claude plugin validate <dir>`, `claude plugin test <dir>` (make a fresh copy) and `npm run test:shim` pass; commit `feat: answer sync review items in the Sync tab`.

### Task 5: documentation

**Files:** Modify `docs/panel.md` (the Sync view section, the `Review` button in the Buttons row and warnings table, the paragraph on what the buttons change), `AGENTS.md` (the panel rows of WHERE TO LOOK: `panel review`, `review.ts`, `review-logic.js`, `review-draw.tsx`, and `sync unblock --shown`).

- [ ] **Step 1:** Write to match the spec and the code as built.
- [ ] **Step 2:** `npm run test:shim` passes (it checks the documents); commit `docs: answering review items in the panel`.

# Panel Search View Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `Search` view in the desktop sidebar that searches memories, knowledge and past sessions without changing metrics or ranking.

**Architecture:** A new read-only MCP tool `panel_search` serves memories and knowledge; past sessions use `transcript_search` unchanged. The panel gets pure logic in `search-logic.js`, drawing in `search-draw.tsx`, and state and calls in `now.ts`, reusing Now's open row, Pin and Forget.

**Tech Stack:** C# (.NET 10 NativeAOT), xUnit; Claude Code mod (TSX), `node --test`, `claude plugin test`.

**Spec:** docs/superpowers/specs/2026-12-24-panel-search-view-design.md (read it; it is read-only, never edit it)

## Global Constraints

- The terminal draws exactly what it draws today.
- `Search` is the fourth view button, between `Now` and `Stats`, drawn only where `canDrawBars` is true (2.1.355 and later).
- At most 10 results. Enter searches; nothing is searched while typing.
- `panel_search` arguments: `query` (required, not blank), `kind` (`memory` | `knowledge`, required). Preview at most 500 characters; remote content at most 20,000 characters, marked as cut.
- `_meta`: `{"anthropic/maxResultSizeChars":500000,"ui":{"visibility":["app"]}}`. The panel calls it with `{ asApp: true }`.
- The panel never falls back to `memory_search` or `kb_search`.
- Notices, verbatim: `searching…`, `nothing found`, `search failed`, `not available here`, `cut`. Under a `(... failed)` storage name: `search is not available` and no field. `postgres`: no `Past sessions`.
- Past sessions: `transcript_search` with `{ query, scope: 'all', top_k: 10 }`.
- Queries and result text are never logged; drawn text has control characters other than newline and tab removed.
- No `sprintf`, interpolated strings or `%A` in F#. No new dependency.
- Commits carry no AI attribution and no Co-Authored-By trailer.
- Never `git add -A`; stage named files.

## Review Focus

- A newer search (or a changed choice) while an older one is out: the older answer is dropped. (Task 3 test.)
- A result deleted between the search and the open: `no longer stored`, row removed. (Task 3 test.)
- Control characters in a result or hit: stripped, the drawing is not refused. (Task 2 test.)
- An answer that is not the expected JSON (the archive-off prose, a truncated answer): a message or `search failed`, never `nothing found`. (Task 2 test.)
- A scoped or blank query: blank searches nothing and sends no call. (Task 3 test.)

---

### Task 1: The `panel_search` tool

**Files:**
- Create: `src/TotalRecall.Server/Handlers/PanelSearchHandler.cs`
- Modify: `src/TotalRecall.Infrastructure/Search/HybridSearch.cs` (and the file declaring `HybridSearchOpts`)
- Modify: `src/TotalRecall.Server/ServerComposition.cs` (`BuildRegistry`, registered for every storage mode, with the remote backend where `kb_search` gets it)
- Modify: `src/TotalRecall.Server/ToolRegistry.cs` (the `_meta`), `src/TotalRecall.Server/JsonContext.cs` (DTOs)
- Modify: `catalog.json`, `docs/tools.md` (list; SQLite, Cortex and "45 core tools" counts, now 46), `docs/architecture.md` (the core handler counts), `AGENTS.md` (tool and handler counts)
- Test: `tests/TotalRecall.Server.Tests/PanelSearchHandlerTests.cs` (new), `DumpCatalogTests.cs`, `TranscriptToolHandlerTests.cs` (counts 56→57 and 57→58), `bin/shim/catalog.test.js` (it allows `_meta` only on four tools with only the size key: give `panel_search` its own expected `_meta`)

**Interfaces:**
- Produces: `HybridSearchOpts(..., bool Touch = true)`; `PanelSearchHandler(IEmbedder, IHybridSearch, IRemoteBackend? remote = null, string? scopeDefault = null)`, tool name `panel_search`.
- Wire format, a JSON object: `{"results":[{"id","content_type":"memory"|"knowledge","tier","project"?,"source"?,"score","preview","remote"?:true,"content"?,"cut"?:true}]}`. `remote`, `content` and `cut` appear only for remote knowledge results. Omitted fields are absent, not null.

- [ ] **Step 1: Write failing tests** in `PanelSearchHandlerTests.cs`, named:
  - `Memory_search_returns_results_with_a_preview_of_at_most_500_characters`
  - `Search_leaves_access_count_and_last_access_time_unchanged` (real SQLite store: store, search, `Get`, compare both)
  - `Search_asks_hybrid_search_not_to_touch` (recording fake: `opts.Touch == false`, tiers are every tier of the kind, `TopK == 10`, scopes = the default scope)
  - `Blank_query_and_unknown_kind_are_refused` (`ArgumentException`)
  - `Cortex_knowledge_comes_from_the_remote_with_content_cut_at_20000` (`remote: true`, `cut: true`, length 20000; a cut never splits a surrogate pair)
  - `Cortex_memory_search_stays_local`
  - `Unreachable_cortex_is_an_error_result` (`IsError == true`)
  - `Search_adds_no_retrieval_event_and_no_sync_queue_row` (through a composed SQLite or cortex registry, counting both before and after)
  - `Remote_results_are_limited_to_10`
  and in `DumpCatalogTests`: `panel_search` carries both `_meta` values, the tool count is 57, and `LocalCatalog_DeclaresTheResultLimitOnTheLargeAnswerToolsOnly` expects five marked tools.
- [ ] **Step 2: Run them and see them fail.** `dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~PanelSearch|FullyQualifiedName~DumpCatalog"`
- [ ] **Step 3: Implement.** `HybridSearch.Search` calls `_store.Update(... Touch ...)` only when `opts.Touch`. The handler takes no retrieval log and no sync queue, so it cannot record. Remote results are cut to the first 10 (`Take(10)`). Description: `Search for the desktop panel: reads memories or knowledge without recording a retrieval or counting an access`.
- [ ] **Step 4: Regenerate `catalog.json`** with `dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj -c Release` then `dotnet run --project src/TotalRecall.Host -c Release --no-build -- dump-catalog > catalog.json`, and update `docs/tools.md` (list and counts; `node --test scripts/host-docs.test.js` must pass) and the counts in `AGENTS.md`.
- [ ] **Step 5: Run the whole Server test project and `npm run test:shim`; all pass.**
- [ ] **Step 6: Commit** `feat: add a read-only panel_search tool`.

### Task 2: Search logic

**Files:**
- Create: `hooks/panel/search-logic.js`, `hooks/panel/search-logic.test.js`
- Modify: `scripts/run-shim-tests.js` only if `hooks/panel/*.test.js` are listed one by one.

**Interfaces:**
- Consumes: `textOfAnswer`, `rowOf`, `TEXT_MAX` from `now-logic.js` (export what is missing).
- Produces:
  - `EMPTY_SEARCH = { kind: 'memory', query: '', state: 'idle', notice: null, rows: [], older: [] }`
  - `KINDS = [['memory','Memories'],['knowledge','Knowledge'],['session','Past sessions']]`, `kindsFor(storage)` (drops `session` for `postgres`)
  - `readPanelSearch(answer) -> { state: 'ready', rows, texts } | { state: 'failed' }`
  - `readTranscripts(answer) -> { state: 'ready', rows, texts } | { state: 'message', notice } | { state: 'failed' }`
  - A row is `{ id, type: 'memory'|'knowledge'|'session', project, preview, isRemote, note }`; `texts` is a `Map` from id to the full text, holding only remote and session rows. `note` is the dim line: the project or `global` (memory), the source or `no source` (knowledge), `<project> · <YYYY-MM-DD>` (session). A remote row's text ends with a line `cut` when the answer said so.

- [ ] **Step 1: Write failing tests**, using answers shaped as the engine sends them (`{ content: [{ type: 'text', text: JSON.stringify(...) }] }`):
  - rows from a `panel_search` answer, memory and knowledge, with the notes above;
  - a remote result yields `isRemote: true`, a text in `texts`, and `cut`;
  - a transcript hit `{ id: 12, session: 'claude-code:abc', project: 'o/r', ts: '2026-12-01T10:00:00Z', text: 'User: hello\nmore' }` yields id `'12'`, preview `User: hello`, note `o/r · 2026-12-01`;
  - control characters are removed from previews and texts;
  - `{"enabled":false,"hint":...}` (archive off) and `{"enabled":true,"available":false,"hint":...}` (not set up) give `message` with the `hint` (check `TranscriptToolAnswers` for the exact strings);
  - `{"results":[],"note":"nothing is archived yet; ..."}` gives `message` with the `note`;
  - `isError`, unparseable text, or JSON with no `results` array (such as `{"status":"not_ready"}`) gives `failed`, never `ready` with no rows, for both readers (`readTranscripts` checks `enabled === false` and `available === false` first, so those two answers are `message`);
  - a knowledge `source` with a control character or newline is cleaned and cut in `note` (the same line cleaning as previews);
  - `kindsFor('postgres')` has two kinds, `kindsFor('sqlite')` three.
- [ ] **Step 2: Run and see them fail.** `node --test hooks/panel/search-logic.test.js`
- [ ] **Step 3: Implement** `search-logic.js` as plain JavaScript with no mod API.
- [ ] **Step 4: Run the tests and `npm run test:shim`; all pass.**
- [ ] **Step 5: Commit** `feat: read panel search answers`.

### Task 3: The Search view

**Files:**
- Create: `hooks/panel/search-draw.tsx`
- Modify: `hooks/panel/now.ts` (the `search` atom, `runSearch`, `setKind`, rows of list `results`, open/forget/update/reset), `now-logic.js` (`openModel` reuse), `draw.tsx` (`VIEWS`, `SidebarViews.press.search`; the tab only when `isLined`), `register.tsx` (wiring, `pressView`), `types/index.d.ts` (`PanelSearch`, `'search'` view, `'results'` list, `'session'` row type), `docs/panel.md`, `AGENTS.md` (panel row)
- Test: `hooks/panel/register.test.ts`, `now-logic.test.js`

**Interfaces:**
- Consumes: Task 1's `panel_search`; Task 2's exports.
- Produces (now.ts): `runSearch($, query: string, storage: string | null): Promise<void>`, `setKind($, kind, storage): Promise<void>`, `searchDrawing($, width, store)`.

Behaviour, from the spec:
- `Select` (key `search-kind`) then `Input` (key `search-query`, submit label `search`, `value` the last searched query) then rows. `onSubmit` starts the search from a `$.clock.after(0, ...)`, as the other presses do.
- `callServer` passes `{ asApp: true }` for `panel_search` only. A thrown call (unknown tool, no server) is `not available here`; an `isError` answer is `search failed`.
- One search's answer is taken only if no newer search and no reset came since (the pattern of `scanOut`).
- The `search` atom is declared and used in `now.ts` (the loader refuses an imported atom). Full texts of remote and session rows live in a module variable.
- Rows open through `pressRow($, 'results', id)`: memory and local knowledge read with `memory_get`; remote and session rows show their held text with no buttons.
- `showsPins` includes the `search` view when results are on show; a finished search owes the pins.
- A forget, delete or update by anyone removes or fixes the result row, as for the other lists.
- `resetNow` empties the search atom, its texts and the in-flight token **before** its early return for an already empty `now` value; changing view keeps them.

- [ ] **Step 1: Write failing tests** in `register.test.ts`, following the Now view's tests:
  - the desktop on 2.1.355 draws the `Search` tab; 2.1.346 does not; the terminal tree is unchanged;
  - submitting `cache` calls `panel_search` with `{ query: 'cache', kind: 'memory' }` and draws the rows;
  - a blank submit makes no call;
  - changing the choice after a search searches again; a slower first answer is dropped;
  - `Past sessions` calls `transcript_search` with `{ query, scope: 'all', top_k: 10 }`;
  - an unknown tool draws `not available here` and no other search tool is called;
  - opening a memory result calls `memory_get` and offers `Pin` and `Forget`; a session result offers none;
  - a result that `memory_get` says is gone draws `no longer stored`;
  - a `(... failed)` storage name draws `search is not available` and no `Input`;
  - searches add nothing to the Overview counts and submit no prompt;
  - `/clear` from the Overview with empty Now lists still empties the search.
- [ ] **Step 2: Run and see them fail.** `node scripts/panel-mod-copy.js <empty dir> && claude plugin test <empty dir>`
- [ ] **Step 3: Implement** the wiring and `search-draw.tsx` (reuse `drawRow`).
- [ ] **Step 4: Update `docs/panel.md`** (a `Search` section: what it searches, Enter, what opens, what it leaves unchanged, when it is not available) and the panel row of `AGENTS.md`.
- [ ] **Step 5: Run `claude plugin validate`, `claude plugin test` on a fresh copy, `npm run test:shim`; all pass.**
- [ ] **Step 6: Commit** `feat: add the panel's Search view`.

## After the tasks: live check (main session, with the person, before the pull request)

Not a task for an implementer. Run a build of this branch's engine and mod in the desktop app (`scripts/panel-mod-copy.js`, with the built engine in the copy's `binaries/`), then:

1. `panel_search` is callable from the panel and is not in the model's tool list. If the model still sees it, ship it and say so in the pull request. If the panel cannot call it while hidden, drop `ui.visibility` from its `_meta` (with `catalog.json`, `DumpCatalogTests` and `bin/shim/catalog.test.js`), and say so in the pull request.
2. A search finds a stored memory; it opens in full.
3. `eval_report` and that memory's access count and last-access time are the same after the search as before.

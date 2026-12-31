# Paseo Panel Part 4: Memory Actions Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** From the Paseo panel's `Memory` tab a person searches memory, adds, edits, pins, unpins, forgets and clears near-duplicates.

**Architecture:** A new engine command, `total-recall panel act`, reads one JSON request on standard input and runs the server's own tool handler for it, after checking read-only that the database may be written. The Paseo daemon runs it once per action, one at a time. The tab reuses the Claude Code panel's pure readers, copied by `scripts/sync-paseo-logic.js`.

**Tech Stack:** C# (.NET 10 NativeAOT), xUnit; Paseo plugin API 0.22.4, React Native, react-query, zod; `node:test`.

**Spec:** `docs/superpowers/specs/2026-12-30-paseo-panel-memory-actions-design.md`

## Global Constraints

- Tools, and no others: `memory_store`, `memory_update`, `memory_delete`, `memory_pin`, `memory_unpin`, `panel_search`, `insights`, each run by the handler the server uses.
- The command never creates or upgrades a database, imports, sweeps, syncs or checks for an update, and writes no file but the database.
- Refused: no database, another schema version, embeddings of another embedder, `postgres`, a fallback store. A refused database is left byte for byte as it was.
- Exit 0 with a state for every outcome it can name; 2 for an engine without the command.
- The daemon runs one action at a time, limit 60 s, host owner only. No memory text in any log or process argument.
- An action only on a card whose whole text is shown; one change at a time; a second press to forget; no changes on a fallback store.
- AOT: source-generated or hand-written JSON only; no reflection serialization.
- Commits: conventional, no trailers. No push, no merge.

## Rulings in this plan

- The request `{}` checks only: it answers whether actions may run, and the pin length limit. The spec needs both (`says why the actions are off`, `Pin` offered within the limit) and it runs no tool.
- A database whose embeddings carry no stamp is refused as `embedder`: any database a server has run on has one.
- `This project` is resolved by the engine from a `projectDir` in the request. A folder that names no project answers `noProject` and stores nothing.

## Review Focus

- A write cut off by the 60 s limit: the panel says it may not have happened and reads again; it never reports success.
- An engine that exits before reading its input (an older one): the daemon must not crash on the broken pipe.
- A second press that lands before the first action answered (double `Add`, double `Forget`): one write only.
- An edit that fails: the modal stays open with the typed text.
- A memory forgotten or edited while it is also in a search result, the agent's lists and the duplicates: no stale text, no action on it.

## File Structure

- `src/TotalRecall.Server/PanelAct.cs` (new): the request, the gate, the dispatch, the answer.
- `src/TotalRecall.Host/Program.cs`: routes `panel act` to it.
- `paseo/server/run-panel.js`: standard input. `paseo/server/actions.js` (new): the queue and the answers.
- `paseo/shared/contracts.ts`, `index.server.ts`: four RPCs.
- `paseo/client/memory.tsx`: the tab; `memory-search.tsx`, `memory-actions.tsx`, `memory-duplicates.tsx` (new).

---

### Task 1: The gate of `panel act`

**Files:**
- Create: `src/TotalRecall.Server/PanelAct.cs`, `tests/TotalRecall.Server.Tests/PanelActTests.cs`
- Modify: `src/TotalRecall.Infrastructure/Storage/Schema.cs` (expose `public static int LatestVersion => Migrations.Length;` on `MigrationRunner`)

**Interfaces:**
- Produces:
  - `public static Task<int> PanelAct.RunAsync(TextReader input, TextWriter output, PanelActOptions? options = null)`; returns 0.
  - `public sealed record PanelActOptions(Func<Core.Config.TotalRecallConfig> LoadConfig, Func<string> DbPath, Func<Core.Config.EmbeddingConfig, IEmbedder> CreateEmbedder, string? PathVariable)`; null means `ConfigLoader` and `EmbedderFactory.CreateFromConfig`.
  - Answers, one line: `{"state":"ready","pinMaxChars":N}` for `{}`; `{"state":"refused","reason":R}` with R one of `badRequest`, `noDatabase`, `version`, `embedder`, `postgres`, `fallback`, `locked`, `failed`.

- [ ] **Step 1: Write the failing tests.** A temp directory, a database made with `MigrationRunner.RunMigrations` and stamped with the fake embedder's descriptor. Tests, each asserting the exact answer line:
  - `Check_ReadyDatabase_AnswersReadyWithThePinLimit` (`tiers.hot.max_content_chars` default 1200).
  - `NoDatabase_IsRefused_AndNoneIsCreated`.
  - `OlderSchema_...` and `NewerSchema_...` → `version`; `OtherEmbedder_...` and `NoStamp_...` → `embedder`.
  - `Postgres_...` → `postgres`; `CortexWithoutItsSettings_...` and `GitThatCannotWork_...` (empty `PathVariable`) → `fallback`.
  - `PendingWal_...` (a `-wal` file alone) → `locked`.
  - `NotJson`, `AnArray`, `UnknownTool` (`config_set`) → `badRequest`.
  - Every database refusal also asserts the file's bytes are unchanged and no `-wal`/`-shm` appeared.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Server.Tests --filter FullyQualifiedName~PanelActTests`. Expected: build failure, `PanelAct` does not exist.
- [ ] **Step 3: Implement.** Order: parse the request; load config; storage mode by `Core.SyncSetup.effectiveMode` as `ServerComposition` does (cortex without `[cortex]`, and git with a `GitSyncStartupCheck.Problem`, are `fallback`); open with `ReadOnlyDatabase.Open(path, 2)` (no connection and no reason: `noDatabase`; a reason: `locked`); compare `MAX(version)` of `_schema_version` with `LatestVersion` (a missing table is `version`); compare `EmbedderFingerprint.ReadStamp(new ReadOnlyMeta(conn))` with the descriptor of the created embedder; close. Any other exception: `ExceptionLogger.LogChain` to stderr, `failed`.
- [ ] **Step 4: Run the tests.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: add the checks of panel act`.

### Task 2: The tools, and the command

**Files:**
- Modify: `src/TotalRecall.Server/PanelAct.cs`, `src/TotalRecall.Server/Handlers/InsightsHandler.cs`, `src/TotalRecall.Host/Program.cs`, `AGENTS.md` (WHERE TO LOOK row)
- Test: `tests/TotalRecall.Server.Tests/PanelActTests.cs`

**Interfaces:**
- Consumes: Task 1.
- Produces:
  - Request `{"tool":T,"arguments":{...},"projectDir":"/abs"?}`.
  - Answer `{"state":"done","result":{"content":[{"type":"text","text":S}],"isError":true?}}` (the server's `ToolCallResult`), or `{"state":"refused","reason":R}` with R also `noProject`.
  - `internal static InsightsHandler InsightsHandler.ForDatabase(Core.Config.TotalRecallConfig cfg, string dbPath, Func<Core.Config.EmbeddingConfig, IEmbedder> createEmbedder)`.

- [ ] **Step 1: Write the failing tests.**
  - `Store_AddsTheMemory`, `Update_ChangesTheText`, `Delete_Removes`, `Pin_SetsSticky`, `Unpin_MovesToWarm`, `Search_FindsIt` (`kind` memory) and `Insights_AnswersNearDuplicates` (two equal texts), each through `RunAsync` and checked in the database.
  - `PinTooLong_IsAnErrorResultNamingTheLimit` (`isError`, text holds `hot entries are limited to`), entry unchanged.
  - `Store_WithProjectDir_UsesItsProject` (a temp git repo with an origin → `owner/repo`); `Store_WithAFolderThatIsNoProject_IsNoProject` and stores nothing.
  - `Cortex_QueuesTheChange` (the `sync_queue` row count rises; no request leaves).
- [ ] **Step 2: Run.** Expected: FAIL, the tools answer `badRequest` or nothing.
- [ ] **Step 3: Implement.** After the gate, open with `SqliteConnection.Open` (no `RunMigrations`) and build only the asked handler, with the constructor arguments of `ServerComposition.BuildRegistry` (scope default, pinned and hot limits, compaction log, config snapshot null). Cortex: `RoutingStore` + `SyncQueue` + `CortexClient`, the client also as `panel_search`'s remote backend. `InsightsHandler.ForDatabase` opens its context on that path without migrating. An exception from a handler goes through `ErrorTranslator.Translate` into a `done` answer. In `Program.Main`, before `CliApp`: `panel act` with no further argument sets UTF-8 on both streams and calls `PanelAct.RunAsync(Console.In, Console.Out)`; with more, exit 2.
- [ ] **Step 4: Run** the class, then `dotnet test src/TotalRecall.sln --filter "Category!=Integration"`. Expected: PASS.
- [ ] **Step 5: AOT check.** `dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r linux-x64 -p:PublishAot=true -p:Version=4.32.0`, then on a throwaway `TOTAL_RECALL_HOME` seeded by one `serve` call, pipe `{}`, a store, a search and an insights request into `total-recall panel act`. Expected: `ready`, then three `done` answers without `isError`.
- [ ] **Step 6: Commit** `feat: add panel act, one memory action without a server`.

### Task 3: The daemon

**Files:**
- Modify: `paseo/server/run-panel.js`, `paseo/shared/contracts.ts`, `paseo/index.server.ts`, `scripts/sync-paseo-logic.js` (`NAMES` gains `search-logic.js`, `stats-logic.js`), and its test
- Create: `paseo/server/actions.js`, `paseo/server/actions.test.js`; generated `paseo/shared/panel/{search,stats}-logic.js`

**Interfaces:**
- Consumes: the answers of Tasks 1 and 2; `storeOf`, `findEngine`; `readPanelSearch`, `readScan`, `pinNotice`, `readDeleted`, `isDone`.
- Produces:
  - `runPanel({ binary, args, env, timeoutMs, input })`: `input` is written to standard input; a run killed by the limit answers `{ state: 'timedOut' }`.
  - `createActions({ find, run, settings, home, env, log })` → `{ check(), search({kind, query}), change(action), duplicates() }`.
  - RPCs: `memory.check` → `{state:"ready",pinMaxChars}` | `{state:"off",reason}`; `memory.search {kind:"memory"|"knowledge", query}` → `{state:"ready",rows:(row & {note:string, text:string|null})[]}` | `{state:"off",reason}`; `memory.change` with input one of `{do:"add",text,projectDir:string|null,pin:boolean}`, `{do:"edit",id,text}`, `{do:"forget"|"pin"|"unpin",id}` → `{state:"done"}` | `{state:"notDone",message}` | `{state:"off",reason}`; `memory.duplicates` → `{state:"ready",scanned,scannable,groups:Row[][]}` | `{state:"off",reason}`.
  - `reason`: the engine's refusal names, plus `tooOld`, `missing`, `noFolder`, `timedOut`.

- [ ] **Step 1: Write the failing tests** in `actions.test.js` with a fake `run`:
  - the request is on `input` and `args` is exactly `['panel','act']` (no memory text in it); `timeoutMs` is 60000.
  - two changes started together run one after the other; one that throws does not stop the next.
  - `add` sends `memory_store` with `{content, pinned}` and `projectDir` only for `This project`; `forget` answering `deleted:false` is `notDone`; a too-long pin is `notDone` with `too long to pin`; `timedOut` on a change is `notDone` with `may not have happened`.
  - `tooOld`, a refusal and a missing engine give `off` with that reason; the log lines hold no text of the request.
  - in `run-panel.test.js`: a child that exits without reading a 1 MB input resolves, and nothing is thrown.
- [ ] **Step 2: Run** `cd paseo && node --test server/`. Expected: FAIL.
- [ ] **Step 3: Implement.** `child.stdin.on('error', () => {})` before `end(input)`. The query is cut to 2,000 characters. Register the four RPCs with no permission name. Run `node scripts/sync-paseo-logic.js`.
- [ ] **Step 4: Run** `node --test server/ shared/`, `npm run typecheck` in `paseo/`, and `npm run test:shim` at the root. Expected: PASS.
- [ ] **Step 5: Commit** `feat: run Paseo memory actions through the engine`.

### Task 4: Search, add and the card actions

**Files:**
- Create: `paseo/client/memory-search.tsx`, `paseo/client/memory-actions.tsx`, `paseo/shared/actions.js`, `paseo/shared/actions.test.js`
- Modify: `paseo/client/memory.tsx`, `paseo/client/panel.tsx` (passes `projectDir`, `sync` and whether the status is known)

**Interfaces:**
- Consumes: the four RPCs; `confirmLabel`, `isFallbackStore`.
- Produces, in `shared/actions.js`: `offText(reason)`; `actionsFor({ isShown, isRemote, type, isPinned, isOff, isBusy })` → list of `'edit' | 'pin' | 'unpin' | 'forget'`; `confirm(now)` → `{ press(at): boolean }`, true only for a second press 500 ms or more later; `canPin(text, pinMaxChars)`; `applyChange({ gone, edited }, change)`.

- [ ] **Step 1: Write the failing tests** for those functions: no action on a text not shown, a knowledge or remote row, a fallback store, or while busy; `pin` xor `unpin`; a press 499 ms later does not confirm; `canPin` at the limit and one over; a forgotten id is gone and an edited one carries its new preview; one `offText` per reason (`tooOld`: `update total-recall to change memories here`).
- [ ] **Step 2: Run** `node --test shared/`. Expected: FAIL.
- [ ] **Step 3: Implement** the functions, then the screen. Top to bottom: search `TextInput` (enter runs it; `Memories` | `Knowledge`; clearing it brings the lists back), `Add` (modal: multiline text, `This project` | `Everywhere`, default `This project`, `Pin` enabled only while `canPin`), then results or the three lists. An open memory card draws the buttons of `actionsFor`; `Edit` opens a modal with the whole text. A failed change shows its message by the card or in the modal, which stays open with the text. One change at a time across the tab. After a change: invalidate `["memory.pins"]` and `["memory.get", id]`, run the search again, apply `applyChange`. When `memory.check` answers `off`, the tab draws `offText` and no `Add`, no search and no buttons.
- [ ] **Step 4: Run** `node --test server/ shared/` and `npm run typecheck`. Expected: PASS.
- [ ] **Step 5: Commit** `feat: search, add, edit, pin and forget memories in Paseo`.

### Task 5: Find duplicates, and the docs

**Files:**
- Create: `paseo/client/memory-duplicates.tsx`
- Modify: `paseo/client/memory.tsx`, `paseo/shared/actions.js` and its test, `paseo/README.md`, `PRIVACY.md` if it says the Paseo panel only reads

**Interfaces:**
- Consumes: `memory.duplicates`; `withoutDup`, `withDupText`; the card of Task 4.

- [ ] **Step 1: Write the failing test** `a forgotten member leaves its group, and a group of one goes` for `applyChange` with `groups`.
- [ ] **Step 2: Run** `node --test shared/`. Expected: FAIL.
- [ ] **Step 3: Implement.** `Find duplicates` runs on press only, shows `checking…`, then the groups with `checked N of M`, or `no near-duplicates found`. A member opens and offers `Forget` only. The README says what can be changed from the panel and that each search and change loads the model once.
- [ ] **Step 4: Run** `node --test server/ shared/`, `npm run typecheck`, `npm run test:shim`, then `paseo plugin reload total-recall`. Expected: PASS and `Plugin ready`.
- [ ] **Step 5: Commit** `feat: clear near-duplicate memories in Paseo`.

## Hand check

The installed engine has no `panel act` until a release, so copy a local publish (Task 2, Step 5) into this worktree's `binaries/linux-x64/` (git ignores it) and set the plugin's install folder setting to the worktree root, then: search, add to this project and everywhere, edit, pin, unpin, forget, find duplicates; and with the setting cleared, see `update total-recall to change memories here`.

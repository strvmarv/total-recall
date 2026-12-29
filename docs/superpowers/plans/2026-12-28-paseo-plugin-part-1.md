# Paseo Panel, Part 1 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A read-only total-recall tab in Paseo that follows the focused agent, installed from the `paseo/` folder.

**Architecture:** Two new read-only engine commands give the pinned list and one whole entry. A Paseo plugin's daemon side finds the installed engine, runs its `panel` commands and folds the agent's timeline with the Claude Code panel's own logic; its client side only draws.

**Tech Stack:** C#/.NET NativeAOT and xUnit; plain ESM JavaScript with `node --test`; TypeScript and React Native for the plugin's entries and client (`@getpaseo/plugin` 0.22.4).

**Spec:** `docs/superpowers/specs/2026-12-28-paseo-plugin-design.md`

## Global Constraints

- Nothing here changes the database: no migration, re-embed, sync, new file, `serve`, `session_start` or `bin/start.js`.
- Panel commands exit 0 whatever they could read, 2 on wrong usage, use no network and load no model. NativeAOT: build JSON with `JsonWriter`; no reflection JSON, no F# `ToString()`.
- RPCs and the subscription leave `permissions` unset (owner-only).
- Memory text never goes to a log. A failure logs the command name only.
- Modules with tests are plain `.js`, zero dependencies, and run on Node 20. `client/` uses React Native primitives and `theme` colours only: no DOM, no HTML elements.
- `paseo/package.json` is `private`; nothing in the release workflow or `sync-version.js` changes.
- `hooks/panel/*.js` are not edited. No co-author or other trailers in commits.

## Review Focus

1. A tool answer that is not an object (text, MCP content blocks, cut JSON): the call counts, no row, no crash. Task 4.
2. `total-recall` on `PATH` is an unrelated program or a dangling link: skipped, never run. Task 3.
3. Switching agents while the first one's history is still loading: the old agent's figures never appear. Task 5 (abort), Task 7.
4. A memory id that starts with `-`, or a text with control characters: opens, and draws cleanly. Tasks 1 and 6.
5. The daemon started without `total-recall` on `PATH` or without `HOME`: a message, not an exception. Task 3.

---

### Task 1: `panel pins` and `panel show`

**Files:**
- Create: `src/TotalRecall.Infrastructure/Panel/PanelMemoryReader.cs`, `src/TotalRecall.Cli/Commands/Panel/PanelPinsCommand.cs`, `PanelShowCommand.cs`
- Modify: `src/TotalRecall.Cli/CliApp.cs:230-233` (register both), `docs/panel.md` ("What it runs": one sentence, that the engine also has these two read-only commands and the Claude Code panel does not use them)
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelMemoryReaderTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/PanelMemoryCommandTests.cs`

**Interfaces:**
- Produces, C#:
  - `record PanelPinRow(string Id, string ContentType, string Content, string? Project)`
  - `record PanelPinList(IReadOnlyList<PanelPinRow> Pins, int Total)`
  - `record PanelEntry(string State, string? ContentType, string? Project, string? Text)`; `State` is `shown`, `gone` or `unreadable`
  - `PanelMemoryReader.Pins(Func<TotalRecallConfig> loadConfig, Func<string> dbPath) -> PanelPinList?`, `.Show(loadConfig, dbPath, string id) -> PanelEntry`, `.ToJson(...)` for each. Neither read throws.
- Produces, on stdout (one line):
  - `panel pins [--json]`: `{"pins":[{"id":"…","content_type":"memory","content":"…","project":null}],"total":5}`, or `{"pins":null,"total":null}`
  - `panel show <id> [--json]`: `{"state":"shown","content_type":"memory","project":null,"text":"…"}`, `{"state":"gone"}`, `{"state":"unreadable"}`

Rules: at most 200 pins, pinned memories then pinned knowledge, all projects, in `store.List` order; `content` is the first 1,000 UTF-16 units, never half a surrogate pair; `total` is the real count. `Show` looks through `TierNames.AllTablePairs`. Open with `ReadOnlyDatabase.Open(path, 2)`. `postgres` is unread. No database file: `Pins` is an empty list with total 0, `Show` is `gone`. `show`'s first argument is always the id, whatever it looks like. Follow `PanelStatusReader` for the mode check and `PanelReviewCommand` for constructors, usage text and plain output.

- [ ] **Step 1: Write the failing reader tests** (seed as `PanelStatusReaderTests` does)

```csharp
Pins_ListsEveryProjectsPins_MemoriesFirst        // global + acme/widgets + pinned knowledge; unpinned absent
Pins_CutsAt1000UnitsWithoutHalfAPair             // 999 'a' + "😀" => Content.Length == 999
Pins_StopAt200_TotalSaysHowMany                  // 201 pins => Pins.Count == 200, Total == 201
Show_FindsAnEntryInAnyTier                       // warm memory, cold knowledge => "shown", whole text
Show_UnknownId_IsGone
NoDatabase_PinsAreEmpty_ShowIsGone_NothingCreated // Assert.False(File.Exists(_db)); its directory not created
Postgres_IsUnread                                // Pins null, Show "unreadable"; dbPath delegate throws if called
OldSchema_FileIsUnchanged                        // drop the sticky column's table, Hash(_db) equal before and after, no -wal/-shm
```

- [ ] **Step 2: Run them, expect a compile failure**

Run: `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~PanelMemoryReaderTests"`

- [ ] **Step 3: Implement `PanelMemoryReader`**, then run again. Expected: PASS.
- [ ] **Step 4: Write the failing command tests**: `Pins_Json_IsOneLine`, `Show_IdStartingWithADash_IsAnId` (`["-x1","--json"]`), `Show_WithoutId_Exits2WithUsage`, `Unread_StillExits0`, `BothCommands_AreRegistered`.
- [ ] **Step 5: Implement and register the commands.** Run: `dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~Panel"`. Expected: PASS.
- [ ] **Step 6: Commit** `feat: read-only panel pins and panel show commands`

### Task 2: The plugin folder and the copied logic

**Files:**
- Create: `paseo/paseo-plugin.json`, `package.json`, `package-lock.json`, `tsconfig.json`, `.gitignore`, `README.md`, `index.client.tsx`, `index.server.ts`, `client/panel.tsx`, `scripts/sync-paseo-logic.js`, `scripts/sync-paseo-logic.test.js`
- Generated: `paseo/shared/panel/logic.js`, `paseo/shared/panel/now-logic.js`
- Modify: `scripts/run-shim-tests.js` (add `paseo/` and `scripts/sync-paseo-logic.test.js`), `.github/workflows/dotnet-ci.yml`

**Interfaces:**
- Produces: `node scripts/sync-paseo-logic.js [--check] [--root <dir>]`; exit 0 in step, 1 when a copy differs or is missing. First line of each copy: `// Generated from hooks/panel/<name> by scripts/sync-paseo-logic.js. Do not edit.`, then the source byte for byte.
- Produces: panel id `total-recall`, a workspace panel that Task 7 fills.

- [ ] **Step 1: Write the failing test** for the script on a temporary root: writes both copies; `--check` passes, then fails after one byte changes and when a copy is missing; and `--check` on the real repository passes.
- [ ] **Step 2: Implement the script and generate the copies.** Run: `node --test scripts/sync-paseo-logic.test.js`. Expected: PASS.
- [ ] **Step 3: Scaffold.** Start from `paseo plugin init` output in a scratch folder and keep its versions. Manifest: id `total-recall`, name `total-recall`, description `Shows what your agents recall and store, and the state of your memory store`, `requirements.paseo` `>=0.22.4`. `package.json`: name `@strvmarv/paseo-total-recall`, version `0.0.0`, `private: true`, `type: "module"`. `tsconfig.json`: add `allowJs: true`, `checkJs: false` and include `**/*.js`. Remove the greeting example.
- [ ] **Step 4: Register a placeholder panel**: `addWorkspacePanel` with `locations: ["explorer", "workspace"]`, `icon: "Brain"`, `minWidth: 280`, and a workspace Command Center item `Open total-recall panel` that opens it with placement `{ type: "explorer" }` and calls `explorer.show()`.
- [ ] **Step 5: Add the CI job `paseo-plugin`**: Node 22, `npm ci --ignore-scripts` and `npm run typecheck` in `paseo/`.
- [ ] **Step 6: Verify.** Run in `paseo/`: `npm install && npm run typecheck`, expected clean. Run `npm run test:shim` and `node scripts/sync-version.js --check`, expected PASS.
- [ ] **Step 7: Install it, once the person agrees**: `paseo plugin install <abs>/paseo` and `paseo plugin ls`. Expected: `total-recall … running`, and the Command Center item opens an empty tab. This proves the packaging before anything is built on it.
- [ ] **Step 8: Commit** `feat: scaffold the Paseo plugin`

### Task 3: Finding and running the engine

**Files:**
- Create: `paseo/server/engine.js`, `paseo/server/run-panel.js`
- Test: `paseo/server/engine.test.js`, `paseo/server/run-panel.test.js`

**Interfaces:**
- Produces:
  - `findEngine({ installDir, env, platform, arch, home }) -> { state: 'ready', root, binary, version } | { state: 'missing' }`; synchronous, never throws
  - `storeOf({ dataDir, env }) -> { env, path }`: the child's environment, and the data folder or database file to show (`path` is null when unknown)
  - `runPanel({ binary, args, env, timeoutMs = 15000 }) -> Promise<{ state: 'ok', value } | { state: 'tooOld' } | { state: 'failed' }>`; never rejects

Rules. An install root is a directory whose `package.json` is named `@strvmarv/total-recall`; its engine is `binaries/<rid>/total-recall[.exe]` and must pass the rules of `payloadIntact` (`scripts/fetch-binary.js:149`). `version` is that `package.json`'s. A non-empty `installDir` is the only candidate. Otherwise: for each absolute `PATH` entry, the first `total-recall`, `.cmd` or `.exe`, by its real path up to the nearest install root, else `<entry>/node_modules/@strvmarv/total-recall`; and every `installPath` under keys starting `total-recall@` in `<CLAUDE_CONFIG_DIR or home/.claude>/plugins/installed_plugins.json`. The highest version wins (SemVer order, a prerelease below its release); on a tie, `PATH`.

`storeOf`: a set `dataDir` becomes `TOTAL_RECALL_HOME` and removes `TOTAL_RECALL_DB_PATH`, which would win over it. `runPanel` uses `execFile` with no shell, `windowsHide`, `maxBuffer` 32 MiB and the engine's own folder as `cwd`. Exit 2 is `tooOld`; a timeout, another exit code or output that is not one JSON object is `failed`.

- [ ] **Step 1: Write the failing engine tests** over temporary trees: symlink on `PATH`; Windows-style shim beside `node_modules`; newest of two; `4.33.0` over `4.33.0-beta.1`; `installDir` wins although older, and gives `missing` when unusable; foreign `total-recall`, dangling link, relative `PATH` entry and corrupt `installed_plugins.json` are skipped; no `PATH` and no `HOME` give `missing`; unsupported platform gives `missing`; a truncated model gives `missing`. For the model cases also assert the same verdict as `payloadIntact` imported from `scripts/fetch-binary.js`.
- [ ] **Step 2: Implement `engine.js`.** Run: `node --test paseo/server/engine.test.js`. Expected: PASS.
- [ ] **Step 3: Write the failing runner tests** with `process.execPath` and small scripts as the binary: JSON gives `ok`; exit 2 `tooOld`; exit 1, `not json`, `[]` and a sleeping child with `timeoutMs: 200` give `failed`; a missing binary gives `failed`; `storeOf` sets and removes the two variables and names the file when only `TOTAL_RECALL_DB_PATH` is set.
- [ ] **Step 4: Implement `run-panel.js` with `storeOf`.** Expected: PASS.
- [ ] **Step 5: Commit** `feat: Paseo plugin finds and runs the installed engine`

### Task 4: Folding an agent's calls

**Files:**
- Create: `paseo/server/session-fold.js`; `paseo/server/fixtures/claude-timeline.json` (items in the shape under "What was checked" in the spec, with invented text, never a real session's)
- Test: `paseo/server/session-fold.test.js`

**Interfaces:**
- Consumes: `countAfter`, `sessionServer` from `shared/panel/logic.js`; `EMPTY_NOW`, `recordCall`, `changesPins` from `now-logic.js`
- Produces:
  - `toolNameOf(item) -> 'mcp__total-recall__<tool>' | null`
  - `answerTextOf(detail) -> string | undefined`
  - `emptyFold() -> Fold`; `foldItem(fold, item) -> Fold` (the same object when nothing changed)
  - `viewOf(fold, { since, turnEnds }) -> SessionView`, where `SessionView = { counts: {searches, used, stored}, recalled: {rows, older}, stored: {rows, older}, server, since, turnEnds, pinsRevision }`; `older` is a number, `server` is `sessionServer`'s value or null, rows are `now-logic.js` rows

Rules. A call is ours by the spec's `mcp.server` rule, else by `TOOL_PREFIXES`. It is folded once per `callId`, when `status` is `completed`, `failed` or `canceled`; the last two count as failed. The answer is `detail.output.output`, else `detail.output`: a string as it is, MCP text blocks joined, any other object as JSON, anything else undefined. A call for which `changesPins` is true adds one to `pinsRevision`.

- [ ] **Step 1: Write the failing tests**: search raises `searches` and adds its rows newest first; `memory_feedback` with `used: false` counts nothing; running then completed counts once; the same `callId` twice counts once; failed counts nothing; `memory_delete` removes the row; `session_start` with `storage: "sqlite (cortex failed)"` gives `server.isFallback === true`; servers `plugin_total-recall_total-recall`, `total-recall`, `total_recall` are ours, `my-total-recall-notes` and `github` are not; answers as text, as `{content:[{type:'text',text}]}`, as an array and as cut JSON all count, and only readable ones add rows; `foldItem` returns the same object for a foreign tool.
- [ ] **Step 2: Implement.** Run: `node --test paseo/server/session-fold.test.js`. Expected: PASS.
- [ ] **Step 3: Commit** `feat: fold total-recall calls from a Paseo timeline`

### Task 5: Watching an agent

**Files:**
- Create: `paseo/server/session-watch.js`
- Test: `paseo/server/session-watch.test.js`

**Interfaces:**
- Consumes: Task 4
- Produces: `watchSession({ timeline, push, signal, maxEntries = 2000, pageSize = 200, delayMs = 250 }) -> () => void`. `timeline` needs `subscribe(handler)` (returns a function with `ready`) and `refetch(options)`. `push` gets `{ type: 'session', session: SessionView }` or `{ type: 'unavailable' }`.

Order of work, once per generation:

1. Subscribe once and await `ready`; hold live `timeline` items.
2. `refetch({ direction: 'tail', limit: pageSize, projection: 'projected' })`, then `direction: 'before'` with `cursor: startCursor` while `hasOlder` and under `maxEntries`.
3. Drop entries whose `seqStart` lies in a page's `retirements` range `[retireFromSeq, seq)`. Fold oldest first, then the held items, then push. `since` is the oldest entry's timestamp when `hasOlder` is still true, else null.
4. Live: fold, and push at most once per `delayMs`, only when something changed. `turn_completed`, `turn_failed` and `turn_canceled` add one to `turnEnds` and push.

`replacement`, `rewind` and `subscription_restored` start a new generation, and what an older one still returns is dropped. A page with `reset`, `staleCursor`, `gap`, an `error` or another `epoch` also starts again, three times at most, then `unavailable`. An `error` event or a rejected read is `unavailable`. After `signal` aborts nothing is pushed and the subscription and timer are released.

- [ ] **Step 1: Write the failing tests** with a fake timeline and `node:test` mock timers: history then live; an item in both history and live counts once; three pages fold in order; 2,001 entries give a non-null `since` and stop reading; a rewind mid-read discards the first read; `replacement` starts from zero; a burst of five items gives one push; a turn end alone pushes with `turnEnds` 1; abort during the read pushes nothing and unsubscribes; a page that is always stale ends in `unavailable` after three restarts.
- [ ] **Step 2: Implement.** Run: `node --test paseo/server/session-watch.test.js`. Expected: PASS.
- [ ] **Step 3: Commit** `feat: watch an agent's timeline for the Paseo panel`

### Task 6: Contracts, handlers and what is drawn

**Files:**
- Create: `paseo/shared/contracts.ts`, `paseo/shared/settings.ts`, `paseo/shared/view.js`, `paseo/server/store.js`
- Modify: `paseo/index.server.ts`
- Test: `paseo/shared/view.test.js`, `paseo/server/store.test.js`

**Interfaces:**
- Consumes: Tasks 1, 3, 5
- Produces, contracts: subscription `session.watch` `{agentId}` with Task 5's events; RPC `store.status` `{projectDir: string | null}` -> `StoreStatus`; `memory.pins` `{}` -> `PinsAnswer`; `memory.get` `{id}` -> `EntryAnswer`
  - `StoreStatus = { engine: 'ready' | 'missing' | 'failed' | 'tooOld', version, path, at, status }`; `status` is `parseStatus`'s value or null
  - `PinsAnswer = { state: 'ready', rows, total } | { state: 'missing' | 'tooOld' | 'failed' | 'unavailable' }`; `unavailable` is `pins: null`
  - `EntryAnswer = { state: 'shown', type, project, text } | { state: 'gone' | 'unreadable' | 'missing' | 'tooOld' }`
- Produces, settings: host document `store`, `{ installDir: string = '', dataDir: string = '' }`; `~/` is expanded on the daemon; a value that is not then absolute counts as empty
- Produces, `store.js`: `createStore({ find, run, settings, now, home }) -> { status, pins, entry }`. Status is kept per `projectDir` for 60 s after a success and 10 s after a failure (`isDue`), and calls that arrive together share one run. A null `projectDir` uses `home`.
- Produces, `view.js`: `overviewModel({ store, session, now }) -> { statusLine, checked, attention, session, memory, foot }`, `pinsNotice(answer, storage)`, `agentToShow({ focusedAgentId, lastAgentId, agents })`

Rules for `view.js`. The storage name is `session.server.storage`, else `status.storage`. The status line is `ready · <storage> · <sync>`, with the sync words of the Claude Code panel: `synced <age>`, `not synced yet`, `last try failed`. `attention` maps `attentionOf` (with `isStalled: false`) to `{ text, detail }` without the leading `! `, and replaces the update row's second line with `update total-recall`. `memory` has the tier line, the pins count and three token rows through `formatCount`; what is null is left out. `pinsNotice` says, for a fallback storage, `the pinned list is not available on a fallback store`; `unavailable`: `not available for this storage`; `tooOld`: the spec's sentence. `agentToShow` returns the focused agent, else the last one if it is still listed, else the latest `lastActivityAt`; background agents are never chosen.

Texts and rows are cleaned with `drawable` and `plain` / `rowOf` before they leave the daemon.

- [ ] **Step 1: Write the failing `view.js` tests**, one per rule above, with exact strings, plus: unknown memory gives no memory line, never 0.
- [ ] **Step 2: Implement `view.js`.** Run: `node --test paseo/shared/view.test.js`. Expected: PASS.
- [ ] **Step 3: Write the failing `store.js` tests** with fake `find` and `run`: argument lists are exactly `['panel','status','--json','--project-dir',dir]`, `['panel','pins','--json']`, `['panel','show',id,'--json']`; two calls together run once; a second call after 59 s is served from memory and after 61 s runs; the engine is looked up again after `missing` or `failed`; an entry holding `\u0007` and a tab comes back with only the tab.
- [ ] **Step 4: Implement `store.js`, the contracts, the settings and `index.server.ts`.** `session.watch` passes `paseo.agents.ref(agentId).timeline` to `watchSession`. Run: `npm run test:shim` and, in `paseo/`, `npm run typecheck`. Expected: PASS.
- [ ] **Step 5: Live check, once the person agrees to a reload**: `paseo plugin reload total-recall`, then `paseo plugin logs total-recall`. Expected: `running`, no error, no memory text in the logs. If a real event differs from the shapes above, fix Tasks 4 and 5 with a fixture first.
- [ ] **Step 6: Commit** `feat: serve the store and session to the Paseo panel`

### Task 7: The panel

**Files:**
- Create: `paseo/client/overview.tsx`, `memory.tsx`, `parts.tsx` (section, row, notice), `settings-screen.tsx`, `use-shown-agent.ts`
- Modify: `paseo/client/panel.tsx`, `paseo/index.client.tsx`, `paseo/README.md`, `AGENTS.md` (layer list, one WHERE TO LOOK row, the two commands)

**Interfaces:**
- Consumes: Task 6
- Produces: `useShownAgent(workspaceId, tab) -> { id, title, cwd } | null`

Behaviour:

- `useShownAgent` reads the focused `paseo/agent` tab with `useWorkspaceLayout`, the workspace's agents with `useAgents`, and `agentToShow`. The last agent and the open view are kept in `tab.state`.
- The session part is a component keyed by agent id, so a switch starts empty and the old subscription is released. Until the first event: `reading…`. On `unavailable` or a subscription error: `this agent's history could not be read`, with `Try again`.
- `store.status` through TanStack Query: every 5 minutes, and again when `turnEnds` rises. Pins: read when `Memory` is shown and when `pinsRevision` rises. An entry: read when its row opens.
- One row open at a time. An `isRemote` row opens to `kept on the remote knowledge base` with no call.
- A failed pins read keeps the last list and shows `could not read the memories` with `Try again`.
- `missing`: `total-recall was not found on this host`, a link to `https://github.com/strvmarv/total-recall/blob/main/INSTALL.md`, and `Set the install folder` that opens the settings screen.
- A permission error: `only this host's owner can see total-recall here`.
- Section headings and layout are the spec's sketch. Tabs, rows and buttons are `Pressable` with role and label; text is selectable in an open entry; `ScrollView` comes from `/client/ui`.
- Settings screen: `Install folder` and `Data folder`, each saved on `Save`, with the hint `Leave empty to use what the agents use`.

- [ ] **Step 1: Build the components.** Run in `paseo/`: `npm run typecheck`. Expected: clean.
- [ ] **Step 2: DOM audit.** Run: `rg -n "document\.|window\.|localStorage|className=|onClick=|<(div|span|p|button|input)[ />]" paseo/client`. Expected: no output.
- [ ] **Step 3: Check it live** against each line of the spec's "Done when", and by hand: wide and compact window, dark theme, a phone if there is one, install folder pointing nowhere, an engine without the new commands (4.29.1), and quick switching between two agents. For the new commands, publish an engine from this branch into a scratch install root, never into the repository. Compare `sha256sum` of the database before and after with every agent closed.
- [ ] **Step 4: One other harness.** Run a `memory_search` from any other agent Paseo has here, and write its item's `name`, `mcp` and answer shape into the spec's "What was checked". If no other provider is available, say so there.
- [ ] **Step 5: Write `paseo/README.md`** (what it shows, what it needs, install from the folder, the two settings, what it reads, limits) and the `AGENTS.md` entries.
- [ ] **Step 6: Full verify.** Run: `dotnet test src/TotalRecall.sln --filter "Category!=Integration"`, `npm run test:shim`, `sh -c 'cd paseo && npm run typecheck'`. Expected: PASS.
- [ ] **Step 7: Commit** `feat: total-recall panel for Paseo`

The pull request is titled `feat: a total-recall panel for Paseo` and says that the plugin is not published yet.

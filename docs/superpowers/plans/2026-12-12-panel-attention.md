# Panel Needs-Attention Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The panel shows what needs attention, and a large `session_start` result reaches Claude Code whole.

**Architecture:** Two values come from the read-only `panel status` command (`reembed`, `update`); three come from the `session_start` result the mod already sees pass by. `logic.js` turns both into rows and a count. The engine declares a larger result limit on the two tools that return the session context.

**Tech Stack:** .NET 10 NativeAOT (C#), Claude Code mod (TSX + plain JavaScript), Node 20 tests, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-12-panel-attention-design.md` (read it; it is the authority)

## Global Constraints

- The spec file is read-only.
- AOT-safe C#: no reflection serialization; 0 new IL/AOT warnings.
- `panel status` stays read-only and offline: no model loaded, no file or directory created, no network, nothing marked seen.
- `_meta` is `{"anthropic/maxResultSizeChars": 500000}` on `session_start` and `session_refresh` only; the key is absent (not `null`) on every other tool.
- `update` and `reembed` keys are always present in the JSON; an unknown value is `null`; each value fails alone.
- Mod: hooks catch their own errors, block and rewrite nothing, add nothing to the model's context, never wait on the engine before letting a prompt through. `logic.js` has no imports, no I/O, no mod API.
- Rows, in order, verbatim: `! storage fell back to sqlite`, `! embeddings out of date`, `! retrieval quality dropped`, `! startup self-test failed`, `↑ <version> is available` followed by `  update it in /plugin`. Section title `NEEDS ATTENTION`, above `THIS SESSION`. Bar: `! <n> need attention`, `! 1 needs attention` for one.
- No button, and nothing that updates, re-embeds or repairs.
- No version bump; the panel stays switched off (`hooks/hooks.json` gets no `modules`); no user docs for the panel.
- Commits: author as configured, no `Co-Authored-By` or other AI attribution. Every test that runs the engine or CLI uses a temporary `TOTAL_RECALL_HOME`; never the user's real data directory.

## Review Focus

- A `session_start` result that parses but lacks the fields, or carries the wrong types (an older engine): no row, no crash.
- A truncated or not-ready `session_start` result (error text, not JSON): earlier warnings stay.
- `/clear` empties `$.state` while the server is the same: the warnings and the storage name must still show.
- A hostile `latest-*.json` (control characters, a huge or non-version string): no row, or a clean one.
- A database with a partial stamp, or a remote provider with no API key: `reembed` is `null`, and pins and counts are unaffected.

---

### Task 1: A large `session_start` result arrives whole

**Files:**
- Modify: `src/TotalRecall.Server/JsonContext.cs` (`ToolSpec`), `src/TotalRecall.Server/ToolRegistry.cs` (`ListTools`)
- Modify: `catalog.json` (regenerated, never edited by hand: `dotnet build src/TotalRecall.sln` then `dotnet run --project src/TotalRecall.Host --no-build -- dump-catalog > catalog.json`, or build output lands in the file), `CHANGELOG.md` (`## Unreleased`, a `### Fixed` entry), `AGENTS.md`
- Test: `tests/TotalRecall.Server.Tests/DumpCatalogTests.cs`, `tests/TotalRecall.Server.Tests/McpServerTests.cs`, and a new `bin/shim/catalog.test.js` that reads the real `catalog.json` (`test:shim` picks it up)

**Interfaces:**
- Produces: `ToolSpec.Meta` (`JsonElement?`, `[JsonPropertyName("_meta")]`, `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]`); `ToolRegistry.ListTools()` sets it for the names `session_start` and `session_refresh`.

- [ ] **Step 1: Write the failing tests.** `tools/list` from the server and `DumpLocalCatalogJson()`: for every tool, `name is "session_start" or "session_refresh"` ⇒ `tool.GetProperty("_meta").GetProperty("anthropic/maxResultSizeChars").GetInt32() == 500000`; otherwise `Assert.False(tool.TryGetProperty("_meta", out _))`. The shim test asserts the same over `catalog.json`.
- [ ] **Step 2: Run them; they fail** (`dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~DumpCatalog|FullyQualifiedName~McpServer"`).
- [ ] **Step 3: Implement**, regenerate `catalog.json`, check `git diff catalog.json` shows only the two added `_meta` objects.
- [ ] **Step 4: Run the Server tests and `npm run test:shim`; all pass.**
- [ ] **Step 5: Docs.** `CHANGELOG.md`: a session context too large for Claude Code's default limit is no longer set aside in a file. `AGENTS.md`: one line where the tool list / catalog is described.
- [ ] **Step 6: Commit** `fix: let Claude Code take a large session context whole (#199)`.

### Task 2: `panel status` reports `reembed` and `update`

**Files:**
- Create: `src/TotalRecall.Infrastructure/Panel/PanelUpdate.cs`
- Modify: `src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs`, `src/TotalRecall.Cli/Commands/Panel/PanelStatusCommand.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelStatusReaderTests.cs`, `PanelUpdateTests.cs` (new), the CLI's panel status tests

**Interfaces:**
- Produces: `PanelStatus(string? Storage, PanelPins? Pins, PanelMemory? Memory, PanelKnowledge? Knowledge, bool? Reembed, string? Update)`.
- Produces: `PanelUpdate.Read(string stateDir, string runningVersion, bool noticeEnabled, bool checkSetting, string? envValue) : string?` — null unless `UpdateSettings.CheckOn(...)`; reads `LatestReleaseState.Read(stateDir, UpdateChannel.Of(version))`; applies the existing rule by calling `WhatsNewDecider.Decide(version, null, seenVersion: <version without build metadata>, noticeEnabled, latest, availableSeen: null)` and returns the notice's `Version` when its kind is `Available`. Never writes.
- `PanelStatusReader.Read(loadConfig, dbPath, projectDir, ...)` takes the two further values as injectable functions so tests need no real settings: the update reader (`Func<string?>`) and the configured descriptor (`Func<Core.Config.EmbeddingConfig, EmbedderDescriptor>`, default `EmbedderFactory.CreateFromConfigWithoutSideEffects(cfg).Descriptor`, disposing the embedder when it is disposable).
- `reembed`: inside the existing read-only connection, `EmbedderFingerprint.ReadStamp(new ReadOnlyMeta(connection))`; `null` without a stamp or when the descriptor throws; else `stamp != configured`. `postgres` and no database: `null`.
- `update`: set in every storage mode once the config is read (also `postgres` and no database). Without a readable config every value stays `null`, as today.
- JSON: `...,"knowledge":{...},"reembed":true|false|null,"update":"4.10.0"|null}`. Plain lines: `embeddings: current|out of date|unavailable` and `update: <version> is available|none`.
- The command passes `CliApp.CurrentVersion`, `WhatsNewState.DefaultDir()`, `ConfigLoader.LoadUpdatesNoticeEnabled()`, `ConfigLoader.LoadUpdatesCheckEnabled()` and `Environment.GetEnvironmentVariable(UpdateSettings.NoUpdateCheckEnvVar)`; a throw in any of them gives `update: null` and nothing else.

- The command's test constructor gets an optional update reader (`Func<string?>`, default returns `null`) passed through to the reader, so no CLI test reads the real data directory's `config.toml` or `whats-new/`.

- [ ] **Step 1: Write the failing tests.** `reembed`: matching stamp `false`; each of provider, model, revision, dimensions differing `true`; missing and partial stamp `null`; no database `null`; descriptor throws `null` with pins and counts still read; `postgres` `null`; `cortex` and `git` computed. A non-null `update` for `postgres`, for no database and for a database that cannot be opened. `update`: newer `"4.10.0"`; equal and older `null`; prerelease record for a stable engine `null`; prerelease engine reads `latest-pre.json`; missing, damaged and non-version record `null`; `notice=false`, `check=false`, env `1` each `null`; dev build `1.0.0` `null`; already in `seen-<host>.json` `availableSeen` still returned. One test (non-parallel collection) over a seeded data directory with `HOME` and `USERPROFILE` also pointed at a temporary directory, running the **default** descriptor reader with the local provider: every file's bytes and the file list are unchanged, and no `.total-recall/models` appears under either directory (the side-effecting factory writes under `HOME`, not `TOTAL_RECALL_HOME`).
- [ ] **Step 2: Run them; they fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: `dotnet test` on the Infrastructure and Cli test projects filtered to `Category!=Integration`; all pass.**
- [ ] **Step 5: Commit** `feat: report stale embeddings and a waiting update in panel status (#199)`.

### Task 3: The rows and the count, in `logic.js`

**Files:**
- Modify: `hooks/panel/logic.js`
- Test: `hooks/panel/logic.test.js`

**Interfaces:**
- `parseStatus` adds `reembed: boolean | null` (only a real boolean) and `update: string | null` (only a string of at most 64 characters matching `^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$`).
- Replace `storageOf`/`sessionStorage` with `serverOf(text)` and `sessionServer(tool, ran, isSubagent)`, both returning `{ storage: string | null, isFallback: boolean, isRetrievalDropped: boolean, isSelfTestFailed: boolean } | null`. `null` when the text is not a JSON object, or (for `sessionServer`) the call is not the main loop's successful `session_start`. `isFallback`: `storage` ends with ` failed)`. `isRetrievalDropped`: `regressionAlerts` is a non-empty array. `isSelfTestFailed`: `smokeTest?.passed === false`.
- `attentionOf({ engine, status, server }) : string[][]` — one array of rows per condition, in the order of Global Constraints; `reembed` and `update` count only when `engine === 'ready'`.
- `barText({ engine, status, server, counts, tasks })`: with `n > 0` the attention part goes where the pin part goes, replacing it.
- In `register.tsx`, rename the import and the one call to `sessionServer` in this task (the atom keeps taking `server?.storage` until Task 4), so no commit imports a missing export.
- `sidebarModel({ engine, status, server, at, now, counts, tasks })`: with `n > 0` the first section is `{ key: 'attention', title: 'NEEDS ATTENTION', note: String(n), rows: <all rows flattened>, button: null }`; the status line takes `server?.storage` over `status.storage`, as it takes `storage` today.

- [ ] **Step 1: Write the failing tests:** `parseStatus` with each value good, absent, wrong type, hostile; `serverOf` for each field present, absent, wrong type (`regressionAlerts: {}`, `smokeTest: null`, `passed: 'false'`), non-JSON and the oversized-result error text; `attentionOf` for none, each alone, all five (count 5, six rows), `engine: 'failed'` with server warnings; `barText` with none, one, several, each with and without a pin part, exact strings such as `● total-recall · ! 2 need attention · searches 0 · stored 0`; `sidebarModel` section order and absence.
- [ ] **Step 2: Run `node --test hooks/panel/logic.test.js`; they fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the tests; all pass.**
- [ ] **Step 5: Commit** `feat: turn the panel's warnings into rows and a count (#199)`.

### Task 4: The mod keeps and draws the warnings

**Files:**
- Modify: `hooks/panel/register.tsx`, `types/index.d.ts` (and `hooks/panel/draw.tsx` only if a row needs it)
- Test: `hooks/panel/register.test.ts`
- Modify: `AGENTS.md` if it describes what the panel shows or what `panel status` returns

**Interfaces:**
- Consumes: Task 3's `sessionServer`, `barText`, `sidebarModel`.
- `types/index.d.ts`: `PanelServer = { storage: string | null; isFallback: boolean; isRetrievalDropped: boolean; isSelfTestFailed: boolean }`; the `storage` state key becomes `server: PanelServer | null`; `PanelEngine.status` gains `reembed` and `update`.
- A module variable keeps the last server answer (like `latest`), because `/clear` and `/resume` empty `$.state`: a drawing reads `(await read($, server)) ?? latestServer`, and `session.end` no longer empties the storage name. The variable is set in `tool.call` beside the atom. A reload loses neither the atom nor, therefore, the warnings; a reload after `/clear` shows none until the next `session_start`.

The existing test "clear and resume empty tasks, counts and storage and keep the pane" asserts that `storage` is emptied; rewrite it: tasks and counts are emptied, the storage name and the warnings stay.

- [ ] **Step 1: Write the failing tests:** a `session_start` result with all three warnings shows the section and the bar count; a newer clean result removes them; a subagent's, a denied, an errored, a non-JSON and the shim's not-ready result (JSON `{"status":"not_ready"}` with `isError: true`) change nothing; after `session.end` with `clear` and with `resume` (state emptied, as the test host does it) the rows and the storage name still show; `reembed: true` and `update: "4.10.0"` from the engine show their rows and `update it in /plugin`, and `null` shows none; with no conditions there is no `NEEDS ATTENTION` and the bar is as before; no drawing adds a button for the section.
- [ ] **Step 2: Run `node scripts/panel-mod-copy.js <tmp> && claude plugin test <tmp>`; the new tests fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: `claude plugin validate <tmp>` and `claude plugin test <tmp>` pass; `npm run test:shim` passes.**
- [ ] **Step 5: Commit** `feat: show what needs attention in the panel (#199)`.

---

### Task 5: Live check

Run by the main session, not a subagent: it drives an interactive Claude Code.

**Files:** none committed (scratch directory only; what is found goes in the PR body)

- [ ] **Step 1:** AOT publish `osx-arm64` (`dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r osx-arm64 -p:PublishAot=true`); 0 IL or AOT warnings.
- [ ] **Step 2:** Copy the mod (`node scripts/panel-mod-copy.js <dest>`), put the published engine in `<dest>/binaries/osx-arm64`, and run Claude Code on it with a scratch `TOTAL_RECALL_HOME`.
- [ ] **Step 3:** Drive: a storage fallback (`git` mode with no remote, or an unreachable `postgres` connection string; opening cortex makes no network call, so it would not fall back); an embeddings mismatch (the stored fingerprint changed in the scratch database, with `embedding.on_model_change = "warn"` so the server does not re-stamp it) and its disappearance when restored; an update (a scratch `latest-*.json` and an engine published with `-p:Version=4.0.0`); the bar and the sidebar; `/clear`; a `session_start` result above 150,000 characters reaching the mod whole.
- [ ] **Step 4:** Try pi or Codex with the published engine to confirm the tool list with `_meta` is accepted; if neither can be driven, say "untried".
- [ ] **Step 5:** Record what was not driven (the retrieval and self-test warnings) for the PR body.

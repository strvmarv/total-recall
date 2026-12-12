# Panel Line Bar Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A one-line bar above the Claude Code prompt and a `/total-recall-panel` command, fed by a read-only `total-recall panel status` command, with the mod switched off for users.

**Architecture:** The engine gains one read-only command that prints storage and pin values as JSON. A Claude Code mod in `hooks/panel/` runs it through `hooks/engine-path.js`, counts searches and stores from tool calls, and draws one line. A copy script adds the two manifest entries that load the mod, so the shipped manifests stay unchanged.

**Tech Stack:** C# / .NET 10 NativeAOT, plain ESM JavaScript with `node --test` (Node 20, no dependencies), a Claude Code hooks module (`register.tsx`), `claude plugin validate` / `claude plugin test` (CLI 2.1.346).

**Spec:** `docs/superpowers/specs/2026-12-12-panel-line-bar-design.md` (read-only; executors read it, and never edit it).

## Global Constraints

- `hooks/hooks.json` and `.claude-plugin/plugin.json` are **not** changed. No version bump, no release.
- The status command writes nothing: no migration, no pragma, no file or directory created, no network.
- Unknown is not zero: an unreadable value is `null` in JSON and left out of the bar, never `0`.
- No hook waits on the engine before letting a prompt or tool call through. Every hook catches its own errors, logs one line with the error's name only, and blocks and rewrites nothing.
- Nothing is added to the model's context.
- Only this plugin's already provisioned engine runs; never `bin/start.js`, never a `total-recall` on PATH.
- Engine code is NativeAOT-safe: no reflection-based JSON (use `TotalRecall.Infrastructure.Json.JsonWriter`).
- Logic lives in plain `.js` with no imports; only `register.tsx` touches the mod API. A mod has no Node APIs.
- Commits: author `strvmarv`, no `Co-Authored-By` or any AI attribution. Never merge to main, rebase or force-push.

## Review Focus

1. A plugin installed under a path with spaces: the engine is run by argument vector and the printed path is trimmed (Task 3 test).
2. An installed engine that predates `panel status` (every release until this ships) exits non-zero: the bar says `status unavailable`, no toast, no crash (Task 3 test).
3. Several prompts in quick succession: one status process at a time (Task 3 test).
4. Status JSON with unknown extra fields, or `pins` missing or half-formed: ignored or left out, never `0` (Task 2 test).
5. A very narrow terminal: the text truncates at the end and `Hide` stays (Task 3 test).

---

### Task 1: `total-recall panel status`

**Files:**
- Create: `src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs`
- Create: `src/TotalRecall.Cli/Commands/Panel/PanelStatusCommand.cs`
- Modify: `src/TotalRecall.Server/ServerComposition.cs` (`OpenConfigured` uses `Core.SyncSetup.effectiveMode`), `src/TotalRecall.Cli/CliApp.cs` (`BuildRegistry`)
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelStatusReaderTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/PanelStatusCommandTests.cs`

**Interfaces:**
- Produces:
  - The mode is `TotalRecall.Core.SyncSetup.effectiveMode(cfg.Storage?.Mode, cfg.Storage?.ConnectionString)` (it already exists; `OpenConfigured` calls it instead of repeating it). The reader maps `local` to `sqlite`. Do not call `TranscriptSentinel.EffectiveStorageMode` from the server (a test forbids it).
  - `public sealed record PanelPins(int Count, int Tokens);`
  - `public sealed record PanelStatus(string? Storage, PanelPins? Pins);`
  - `public static class PanelStatusReader { static PanelStatus Read(Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, string projectDir); static string ToJson(PanelStatus status); }`
  - CLI: `total-recall panel status [--json] [--project-dir <dir>]` (Group `panel`, Name `status`, `Hidden => true`: user documentation arrives with Part 7).
  - JSON, one line, both keys always present: `{"storage":"sqlite","pins":{"count":3,"tokens":157}}`, unreadable parts `null`.

**Behaviour that the tests pin:**
- Config throws: `Storage` and `Pins` both null.
- `dbPath` is resolved inside the reader's catch (`ConfigLoader.GetDbPath` throws on a bad `TOTAL_RECALL_DB_PATH`): `Pins` null, `Storage` kept.
- `postgres`: `Pins` null, and the database path is not opened.
- Otherwise pins come from `ReadOnlyDatabase.Open(dbPath)` + `new SqliteStore(connection)`, listing `Tier.Hot` memory and knowledge with `StickyOnly` under `PinnedScope.OptsFor(new ProjectResolver().Resolve(projectDir), <tiers.pinned.project_scoping, default true>)`, rendered by `PinnedBlockRenderer.Render`. `Tokens` = `ExchangeText.Tokens(block)`; no pins is `(0, 0)`.
- No database, one pending `-wal`/`-shm`, a schema without the queried tables, or any exception while reading: `Pins` null, `Storage` kept.
- Exit code 0 in all of the above; an unknown argument prints usage and exits 2.
- Plain output is two lines, `storage: <mode|unavailable>` and `pins: <n> (~<t> tokens each injection)` or `pins: unavailable`.

- [ ] **Step 1: Write the failing reader tests**

```csharp
[Fact] void Pins_AreCountedAndEstimatedAtFourCharactersPerToken()
// seed one sticky memory, one sticky knowledge entry, one non-sticky entry
// Count == 2; Tokens == (expectedBlock.Length + 3) / 4, expectedBlock from PinnedBlockRenderer.Render
[Fact] void Pins_OfAnotherProject_AreNotCounted()          // projectDir is a temp repo with its own origin; one global pin, one pin of another project -> Count 1
[Fact] void ProjectScopingOff_CountsEveryPin()
[Fact] void NoPins_IsZeroNotNull()                          // new PanelPins(0, 0)
[Fact] void MissingDatabase_PinsNull_AndNothingIsCreated()  // parent directory does not exist afterwards
[Fact] void PendingWal_PinsNull()                           // only "<db>-wal" exists
[Fact] void DatabaseWithoutOurTables_PinsNull_StorageKept()
[Fact] void OldSchemaWithoutStickyColumn_PinsNull()         // hot tables without `sticky`
[Fact] void LiveWriter_IsReadAndDatabaseAndWalStayByteIdentical()  // writer connection open in WAL mode: the pins are counted; db and -wal hashes unchanged
[Theory] void CortexAndGit_StillReadPins()
[Fact] void BadDatabasePath_PinsNull_StorageKept()          // dbPath() throws
[Fact] void Reading_LeavesTheDatabaseByteIdentical()        // SHA-256 before == after; no -wal/-shm appears; directory listing unchanged
[Theory] void Postgres_NamedOrImplied_DoesNotOpenTheDatabase()  // mode="postgres"; connection_string only
[Fact] void UnreadableConfig_BothNull()                     // loadConfig throws InvalidDataException
[Fact] void ToJson_WritesNullsExplicitly()                  // {"storage":null,"pins":null}
```

- [ ] **Step 2: Run them; they fail to compile**

Run: `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Panel"`
Expected: build error, `PanelStatusReader` does not exist.

- [ ] **Step 3: Implement `PanelStatusReader`; make `OpenConfigured` call `Core.SyncSetup.effectiveMode`**

- [ ] **Step 4: Run them; they pass**, and so does `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~Composition"`.

- [ ] **Step 5: Write the failing command tests**

```csharp
[Fact] Task Json_PrintsOneLine()                 // exit 0; JsonDocument parses; pins.count matches the seed
[Fact] Task Plain_PrintsStorageAndPins()
[Fact] Task Unreadable_SaysUnavailable_AndExitsZero()
[Fact] Task ProjectDir_SelectsThePins()
[Fact] Task ProjectDir_DefaultsToTheWorkingDirectory()
[Fact] Task UnknownArgument_ExitsTwo()
[Fact] void IsRegistered_AndHiddenFromTopLevelHelp()
```

Test constructor: `PanelStatusCommand(Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath, TextWriter output, TextWriter error)`. The parameterless production constructor passes `ConfigLoader.GetDbPath` itself, uncalled.

- [ ] **Step 6: Implement the command and register it; run** `dotnet test tests/TotalRecall.Cli.Tests` — all pass.

- [ ] **Step 7: Commit** `feat: add the read-only panel status command (#195)`

---

### Task 2: The mod's logic

**Files:**
- Create: `hooks/panel/logic.js`, `hooks/panel/logic.test.js`
- Modify: `scripts/run-shim-tests.js` (add `'hooks/panel/'` to `SHIM_TEST_TARGETS`)

**Interfaces:**
- Consumes: the JSON of Task 1.
- Produces (all pure):
  - `parseStatus(stdout: string): { storage: string|null, pins: {count, tokens}|null } | null` — null unless stdout is one JSON object; `pins` null unless both are non-negative integers.
  - `isDue(last: null | {at: number, isOk: boolean}, now: number): boolean` — due when `last` is null, or `now - at >= 60000` after success, `>= 10000` after failure.
  - `counterOf(toolName: string): 'searches' | 'stored' | null` — `memory_search` and `kb_search` to `searches`, `memory_store` to `stored`, under `mcp__plugin_total-recall_total-recall__` and `mcp__total-recall__` only.
  - `countAfter(counts: {searches, stored}, toolName, ran: {deny?: string, isError?: boolean}): counts`
  - `parseChoice(args: string): 'sidebar' | 'line' | 'off' | 'status' | null` (trimmed, any case)
  - `isBarShown(choice): boolean` — true for `sidebar` and `line`.
  - `barText({ engine: 'pending'|'ready'|'missing'|'failed', status, counts }): string`

**Exact bar texts:**
- ready: `● total-recall · 3 pins ~157 tok · searches 14 · stored 3`
- `1 pin ~40 tok`; no pins is `0 pins`; `pins` null leaves the part out.
- missing: `● total-recall · engine not installed yet · searches 0 · stored 0`
- failed: `● total-recall · status unavailable · searches 2 · stored 0`
- pending: `● total-recall · searches 0 · stored 0`

- [ ] **Step 1: Write `logic.test.js`** with one `test` per function: the five texts above verbatim; `1 pin`, `0 pins`, null pins; `parseStatus` of `''`, `'oops'`, `'[1]'`, extra keys (ignored), `pins: {count: 3}` (null), `pins: {count: -1, tokens: 0}` (null); `isDue` at 9999/10000 and 59999/60000; `counterOf` for all six tool names plus `memory_get`, `mcp__other__memory_search`; `countAfter` with `deny` and `isError` (unchanged); `parseChoice(' Line ')`, `''`, `'sidebar now'` (null).

- [ ] **Step 2: Run** `node --test hooks/panel/logic.test.js` — fails, module not found.

- [ ] **Step 3: Implement `logic.js`** (no imports).

- [ ] **Step 4: Run** `node --test hooks/panel/logic.test.js` and `npm run test:shim` — pass.

- [ ] **Step 5: Commit** `feat: add the panel mod's logic (#195)`

---

### Task 3: The mod and its loading harness

**Files:**
- Create: `hooks/panel/register.tsx`, `hooks/panel/register.test.ts`, `types/index.d.ts`, `scripts/panel-mod-copy.js`, `scripts/panel-mod-copy.test.js`
- Modify: `package.json` (`files`: add `types/`), `scripts/run-shim-tests.js` (add `'scripts/panel-mod-copy.test.js'`)

**Interfaces:**
- Consumes: everything `logic.js` exports; `hooks/engine-path.js`; `panel status [--json] --project-dir <dir>`.
- Produces:
  - `export const register: Register` in `hooks/panel/register.tsx`, importing `./logic.js`.
  - `export function makeModCopy(dest: string, { root }?): void` and CLI `node scripts/panel-mod-copy.js <dest>`: copies the paths in `package.json` `files` that exist (plus `package.json`; `models/` is symlinked, `binaries/` is left as a real, empty directory so nothing published into the copy reaches the worktree, `node_modules` skipped), then adds `"modules": ["./panel/register.tsx"]` to the copy's `hooks/hooks.json` and `"types": "./types/index.d.ts"` to its `.claude-plugin/plugin.json`. Throws when `dest` exists and is not empty. Never writes under `root`.
  - `types/index.d.ts` declares `PluginState['total-recall']`: `counts`, `engine` (`{state, status, at}`) and `choice`.

**Behaviour:**
- `session.start`: register `total-recall-panel`; keep `isInteractive` in a module variable; when interactive, start a refresh without awaiting it. When not interactive, nothing runs and nothing is drawn: the refresh itself checks the flag, so `prompt.submit` and `turn.complete` start nothing either.
- The choice: kept in `$.store` (default `sidebar`; an unknown stored value reads as `sidebar`). The `$.state` copy only redraws the bar. Whenever it is unset (no `session.start` follows `/clear` or `/resume`), the drawing and the command read `$.store`, so `off` stays off.
- `prompt.submit`, `turn.complete`: call `next` and start a refresh without awaiting it.
- Refresh: skipped unless `isDue`, and while one is running. `$.process.run(['node', `${$.plugin.root}/hooks/engine-path.js`])`; empty trimmed output is `missing`. Else `$.process.run([engine, 'panel', 'status', '--json', '--project-dir', <session cwd>], {timeoutMs: 10000})`; a throw from either run, a non-zero exit or `parseStatus` null is `failed` (earlier values are dropped). The whole refresh is inside one catch that logs the error's name; an unawaited refresh never rejects. `missing` and `failed` are both `isOk: false` for `isDue`.
- `session.end` with reason `clear` or `resume`: reset the counts.
- `tool.call`: `await next(e)`, then `update()` (from `claude-code`) on the counts with `countAfter` applied inside it, so parallel and subagent calls lose none; return the result unchanged.
- `ui.render` `AbovePrompt`: `next(e)` first; return it alone when not interactive, the choice is `off`, or `e.props.hasSurvey`; else a column of that and one row: `Text` (`wrap="truncate-end"`) and a `Button` `Hide` that sets the choice `off`.
- `command.run` `total-recall-panel`: always `{ text, isTextDisplayOnly: true }`. `sidebar`/`line`/`off` store the choice and say what is shown (`sidebar`: the line, since there is no sidebar yet). `status` runs the engine without `--json` and returns its output, or `engine not installed yet` / `status unavailable`. Anything else: `Usage: /total-recall-panel sidebar | line | off | status`.

- [ ] **Step 1: Write `panel-mod-copy.test.js`** — a fixture root in a temp dir: the copy has both entries; the fixture's own files are unchanged; `models/` is a symlink and `binaries/` is an empty real directory; a non-empty `dest` throws.

- [ ] **Step 2: Run it (fails), implement `panel-mod-copy.js`, run it (passes).**

- [ ] **Step 3: Write `register.test.ts`** (`claude-code/testing`; hooks registered with `on` stand for the engine; `process.run` answers `{ value: { exitCode, stdout, stderr, isStdoutTruncated: false, isStderrTruncated: false } }`):

```ts
test('the bar shows pins and counts once the engine answers')
test('a successful search under either prefix counts; an errored one does not')
test('clear and resume set the counts back to zero')
test('a plugin root with spaces reaches the engine as one argument')
test('no engine reads "engine not installed yet"')
test('an engine without the command reads "status unavailable"')       // exitCode 2
test('two prompts while one status runs start one process')
test('an engine that never answers holds up no prompt')
test('a non-interactive session runs no process and draws nothing')
test('off hides the bar, and the choice is stored')
test('status answers with the engine text, for the person only')        // isTextDisplayOnly === true
test('an unknown word prints the usage')
test('a survey keeps the band to itself')
test('the bar truncates at the end and keeps Hide')                     // Text wrap 'truncate-end'
test('off holds when the choice is unset in state, as after a clear')        // interactive session.start, then a state.get hook answers total-recall/choice as unset: store 'off' draws no bar; store 'line' draws one
test('pressing Hide stores off and the bar goes')
test('a failing engine run or store read logs the name and lets the call through')
```

- [ ] **Step 4: Implement `register.tsx` and `types/index.d.ts`.**

- [ ] **Step 5: Run the mod checks on a copy**

Run: `d=$(mktemp -d)/p && node scripts/panel-mod-copy.js "$d" && claude plugin validate "$d" && claude plugin test "$d"`
Expected: `Validation passed` (directory warnings are fine), every test passes. Keep the output for the PR body.
Also run `npm run test:shim`: passes, and `git status` shows no change to `hooks/hooks.json` or `.claude-plugin/plugin.json`.

- [ ] **Step 6: Commit** `feat: draw the panel's line bar and command in a switched-off mod (#195)`

---

### Task 4: Live check and contributor notes

**Files:**
- Modify: `AGENTS.md` (rows in "WHERE TO LOOK" for the status command, the mod and the copy script; `hooks/panel/` in the shim test note)

- [ ] **Step 1: Publish the engine into a copy, not the worktree**

Run: `npm ci --ignore-scripts && sh scripts/fetch-bge-small.sh` (publish needs vec0 and the model), then `d=$(mktemp -d)/p; node scripts/panel-mod-copy.js "$d"` and `dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r osx-arm64 -p:PublishAot=true -o "$d/binaries/osx-arm64"`. Check `node "$d/hooks/engine-path.js"` prints the path.
Expected: AOT publish with no new trim or AOT warnings from the added files.

- [ ] **Step 2: Check the command against a scratch database**

With `TOTAL_RECALL_HOME=$(mktemp -d)` and every command under `env -u TOTAL_RECALL_DB_PATH`: `panel status --json` prints `{"storage":"sqlite","pins":null}` and leaves the directory empty. After `memory_pin`-equivalent seeding (CLI `memory import` then `memory pin`), it prints the pin count and tokens.

- [ ] **Step 3: Drive an interactive session** in `tmux`: `env -u TOTAL_RECALL_DB_PATH TOTAL_RECALL_HOME=<scratch> claude --plugin-dir "$d" --model haiku`. Confirm and record: the bar shows the pins; a search and a store raise the counts; `/clear` and `/resume` reset them; `off`, `line`, `sidebar` take effect and survive a new session, and `off` still holds after `/clear` and `/resume`; in a pane about 40 columns wide `Hide` stays on the line; a reload of the mod keeps the counts; `status` prints and the model does not see it (ask it what the last command printed). Confirm isolation from the scratch `panel status` output (only the seeded pins), not from any file time. Anything that cannot be driven is written down as a check for the person to do before merging.

- [ ] **Step 4: Update `AGENTS.md`; commit** `docs: note where the panel's first slice lives (#195)`

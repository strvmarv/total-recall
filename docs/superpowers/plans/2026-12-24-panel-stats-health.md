# Panel Stats: Health and Payoff Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The panel's Stats tab shows store health (sizes) and memory payoff (never recalled, activity sparklines), and the `Now` tab is renamed `Memory`.

**Architecture:** A new read-only engine command, `total-recall panel stats --json`, computes the figures. The panel runs it only while Stats is on show, keeps the answer in `PanelNow.health`, and draws it from pure rules in `stats-logic.js`.

**Tech Stack:** C# (.NET 10 NativeAOT, Microsoft.Data.Sqlite, hand-written JSON), Claude Code mod (TS/TSX), pure JS rules, `node --test`, `claude plugin test`.

**Spec:** [docs/superpowers/specs/2026-12-24-panel-stats-health-design.md](../specs/2026-12-24-panel-stats-health-design.md)

## Global Constraints

- Read-only: no migration, no model load, no file created; `panel stats` exits 0 whatever it could read.
- Each JSON value is `null` on its own when unreadable. `postgres`: all `null`. `cortex`: local database.
- JSON keys exactly: `databaseBytes`, `folderBytes`, `warm` (`total`, `neverRecalled`), `days` (14 × `date`, `stored`, `searched`; oldest first; `date` is `yyyy-MM-dd`, local).
- `searched` counts `retrieval_events` with `query_source = 'assistant'` only.
- `panel status`, the MCP tools, and the internal `now` state/file/list-key names do not change.
- No F# format strings in `src/`; no reflection-based JSON.
- Commit messages are conventional and carry **no** `Co-Authored-By` trailer (AGENTS.md).

## Review Focus

1. Database present but not openable (one `-wal`/`-shm` sidecar): sizes still shown, `warm` and `days` null (Task 1).
2. Database relocated outside the data folder, or a file vanishing or a link inside the folder during the walk: no failure, links not followed (Task 1).
3. A row just before local midnight, older than 14 days, or dated in the future: bucketed by local date, out-of-window ignored (Task 1).
4. Fourteen zero days, or one huge day beside days of 1: no divide-by-zero; small days stay visible (Task 3).
5. A stats run still out when `/clear` resets the panel, or an engine without the command: the answer is dropped / shows `not available here` (Task 4).

---

### Task 1: Engine reader

**Files:**
- Create: `src/TotalRecall.Infrastructure/Panel/PanelStatsReader.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelStatsReaderTests.cs` (seed with `SyncDb.OpenMigrated`, as `PanelStatusReaderTests` does; no `Integration` trait)

**Interfaces (produces):**

```csharp
public sealed record PanelWarm(int Total, int NeverRecalled);
public sealed record PanelDay(string Date, int Stored, int Searched);
public sealed record PanelStats(long? DatabaseBytes, long? FolderBytes, PanelWarm? Warm, IReadOnlyList<PanelDay>? Days);

public static class PanelStatsReader
{
    public static PanelStats Read(Func<Core.Config.TotalRecallConfig> loadConfig, Func<string> dbPath,
        Func<string> dataDir, Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null); // never throws
    public static string ToJson(PanelStats stats); // one line, every key present
}
```

- [ ] **Step 1: Write the failing tests**, with `now` fixed at `2026-12-24T12:00:00Z` and `zone` UTC unless stated:

| Test | Arrange | Assert |
|------|---------|--------|
| `Sizes_are_file_lengths` | db + an open writer (so `-wal` exists); folder with `a` (100 B), `sub/b` (50 B) | `DatabaseBytes` = len(db)+len(wal); `FolderBytes` = sum of all file lengths under the folder |
| `Links_are_not_followed` (skip on Windows) | symlink in folder to a 1 MB file and to a directory outside | `FolderBytes` excludes both |
| `Database_outside_folder` | db elsewhere | `DatabaseBytes` set, `FolderBytes` excludes it |
| `Warm_counts` | 3 warm, one with `access_count = 2`; 1 cold with 0 | `new PanelWarm(3, 2)` |
| `Days_are_14_oldest_first` | one memory in each of hot, warm, cold today; 2 `assistant` events and 1 `web-ui` event yesterday; a memory 20 days old; one dated tomorrow | `Days.Count == 14`; `Days[0].Date == "2026-12-11"`; `Days[13] == new("2026-12-24", 3, 0)`; `Days[12] == new("2026-12-23", 0, 2)`; all others zero |
| `Days_use_local_midnight` | zone UTC-5, memory at `2026-12-24T03:00Z` | counted on `2026-12-23` |
| `One_sidecar_keeps_sizes` | create only `total-recall.db-wal` beside a closed db | sizes set; `Warm` and `Days` null |
| `No_database` | empty folder | `DatabaseBytes`, `Warm`, `Days` null; `FolderBytes == 0` |
| `Postgres_reads_nothing` | `[storage] mode = "postgres"` | all four null |
| `Writes_nothing` | closed db | same file list, lengths and last-write times after `Read` |
| `Json_shape` | a `PanelStats` with nulls, and a filled one | exact strings, e.g. `{"databaseBytes":null,"folderBytes":0,"warm":null,"days":null}` |

- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter PanelStats`. Expected: build fails, type missing.
- [ ] **Step 3: Implement.** Open with `ReadOnlyDatabase.Open`; read the mode as `PanelStatusReader.Read` does (`SyncSetup.effectiveMode`). Folder walk: `EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }`, skipping a file whose length can no longer be read. Days: select `created_at` from the three `*_memories` tables and `timestamp` from `retrieval_events` from the window's start, and bucket each by its local date in C#. Catch per value, log with `ExceptionLogger.LogChain`.
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** `feat(panel): read store health figures`

### Task 2: CLI command

**Files:**
- Create: `src/TotalRecall.Cli/Commands/Panel/PanelStatsCommand.cs`
- Modify: `src/TotalRecall.Cli/CliApp.cs` (beside `PanelStatusCommand`, line ~214)
- Test: `tests/TotalRecall.Cli.Tests/Commands/PanelStatsCommandTests.cs`

**Interfaces:** consumes Task 1. Produces `panel stats [--json] [--project-dir <dir>]`; same two-constructor shape as `PanelStatusCommand`; `Name => "stats"`, `Group => "panel"`.

- [ ] **Step 1: Failing tests:** `Json_prints_the_reader_line` (starts `{"databaseBytes":`, exit 0); `Project_dir_is_accepted_and_ignored`; `Unknown_argument_prints_usage_and_exits_2`; `Plain_output_says_unavailable` (lines `database: unavailable`, `data folder: …`, `warm never recalled: unavailable`, `last 14 days: unavailable`); `Registered` (CliApp registry holds `panel stats`).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Cli.Tests --filter PanelStats`. Expected: FAIL.
- [ ] **Step 3: Implement.** Data dir is `ConfigLoader.GetDataDir`, db `ConfigLoader.GetDbPath`, neither called in the constructor. Plain output: `database: <bytes>`, `data folder: <bytes>`, `warm never recalled: <n> of <total>`, `last 14 days: <stored> stored, <searched> searches`.
- [ ] **Step 4: Run** the tests, expected PASS; then publish AOT (`dotnet publish src/TotalRecall.Host -c Release -r osx-arm64 -p:PublishAot=true`) and run `total-recall panel stats --json` from it. Expected: one JSON line with non-null values.
- [ ] **Step 5: Commit** `feat(cli): add panel stats`

### Task 3: Panel rules

**Files:**
- Modify: `hooks/panel/stats-logic.js`, `hooks/panel/now-logic.js` (`EMPTY_NOW.health: null`), `types/index.d.ts`
- Test: `hooks/panel/stats-logic.test.js`

**Interfaces (produces):**

```ts
export type PanelHealth =
  | { state: 'ready'; databaseBytes: number | null; folderBytes: number | null
      warm: { total: number; neverRecalled: number } | null
      days: { stored: number; searched: number }[] | null }
  | { state: 'failed' | 'unavailable' }
// PanelNow gains: health: PanelHealth | null
export type StatsModel = { storage: string[]; activity: string[] | null; payoff: string[]; dups: /* unchanged */ }
// stats-logic.js
export function readHealth(stdout: string): PanelHealth  // unreadable JSON -> {state:'failed'}
export function sparkline(values: number[]): string      // one of ▁▂▃▄▅▆▇█ per value
export function formatBytes(bytes: number): string
```

`statsModel` no longer reads `tokens` or `memory`.

- [ ] **Step 1: Failing tests** (replace the token and memory-line tests):

```js
assert.equal(sparkline(Array(14).fill(0)), '▁'.repeat(14));
assert.equal(sparkline([0, 1, 1000]), '▁▂█');
assert.equal(sparkline([0, 25, 5, 0, 0, 14, 7, 9, 13, 0, 0, 0, 19, 33]), '▁▆▂▁▁▄▂▃▄▁▁▁▅█');
assert.equal(formatBytes(900), '900 B');
assert.equal(formatBytes(89 * 1024 * 1024), '89 MB');
assert.equal(formatBytes(1.5 * 1024 ** 3), '1.5 GB');
```

For a ready health (the spec's example numbers): `storage` = `['database 89 MB · data folder 489 MB']`; `activity` = `['stored    ▁▆▂▁▁▄▂▃▄▁▁▁▅█  125', 'searched  ▁▂▁▁▁▂▂▁▁▁▁▁▆█  18']` (searched input `[0,1,0,0,0,1,1,0,0,0,0,0,7,8]`); `payoff` = `['used in 43% of 14 searches (7 days)', '110 of 145 warm memories never recalled']`.

Also: a `null` value leaves its line or half line out; `health === null` gives `storage: ['reading…']`, `activity: null` (section not drawn yet); `failed`/`unavailable`, `postgres` and a `(... failed)` name give `['not available here']` for both, as does a section of a ready health with no line left (`days: null`, or both sizes null); the recall cases of the old `recall line` test now read `payoff[0]`, with ` (7 days)` appended to the two `used in` forms.

- [ ] **Step 2: Run** `node --test hooks/panel/stats-logic.test.js`. Expected: FAIL.
- [ ] **Step 3: Implement.** `sparkline`: `0` → `▁`; else index `Math.max(1, Math.ceil(v / max * 7))`. `formatBytes`: 1024 steps, no decimals below GB, one at GB.
- [ ] **Step 4: Run**, expected PASS.
- [ ] **Step 5: Commit** `feat(panel): model the health and payoff Stats view`

### Task 4: Panel wiring and drawing

**Files:**
- Create: `hooks/panel/engine.ts` (move `findEngine($)` here unchanged; `register.tsx` imports it, so `now.ts` can too)
- Modify: `hooks/panel/now.ts`, `hooks/panel/register.tsx` (where `readRecalled` is defined and called), `hooks/panel/stats-draw.tsx`
- Test: `hooks/panel/register.test.ts`

**Interfaces:** consumes Task 3. Produces in `now.ts` `refreshHealth($, storage: string | null, dir: string): Promise<void>`, shaped as `refreshRecall`.

- [ ] **Step 1: Failing tests** (extend the test world so `panel stats` answers):
  - Stats pressed → one run of `[ENGINE, 'panel', 'stats', '--json', '--project-dir', <dir>]`; the four headings `STORAGE`, `LAST 14 DAYS`, `PAYOFF`, `NEAR-DUPLICATES` are drawn; `TOKENS USED` is not.
  - On Overview only → no `panel stats` run.
  - A second turn end within 5 minutes → no second run; after 5 minutes → one more.
  - Exit code 2 → `not available here`.
  - `postgres` → no run.
  - `/clear` while a run is out → its answer is not drawn.
- [ ] **Step 2: Run** the mod tests: `node scripts/panel-mod-copy.js <scratch>/copy && claude plugin test <scratch>/copy`. Expected: FAIL.
- [ ] **Step 3: Implement.** `refreshHealth`: one run at a time (`healthOut`), only with view `stats` and the pane docked, `hasReports(storage)`, and `healthAt` (module variable) older than 300 000 ms; `timeoutMs: 10000`; `resetNow` clears both. Call it beside every `refreshRecall` trigger. `drawStats` draws `STORAGE`, `LAST 14 DAYS` (when `activity`), `PAYOFF`, `NEAR-DUPLICATES`, with the existing `section` helper.
- [ ] **Step 4: Run** the mod tests and `npm run test:shim`. Expected: PASS.
- [ ] **Step 5: Commit** `feat(panel): show store health and payoff in Stats`

### Task 5: Rename and docs

**Files:**
- Modify: `hooks/panel/draw.tsx:53` (`['now', 'Memory']`), `hooks/panel/register.test.ts` (`VIEWS`, `Now:secondary`), comments that name the "Now view", `docs/panel.md`, `AGENTS.md` (the panel rows), `PRIVACY.md` if it lists what the panel reads

- [ ] **Step 1:** Update the tests to expect `Memory`; run the mod tests. Expected: FAIL.
- [ ] **Step 2:** Change the label and comments. Run again. Expected: PASS.
- [ ] **Step 3:** Docs: `panel stats` (arguments, keys, when the panel runs it), the new Stats sections, the `Memory` name. Run `npm run test:shim` (includes `host-docs.test.js`). Expected: PASS.
- [ ] **Step 4: Commit** `docs(panel): Stats health and payoff, Memory tab`

# Panel token usage Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The Claude Code sidebar shows tokens in and out for today, 7 and 30 days, and the server keeps the stored usage current during a session.

**Architecture:** A small sequential timer in the MCP server re-runs the Claude Code usage import on its own connection. `panel status --json` gains a read-only `tokens` part built on `UsageQueryService`. The mod parses it, draws a section and re-reads a stale status on its minute timer.

**Tech Stack:** .NET 10 NativeAOT (C#), SQLite, xUnit; plain JavaScript mod logic with `node:test`; `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-13-panel-token-usage-design.md` (read it first; it is read-only).

## Global Constraints

- AOT-safe: no reflection, no reflection-based JSON. `JsonWriter` as `PanelStatusReader` uses it.
- `panel status` stays read-only: no write, migration, pragma or new file.
- Unknown is not zero.
- The refresh: every 5 minutes; storage modes `sqlite`, `git`, `cortex` (never `postgres`); only when `CurrentHost.Get()` is `claude-code`; the Claude Code importer only; no rollup; own connection shared by event log, watermark store and Cortex queue; first pass one interval after start; started only by `Program.RunServeAsync`; a successful pass prints nothing.
- `hooks/hooks.json` is not touched: no `modules` entry. No version bump, no release.
- Node tests run on Node 20 with no dependencies.
- No test reads or writes the real `~/.claude` or `~/.total-recall`.
- Tests wait on events or an injected delay, never on elapsed real time (the repository recently removed timing-sensitive tests).
- Commits: author `strvmarv <strvmarv@gmail.com>`, no AI attribution or co-author trailer.

## Review Focus

1. The panel reads while a refresh holds the database open (WAL and shm present): the figures are still read (Task 3).
2. A refresh reads a transcript whose last line is half written: the line is skipped and counted on a later pass (Task 1).
3. A pass fails (database busy, unreadable directory): one log line, and the next pass runs (Task 1).
4. The server exits while a pass is running: shutdown returns after a bounded wait (Task 1).
5. `countedAt` ahead of the panel's clock: `counted 0m ago`, never negative (Task 4).

---

### Task 1: The refresh pass and its timer

**Files:**
- Create: `src/TotalRecall.Infrastructure/Usage/UsageRefresh.cs`
- Modify: `src/TotalRecall.Infrastructure/Usage/UsageIndexer.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Usage/UsageRefreshTests.cs`

**Interfaces:**
- Produces:
  - `UsageIndexer(..., SyncQueue? syncQueue = null, bool quiet = false)`: `quiet` drops the "scanned", "repair" and "rollup" progress lines; "could not read" and failures are still written.
  - `public static class UsageRefreshPass { public static Task RunAsync(string dbPath, IUsageImporter importer, bool queueForCortex, TextWriter errors, CancellationToken ct); }` opens `Storage.SqliteConnection.Open(dbPath)`, builds `UsageEventLog`, `UsageWatermarkStore`, a `SyncQueue` only when `queueForCortex`, and runs a quiet `UsageIndexer` over that one importer with no rollup. No migration.
  - `public sealed class UsageRefreshScheduler : IDisposable` with `public static readonly TimeSpan Interval` (5 minutes), constructor `(Func<string?> host, Func<CancellationToken, Task> pass, Func<TimeSpan, CancellationToken, Task>? delay = null, TextWriter? errors = null)`, `void Start()` (returns at once, idempotent, no-op after dispose), `Task Completion` (`Task.CompletedTask` until `Start`), `Dispose()` (cancels, waits at most 5 s through `delay`, never throws; a second call returns at once).

Follow `GitSync/GitSyncScheduler.cs` for the loop, cancellation and error handling. The loop is sequential, so two passes cannot overlap. `host()` is read at every tick.

- [ ] **Step 1: Write the failing tests** (`UsageRefreshTests`). Timer tests use a controllable delay that records each requested `TimeSpan`:
  - `Start_WaitsOneInterval_BeforeTheFirstPass`: after `Start`, one delay of `Interval` is pending and `passes == 0`.
  - `Tick_RunsThePass_OnlyForClaudeCode`: host `null`, then `"pi"`, then `"claude-code"` over three ticks gives `passes == 1`.
  - `Tick_DoesNotAskForTheNextDelay_WhileAPassRuns`.
  - `FailedPass_IsLogged_AndTheNextOneRuns`: errors contain the exception message; `passes == 2`.
  - `Start_Twice_RunsOneLoop` and `Dispose_EndsTheLoop` (`Completion` completes).
  - `Dispose_WithAPassRunning_ReturnsAfterTheBoundedWait`: the pass never completes; the injected shutdown delay completes; `Dispose` returns.
  - `Dispose_Twice_WaitsOnce`.
  - Pass tests over a temporary transcripts directory (`new ClaudeCodeUsageImporter(projectsDir)`) and a migrated temporary database. After each rewrite of a transcript set its mtime later explicitly with `File.SetLastWriteTimeUtc` (as `ClaudeCodeUsageImporterTests.SetModified` does): the importer skips files older than the last scan, and Linux file times are coarse.
    - `Pass_StoresTheMessage_AndPrintsNothing`: one row, a `claude-code` watermark row, `errors` empty.
    - `Pass_Again_AddsNothing_AndALargerLineRaisesTheStoredCounts`.
    - `Pass_SkipsAHalfWrittenLine_AndTakesItNextTime`.
    - `Pass_ForCortex_QueuesEachNewEventOnce` (one `sync_queue` row with entity type `usage`) and `Pass_NotForCortex_QueuesNothing`.
    - `Pass_DoesNotRollUp`: an event 40 days old stays in `usage_events`.
- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/TotalRecall.Infrastructure.Tests --filter FullyQualifiedName~UsageRefreshTests` — expected: build error, the types do not exist.
- [ ] **Step 3: Implement** the three items above.
- [ ] **Step 4: Run** the same filter and `--filter FullyQualifiedName~UsageIndexer` — expected: all pass.
- [ ] **Step 5: Commit** — `feat(usage): re-run the Claude Code usage import on a timer (#198)`

### Task 2: The server starts the refresh

**Files:**
- Modify: `src/TotalRecall.Server/ServerComposition.cs` (`ServerCompositionHandles`, `OpenSqlite`, `OpenCortexCore`), `src/TotalRecall.Host/Program.cs` (`RunServeAsync`)
- Test: `tests/TotalRecall.Server.Tests/UsageRefreshCompositionTests.cs` (source-scan tests follow `GitSyncSchedulerIsolationTests`)

**Interfaces:**
- Consumes: Task 1.
- Produces: `public UsageRefreshScheduler? ServerCompositionHandles.UsageRefresh` (built unstarted; null on Postgres) and `internal bool UsageRefreshQueuesForCortex`.

The composition builds the scheduler with `host: currentHost.Get` and a pass of `UsageRefreshPass.RunAsync(resolvedDbPath, new ClaudeCodeUsageImporter(), queueForCortex, Console.Error, ct)`. `Program.RunServeAsync` starts it beside the git sync timer, inside its own `try`, and disposes it in the `finally` before `handles.Dispose()`. `ServerCompositionHandles.Dispose` disposes it too.

- [ ] **Step 1: Write the failing tests**, using the temporary-database helpers the existing composition tests use: `Sqlite_HasARefresh_NotForCortex` (`UsageRefresh` not null, `Completion.IsCompleted` semantics show it was not started, `UsageRefreshQueuesForCortex` false); `Cortex_HasARefresh_ForCortex` (`ServerComposition.OpenCortexForTest`, flag true); `Dispose_IsSafe_WhenNeverStarted`; and two source-scan tests: `Start_IsCalledOnlyBy_RunServeAsync` (`UsageRefresh?.Start(` appears exactly once in `src/`, inside the `RunServeAsync` slice, as `TheTimer_IsStartedOnlyInRunServeAsync` asserts) and `Refresh_ReadsTheHostSessionStartRecords` (both `new UsageRefreshScheduler(` sites pass `currentHost.Get`, the `currentHost` their `BuildRegistry` call receives). Without these every other test passes while nothing is ever counted in a session.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Server.Tests --filter FullyQualifiedName~UsageRefreshComposition` — expected: build error.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the filter, then `dotnet run --project src/TotalRecall.Host -- dump-catalog | diff -u catalog.json -` — expected: pass, no diff.
- [ ] **Step 5: Commit** — `feat(server): keep Claude Code usage current while a session is open (#198)`

### Task 3: `tokens` in `panel status`

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Panel/PanelStatusReader.cs`, `src/TotalRecall.Cli/Commands/Panel/PanelStatusCommand.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelStatusReaderTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/PanelStatusCommandTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record PanelTokenWindow(long? In, long? Out);`
  - `public sealed record PanelTokens(PanelTokenWindow Today, PanelTokenWindow Week, PanelTokenWindow Month, long? CountedAt);`
  - `PanelStatus(..., string? Update, PanelTokens? Tokens = null)`
  - `PanelStatusReader.Read(..., Func<DateTimeOffset>? now = null, TimeZoneInfo? zone = null)` (defaults: now, local zone).
  - JSON: `"tokens":{"today":{"in":N,"out":N},"week":{…},"month":{…},"countedAt":N}`; each number may be `null`; `"tokens":null` when unread.

Rules (spec, "Engine: `panel status`"):
- `tokens` is null when no `usage_watermarks` row has a `host` other than `__rollup__`.
- `CountedAt` is `last_scan_at` of the row with host `claude-code`.
- Each window is `UsageQueryService.Query(new UsageQuery(start, now, null, null, GroupBy.None, 0)).GrandTotal`. `In` sums input, cache creation and cache read, and is null only when all three are.
- Starts: today = local midnight in `zone`; week = now − 7×24 h; month = now − 30×24 h.
- A window with `TurnCount == 0` is `(null, null)` when `CountedAt` is null or the window start is after it, else `(0, 0)`.

In the JSON `"tokens"` comes after `"update"`. In the plain text the token lines go before the `update:` line.

Plain text: `tokens today: <in> in, <out> out`, the same for `7 days` and `30 days`, then `tokens counted: <local time, yyyy-MM-dd HH:mm>` (or `never`); an unknown figure is `unknown`; `tokens: unavailable` when null.

- [ ] **Step 1: Write the failing tests** with `now` = `2026-06-15T12:00:00Z` and a custom zone of UTC+2:
  - `Tokens_SumsEachWindow`: events one second either side of local midnight, of now−7d and of now−30d, with all four input kinds; assert exact `In`/`Out` per window.
  - `Tokens_CountsRolledUpDays` (a `usage_daily` row inside 30 days).
  - `Tokens_MatchTheUsageQuery`: month `In` equals input + cache creation + cache read of a `UsageQueryService` report over the same start and end.
  - `Tokens_OutputOnlyRows_LeaveInNull`.
  - `Tokens_NeverCounted_IsNull` and `Tokens_OnlyTheRollupRow_IsNull`.
  - `Tokens_EmptyWindowAfterTheLastCount_IsUnknown` and `Tokens_EventsInAWindowAfterTheLastCount_AreShown`; `Tokens_EmptyWindowBeforeTheLastCount_IsZero`.
  - `Tokens_AreReadWhileAWriterHoldsTheDatabase` (an open writer connection with an uncheckpointed insert).
  - `Tokens_MissingTables_IsNull`; `Tokens_Cortex_AreRead`; `Tokens_Postgres_IsNull`.
  - `ToJson_WritesTokens` (exact string, with a null cell) and `ToJson_WritesNullTokens`; in `Reading_LeavesTheDatabaseByteIdentical` also seed a `claude-code` watermark row and one usage event and assert `Tokens` is not null (without them the usage query never runs).
  - Update the existing assertions the new part breaks: in `PanelStatusCommandTests` the line counts, `Lines()[4..]`, the exact JSON strings and `ProductionUpdateLine()`; in the reader tests `ToJson_WritesNullsAndKeyOrder`.
  - CLI: the plain summary lines, with a figure, an `unknown` and `unavailable`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter FullyQualifiedName~PanelStatus` and the Cli tests with the same filter — expected: build error.
- [ ] **Step 3: Implement.** Read through the existing `ReadValue("token usage", …)` so a failure drops only this part.
- [ ] **Step 4: Run** both filters — expected: all pass.
- [ ] **Step 5: Commit** — `feat(panel): report token usage in panel status (#198)`

### Task 4: The section in the mod

**Files:**
- Modify: `hooks/panel/logic.js`, `hooks/panel/register.tsx`, `types/index.d.ts`
- Test: `hooks/panel/logic.test.js`, `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: `panel status --json`, whose new key is exactly
  `"tokens":{"today":{"in":N,"out":N},"week":{"in":N,"out":N},"month":{"in":N,"out":N},"countedAt":N}`
  (each `N` may be `null`, and `"tokens"` itself may be `null`). The rows labelled `today`, `7 days`, `30 days` are `today`, `week`, `month`.
- Produces, in `logic.js`: `formatCount(n)`, `countedText(at, now)`, `isStale(at, now)` (true from 300 000 ms), `parseStatus(...).tokens` (`null` unless all three windows are objects whose `in` and `out` are each a count or `null`, and `countedAt` is a count or `null`), and a `tokens` section from `sidebarModel` after `knowledge` and before `tasks`, with `note: null` and `button: null`.

Layout: a line is `label.padEnd(13) + in.padStart(8) + out.padStart(8)`. The title is that line for `TOKENS USED`, `in`, `out`; the rows are `today`, `7 days`, `30 days`, then `countedText` when `countedAt` is not null. A null figure is `—`. `draw.tsx` needs no change.

`formatCount`: under 1000 as is; then `k`, `M`, `B`, one decimal below 9.95 of a unit and none from there; a value that rounds to 1000 of a unit takes the next.

`countedText`: `counted <n>m ago` under 60 minutes, `counted <n>h ago` under 48 hours, then `counted <n>d ago`; never negative.

In `register.tsx`, `tickMinute` also calls `refresh($)` (not awaited) when the sidebar shows (`(await ourPane($))?.isPlaced === true`, not merely listed) and the last answer is stale.

- [ ] **Step 1: Write the failing tests.** `logic.test.js`:
  - `formatCount`: `0→'0'`, `999→'999'`, `1000→'1.0k'`, `9949→'9.9k'`, `9950→'10k'`, `38000→'38k'`, `999999→'1.0M'`, `1200000→'1.2M'`, `196000000→'196M'`, `1100000000→'1.1B'`.
  - `countedText`: 0 and a future `at` → `counted 0m ago`; 59 min → `59m`; 60 min → `1h`; 47 h → `47h`; 48 h → `2d`.
  - `isStale`: false at 299 999 ms, true at 300 000.
  - `parseStatus`: the literal string `{"tokens":{"today":{"in":1,"out":2},"week":{"in":3,"out":4},"month":{"in":5,"out":6},"countedAt":7}}` parsed with those values, null cells kept, and `null` for a missing window, a negative number or a string. Update the existing `deepEqual` cases, which now also carry `tokens: null`.
  - `sidebarModel`: the exact section `{key: 'tokens', title: 'TOKENS USED        in     out', note: null, rows: ['today            1.2M     38k', '7 days           6.4M    210k', '30 days           24M    902k', 'counted 3m ago'], button: null}`, its place between `knowledge` and `tasks`, a `—` cell, no age row for a null `countedAt`, and no section when `tokens` is null or the engine is not ready.
- [ ] **Step 2: Run** `node --test hooks/panel/logic.test.js` — expected: the new tests fail.
- [ ] **Step 3: Implement** logic and types; rerun — expected: pass.
- [ ] **Step 4: Write the failing plugin test** in `register.test.ts`, with its `mock.clock`: `the open sidebar reads the status again once it is 5 minutes old` (one engine run after drawing; none added after 4 minutes; one added by 6 minutes) `a pane waiting for width reads nothing on a timer` (`surface.isPlacing = false`) and `the line bar reads nothing on a timer`.
- [ ] **Step 5: Run** `d=$(mktemp -d)/p && node scripts/panel-mod-copy.js "$d" && claude plugin test "$d"` — expected: the new test fails; implement; rerun — expected: all pass. Then `claude plugin validate "$d"`.
- [ ] **Step 6: Commit** — `feat(panel): show token usage in the sidebar (#198)`

### Task 5: Documentation and live check

**Files:**
- Modify: `AGENTS.md`, `CHANGELOG.md`

- [ ] **Step 1: `AGENTS.md`** — the WHERE TO LOOK table gains the refresh (`Usage/UsageRefresh.cs`, started by `Program.RunServeAsync`, Claude Code only, 5 minutes) and the `tokens` key of `panel status`. Keep each to one row.
- [ ] **Step 2: `CHANGELOG.md`** — under Unreleased, `Changed`: under Claude Code, token usage is now also counted every 5 minutes while a session is open, so `total-recall usage` and `usage_status` include the running session.
- [ ] **Step 3: Live check** (main session): publish `osx-arm64`, place the engine in a temporary mod copy, run with a scratch `TOTAL_RECALL_HOME`. Check: `panel status --json` figures match `total-recall usage --last 7d` (input + cached, output); the section draws in a wide fullscreen terminal; after at least 6 minutes of work the figures have risen with no restart; the age line resets. Record what was and was not observed for the PR.
- [ ] **Step 4: Commit** — `docs: note the token usage section and the usage refresh (#198)`

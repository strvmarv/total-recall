# Join and leave git sync from the Sync tab — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** The panel's `Sync` tab starts, joins and leaves git sync, and a running server on local storage follows the change.

**Architecture:** A `GitSyncFollower` in `Infrastructure/GitSync` implements `IGitSyncScheduler`, so `Program.cs` starts it and `ServerCompositionHandles.Dispose` waits for it as today; it polls `config.toml` and swaps schedulers. The panel runs the existing `sync join|init|leave` commands.

**Tech Stack:** C# (.NET 10 NativeAOT), F# Core unchanged, Claude Code mod (TSX + plain JS), xunit, `node:test`, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-25-panel-sync-join-leave-design.md` (read-only; do not edit it).

## Global Constraints

- Server check interval 5 s; a change is applied only when content and last-write time are the same on two checks.
- Nothing to stdout from the follower; it runs no `git` command and makes no network request.
- The address and refusal text are never logged; refusal text is drawn with control and bidirectional characters removed.
- No F# format strings in `src/`; no reflection (NativeAOT).
- `sync init`, `join`, `leave` behaviour and output are unchanged.
- Nothing in the panel flow reaches the assistant.
- Commits: conventional messages; tests that start git carry `[GitFact]` and run with `TR_GITSYNC_TESTS=1`.

## Review Focus

- A `config.toml` half-written or invalid: the running timer keeps running; one stderr line per distinct bad content (Task 1).
- A switch while a sync is in progress: cancelled, connection closed after it ends, exit waits for it (Task 1).
- Two edits faster than the checks (git → local → git with another remote): the last one wins, one live timer (Task 1).
- `/clear` or a reload while a join is out: its late answer is dropped, no toast of a stale ending, no second run (Task 3).
- An address that is blank or starts with `-`: no run for blank; for `-x` the panel says it is not a repository address (Task 3).

---

### Task 1: The follower

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/ConfigFileWatch.cs`, `src/TotalRecall.Infrastructure/GitSync/GitSyncFollower.cs`
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncScheduler.cs` (only if an internal member is needed)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/ConfigFileWatchTests.cs`, `GitSyncFollowerTests.cs` (fakes as in `SchedulerTestSupport.cs`; no git)

**Interfaces (produces):**

```csharp
public sealed class ConfigFileWatch(string path)
{
    // Seeded with what is on disk now (construct it before the composition loads cfg, so a change made during
    // startup is still seen). True when (content, last-write time) differs from the last one taken and was the same
    // on the previous call. content null: no file. A read error takes nothing and is reported once per distinct
    // failure: it is never "no file".
    public bool TryTake(out string? content);
}

/// Key: what is compared ("same settings"). StorageName: sqlite | git | sqlite (git failed).
public sealed record GitSyncPlan(
    object Key, string StorageName, Func<IGitSyncScheduler>? CreateScheduler, Func<SyncReport.Block>? Status, string? Problem);

public sealed class GitSyncFollower : IGitSyncScheduler
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    public GitSyncFollower(GitSyncPlan initial, ConfigFileWatch watch, Func<GitSyncPlan> loadPlan,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TextWriter? errors = null);
    public (string Storage, Func<SyncReport.Block>? Sync) Current { get; }
    public string StorageName { get; }
    public Func<SyncReport.Block>? Status { get; }
    public GitSyncSchedulerRun? Start();   // starts the current scheduler and the check loop; never throws
    public Task Completion { get; }        // check loop, current and retired schedulers
    public void Dispose();
}
```

Behaviour:
- The constructor creates the initial scheduler (unstarted). `loadPlan` throwing changes nothing and writes `[total-recall] config.toml could not be applied: <type>: <message>` once per distinct content; the message must not quote file text (write the type name only if it could).
- A plan with `Key` equal to the current one does nothing, except when the current scheduler stopped itself (its run completed without the follower cancelling it) or `StorageName == "sqlite (git failed)"`: then it is replaced.
- Replace: publish name and status; retire the old (`run.Cancel()`, then after `run.Completion`, `scheduler.Dispose()`); create and start the new. A non-null `Problem` is written as `[total-recall] git storage failed, falling back to sqlite: <problem>`.
- The swap and `Dispose` share one lock, so no timer is started after `Dispose`. The new name and status are published only after `CreateScheduler` succeeded; if it throws, publish `sqlite (git failed)`. Name and status reader are one immutable snapshot (`Current`).
- "Stopped itself" means a non-null run completed without the follower cancelling it; a null run (interval 0) never counts.
- Disposing the returned run cancels the loop first, then every scheduler, and waits at most `GitSyncScheduler.ShutdownWait`.

- [ ] **Step 1: Write failing tests**, one per line:
  - `Watch_NeedsTwoEqualLooks` (first look false, second true, third false); `Watch_RewriteWithSameContent_TakenAgain`; `Watch_ChangingFile_NotTaken`; `Watch_MissingFile_GivesNull`
  - `UnchangedKey_KeepsTheScheduler`; `NewKey_RetiresOldAndStartsNew`; `LocalPlan_StopsAndNamesSqlite`; `BadConfig_KeepsRunning_OneLinePerContent`; `StoppedScheduler_ReplacedOnRewrite`; `GitFailed_RetriedOnRewrite`
  - `Retire_DisposesOnlyAfterRunEnds`; `Dispose_WaitsForRetiredRun`; `TwoQuickChanges_OneLiveScheduler`
  - `UnreadableFile_KeepsRunning_OneLine`; `UnchangedFileAfterStart_NoRecheck`; `GitTurnsIntoGitFailed_StopsTheTimer`; `DisposeDuringSwap_LeavesNoLiveTimer`; `IntervalZero_NotTreatedAsStopped`
- [ ] **Step 2:** `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~Follower|FullyQualifiedName~ConfigFileWatch"` fails to compile.
- [ ] **Step 3:** Implement. Drive the loop through the injected delay, as `GitSyncScheduler` does.
- [ ] **Step 4:** Same command passes.
- [ ] **Step 5:** Commit `feat: follow git sync settings in a running server (core)`.

### Task 2: Wire the follower into the server

**Files:**
- Modify: `src/TotalRecall.Server/ServerComposition.cs`, `Handlers/StatusHandler.cs`, `SessionLifecycle.cs`
- Test: `tests/TotalRecall.Server.Tests/ServerCompositionGitTests.cs`, `GitSyncSchedulerIsolationTests.cs`

The isolation test `TheTimer_IsStartedOnlyInRunServeAsync` allows one more start site, exactly `GitSync/GitSyncFollower.cs`; it also asserts that the follower is constructed only in `ServerComposition.OpenSqlite` and started only through `handles.GitSync` in `RunServeAsync`, so `ui`, `dump-catalog` and tests start nothing. (Edit it in this task.)

**Interfaces:**
- Consumes: Task 1's `GitSyncPlan`, `GitSyncFollower`.
- Produces: `StatusHandler` takes `Func<(string Storage, Func<SyncReport.Block>? Sync)>? storage` and reads it once per call; `SessionLifecycle` takes `Func<string>? currentStorage` and stamps it on every answer it returns, the cached `session_start` result included.

Behaviour: in `OpenSqlite`, for the storage names `sqlite`, `git`, `sqlite (git failed)` (not the cortex or postgres paths) `handles.GitSync` is a `GitSyncFollower`. The existing runner/scheduler construction becomes the plan factory; `loadPlan` is `ConfigLoader.LoadEffectiveConfig()` plus `SyncSetup.effectiveMode` and `GitSyncStartupCheck.Problem`. Key is `(mode == "git", settings)`; any mode other than `git` gives storage `sqlite`. `OpenGit`'s startup fallback passes its reason through so the initial plan is `sqlite (git failed)`. `Program.cs` is unchanged. The watch is created before `LoadEffectiveConfig` in `OpenProduction`; pass it (optional) and `pathVariable` through `OpenConfigured`/`OpenGit` to `OpenSqlite`, so a server that starts local uses the same PATH in `loadPlan`. Rewrite the two existing tests `TheFallbackLocalAndCatalogCompositions_BuildNoTimer` and `IntervalZero_BuildsATimerWhoseStartIsNull`: a follower is present and starts no inner timer.

- [ ] **Step 1: Write failing tests:**
  - `LocalComposition_HasAFollower_NoScheduler`; `CortexFallback_HasNoFollower`
  - `RewritingTheSameGitSettings_KeepsTheScheduler` (real `GitSyncConfig` equality)
  - `StatusAndSessionStart_FollowAConfigChange`: open in local mode with the test's own data dir, call `session_start`, write a git config, drive two checks, assert `status.storage == "git"`, `status.sync` not null, and `session_start.storage == "git"`; then write local mode, drive two checks, assert `sqlite` and `sync` null.
  - (Expose a test seam for the delay on the follower or `ServerCompositionHandles` rather than sleeping.)
- [ ] **Step 2:** Run `dotnet test tests/TotalRecall.Server.Tests --filter "FullyQualifiedName~GitSync|FullyQualifiedName~ServerCompositionGit"`; fails.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Same command with `TR_GITSYNC_TESTS=1`, then the whole Server test project: pass.
- [ ] **Step 5:** Commit `feat: the server starts and stops git sync without a restart`.

### Task 3: Join, Start new and Leave in the Sync view

**Files:**
- Modify: `hooks/panel/sync-logic.js`, `sync-draw.tsx`, `sync.ts`, `register.tsx`, `types/index.d.ts`
- Test: `hooks/panel/sync-logic.test.js`, `register.test.ts`

**Interfaces (produces):**

```js
// sync-logic.js
syncViewModel({ read, ending, isSyncing, now, running, isDesktop, leaveConfirm })
//   git section adds: form: { value } | null, leave: 'leave' | 'confirm' | null
setupArgv(kind /* 'join' | 'start' */, address)   // ['sync','join',a] | ['sync','init','--url',a] | null when blank
setupEnding(kind, result /* {exitCode,stdout,stderr} | null */)  // { ok: boolean, lines: string[] }
```

Behaviour (spec, "Panel"):
- Form in `notSetUp` and `notJoined`, only when `isDesktop`; `notJoined` shows the line `share memories between machines through a private git repository you own`; desktop drops the two command lines and `HINT`. Prefill `remote` unless it contains `***` or has 500 characters or more.
- `Leave` in `joined`, `notJoined`, `broken`, both surfaces; second press `Confirm leave` at least 500 ms later, with a line `memories and the repository are kept`.
- Buttons: `Join`, `Start new (empty repository)`. While `running` is `'joining'`, `'starting'` or `'leaving'` the section says `joining…` / `starting…` / `leaving…` and has no button, field or `Sync now`. One setup run or sync at a time (share `isSyncing`'s guard); setup runs use `timeoutMs: 600000`.
- `setupEnding`: success lines are `joined` / `started` / `left git sync`, then for join and start `keep the repository private: it holds your memories in plain text`, then every `note:` line from stdout and stderr. Failure: the `refused: <name>: <text>` line without the `refused: ` prefix, then `note:` lines; exit 2 gives `that is not a repository address`; no refusal line gives `it failed`; null gives `did not finish`. All lines through `plain`.
- The typed address is taken with the `Input`'s `onInput` into a module variable whose first value is the prefill; `onSubmit` (Enter) runs `Join`.
- The one-at-a-time guard is held until the engine process ends and is released before the follow-up `submitSync`. After a reset nothing is shown and no sync starts. The `Leave` confirm is dropped on a view change, a pane close and a reset, as `dropConfirm` does.
- After join or start succeeds, `submitSync` runs at once. After any of the three: `forceRead`, `refreshSyncTab`. The lines are kept until the next run or a reset; on failure the field keeps the typed address (module variable, not `$.state`, never logged). A reset during a run drops its answer (as `startSyncRun`/`setSyncEnding` do).

- [ ] **Step 1: Write failing `node:test` cases** in `sync-logic.test.js`: one per git state for `form`/`leave` on desktop and terminal; prefill with `***` and with 500 characters is empty; `setupArgv` blank → null; `setupEnding` for success with notes on both streams, a refusal with a note and a U+202E in it (removed), exit 2, no refusal line, null.
- [ ] **Step 2:** `npm run test:shim` fails on them.
- [ ] **Step 3:** Implement logic, draw, runs.
- [ ] **Step 4: Add `register.test.ts` cases:** desktop submit → `sync join <addr>` then `sync now`, both in order; typing then pressing `Join`, and `Start new`, sends the typed text; an edited prefill is what is sent; a view change drops the `Leave` confirm; refusal shown and address kept; terminal has no `Input`; Leave needs two presses 500 ms apart; `/clear` during a join shows nothing afterwards and allows a new run once the old process has ended.
- [ ] **Step 5:** `npm run test:shim` passes; `node scripts/panel-mod-copy.js <empty dir>` then `claude plugin validate <dir>` and `claude plugin test <dir>` pass.
- [ ] **Step 6:** Commit `feat: start, join and leave git sync from the Sync tab`.

### Task 4: The storage name follows

**Files:**
- Modify: `hooks/panel/register.tsx`, `now.ts`, `logic.js` (the fallback test, if it is there)
- Test: `hooks/panel/logic.test.js`, `register.test.ts`

**Interfaces (produces):** `export async function serverStorage($): Promise<string | null>` in `now.ts`, using `callServer($, 'status', {})`; null on any failure.

Behaviour: after each status read in `refresh` (not the session-end one), ask `serverStorage` when the held server name is `sqlite`, `git` or starts with `sqlite (git`, or when nothing is held and the `panel status` storage is `sqlite` or `git`. `refresh` does not await it: it has its own one-at-a-time flag and time limit (as `recallInTime` in `now.ts`), and an answer arriving after a reset or a newer `session_start` is dropped. A name sets `storage` and `isFallback` (same rule as for a `session_start` result) in `latestServer` and the `server` atom, creating the record with the other flags false. After a successful join, start or leave, one more `forceRead` and `refreshSyncTab` 15 s later.

- [ ] **Step 1: Failing tests** in `register.test.ts`: a held `git` name becomes `sqlite` after the next status read; `sqlite (git failed)` shows the fallback warning; a failing `status` call keeps the held name; a `cortex` name makes no `status` call; 15 s after a leave a second read happens; with nothing held and a `git` status the name `sqlite (git failed)` appears; a `status` call that never answers does not stop the next status read.
- [ ] **Step 2:** `claude plugin test` on the copy fails.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** `npm run test:shim`, `claude plugin test` pass.
- [ ] **Step 5:** Commit `fix: the panel's storage name follows the server`.

### Task 5: Documentation

**Files:** `docs/panel.md` (Sync view table, controls, "what reaches the model", privacy of the address), `docs/configuration.md` (the git sync paragraph: a running server follows `storage.mode` and `[git_sync]` within about 10 s), `AGENTS.md` (a WHERE TO LOOK row for the follower; update the runner/timer row, the panel row's Sync sentences and the project overview where they say the server reads the settings once).

- [ ] **Step 1:** Write them from the spec and the built code.
- [ ] **Step 2:** `npm run test:shim` (the docs checks) passes.
- [ ] **Step 3:** Commit `docs: joining and leaving git sync from the panel`.

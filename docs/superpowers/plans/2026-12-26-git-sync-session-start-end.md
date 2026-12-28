# Git sync at session start and end Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** In exact git mode, `session_start` pulls within a time budget and reports what arrived, and `session_end` carries the session's changes out.

**Architecture:** A `GitSessionSync` coordinator (Infrastructure) sits beside the long-lived `GitSyncRunner`: it joins or starts runs, applies a pure budget rule from Core, holds a handed-over pull through `Pacing`, and reads the report on the request connection. The two session handlers reach it through the public `IGitSessionSync`, fetched per call from the follower.

**Tech Stack:** .NET 10 NativeAOT, C# and F# (Core), xUnit, zero-dependency Node for the installer.

**Spec:** `docs/superpowers/specs/2026-12-26-git-sync-session-start-end-design.md` (read it; it wins over this plan).

## Global Constraints

- Only exact git mode syncs; elsewhere both results are as before plus `"sync": null` (and `"syncArrivals": null` on start).
- No sync ending or exception fails `session_start` or `session_end`; log with `ExceptionLogger.LogChain` and report `failed`.
- A handed-over run is never cancelled by the hand-over; hold at most 120 s.
- `session_start` sync wait: at most `session_start_max_seconds` (20) plus 1 s; stall `session_start_stall_seconds` (8), not while phase `lock`. `session_end`: at most `session_end_seconds` (8).
- Poll step at most 250 ms, delay and clock injected; no test sleeps.
- No F# format strings (`sprintf`, interpolation) under `src/`; new DTOs registered in `JsonContext`; nothing new on stdout.
- Tests that start git use `[GitFact]`; run them with `TR_GITSYNC_TESTS=1`.
- The spec file is read-only. Commits are conventional, with no AI attribution and no co-author trailer.

## Review Focus

1. The runner is retired (config change) while a handler is waiting: the call returns `skipped`, reason "the sync settings changed", and never hangs.
2. The server shuts down while a pull is held: cancellation ends the hold at once; `Dispose` does not wait 120 s.
3. The database is locked or unreadable when the report is read: the call succeeds, counts 0, arrivals kept.
4. A run that ends before the wait begins (not joined, a fast refusal): its ending is reported, also in `background` mode.
5. The awaited run throws or is cancelled while a follow-up or `session_end` cycle waits behind it: the waiting cycle still ends (runs or is dropped), and `Idle` completes.

---

### Task 1: The budget rule

**Files:** Create `src/TotalRecall.Core/SyncBudget.fs` (add to the fsproj after `SyncRunner.fs`), `tests/TotalRecall.Core.Tests/SyncBudgetTests.fs` (add to its fsproj).

**Interfaces:**
- Produces: `TotalRecall.Core.SyncBudget.shouldHandOver (elapsed: TimeSpan) (sinceProgress: TimeSpan) (waitingForLock: bool) (stallSeconds: int) (maxSeconds: int) : bool`; `waitedPastSoft (elapsed: TimeSpan) (softSeconds: int) : bool` (`>=`).

- [ ] Write tests: `elapsed >= max` hands over (19.9 s false, 20 s true, even while waiting for the lock); `sinceProgress >= stall` hands over (7.9 false, 8 true); waiting for the lock never stalls; `waitedPastSoft` 9.9 false, 10 true.
- [ ] Run `dotnet test tests/TotalRecall.Core.Tests --filter SyncBudget`; expect a compile failure.
- [ ] Implement; rerun; expect PASS (also `NoFormatStringsTests`).
- [ ] Commit `feat: add the session-start wait budget rule (#184)`.

### Task 2: Joinable runs and retiring a runner

**Files:** Modify `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`, `GitSyncScheduler.cs`, `GitSyncFollower.cs`; test `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerJoinTests.cs` (rig as `GitSyncRunnerModeTests.cs`: `RunCycleWith` seam), `GitSyncFollowerTests.cs`, `GitSyncSchedulerTests.cs`.

**Interfaces:**
- Produces, in `GitSyncRunner.cs`: `internal interface IGitSessionRunner { Task<GitSyncRunResult> StartOrJoin(GitSyncRunMode mode, out bool joined); Task<GitSyncRunResult?> RunAfter(Task<GitSyncRunResult> previous, bool onlyIfDone); SyncProgressSnapshot Progress(); void Hold(ApplyPacing? pacing); }`, implemented explicitly by `GitSyncRunner` (as are the `Cancel()` and `Idle` of `IGitSyncRunner`, forwarding to the internal members); `internal void Cancel()` (cancels the lifetime token, refuses every later start, drops a pending cycle); `internal Task Idle` (completes when nothing runs or is pending).
- `RunAsync` waits for the gate outside any lock, so a queued run (the pending cycle included) can hold the gate for a moment before it publishes. `StartOrJoin` never returns a completed task: the publication is cleared under the lock before its task completes. When it can neither join nor take the gate, it queues a run of its own and returns that task (`joined` false).
- `StartOrJoin` and `RunAfter` start the run with `Task.Run`, so nothing of it (database open, migrations) runs on the request thread before the budget wait.
- `StartOrJoin` uses kind `Manual`. `TryRunAsync`, `RunAsync` and `StartOrJoin` publish the run under one lock, so any run can be joined. The published task never faults and completes before the gate admits the next run.
- `RunAfter`: at most one pending full cycle. A caller while one is pending and not started shares its task; if any sharer passed `onlyIfDone: false`, it runs however `previous` ended. Returns null when it was conditional and `previous` did not end `Done`, or the runner was cancelled.
- `IGitSyncScheduler.Completion` includes `Idle`, with or without a started timer.
- `GitSyncFollower.RetireAsync`: cancel the runner together with the loop, await the loop and the scheduler's `Completion`, then dispose. `IGitSyncRunner` gains `Cancel()` and `Idle`; `IGitSyncScheduler` gains `void Cancel()` with a default no-op (so fake schedulers still compile), which `GitSyncScheduler` forwards to the runner. Update `FakeRunner` in `tests/TotalRecall.Infrastructure.Tests/GitSync/SchedulerTestSupport.cs`.

- [ ] Tests: `StartOrJoin_while_a_run_is_under_way_returns_its_task` (also for a `TryRunAsync` run; `joined` true); `RunAfter_shares_one_pending_cycle` (two calls, one cycle counted); `RunAfter_conditional_is_dropped_when_previous_failed`; `RunAfter_shared_with_an_unconditional_caller_runs`; `Cancel_cancels_the_running_cycle_refuses_new_ones_and_completes_Idle`; `Idle_completes_after_a_cycle_that_throws`; `StartOrJoin_never_returns_a_completed_run` (start again right after a paused timer run: a new task); `StartOrJoin_behind_a_queued_run_returns_its_own_run`; `StartOrJoin_returns_before_the_cycle_body_runs`; follower: `A_config_change_during_a_held_session_run_cancels_it_and_closes_the_connection` (assert `ConnectionOpen` false, no further cycle); scheduler: `Completion_waits_for_a_session_run_with_interval_zero`.
- [ ] Run `dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~GitSync"`; expect the new tests to fail.
- [ ] Implement; rerun with `TR_GITSYNC_TESTS=1`; expect PASS, existing runner, follower and scheduler tests unchanged.
- [ ] Commit `feat: let a sync run be joined, followed and retired (#184)`.

### Task 3: The session coordinator

**Files:** Create `src/TotalRecall.Infrastructure/GitSync/GitSessionSync.cs` (coordinator), `IGitSessionSync.cs` (public interface and records); test `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSessionSyncTests.cs` with fake `IGitSessionRunner` and reader, and a manual clock/delay.

**Interfaces:**
- Consumes: Task 1, Task 2.
- Produces:

```csharp
public interface IGitSessionSync
{
    Task<ISessionSyncStart> StartAsync(CancellationToken ct);
    Task<SessionSyncOutcome> EndAsync(bool waitAllowed, CancellationToken ct);
    SessionSyncReport ReadReport();
    void ClearArrivals(string? readValue);
}
public interface ISessionSyncStart : IDisposable   // Dispose = "the response is built"
{
    SessionSyncOutcome Outcome { get; }
    bool WaitedPastSoft { get; }
}
public sealed record SessionSyncOutcome(string State, string? Reason, double Seconds, int? Applied, long? Remaining, string? PriorError);
public sealed record SessionSyncReport(SyncReport.Block Block, IReadOnlyList<ReviewItem> Waiting, string? ArrivalsRaw, SyncArrivals.Arrivals Arrivals);
internal interface ISessionSyncReader
{
    string? LastErrorLine();
    SessionSyncReport Read();
    void ClearArrivals(string readValue);
}
internal sealed class GitSessionSync(IGitSessionRunner runner, Config.GitSyncConfig settings, ISessionSyncReader reader,
    Func<DateTimeOffset> clock, Func<TimeSpan, CancellationToken, Task> delay, TextWriter? errors = null) : IGitSessionSync
```

- States: `SyncRunner.stateName(ending)`, plus `continuing` and `off`; an ending `Cancelled` is `skipped` with reason `the sync settings changed`; an exception is `failed`. `Applied`: pulled new + updated + deleted of a `Done` cycle summary, mapped as `SyncNowService` fills `NowSummary`. `Remaining`: `Total - Done` of the progress, only when `continuing` in phase `Apply`. `PriorError`: the sanitised error part of `reader.LastErrorLine()`, read before any run is started or joined, for every outcome of start and end, `off` included.
- Start: mode `Off` → `off`, no run, no follow-up. Else `StartOrJoin(PullOnly)`; a joined run ending paused (no `Cycle`, no `Stop`) → start the pull again. `Background`, or `SyncRunner.networkRetryAt(now, line)` is some → hand over at once unless already completed. `Blocking` → poll until completed or `SyncBudget.shouldHandOver`; time since progress = now − max(wait start, `Progress().LastProgressAt`). Hand over: create one hold task at hand-over (ends on release, on one 120 s `delay`, or on the token) and `runner.Hold` a delegate that returns that same task, combined with the delegate's own token; state `continuing`.
- Start dispose: release the hold (`Hold(null)`), then, unless mode `Off`, `RunAfter(run, onlyIfDone: true)` without awaiting. Idempotent.
- End: `settings.SessionEnd` false → `off`. Otherwise call `StartOrJoin(Full)`: when not joined, that run is the end cycle; when joined, the end cycle is `RunAfter(joined, onlyIfDone: false)`. Do not wait when `waitAllowed` is false or the network failed recently (`continuing`); else wait at most `session_end_seconds` by the clock.

- [ ] Tests (names as sentences, one each): hung run ends the wait at stall (`Outcome.Seconds` in [8, 9]); progressing run ends at the ceiling in [20, 21] with `continuing`; `lock` phase does not stall and ends `busy` when the run returns it; hand-over holds (the captured `ApplyPacing` task is incomplete), released by `Dispose`, and also after 120 s (a second pacing call after that completes at once), and at once on token cancel; no follow-up before `Dispose`; follow-up after a `Done` pull, none after a failed one, none with `off`; `background` returns with no delay; a recent network error does not wait; an already completed run is reported in `background`; `WaitedPastSoft` true at 10 s; a paused joined run starts a pull; `Cancelled` maps to `skipped`; a throwing runner gives `failed`; `PriorError` is the value before the run; end: awaits a held run then runs one full cycle; returns within 8 s with `continuing` and the cycle still runs; `waitAllowed: false` returns at once and the cycle runs; `SessionEnd` false runs nothing; after a recent network error `session_end` returns at once and the cycle still runs; a second start during a run reports that run's ending, or `continuing` at hand-over; `off` still reports `PriorError`.
- [ ] Run `dotnet test tests/TotalRecall.Infrastructure.Tests --filter GitSessionSync`; expect failure, implement, rerun to PASS.
- [ ] Commit `feat: add the git sync session coordinator (#184)`.

### Task 4: The report reader and the wiring

**Files:** Create `src/TotalRecall.Infrastructure/GitSync/SessionSyncReader.cs`; modify `GitSyncScheduler.cs`, `GitSyncFollower.cs`, `src/TotalRecall.Server/ServerComposition.cs` (the git `Plan`'s `CreateScheduler`); test `GitSessionSyncReaderTests.cs`, `tests/TotalRecall.Server.Tests/ServerCompositionGitTests.cs`.

**Interfaces:**
- Consumes: `GitSyncStatusReader.Read(conn, source)`, `ReviewService.List()` (construct with `readTimeoutSeconds: 3`), `GitSyncArrivals.Read`, `SyncIdentity.MetaKeys.{LastError, Arrivals}`.
- Produces: `internal sealed class SessionSyncReader(MsSqliteConnection conn, SyncStatusSource source, ReviewService reviews) : ISessionSyncReader`; `IGitSyncScheduler.Session` (`IGitSessionSync?`, default null); `GitSyncFollower.Session` (the current scheduler's).
- The Server cannot see Infrastructure internals, so the one public entry point is `public static IGitSessionSync GitSessionSyncFactory.Create(GitSyncRunner runner, Core.Config.GitSyncConfig settings, MsSqliteConnection requestConnection, SyncStatusSource source, ReviewService reviews)` (builds the reader and the coordinator; real clock and delay). `GitSyncScheduler`'s public constructor gains an optional last parameter `IGitSessionSync? session = null`. `CreateScheduler` calls both. `SessionSyncReader : IDisposable` disposes the `ReviewService`; `GitSessionSync.Dispose` calls `(reader as IDisposable)?.Dispose()`, and `GitSyncScheduler.Dispose` disposes its session.
- `Read()`: `Waiting` = list items of kind `new-pin`, `pin-edit` or `conflict` (all of them; the handler caps); a `Failed` listing → empty, logged, and `ArrivalsRaw` null so nothing is cleared. `ClearArrivals(raw)`: delete the `_meta` row only if its value still equals `raw`, in one immediate transaction; a failure is logged.

- [ ] Tests: waiting items exclude `held-delete`; a locked database gives empty waiting, null raw and no throw; `ClearArrivals` removes an unchanged value and keeps one that grew; composition: git mode has a `Session` with `interval_seconds = 0` too, and `sqlite` and `sqlite (git failed)` have none.
- [ ] Run, expect failure; implement (`CreateScheduler` builds the session with the factory and passes it to the scheduler); rerun with `TR_GITSYNC_TESTS=1` to PASS.
- [ ] Commit `feat: read the session sync report and expose the coordinator (#184)`.

### Task 5: session_start reports the sync

**Files:** Create `src/TotalRecall.Server/GitSessionSyncDtos.cs` (DTOs and mapping), `src/TotalRecall.Server/SyncHints.cs`; modify `JsonContext.cs`, `SessionLifecycle.cs`, `ISessionLifecycle.cs`, `Handlers/SessionStartHandler.cs`, `ServerComposition.cs` (`BuildRegistry` gains `Func<IGitSessionSync?>? gitSession = null`, passed `() => follower?.Session`); test `tests/TotalRecall.Server.Tests/SessionStartGitSyncTests.cs` with `TestSupport/FakeGitSessionSync.cs`.

**Interfaces:**
- Consumes: Task 3's public types.
- Produces: `ISessionLifecycle` default member `Task<SessionInitResult> EnsureInitializedAsync(bool deferSmokeTest, CancellationToken ct) => EnsureInitializedAsync(ct);` overridden by `SessionLifecycle` (the flag reaches `RunInit`; a deferred smoke test is not run and nothing is recorded); `SessionInitResult.Sync` (`GitSessionSyncDto?`) and `.SyncArrivals` (`SyncArrivalsDto?`), both defaulting null; `GitSessionSyncDto.From(SessionSyncOutcome, SyncReport.Block)` (also used by Task 6); `SyncArrivalsDto.From(SessionSyncReport)` (null when nothing arrived and nothing waits; at most 50 waiting, rest in `waitingOmitted`); `SyncHints.Build(SessionSyncOutcome, SyncReport.Block, DateTimeOffset now) : IReadOnlyList<Hint>`.
- Wire names exactly as the spec's "Wire shape": `state, reason, seconds, applied, remaining, pinsAwaitingReview, conflicts, deletionsHeld, lastSuccess` (the `SyncCycle.okValue` form), `lastError` (= `PriorError`); `fromMachines, counts{hot,warm,cold,updated,removed}, waiting[kind,id,record_hash,project,machine,when,text,textCut,currentText,currentTextCut,alternatives[side,machine,text,textCut]], waitingOmitted, previews[id,tier,project,text], previewsOmitted`. `when` is `ArrivedAt` in the unit the review list already shows.
- Hints (outside the 5-hint cap) per the spec's table: `sync_waiting`, `sync_blocked`, `sync_stale` (a remote is configured and `PriorError` is set, or `lastSuccess` is null or older than 1 h after the wait; the age alone does not fire when state is `continuing`), `sync_not_joined`.
- Handler order: `StartAsync` → `EnsureInitializedAsync(start.WaitedPastSoft, ct)` → existing flush and notice → `ReadReport` → add `Sync`, `SyncArrivals`, hints → serialize → `ClearArrivals(report.ArrivalsRaw)` → dispose `start` in a `finally` that covers everything after `StartAsync`. `gitSession` is read once. Every sync step is caught (`failed`, logged) and never `OperationCanceledException` from `ct`.

- [ ] Tests: the fake records call order (`start` before the importer-running init, `dispose` after serialization, also when init throws); `WaitedPastSoft` defers the smoke test (a `SessionLifecycleSmokeTestTests`-style case: not run, nothing recorded, run by a new lifecycle); each state is serialized and `IsError` false; a throwing fake gives `state: "failed"`; without a session both fields are JSON `null`; arrivals present once and `ClearArrivals` called with the raw value; 51 waiting give 50 and `waitingOmitted` 1; a `pin-edit` carries `currentText`; one test per hint row, plus no `sync_stale` after a successful pull following a gap over an hour, and none for a `continuing` start with no error. Importer test: with a real store, a host file already recorded by a pull is not imported again.
- [ ] Run `dotnet test tests/TotalRecall.Server.Tests --filter "SessionStart|SessionLifecycle"`; expect failure, implement, rerun to PASS.
- [ ] Commit `feat: session_start pulls and reports what arrived (#184)`.

### Task 6: session_end syncs

**Files:** Modify `Handlers/SessionEndHandler.cs`, `JsonContext.cs` (`SessionEndResultDto` gains `Sync`), `ServerComposition.cs` (pass `gitSession` and `CurrentHost`); test `tests/TotalRecall.Server.Tests/SessionEndGitSyncTests.cs`.

**Interfaces:** Consumes Task 5's `GitSessionSyncDto.From`, `FakeGitSessionSync`; `CurrentHost.Get()`.
- After the compaction: `EndAsync(waitAllowed: currentHost?.Get() != "kiro", ct)`, then `ReadReport().Block` for the counts. Exceptions → `failed`, logged.

- [ ] Tests: `EndAsync` runs after the compaction (fake records that the hot entry had moved); `waitAllowed` false for host `kiro`, true for `claude-code` and unknown; no session → `"sync": null`; a throw → `failed` and `IsError` false; `session_end_seconds` respected is Task 3's.
- [ ] Run, expect failure, implement, rerun to PASS.
- [ ] Commit `feat: session_end syncs the session's changes (#184)`.

### Task 7: Kiro is recognised

**Files:** Modify `scripts/install-kiro-hooks.js`, `scripts/lib/merge-json-config.js`, `.kiro/settings/mcp.json`, `docs/hosts/kiro.md`, `docs/npm-postinstall.md`; test beside the existing installer tests (find them with `grep -rl mergeJsonConfig scripts/*.test.js`; a new file must be added to `SHIM_TEST_TARGETS` in `scripts/run-shim-tests.js`).

**Interfaces:** `mergeJsonConfig` adds, for an entry it would keep or refresh (not `custom`), each `entry.env` key the existing entry lacks; it never overwrites or removes a key, and writes only when something changed. The Kiro entry is `npxEntry({ cwd: '${workspaceFolder}', env: { TOTAL_RECALL_HOST: 'kiro' } })`.

- [ ] Tests: a new entry has the env; an old script-form entry at the current version gains it and keeps other `env` keys and `cwd`; an existing `TOTAL_RECALL_HOST` value is kept; a custom entry is untouched; other hosts' entries are unchanged.
- [ ] Run `npm run test:shim`; expect failure, implement and update the three documents, rerun to PASS (`scripts/host-docs.test.js` included).
- [ ] Commit `feat: the Kiro installer names the host (#184)`.

### Task 8: Contributor docs and criteria

**Files:** Modify root `AGENTS.md` (WHERE TO LOOK row; `session_start` steps; a `session_end` line), `src/TotalRecall.Core/AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`, `src/TotalRecall.Server/Handlers/AGENTS.md`, `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` (`### 2 part 3. session_start and session_end (#184)`, the ticket's criteria).

- [ ] Write them from the code as built; correct any sentence that now says `session_start` never syncs.
- [ ] Run `npm run test:shim` and `dotnet build src/TotalRecall.sln`; expect PASS with no new warning.
- [ ] Commit `docs: describe git sync at session start and end (#184)`.

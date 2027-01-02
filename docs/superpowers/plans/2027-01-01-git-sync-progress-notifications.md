# Git Sync Progress At Session Start Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `session_start` sends MCP progress while it waits for git sync, and hands a sync that cannot finish in time to the background at the soft limit.

**Architecture:** Pure rules in `TotalRecall.Core` (projection, hand-over, message text); `SyncProgress` records which counted step is running; `GitSessionSync`'s wait loop applies the rules; an opt-in handler interface carries the progress token from `McpServer` to `session_start`.

**Tech Stack:** .NET 10 NativeAOT (C# shell, F# core), xUnit, `node --test` for the shim.

**Spec:** `docs/superpowers/specs/2027-01-01-git-sync-progress-notifications-design.md` (read-only: never edit it)

## Global Constraints

- No `sprintf`, interpolated strings or `%A` in F#; no F# union/record `ToString()` from C#.
- JSON only through source-generated contexts.
- A sync run is never cancelled by the wait; a failed progress write never fails the call or the sync.
- Messages hold counts and sizes only: no memory text, machine name, repository address or git output.
- Soft limit and ceiling are `session_start_soft_seconds` and `session_start_max_seconds`.
- stderr progress lines stay as they are.
- Commits: conventional subject, no trailers of any kind.
- Tests that start git run only with `TR_GITSYNC_TESTS=1`; set it when running `GitSync` tests.

## Review Focus

- A joined timer run (another mode, started long before): projection uses that step's first report, not this call's start.
- A small fetch prints only "Unpacking objects": it counts as the download.
- A second fetch in the same cycle (lost push, recovered clone): no count or first report survives the re-entry.
- A progress sink that throws: the outcome is the same as with no sink, not `failed`.
- A `tools/call` with `_meta` that is not an object, or a token that is a boolean or object: the call behaves as without a token.

---

### Task 1: Core rules

**Files:**
- Create: `src/TotalRecall.Core/SyncEta.fs` (add to `TotalRecall.Core.fsproj` after `SyncBudget.fs`)
- Test: `tests/TotalRecall.Core.Tests/SyncEtaTests.fs` (add to its fsproj)

**Interfaces — Produces** (`module TotalRecall.Core.SyncEta`):
- `type SyncStep = | Uncounted = 0 | Download = 1 | ApplyEntries = 2`
- `type SyncActivity = | Starting = 0 | Waiting = 1 | Checking = 2 | Fetching = 3 | Applying = 4 | Sending = 5`
- `isDownloadStage (stage: string) : bool`
- `secondsLeft (doneCount: int64) (total: int64) (firstDone: int64) (sinceFirst: TimeSpan) : Nullable<float>`
- `cannotFinish (elapsed: TimeSpan) (left: Nullable<float>) (softSeconds: int) (maxSeconds: int) : bool`
- `message (activity: SyncActivity) (step: SyncStep) (doneCount: int64) (total: int64) (bytes: int64) (left: Nullable<float>) : string`

- [ ] **Step 1: Write the failing tests** with these assertions:
  - `isDownloadStage` true for `"Receiving objects"`, `"Unpacking objects"`; false for `"Resolving deltas"`, `""`.
  - `secondsLeft 30L 100L 10L 4s` = 14.0 (70 × 4 ÷ 20); null when `doneCount = firstDone`, when `doneCount >= total`, when `total = 0`, when `sinceFirst` is 1.9 s.
  - `cannotFinish 10s (11.0) 10 20` true; `10s (10.0)` false (ends exactly at the ceiling); `9.9s (100.0)` false; null left false.
  - `message`: `"Syncing memories: starting"`, `"Syncing memories: waiting for another sync run"`, `"Syncing memories: checking for changes"`, `"Syncing memories: sending changes"`; Fetching/Download 81,180, bytes 3250586 → `"Syncing memories: fetching 81 of 180 objects, 3.1 MiB"`; bytes 0 → no size; Fetching/Uncounted with counts → `"Syncing memories: fetching"`; Applying/ApplyEntries 120,480, left 12.2 → `"Syncing memories: applying 120 of 480 entries, about 13 s left in this step"`; Applying/Uncounted → `"Syncing memories: applying"`.
- [ ] **Step 2:** `dotnet test tests/TotalRecall.Core.Tests --filter SyncEta` fails to compile.
- [ ] **Step 3: Implement.** Seconds round up (`ceil`). Sizes use the units and one optional decimal of `SyncProgress.Size` (bytes, KiB, MiB, GiB), built with integer arithmetic and concatenation.
- [ ] **Step 4:** `dotnet test tests/TotalRecall.Core.Tests` passes (including `NoFormatStringsTests`).
- [ ] **Step 5:** Commit `feat: add the sync progress projection and message rules`.

### Task 2: Progress records the counted step

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/SyncProgress.cs`, `GitSyncApplier.Pull.cs` (the `"applying entries"` `Enter` after `"reading records"`), `GitSyncPusher.cs` and `GitSyncPusher.Write.cs` (the network push is `_client.PushAsync` there), `GitSyncCycle.Push.cs` or wherever the pusher is built
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncProgressTests.cs`

**Interfaces**
- Consumes: `SyncEta.SyncStep`, `SyncEta.isDownloadStage`.
- Produces: `SyncPhase.Send` (new last member); `Enter(SyncPhase phase, string stage, SyncStep step = SyncStep.Uncounted)`; `SyncProgressSnapshot(Phase, Done, Total, BytesReceived, LastProgressAt, Step, FirstDone, FirstAt)` with `DateTimeOffset? FirstAt`. The three new members are optional with defaults `Step = Uncounted`, `FirstDone = 0`, `FirstAt = null`, so existing five-argument constructions compile; update the existing record-equality asserts in `SyncProgressTests` for `FirstDone`/`FirstAt`.

- [ ] **Step 1: Write the failing tests:**
  - After `Enter(Apply, "applying entries", ApplyEntries)`, `Counted(1,10)`, clock +3 s, `Counted(4,10)`: `Step == ApplyEntries`, `Done == 4`, `FirstDone == 1`, `FirstAt` is the first call's time.
  - `FetchLine("Receiving objects:  45% (81/180), 512.00 KiB | 1.20 MiB/s")` gives `Step == Download`, `FirstDone == 81`; `"Unpacking objects:  10% (3/30)"` gives `Download` too.
  - After a download, `FetchLine("Resolving deltas:  1% (1/90)")` gives `Step == Uncounted`, `Done == 1`, `Total == 90`, and `FirstDone == 1`; `BytesReceived` keeps the download's value, so the existing stderr test still passes.
  - A non-progress segment changes neither counts nor `FirstAt`.
  - Through the real applier (existing applier test setup): inside `Pacing` during the entries loop the snapshot's `Step` is `ApplyEntries`; during record reading it is not. Through the real cycle: the phase is `Send` once the pusher's push callback has run (add an internal `ConfigurePusher` seam like `ConfigureApplier` and wrap the callback), and never `Send` when there is nothing to push.
  - `Enter` and `Begin` clear `Step` to `Uncounted`, `FirstDone` to 0, `FirstAt` to null.
- [ ] **Step 2:** Run `SyncProgressTests`; they fail.
- [ ] **Step 3: Implement.** Keep the last parsed fetch stage name; when it changes, clear done, total, `FirstDone`, `FirstAt` (not bytes, which the stderr line keeps showing, and not the line throttle) before applying the line. `FirstAt`/`FirstDone` are set by the first advance that carries a count. The applier's entries `Enter` passes `ApplyEntries`. The pusher gets an optional callback, which the cycle wires to `Enter(SyncPhase.Send, "sending changes")`, and calls it immediately before `PushAsync`, so nothing to push never shows it (a retried attempt re-enters `Check` as today).
- [ ] **Step 4:** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~GitSync&Category!=Integration"` passes.
- [ ] **Step 5:** Commit `feat: record which sync step is counted`.

### Task 3: Early hand-over and the wait's messages

**Files:**
- Modify: `GitSync/GitSessionSync.cs`, `GitSync/IGitSessionSync.cs`, `src/TotalRecall.Server/GitSessionSyncDtos.cs`, every implementer and caller of `IGitSessionSync` (tests included)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSessionSyncTests.cs`, `tests/TotalRecall.Server.Tests/SessionStartGitSyncTests.cs`

**Interfaces**
- Consumes: Task 1 rules, Task 2 snapshot.
- Produces: `Task<ISessionSyncStart> StartAsync(CancellationToken ct, Action<string>? progress = null)`; `SessionSyncOutcome` gains a last member `long? EtaSeconds = null`; `GitSessionSyncDto` gains `[JsonPropertyName("etaSeconds")] long? EtaSeconds` after `remaining`.

- [ ] **Step 1: Write the failing tests** (fake clock and delay, as the file already does; the existing `Remaining == 7` case needs `Step = ApplyEntries` in its snapshot):
  - Apply step slow (soft 10, max 20; projection 30 s left at 10 s): hands over at 10 s with state `continuing`, reason `"many changes"`, `EtaSeconds` the ceiling of the projection, `Remaining` = total − done.
  - Download step slow: reason `"slow connection"`, `Remaining` null.
  - Projection that ends within the ceiling, no projection (`Check`), and an `Uncounted` step with counts: still waiting past 10 s.
  - Hand-over by stall, by the ceiling, and `session_start = "background"`: reason and `EtaSeconds` null.
  - `Remaining` is null for an `Apply` snapshot with `Uncounted` step and a total (reading records).
  - Messages: with a run that ends after 1.5 s, no calls; with one that runs 7 s, calls at 2, 4 and 6 s, each equal to `SyncEta.message` for the snapshot; `off` and `background` make no calls.
  - A `progress` action that throws: same outcome as without it.
  - DTO JSON holds `etaSeconds` (null for `done`).
- [ ] **Step 2:** Run them; they fail.
- [ ] **Step 3: Implement.** `StillRunning` fills `Remaining` only when `Step == ApplyEntries`. In the loop: the existing `HandOverDue` first (reason and eta null, as today); else, if the snapshot's `Step` is not `Uncounted` and `FirstAt` is set, `SyncEta.secondsLeft(..., clock() - FirstAt)` and `SyncEta.cannotFinish(clock() - waitStart, ...)` hand over with reason and eta; else, when `progress` is set and at least 2 s passed since `waitStart` and since the last call, call it inside a `try`. Phase to activity: Idle→Starting, Lock→Waiting, Check→Checking, Fetch→Fetching, Apply→Applying, Send→Sending. `left` in a message is the same `secondsLeft`. `GitSyncGuard.Failed` also clears `EtaSeconds`.
- [ ] **Step 4:** Both test files pass.
- [ ] **Step 5:** Commit `feat: hand a slow session-start sync to the background at the soft limit`.

### Task 4: MCP progress notifications

**Files:**
- Modify: `src/TotalRecall.Server/McpServer.cs`, `IToolHandler.cs`, `JsonContext.cs`, `Handlers/SessionStartHandler.cs`
- Test: `tests/TotalRecall.Server.Tests/McpServerTests.cs`, `SessionStartGitSyncTests.cs`, `bin/shim/engine-proxy.test.js`

**Interfaces**
- Consumes: `StartAsync(ct, progress)`.
- Produces: `public interface IProgressToolHandler : IToolHandler { Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, Action<string>? progress, CancellationToken ct); }`; `SessionStartHandler` implements it, and its two-argument `ExecuteAsync` calls it with null.

- [ ] **Step 1: Write the failing tests** with a test handler that calls `progress` twice then returns:
  - Token `"abc"` and token `7`: two lines before the response, each `{"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":<same JSON type>,"progress":1|2,"message":"..."}}`, no `id`, no `total`.
  - No `_meta`, `_meta` a string, token `true` or `{}`: `progress` is null and the only output is the response.
  - `progress` invoked after the handler returned writes nothing.
  - A handler without the interface and a token: unchanged.
  - `SessionStartHandler` passes the action to `StartAsync`.
  - Shim: an engine `notifications/progress` message reaches the host unchanged.
- [ ] **Step 2:** Run them; the server tests fail (the shim test may pass at once: it pins behaviour).
- [ ] **Step 3: Implement.** `ToolsCallParams` gets `[JsonPropertyName("_meta")] JsonElement? Meta`. One private write lock covers every stdout write (response, error, notification). The action closes under that lock when the handler returns, before the result is written; it swallows any exception. `progress` counts up from 1 per call.
- [ ] **Step 4:** `dotnet test tests/TotalRecall.Server.Tests` and `npm run test:shim` pass.
- [ ] **Step 5:** Commit `feat: send progress notifications while session start waits for sync`.

### Task 5: Instructions, description and docs

**Files:**
- Modify: `kiro/hooks/total-recall-session-start.json` (the fourth carrier of the `sync` instructions, see `scripts/sync-instructions.test.js`), `docs/git-sync.md` (the session-start wait, about lines 85-94) and `docs/configuration.md` (about line 117): say a sync that cannot finish in time is now handed to the background at the soft limit; `skills/commands/SKILL.md`, `skills/using-total-recall/SKILL.md`, `.kiro/steering/total-recall.md`, `Handlers/SessionStartHandler.cs` (`Description`), `catalog.json` (generated), `AGENTS.md` (the git sync progress row, and the MCP server notes), `src/TotalRecall.Infrastructure/AGENTS.md` (the session start and end paragraph), any `docs/*.md` page that describes the `sync` block or the session-start wait (`grep -rn "continuing\|session_start_soft_seconds" docs/*.md README.md`)

- [ ] **Step 1:** Add to each `sync` bullet and to the Kiro hook's prompt: ``If its state is `continuing`, say why if a reason is given, and that `etaSeconds`, when present, estimates the current step only and later steps add to it.``
- [ ] **Step 2:** Append to the description: `sync.etaSeconds, when set, estimates the sync's current step only.`
- [ ] **Step 3:** Regenerate: `dotnet run --project src/TotalRecall.Host -- dump-catalog > catalog.json`; `git diff catalog.json` shows only that description.
- [ ] **Step 4:** `npm run test:shim` passes (it holds the startup-text size limit and doc checks).
- [ ] **Step 5:** Commit `docs: describe sync progress at session start`.

# Git sync, milestone 2: automatic sync (parent spec)

Date: 2026-12-03. Status: draft for review. Part of #93 (git sync); parent ticket of milestone 2. Milestones 0a to 1b-iii are
merged (the cycle, the review service, `sync now`, the `sync` status block). The umbrella design is `2026-11-15-git-sync-design.md`
(the sections "Architecture", "Configuration", "Session boundaries", "Time and progress", "Pin review" (Surfacing and the tool),
"Conflict review", "Arrivals", "Failure handling", "Observability", "Testing" (Session start) and "Delivery plan", milestone 2);
the draft criteria are `2026-11-15-git-sync-acceptance-criteria.md` ("2. Automatic sync"); what exists now is described by
`2026-11-28-git-sync-now-and-status-design.md` (`SyncNowService`, the status reader, the exit codes) and its parent
`2026-11-21-git-sync-review-secrets-design.md`. Where this document is more precise it wins for this milestone; every departure is
listed under "Departures from the earlier designs".

This is a **parent spec**: the umbrella estimates 3 to 3.5k lines for the milestone, and the milestone before it came out larger
than its estimate. It is delivered as a docs-only pull request that merges this spec; one sub-ticket per part is then created, and
each part is defined and delivered on its own, in dependency order. File and line references are to `main` at 2676cc3b.

## Goal

Make git sync run by itself in the MCP server, and make what it does visible to the person through the agent. After this milestone,
on two joined machines with a reachable private repository and default settings:

- a memory stored on machine A is in machine B's store at B's next `session_start`, with no command typed, and B's agent says in a
  sentence what arrived (counts, source machine, a few previews); while a session runs, a background cycle every
  `interval_seconds` (default 300) carries changes both ways;
- a pin, a pin edit, a conflict loser or a held deletion that waits for the person is reported at `session_start` (count, and each
  pin or conflict item with its text as data), and the agent can answer it **per item**, with the person's answer, through the
  `sync_review` MCP tool; an agent never answers on its own initiative, and no tool answers several items at once;
- with default settings, sync adds at most the hard ceiling (`session_start_max_seconds`, default 20 s) plus 1 s to a
  `session_start`, however hung or dead the network (a pull still running at the ceiling is handed over and held at its next
  entry until the response is built, so it does not slow the rest of the call: Shared decision 14); a `session_start` within
  ten minutes of a network failure does not wait at all; `session_end` waits at most `session_end_seconds` (default 8 s). Sync never by itself pushes `session_start` past
  Cursor's 60 s limit; a cold first `session_start` can already exceed it without sync (root `AGENTS.md`, Cursor host item 5),
  which this milestone does not change;
- nothing is deleted, pinned or published that the merged rules (delete guard, proof rule, pin review, conflict review, the
  secret block) do not prove or the person did not approve; every ending is reported by name (Shared decision 7: `needs-auth`,
  `skipped`, `busy`, `format-too-new`, `public-repo`, `no-git`, `not-joined`, `failed`, `refused`) and never fails a tool call.

Success: a two-machine test with a local bare repository, temporary databases and a fake clock shows each bullet, also under the
reduced environment hosts give their MCP server (no `SSH_AUTH_SOCK`; Cursor also no `HOME` on Windows; Codex forwards `HOME` and
the `TOTAL_RECALL_*` variables, `codex/mcp.json` `env_vars`); the existing checks, the shim tests, the catalog check and the
release build pass with no new warning.

## Non-goals

Left to later milestones and **not** built here:

- MCP `notifications/progress`, the per-call context and serialized notification writer, and the rate and ETA projection at
  the soft limit (milestone 3). Before it, the hard ceiling alone decides a hand-over of a pull that keeps progressing.
- The setup experience: `gh` repository creation, `sync doctor`, `--json` and the full exit-code table, running the first cycle
  from `sync init`/`join`, the `sync-setup` skill, `docs/git-sync.md` and host manifests (milestone 4).
- The legacy alias pass and the withhold rule (milestone 5).
- A web UI "Sync now" button, a review screen or a sync badge; `sync_review` stays off the web API.
- A per-entry "merge" of duplicate memories, purging history, encryption (umbrella follow-ups).
- Any change to the record format, `SyncMerge.decide`, the schema (no migration), the exit codes of `sync now`, or the meaning of
  an existing `[git_sync]` key. Every key this milestone reads already exists and is normalised (`Core/Config.fs:94-106`,
  `GitSyncSettings` at `:179`); `config_set` already refuses them (`Core/SyncSettingsGuard.fs`).

## Shared decisions

Constraints every part follows. The owner decided them; they are not reopened.

1. **Exactly one composer names the cycle.** A public `GitSyncRunner` (`src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`)
   takes over the preflight and composition `SyncNowService` does today (its D1 steps 1 to 9, `SyncNowService.cs:59-215`) and is
   the one file outside the cycle's four files that names `GitSyncCycle`. `SyncNowService` keeps the CLI rendering and the exit
   codes (`SyncReport.nowExitCode`) over the runner's result. The scheduler, `session_start`, `session_end` and `sync now` all go
   through a runner; none builds a cycle. `GitSyncCycleCallerTests` (today exactly `SyncNowService.cs`, `:24`, `:67-81`) and the
   1b-iii part 6 criterion "exactly one place in the product can run a sync cycle: the `sync now` command" are reworded to
   "exactly one composer: `GitSyncRunner`".
2. **Only the MCP server, and only in exact git mode, runs sync by itself.** The scheduler is built in the composition only when
   the storage mode string is exactly `"git"` (the gate `gitSyncStatus` uses, `ServerComposition.cs:648`), so `sqlite (git
   failed)` and every other mode get none, and it is started from exactly one place, `Program.RunServeAsync` after
   `OpenProduction`, as the update checker is (`Program.cs:226-244`), and disposed in the same `finally`, before the handles. `ui`,
   `dump-catalog`, the CLI and tests never start it (they reach `ServerComposition` too). The CLI verbs keep their contract; `sync
   now` stays the manual twin. The configuration is read once per process, as today; there are no environment overrides: the
   setup factory moved to Infrastructure (Part 1) takes the composition's already loaded config and resolved database path plus
   a standard-error report action, instead of re-reading them as `SyncSetupFactory` does (`SyncSetupFactory.cs:58`, `:72`); the
   CLI passes the ones it loaded. Dispose cancels a running run and waits for its task at most 5 s; it closes the
   runner's connection only once the run has ended, and otherwise leaves it open (the process is exiting) and writes one
   `[total-recall]` line. It never closes a connection under a live run, so no run is recorded as `Failed` by a disposed
   connection.
3. **One runner per MCP process, with its own connection and the composition's embedder.** The runner opens its own connection
   (`SqliteConnection.Open(path, pooling: false)` and the migrations, as `SyncNowService` does), holds it for the process and never
   touches the request connection (`conn`, `ServerComposition.cs:517`): Microsoft.Data.Sqlite connections are not thread-safe, the
   reason the re-embed worker opens its own (`:403-443`). It builds one `GitSyncCycle` lazily, at its first run after a successful
   preflight, and keeps it (the cycle is meant to live as long as the process: it holds the damaged-clone state, `GitSyncCycle.cs`
   class comment). **Embedder: the runner borrows the composition's request embedder** (`EmbedderFactory.CreateFromConfig`,
   `:533`) through a non-owning wrapper whose `Dispose` does nothing, so there is no second ONNX session and no dispose-after-idle
   question. Basis: `OnnxEmbedder` loads its session under `_loadLock` and each `Embed` builds its own tensors and calls
   `InferenceSession.Run` (`OnnxEmbedder.cs:97-129`, `:182`), which ONNX Runtime supports concurrently on one session. Today the
   loaded state is published by five plain field writes (`:220-224`) and read without the lock (`IsLoaded`, `:71`, which omits
   `_spec`; `Embed`, `:102`, `:129`, `:139`); Part 1 makes that safe: the loaded state (`_session`, `_vocab`, `_spec`,
   `_inputNames`, `_outputName`) becomes one immutable object in a single volatile field set last, read once per call with
   `Volatile.Read`. Two concurrent `Run` calls share the CPU (each is slower while both run; nothing is reserved); a pull handed over by
   `session_start` is held so it does not compete with the call's own init (decision 14). A second
   instance would cost at least the 133 MB model again plus runtime buffers (not measured) for as long as it lives, and a dispose
   after idle would reload the model on most five-minute ticks. The archive pass keeps its own per-pass embedder
   (`ArchivePass.cs:402-468`), unchanged. The MCP `sync_review` service gets the same wrapper (`ReviewService` disposes the
   embedder it created). `sync now` keeps creating its own (a single-use process).
4. **Single flight, then the file lock.** The runner holds an in-process gate around every run. The cycle still takes the OS lock
   itself (`GitSyncCycle.cs:139`; `FileShare.None`, `SyncLock.cs:37`, so a second open in one process fails and reads as `Busy`).
   The MCP runner's `CycleSettings.LockWait` is the smaller of `session_start_stall_seconds` and `session_start_max_seconds` minus 1 s, at least 1 s (the umbrella's bounded `busy` wait; the lock wait starts after the preflight, so the 1 s margin makes it end before the ceiling and never in a ceiling hand-over); a background
   wait that long costs nobody. Waiting for the lock counts as progress for the stall timer (phase `lock`, decision 9), so a
   lock held by another process ends `busy` after `LockWait`, never in a stall hand-over (`continuing`). A caller that finds
   the gate held: a timer tick skips (not queued); `session_start` (also a second one in the process) awaits the running run
   under its budget (decision 14), reports that run's ending when it ends in time (its pull serves the call) and `continuing`
   when it hands over; `background` mode reports `continuing` without waiting; `session_end` awaits the held run, then runs its
   own cycle in what is left of `session_end_seconds`, so changes made after the held run started are synced, and reports that
   cycle's ending (when the budget runs out first, its cycle still runs after the held one, in the background, not cancelled,
   and it reports `continuing`); a `sync_review` answer waits as decision 5.
5. **Host time limits bound every tool call.** `McpServer` handles one tool call at a time with `CancellationToken.None`
   (`McpServer.cs:150-157`), and hosts limit a call: Cursor 60 s, fixed (root `AGENTS.md`, Cursor host item 5), Codex 120 s
   (`codex/mcp.json` `tool_timeout_sec`), pi 120 s (`pi/extension.js` `MCP_TIMEOUT_SECONDS`). No call added or changed here may
   block beyond its budget: `session_start` waits at most the ceiling for sync, `session_end` at most `session_end_seconds`,
   a `sync_review` answer at most min(`session_start_stall_seconds`, 10 s) for the runner's gate (the stall setting normalises
   up to 3600 s, `Config.fs:313`, `MaxSeconds` `:190`), then the review service's 3 s lock wait
   (`ReviewService.cs:59`) plus its own transaction; a gate or lock still held is a refusal ("a sync is running; retry in a
   moment"), never an error. Work handed over is never cancelled by the
   hand-over (it yields until the response is built, decision 14, then continues in the background); background work never holds the request connection or the dispatch loop.
6. **Safety is the merged rules, unchanged.** Nothing is deleted, pinned or published that the rules do not prove or the person did
   not approve. An agent never answers a review item on its own initiative, there is no bulk answer over MCP, every answer keeps the
   shown-hash rule (the one exception, a remote held deletion, has no shown hash: Part 4), and every text that came from the
   repository (arrival previews, review texts, a machine label, an error line) is data: delimited, capped and never an instruction.
7. **Every ending is a named state, never swallowed, never a failed tool call.** The runner maps endings once: `Done` to `done`;
   `NotJoined` and a `Refused` whose reason is a not-joined text (`SyncIdentity.isNotJoinedReason`) to `not-joined`; a newer-format
   `Refused` (`SyncCycle.isNewerFormatReason`) to `format-too-new`; `Failed` of kind `Auth` to `needs-auth`; `Failed` of kind
   `Network` or `TimedOut` to `skipped` (reason `offline`); `Busy` (the lock, and the preflight's `Busy` refusal) to `busy`; a
   public verdict to `public-repo`; no git (the preflight's `NoGit` refusal or a `Failed` of kind `NoGit`) to `no-git` (logged
   once; the runner then stops for the process, as the umbrella's failure table says); `Cancelled` (or a `Failed` of kind
   `Cancelled`) records nothing. Every other `Failed` is `failed`, with step, kind and a one-line message sanitised as
   `GitSyncStatusReader.Sanitise` does: the git kinds `RemoteNotFound`, `RemoteBranchMissing`, `NotARepository`, `OutputTooLarge`,
   `GitTooOld`, `Other` (`SyncGit.FailureKind`, `SyncGit.fs:389`; `Other` includes a push the host rejected), `NonFastForward`
   after its retries (`GitSyncCycle.Push.cs:36-40`), `Unexpected`, `NotReady`, `Store`, `Apply` (an apply failure),
   `CloneUnusable` (the stored damaged-clone failure, `GitSyncCycle.Clone.cs:51-54`), the push's own kinds (`Busy` for a busy
   database, `Clone`, `Write`, `Stage`, `StagedSet`, `Commit`, `Finalize`, `Meta`, `Ref`; `GitSyncPusher.cs:47-51`), and the
   preflight's `Failed` refusals (configuration unreadable, legacy database, embedder not created; `SyncNowService.cs:66`, `:135`,
   `:184`). Every other `Refused` is `refused`, with its reason line: the cycle's (a remote with no branch, a missing or invalid
   manifest, a machine that may not sync) and the preflight's `BadRemote`, `BadBranch`, `GitTooOld`, `HostUnverified`.
   Errors go to standard error with the `[total-recall]` prefix and `ExceptionLogger.LogChain` at each catch boundary; background
   work never writes to standard output.
8. **What must survive a restart is read from the store, not process memory.** Most hosts start one engine per session, so the
   ten-minute network rule reads `_meta git_sync_last_error` (`<okValue> <step> <kind>: ...`, `SyncCycle.errorLine`) and the
   arrivals live in `_meta git_sync_arrivals` (the key exists, `SyncIdentity.fs:30`; `init`/`join` already clear it,
   `GitSyncStateStore.cs:42`).
9. **Progress is internal to the engine in this milestone.** One `SyncProgress` value (phase `lock`, `check`, `fetch` or
   `apply`, done, total, bytes received, the time of the last progress; the apply's tier pre-read of decision 13 advances it
   too, and while the phase is `lock`, the cycle's own `lock` step at `GitSyncCycle.cs:138`, the stall timer does not run) drives
   the stall timer and the `[total-recall]` standard-error lines. The fetch progress comes from git's `--progress` lines
   (`SyncGit.fs:250`) through `GitClient.FetchAsync`'s `onStderr` (`GitClient.cs:377`; the fetcher passes none today,
   `GitSyncFetcher.cs:125`). It is
   a C# type the Server can read through the runner, but it is not on the MCP wire and carries no rate or ETA (milestone 3).
   `GitSyncCycle.OnStep` stays internal.
10. **Tests are the verification, without real time.** Server tests use fakes behind interfaces (`IGitSyncScheduler` and a review
    seam) because only `TotalRecall.Infrastructure.Tests` sees Infrastructure internals (`TotalRecall.Infrastructure.csproj:23`).
    Clocks and delays are injected (as `UpdateChecker` takes `now` and `delay`); no test sleeps. Real-git tests reuse the rigs
    (`BareRemote`, `NowRig`, `SetupRig`, `TwoMachineRig`, `GitShFact`, the test `FakeEmbedder`).
11. **The apply-order change keeps every existing apply, pull, review and cycle test green, unchanged.** Part 2 changes the order
    of the visit, not any decision.
12. **Each part is shippable alone and advertises nothing that does not work.** Each part updates the contributor guides it touches
    (root `AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`, `src/TotalRecall.Server/Handlers/AGENTS.md`, `src/TotalRecall.Core/AGENTS.md`),
    adds a `CHANGELOG.md` line, and adds its draft criteria to the acceptance-criteria file under its own heading
    (`### 2 part <n>. <title> (#<ticket>)`). Estimates (lines with tests): Part 1 ~800, Part 2 ~900, Part 3 ~900, Part 4 ~700,
    Part 5 ~300. Part 2 alone delivers the apply order and the standard-error progress lines (visible in `sync now`); its
    pull-only mode and arrivals are built and tested there but first consumed by Part 3.
13. **The apply order reads the tier first.** The path carries no tier (`memories/<shard>/<id>.json`, `SyncTree.fs:179`) and
    the loop reads blobs one `git cat-file` at a time (`GitSyncApplier.Pull.cs:207`, `:429`). So a counted pre-read phase reads
    each changed record's blob once, into the `blobs` map the preview already shares with the loop (`:112`), classifies the id
    as pin (a pin item or a sticky record), hot, warm or cold, and advances the progress counter per blob. It keeps at most
    64 MiB of record bytes; beyond that the remaining ids are visited after the classified ones, in ordinal order, and read in
    the loop as today, so the pins-first order holds among the records read ahead (all of them, for a catch-up of ordinary
    size). Only the visit order changes. Every list the summary exposes stays in ordinal id order: `Rejected` is
    sorted (`:359`), `GuardTripped` comes from the preview over the ordinal `ids` (`:85-93`), `Postponed` is empty, and the
    loop-built `Deferred`, `Failed`, `ColderTier`, `Deleted`, `Held`, `PushDeletions` (ordinal by contract, `:135`),
    `ClosedHeld`, `Notes`, `RepushMarked` and the loop's tail of `Skipped` (after the scan's items) are stably sorted by id before
    the summary is built (`:356-360`), so existing tests stay unchanged.
14. **The `session_start` budget, and a handed-over pull yields.** `blocking` awaits the pull with `Task.WhenAny` against the
    budget: no progress for `session_start_stall_seconds` hands over (a lock wait is progress, decision 4); past
    `session_start_soft_seconds` it waits only while progress flows; `session_start_max_seconds` is the ceiling, never shortened
    by time already spent; within ten minutes of a network error it acts as `background`, which hands over at once. A hand-over
    never cancels the pull; the pull yields instead. The apply consults a pacing hook (Part 2) before each entry's transaction (its awaitable observes the run's cancellation token: a cancelled hold ends the pass as `Cancelled` before the next entry),
    and on hand-over the runner holds the pull at its next entry boundary until the handler has built the `session_start`
    response (released then, also when the call fails, and by a safety timeout of 120 s, the largest host limit (Codex, pi), so it never waits forever; the handler's release in a `finally` is the normal path);
    then it continues in the background. This holds for ANY run the handler awaits and hands over (the pull, a full cycle a timer tick started, or the full cycle that follows the pull), each held at its next entry boundary until the response is built, and also when `background` mode reports `continuing` at once. So `EnsureInitializedAsync`'s importers, which embed through the shared embedder
    (`ImportUtils.cs:230`) and write the same SQLite file, the smoke test and the response are not slowed by an apply, and the
    bound of the Goal holds. A fetch or pre-read still running at hand-over goes on (no embedding, no store write) and stops at
    the first entry. The held pull keeps the gate and the lock, so a timer tick skips meanwhile.

## Breakdown

### Part 1: Runner and scheduler
Scope: `GitSyncRunner` (Shared decisions 1, 3, 4, 7): `SyncNowService`'s preflight and composition move into it unchanged in behaviour; `SyncNowService` renders its result; the caller test and the criterion are reworded; the shared embedder wrapper and `OnnxEmbedder`'s safe publication (decision 3). `SyncSetupFactory`'s composition moves to Infrastructure with the version, config, database path and a report action passed in (decision 2), so the Server can build a `ReviewEnvironment`; the CLI calls it. `GitSyncScheduler` behind a public `IGitSyncScheduler`: built only in exact git mode, started only from `Program.RunServeAsync`, disposed before the handles; first tick one interval after start, never at once; `interval_seconds = 0` builds no timer; a tick is skipped while any run holds the gate; the public-repository check runs once, at the runner's first cycle (the cycle has none), and a public verdict stops the timer for the process; after a `Network` or `TimedOut` last error the next tick waits until ten minutes after it; `Failed(kind Auth)` is `needs-auth`; shutdown cancels a running cycle, which records nothing (decision 2). Clock and delay injected.
Depends on: none
Done when: the `sync now` tests pass unchanged through the runner and the caller test allows exactly one composer, `GitSyncRunner.cs`; one test per row of decision 7 (a fake cycle or preflight produces each ending and the runner returns its state, kind and sanitised line; nothing throws); with a fake clock the timer runs its first cycle at one interval and none at start, none with interval 0, skips a tick during a run, stops after a public verdict and after no git, and waits ten minutes after a network error; a composition test shows no timer in `sqlite (git failed)`, `ui` or `dump-catalog`; disposing mid-cycle records nothing and closes the connection only after the run ended, and a run that ignores the cancellation for 5 s leaves the connection open with one `[total-recall]` line; the embedder wrapper's `Dispose` leaves the embedder usable; a real-git test with `GitClientOptions.EnvironmentOverrides` removing `HOME`, `SSH_AUTH_SOCK` and every `TOTAL_RECALL_*` variable (worse than any host: Cursor drops `SSH_AUTH_SOCK`, and `HOME` on Windows) ends `needs-auth` with no prompt and no hang.

### Part 2: Pull-only mode, progress and apply order
Scope: `GitSyncCycle.RunAsync` gains `pushAllowed` (default true); false runs the lock, identity, scan, clone check, fetch and apply, records `L` as a complete pull does today, and ends `Done` with the push skipped through `SyncCycle.pushDecision` (reason `pull-only`); the runner offers a pull and a full cycle. Pacing hook (decision 14): the apply takes an optional awaitable the runner controls, consulted at the top of the entry loop (`GitSyncApplier.Pull.cs:143`) before each entry's transaction; null never waits, so existing callers are unchanged. `SyncProgress` (decision 9): phase `lock` while the cycle waits for the lock, a pure Core parser of git's fetch progress lines fed by the fetch's `onStderr`, the pre-read and an applied-entry counter; `[total-recall]` lines on standard error at a bounded rate. Apply order (decision 13): the visit set, ordinal today (`GitSyncApplier.Pull.cs:85-93`), becomes pins, then hot, warm, cold by the incoming tier learned in the counted pre-read, then the rest, ordinal inside each group, so a resumed pass continues in that order; every summary list stays ordinal. Arrivals: each apply pass adds to `_meta git_sync_arrivals` once, in a `finally` (a pass cancelled at shutdown records what it applied): per-tier inserted counts, updated, removed, source machines (`written_by`, data), previews (at most 50, capped and sanitised as review texts), accumulating until reported. Pull-only, the hook and arrivals are first used by Part 3.
Depends on: Part 1
Done when: a pull-only run applies and does not push, and a later full cycle pushes; a remote whose head equals `L` costs one `ls-remote` and no fetch; a pull cut off mid-way resumes with exactly the remainder, pins first, then hot, warm, cold; past the 64 MiB pre-read bound the rest is visited in ordinal order and still applied; progress advances on fetch bytes, on each pre-read blob and on each applied entry, and reads `lock` while another process holds the lock; a holding pacing hook stops the apply before the next entry's transaction, nothing more is applied until it is released, then the pass finishes; a held pass that is cancelled ends `Cancelled` and records nothing further; with no hook the apply is unchanged; two pulls accumulate arrivals with at most 50 previews, and a pass cancelled mid-way records the arrivals it applied; every existing apply, pull, review and cycle test passes unchanged.

### Part 3: `session_start` and `session_end` integration
Scope: in exact git mode `session_start` starts a pull before `EnsureInitializedAsync`, so the importers (once per process, in the cached init) dedupe against what it recorded. Modes: `blocking` (default) waits under the budget of Shared decision 14 and hands over, never cancelling; `background` starts the pull, hands it over at once and goes on; both run a full cycle after the response; `off` runs no sync at session start and no cycle after it (the timer is unaffected). A handed-over pull is held at its next entry through Part 2's pacing hook until the handler has built the response (or 120 s), then continues (decision 14). A held gate or lock is handled as Shared decision 4. A wait past the soft limit defers the smoke test (an init input; nothing recorded). The result gains `sync` (state `done`, `continuing`, `skipped`, `busy`, `not-joined`, `needs-auth`, `format-too-new`, `public-repo`, `no-git`, `failed`, `refused` or `off`, with the umbrella's fields; null outside exact git mode), `syncArrivals` (stored arrivals plus open pin and conflict items read live) and sync hints outside the 5-hint cap; `git_sync_arrivals` is cleared after the response is built if unchanged since read. `session_end`, when `session_end` is true, runs a cycle after the compaction within `session_end_seconds`, not cancelled, after a held run as decision 4 says, and returns `sync`.
Depends on: Part 1, Part 2
Done when: the umbrella's Session start tests pass with a fake scheduler and a slow fake remote: a hung remote ends the wait within the stall limit plus 1 s, a progressing one within the ceiling plus 1 s with `continuing`; a lock another process holds ends `busy` after `LockWait`, never `continuing`; with a slow fake embedder the init time is unchanged by a handed-over pull (it is held), and the pull resumes after the response and finishes, also via the 120 s timeout when no response is built; a timer tick's full cycle that is handed over and the cycle after the pull are held until the response is built, also with `background`; the pull precedes the importers and its received host file is not re-imported; `background` returns at once and `off` pulls nothing and runs no cycle after the response while the timer ticks; a wait over the soft limit defers the smoke test to the next start; a network error under ten minutes old: no wait; each state of decision 7 is returned in `sync` without failing the call; arrivals are reported once; with a run holding the gate, a second `session_start` reports its ending when it ends in time and `continuing` at hand-over, `background` reports `continuing` at once, and `session_end` awaits it, then syncs a change made after it started; hints appear for blocked entries, waiting items and a last success over an hour old; with a slow remote and smoke test sync adds at most the ceiling plus 1 s; `session_end` returns within `session_end_seconds`.

### Part 4: The `sync_review` MCP tool
Scope: `SyncReviewHandler` and its `JsonContext` DTOs over `ReviewService` (list, show, the seven answers), registered in every mode. Active only in exact `git` mode; otherwise `list` and `show` read the local database read-only and say sync is not active and how to fix git mode (in postgres mode `list` is empty), and every answer is refused with that message. An answer first waits for the runner's gate (Shared decision 5); still busy, it is refused with "a sync is running; retry in a moment", never an error. Input `{action, id, record_hash?, kind?, loser?, text?}`: actions `list`, `show`, `accept`, `restore`, `approve`, `decline`, `keep`, `swap`, `merge`; `kind` (`new-pin` or `pin-edit`) required only when one id has both pin items; `loser` for `swap`; `text` for `merge`; no action answers more than one item. Every answer needs the shown `record_hash` except `accept` of a remote held deletion, which has none (`ReviewService.List.cs:126`); the description says to call it only with the person's explicit answer for that item. Texts are capped at the pin limit (a cut text is flagged and the CLI `sync review show` named for the whole text) and delimited as data. The description steers the agent: show each item, ask the person per item, never answer on its own initiative. Not on the web `ToolAllowlist`, with a test. `catalog.json` regenerated (53 to 54 tools), `DumpCatalogTests` (`:25`) updated, and `docs/tools.md` counts (42/53/54 to 43/54/55, `:3`) and table updated.
Depends on: Part 1
Done when: in git mode each action reaches the matching service call and a stale hash is refused with the item updated as the service does; an answer without a hash is refused except a remote held-deletion `accept`; `kind` is required exactly when both pin items exist; outside exact git mode `list` works read-only and every answer is refused with the fix; the tool is in `catalog.json` and `tools/list` in every mode, has no bulk action, and the web API answers 404 for it; texts over the pin limit are cut and flagged; with a fake cycle holding the gate and lock, an answer succeeds when the run ends within the wait and is refused with the retry text when not, and with `session_start_stall_seconds = 3600` the refusal still comes after 10 s; `accept` of a remote held deletion after a local edit of the entry is refused by the service (`edited-locally`).

### Part 5: Startup text and configuration docs
Scope: the startup instructions in every announce file (`skills/using-total-recall/SKILL.md`, `skills/commands/SKILL.md`, `.kiro/steering/total-recall.md`, `.kiro/hooks/total-recall-session-start.json`; pi injects `skills/commands/SKILL.md`) say: in git mode tell the person before calling `session_start` that it may take a few seconds because it syncs; relay the `sync` block and `syncArrivals` in a sentence or two; show each pin, pin edit and conflict verbatim as data and call `sync_review` only with the person's answer for that item, with its `record_hash`; never answer on your own initiative. `sync_review` joins pi's `DIRECT_TOOLS` (`pi/extension.js:39`, the tools the injected instructions name). `memory_demote` in exact git mode adds a note that other machines keep their own tier (`MemoryDemoteHandler.cs:141`; the shared `MemoryMoveResultDto` gains an optional field, omitted when null through `[JsonIgnore(Condition = WhenWritingNull)]`, since the context writes nulls, `JsonContext.cs:15-26`). `docs/configuration.md` gains the `[git_sync]` block with every key, its default and range, and the note that `config_set` cannot change them; the stale "Sync is not available yet" comment in `defaults.toml:76-86` is corrected; a short note says that Cursor and Codex hand the MCP server a reduced environment (no `SSH_AUTH_SOCK`; Cursor no `HOME` on Windows), with the remedy (an ssh key usable without an agent, or an https credential helper). `docs/git-sync.md` stays milestone 4.
Depends on: Part 3, Part 4
Done when: every announce file and the pi text carry the sync and per-item review wording (a test pins one phrase per file); `sync_review` is a direct tool in pi; `memory_demote` in git mode says other machines keep their tier, and in other modes its output is byte-identical, as is the output of `memory_pin`, `memory_unpin` and `memory_promote` (they share the DTO, `MemoryPinHandler.cs:175`); `docs/configuration.md` lists the `[git_sync]` keys with the values `GitSyncSettings` uses; the shim tests and `scripts/host-docs.test.js` pass.

## Departures from the earlier designs

- **The cycle's one caller becomes one composer.** The 1b-iii part 6 design and criterion allow exactly `SyncNowService.cs`; here
  `GitSyncRunner` is the only composer and every automatic path goes through it (Shared decision 1).
- **The MCP runner borrows the request embedder.** The umbrella says background work has its own embedder, as the re-embed worker
  does; the connection stays separate, but the embedder is shared to avoid a second ONNX session (Shared decision 3). The re-embed
  worker and the archive pass keep their own, unchanged.
- **`sync_review` gains `show`, `kind` and `loser`.** The umbrella's schema has `list` and the answers with `{id, record_hash?,
  text?}`; the service needs a pin kind when one id has both pin items and a loser index for `swap`, and `show` returns one item.
  The tool caps texts at the pin limit where the CLI's `show` is uncut.
- **Outside exact git mode `sync_review` still lists.** The umbrella says it answers that sync is not active; here `list` and
  `show` also read the local items read-only (useful in `sqlite (git failed)`, where items exist), and every answer is refused.
- **Two more states, `failed` and `refused`.** The umbrella's failure table names only the states it expects; every other
  `Failed` ending is `failed` (step, kind, sanitised line) and every other `Refused` is `refused` (reason line), so no ending
  is unnamed (Shared decision 7).
- **`sync` is null outside exact git mode in `session_start`, including the fallback**, as the owner's O2 decided for `status`;
  `storage` names the mode.
- **The pull runs on every `session_start` call; the importers keep running once per process** (the init result is cached,
  `SessionLifecycle.cs:175-190`). The sync block, the arrivals and the sync hints are built per call, outside the cached result.
- **A handed-over pull yields until the response is built.** The umbrella lets handed-over work go on in the background at
  once; here it is held at its next entry until the `session_start` response is built (at most 120 s), so it does not slow the
  init that follows (Shared decision 14). Waiting for the file lock counts as progress, so a lock wait ends `busy`, never
  `continuing`.
- **`session_end` syncs after a held run.** It awaits a run already holding the gate, then runs its own cycle in the time left,
  so changes made after that run started are not left to the next timer tick (Shared decision 4).
- **The smoke test is deferred when the wait passed the soft limit; the ceiling is not shortened** by the time `session_start` has
  already spent (owner decision); a test with a slow smoke test proves the 60 s bound.
- **Arrivals are cleared only if unchanged since read**, so a background pull that adds to them while the response is built is
  reported at the next start instead of lost (the umbrella says "replaced after `session_start` reports it").
- **After a network failure the timer waits ten minutes**, the same window as `session_start`'s rule, instead of retrying at the
  next tick, so an offline machine does not run git every interval.
- **`SyncProgress` has no rate or ETA in this milestone** and is not on the wire; `continuing` carries no `etaSeconds` until
  milestone 3.
- **`session_end`'s cycle runs after the hot-tier compaction**, so the compaction's own local moves are scanned in the same cycle
  (moves to a colder tier never sync; nothing else changes).

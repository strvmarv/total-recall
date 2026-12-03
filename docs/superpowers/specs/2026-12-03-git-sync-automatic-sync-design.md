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
- a hung or dead network never holds `session_start` longer than the hard ceiling (`session_start_max_seconds`, default 20 s)
  plus 1 s, a `session_start` within ten minutes of a network failure does not wait at all, `session_end` waits at most
  `session_end_seconds` (default 8 s), and the whole `session_start` stays under Cursor's 60 s limit;
- nothing is deleted, pinned or published that the merged rules (delete guard, proof rule, pin review, conflict review, the
  secret block) do not prove or the person did not approve; every failure is reported by name (`needs-auth`, `skipped`,
  `busy`, `format-too-new`, `public-repo`, `no-git`, `not-joined`) and never fails a tool call.

Success: a two-machine test with a local bare repository, temporary databases and a fake clock shows each bullet; the existing
checks, the shim tests, the catalog check and the release build pass with no new warning.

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
   now` stays the manual twin. The configuration is read once per process, as today; there are no environment overrides.
3. **One runner per MCP process, with its own connection and the composition's embedder.** The runner opens its own connection
   (`SqliteConnection.Open(path, pooling: false)` and the migrations, as `SyncNowService` does), holds it for the process and never
   touches the request connection (`conn`, `ServerComposition.cs:517`): Microsoft.Data.Sqlite connections are not thread-safe, the
   reason the re-embed worker opens its own (`:403-443`). It builds one `GitSyncCycle` lazily, at its first run after a successful
   preflight, and keeps it (the cycle is meant to live as long as the process: it holds the damaged-clone state, `GitSyncCycle.cs`
   class comment). **Embedder: the runner borrows the composition's request embedder** (`EmbedderFactory.CreateFromConfig`,
   `:533`) through a non-owning wrapper whose `Dispose` does nothing, so there is no second ONNX session and no dispose-after-idle
   question. Basis: `OnnxEmbedder` loads its session under `_loadLock` and each `Embed` builds its own tensors and calls
   `InferenceSession.Run` (`OnnxEmbedder.cs:97-129`, `:182`), which ONNX Runtime supports concurrently on one session. A second
   instance would cost at least the 133 MB model again plus runtime buffers (not measured) for as long as it lives, and a dispose
   after idle would reload the model on most five-minute ticks. The archive pass keeps its own per-pass embedder
   (`ArchivePass.cs:402-468`), unchanged. The MCP `sync_review` service gets the same wrapper (`ReviewService` disposes the
   embedder it created). `sync now` keeps creating its own (a single-use process).
4. **Single flight, then the file lock.** The runner holds an in-process gate around every run; a timer tick that finds it held is
   skipped, not queued. The cycle still takes the OS lock itself (`GitSyncCycle.cs:139`; `FileShare.None`, `SyncLock.cs:37`, so a
   second open in one process fails and reads as `Busy`). The MCP runner's `CycleSettings.LockWait` is
   `session_start_stall_seconds` (the umbrella's bounded `busy` wait); a background wait that long costs nobody.
5. **Host time limits bound every tool call.** `McpServer` handles one tool call at a time with `CancellationToken.None`
   (`McpServer.cs:150-157`), and hosts limit a call: Cursor 60 s, fixed (root `AGENTS.md`, Cursor host item 5), Codex 120 s
   (`codex/mcp.json` `tool_timeout_sec`), pi 120 s (`pi/extension.js` `MCP_TIMEOUT_SECONDS`). No call added or changed here may
   block beyond its budget: `session_start` waits at most the ceiling for sync, `session_end` at most `session_end_seconds`,
   `sync_review` at most the review service's 3 s lock wait plus its own transaction. Work handed over is never cancelled by the
   hand-over (it continues in the background); background work never holds the request connection or the dispatch loop.
6. **Safety is the merged rules, unchanged.** Nothing is deleted, pinned or published that the rules do not prove or the person did
   not approve. An agent never answers a review item on its own initiative, there is no bulk answer over MCP, every answer keeps the
   shown-hash rule (the one exception, a remote held deletion, has no shown hash: Part 4), and every text that came from the
   repository (arrival previews, review texts, a machine label, an error line) is data: delimited, capped and never an instruction.
7. **Every ending is a named state, never swallowed, never a failed tool call.** The runner maps endings once: `Done` to `done`;
   `NotJoined` and a `Refused` whose reason is a not-joined text (`SyncIdentity.isNotJoinedReason`) to `not-joined`; a newer-format
   `Refused` (`SyncCycle.isNewerFormatReason`) to `format-too-new`; `Failed` of kind `Auth` to `needs-auth`; `Failed` of kind
   `Network` or `TimedOut` to `skipped` (reason `offline`); `Busy` to `busy`; a public verdict to `public-repo`; no git to `no-git`
   (logged once; the runner then stops for the process, as the umbrella's failure table says); `Cancelled` records nothing.
   Errors go to standard error with the `[total-recall]` prefix and `ExceptionLogger.LogChain` at each catch boundary; background
   work never writes to standard output.
8. **What must survive a restart is read from the store, not process memory.** Most hosts start one engine per session, so the
   ten-minute network rule reads `_meta git_sync_last_error` (`<okValue> <step> <kind>: ...`, `SyncCycle.errorLine`) and the
   arrivals live in `_meta git_sync_arrivals` (the key exists, `SyncIdentity.fs:30`; `init`/`join` already clear it,
   `GitSyncStateStore.cs:42`).
9. **Progress is internal to the engine in this milestone.** One `SyncProgress` value (phase `check`, `fetch` or `apply`, done,
   total, bytes received, the time of the last progress) drives the stall timer and the `[total-recall]` standard-error lines. It is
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
    (`### 2 part <n>. <title> (#<ticket>)`).

## Breakdown

### Part 1: Runner and scheduler
Scope: `GitSyncRunner` (Shared decisions 1, 3, 4, 7): `SyncNowService`'s preflight and composition move into it unchanged in behaviour; `SyncNowService` renders its result; the caller test and the criterion are reworded. `SyncSetupFactory`'s composition (`src/TotalRecall.Cli/Commands/Sync/SyncSetupFactory.cs`, which reads `CliApp.CurrentVersion`) moves to Infrastructure with the version passed in, so the Server can build a `ReviewEnvironment`; the CLI calls it. `GitSyncScheduler` behind a public `IGitSyncScheduler`: built only in exact git mode, started only from `Program.RunServeAsync`, disposed before the handles; first tick one interval after start, never at once; `interval_seconds = 0` builds no timer; a tick is skipped while any run holds the gate; the public-repository check runs once, at the runner's first cycle (the cycle has none), and a public verdict stops the timer for the process; after a `Network` or `TimedOut` last error the next tick waits until ten minutes after it; `Failed(kind Auth)` is `needs-auth`; shutdown cancels a running cycle, which records nothing. Clock and delay injected.
Depends on: none
Done when: the `sync now` tests pass unchanged through the runner and the caller test allows only `GitSyncRunner.cs`; with a fake clock the timer runs its first cycle at one interval and none at start, none with interval 0, skips a tick during a run, stops after a public verdict and after no git, and waits ten minutes after a network error; a composition test shows no timer in `sqlite (git failed)`, `ui` or `dump-catalog`; disposing mid-cycle records nothing; a real-git test with `GitClientOptions.EnvironmentOverrides` removing `HOME`, `SSH_AUTH_SOCK` and every `TOTAL_RECALL_*` variable (what Cursor and Codex give the server) ends `needs-auth` with no prompt and no hang.

### Part 2: Pull-only mode, progress and apply order
Scope: `GitSyncCycle.RunAsync` gains `pushAllowed` (default true, so every caller is unchanged); false runs the lock, identity, scan, clone check, fetch and apply, records `L` as a complete pull does today, and ends `Done` with the push skipped through `SyncCycle.pushDecision` (reason `pull-only`); the runner offers a pull and a full cycle. `SyncProgress` (Shared decision 9): a pure Core parser of git's fetch progress lines, fed by the fetch's `onStderr` (the fetch command already passes `--progress`, `SyncGit.fs:250`; `GitClient.FetchAsync` takes `onStderr`, `GitClient.cs:377`; the fetcher passes none, `GitSyncFetcher.cs:125`), and an applied-entry counter; `[total-recall]` lines on standard error at a bounded rate. Apply order: the visit set, ordinal today (`GitSyncApplier.Pull.cs:85-93`), becomes pins first (ids with a pin item or a sticky incoming record), then hot, warm, cold by the incoming tier, then the rest, ordinal inside each group, so a pass cut off and resumed continues in that order. Arrivals: each apply adds to `_meta git_sync_arrivals` per-tier inserted counts, updated, removed, the source machines (`written_by`, data) and previews (at most 50, texts capped and sanitised as review texts), accumulating across background pulls until reported.
Depends on: Part 1
Done when: a pull-only run applies and does not push, and a later full cycle pushes; a remote whose head equals `L` costs one `ls-remote` and no fetch; a pull cut off mid-way resumes with exactly the remainder, pins first, then hot, warm, cold; progress advances on fetch bytes and on each applied entry; two pulls accumulate arrivals with at most 50 previews; every existing apply, pull, review and cycle test passes unchanged.

### Part 3: `session_start` and `session_end` integration
Scope: in exact git mode `session_start` starts a pull before `EnsureInitializedAsync`, so the importers (which run once per process, in the cached init) dedupe against what it recorded. `session_start` modes: `blocking` (default) awaits the pull task with `Task.WhenAny` against the budget and never cancels it on hand-over (it finishes in the background and a full cycle follows); `background` starts it and goes on; `off` runs none. Budget: no progress for `session_start_stall_seconds` hands over; at `session_start_soft_seconds` it keeps waiting only while progress flows; `session_start_max_seconds` is the ceiling, never shortened by time already spent; a held lock is `busy` after the stall wait; within ten minutes of a network error `blocking` acts as `background`. When the wait passed the soft limit the smoke test is deferred (an input to the init; nothing recorded). The result gains `sync` (state `done`, `continuing`, `skipped`, `busy`, `not-joined`, `needs-auth`, `format-too-new`, `public-repo`, `no-git` or `off`, with the umbrella's fields; null outside exact git mode), `syncArrivals` (stored arrivals plus the open pin and conflict items read live) and sync hints outside the 5-hint cap; `git_sync_arrivals` is cleared after the response is built if unchanged since read; then a full cycle runs. `session_end`, when `session_end` is true, runs a cycle after the compaction, awaited up to `session_end_seconds` and not cancelled, and returns a `sync` field.
Depends on: Part 1, Part 2
Done when: the umbrella's Session start tests pass with a fake scheduler and a slow fake remote: a hung remote ends the wait within the stall limit plus 1 s, a progressing one within the ceiling plus 1 s with `continuing`; the pull precedes the importers and a host file it received is not imported again; `background` returns at once and `off` pulls nothing; a wait over the soft limit defers the smoke test, which runs at the next start; a network error less than ten minutes old means no wait; every state returns its `sync` block and arrivals are reported once; the hints appear for blocked entries, items waiting and a last success over an hour old; the whole `session_start` stays under 60 s with a slow remote and an artificially slow smoke test; `session_end` returns within `session_end_seconds`.

### Part 4: The `sync_review` MCP tool
Scope: `SyncReviewHandler` and its `JsonContext` DTOs over `ReviewService` (List, Show, and the seven answers), registered in every mode through `BuildRegistry`. Active only when the storage mode is exactly `git`; otherwise `list` and `show` read the local database read-only (as `ReviewService.List` does) and say that sync is not active and how to fix git mode, and every answer is refused with that message. Input `{action, id, record_hash?, kind?, loser?, text?}`: actions `list`, `show`, `accept`, `restore`, `approve`, `decline`, `keep`, `swap`, `merge`; `kind` (`new-pin` or `pin-edit`) required only when one id has both pin items; `loser` for `swap`; `text` for `merge`; no action answers more than one item. Every answer needs the shown `record_hash` except `accept` of a remote held deletion, which has none (`ReviewService.List.cs:126`); the description says to call it only with the person's explicit answer for that item. Texts are capped at the pin limit (a cut text is flagged and the CLI `sync review show` named for the whole text) and delimited as data. The description steers the agent: show each item, ask the person per item, never answer on its own initiative. Not on the web `ToolAllowlist`, with a test. `catalog.json` regenerated (53 to 54 tools) and `DumpCatalogTests` (`:25`) updated.
Depends on: Part 1
Done when: in git mode each action reaches the matching service call and a stale hash is refused with the item updated as the service does; an answer without a hash is refused except a remote held-deletion `accept`; `kind` is required exactly when both pin items exist; outside exact git mode `list` works read-only and every answer is refused with the fix; the tool is in `catalog.json` and `tools/list` in every mode, has no bulk action, and the web API answers 404 for it; texts over the pin limit are cut and flagged.

### Part 5: Startup text and configuration docs
Scope: the startup instructions in every announce file (`skills/using-total-recall/SKILL.md`, `skills/commands/SKILL.md`, `.kiro/steering/total-recall.md`, `.kiro/hooks/total-recall-session-start.json`; pi injects `skills/commands/SKILL.md`) say: in git mode tell the person before calling `session_start` that it may take a few seconds because it syncs; relay the `sync` block and `syncArrivals` in a sentence or two; show each pin, pin edit and conflict verbatim as data and call `sync_review` only with the person's answer for that item, with its `record_hash`; never answer on your own initiative. `sync_review` joins pi's `DIRECT_TOOLS` (`pi/extension.js:39`, the tools the injected instructions name). `memory_demote` in exact git mode adds a note that other machines keep their own tier (`MemoryDemoteHandler.cs:141`, the result DTO gains an optional field). `docs/configuration.md` gains the `[git_sync]` block with every key, its default and range, and the note that `config_set` cannot change them; the stale "Sync is not available yet" comment in `defaults.toml:76-86` is corrected; a short note says that Cursor and Codex hand the MCP server a reduced environment (no `SSH_AUTH_SOCK`; Cursor no `HOME` on Windows), with the remedy (an ssh key usable without an agent, or an https credential helper). `docs/git-sync.md` stays milestone 4.
Depends on: Part 3, Part 4
Done when: every announce file and the pi text carry the sync and per-item review wording (a test pins one phrase per file); `sync_review` is a direct tool in pi; `memory_demote` in git mode says other machines keep their tier, and in other modes its output is byte-identical; `docs/configuration.md` lists the `[git_sync]` keys with the values `GitSyncSettings` uses; the shim tests and `scripts/host-docs.test.js` pass.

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
- **`sync` is null outside exact git mode in `session_start`, including the fallback**, as the owner's O2 decided for `status`;
  `storage` names the mode.
- **The pull runs on every `session_start` call; the importers keep running once per process** (the init result is cached,
  `SessionLifecycle.cs:175-190`). The sync block, the arrivals and the sync hints are built per call, outside the cached result.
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

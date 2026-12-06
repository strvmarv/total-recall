# Git sync, milestone 2 part 1: the runner and the scheduler

Parent: #180, Part 1 (docs/superpowers/specs/2026-12-03-git-sync-automatic-sync-design.md)

Date: 2026-12-05. Status: draft for review. Issue #182, sub-ticket of the parent #180, part of #93 (git sync). The parent spec
governs: this is the engineering design of its Part 1, under its Shared decisions 1 to 14 (owner decisions, not reopened). The
shape follows `2026-11-28-git-sync-now-and-status-design.md`. References are to `main` at b21de484; *new* marks a name that does
not exist yet.

## Goal

After this part the MCP server in exact `git` mode syncs by itself, and `sync now` works as before through the same composer:

- one composer, `GitSyncRunner`, holds `SyncNowService`'s preflight and composition (`SyncNowService.cs:59-221`), which now only
  renders the runner's result: `sync now`'s output, exit codes and tests are unchanged;
- a `GitSyncScheduler` runs a **full** cycle every `interval_seconds` (default 300), first one interval after start; only
  `Program.RunServeAsync` starts it; every ending has one name from a pure Core function; a public repository or a missing git
  stops it for the process; after a network failure the next tick waits until ten minutes after it; nothing throws;
- the runner borrows the composition's embedder through a non-owning wrapper, and `OnnxEmbedder` publishes its state safely.

It advertises nothing that does not work: there is nothing to see but `[total-recall]` lines on standard error, the existing
`sync` block of `status` (which now moves by itself) and `sync now`. Success: the tests below, the existing checks, the shim
tests, the catalog check (no tool changes) and the release build pass with no new warning.

## Non-goals

Parts 2 to 5: the pull-only mode, the pacing hook, `SyncProgress` and its progress lines, the apply order, arrivals, the
`session_start` and `session_end` wiring and their `sync` block, hints, `sync_review`, the startup texts, `docs/configuration.md`.
So in Part 1 the timer runs full cycles only, its tick is the **only** automatic caller, and nothing waits on a stall timer (the
`session_start_*` keys feed only the lock wait, D4). No schema, record format, tool, catalog or exit-code change.

## Decisions

**D1. The runner and its result.** *New* `public sealed class GitSyncRunner : IDisposable`
(`src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`), `GitSyncRunner(ReviewEnvironment env, GitSyncRunnerOptions options)`:
it needs what `SyncNowService` needs (setup environment, embedder factory, hot limit). Members: `Task<GitSyncRunResult>
RunAsync(GitSyncRunKind kind, CancellationToken ct, Action<MsSqliteConnection, SyncStatusSource>? afterCycle = null)` (waits for
the gate), `Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, CancellationToken ct)` (null when the gate is held),
`Dispose`. *New* beside it: `enum GitSyncRunKind { Manual, Timer }` (Part 3 adds kinds), `enum GitSyncRunnerLifetime { OneShot,
LongLived }`, `record GitSyncRunnerOptions(GitSyncRunnerLifetime Lifetime, TimeSpan CycleLockWait, string LogLabel, string?
MachineLabel = null, IDisposable? OwnedProbe = null, TextWriter? Errors = null)` (`Errors` takes the runner's own lines, D10;
null is `Console.Error`) and `record GitSyncRunResult(SyncRunner.RunEnding Ending, SyncSetup.Refusal?
Stop, string? StopText, CycleOutcome? Cycle, DateTimeOffset? RetryNotBefore)`; exactly one of `Stop` (a preflight refusal and its
text) and `Cycle` (the raw cycle outcome) is set, except a paused `Timer` run where neither is (`Ending = Skipped`, D6). It never throws except `OutOfMemoryException`: a cancel is `Stop = Cancelled`
with today's `CancelText`; any other exception is logged with `ExceptionLogger.LogChain` under `"<LogLabel> (<phase>)"` and is
`Stop = Failed` with `Sanitise("<phase>: <message>")`, as `SyncNowService.cs:40-46`, with the same phase texts. `CancelText` and
`BusyText` move to the runner; `SyncNowService` keeps `internal const string CancelText = GitSyncRunner.CancelText` for
`SyncNowServiceCycleTests.cs:407`. Internal test seams: `RunCycle` (`Func<CancellationToken, Task<CycleOutcome>>?`, replaces the
cycle's `RunAsync` after setup) and `ConnectionOpen`.

**D2. Two lifetimes.** `OneShot` (`sync now`): each run is today's run: full preflight, the embedder from `env.Embedder()`, the
connection and embedder disposed at its end (`SyncNowService.cs:210-221`); single-use as today. `LongLived` (MCP): the setup of D3
runs once and is kept; the connection lives until `Dispose` (D10); the embedder (D9's wrapper) is taken once and never disposed.

**D3. Setup once, per-run checks, retry.** The setup is `SyncNowService`'s D1 steps 1 to 9 in today's order and texts: settings
load error; mode exactly `git`; remote and branch; the database file; the read-only early identity check; git and its version;
`GitSyncPaths.EnsureCreated`, the lock with the preflight's 3 s wait, `LegacyDatabaseProbe`, `SqliteConnection.Open(path, pooling:
false)` and the migrations, a borrowed `SqliteStore`, the `RepoGuard`; the public check (notice through `Report`); the lock
released; the start line through `Report`; the embedder; the cycle built. `LongLived` caches a setup that reaches the end (paths,
client, connection, store, guard, embedder, cycle), so later runs go straight to the cycle; a setup that stops disposes what it
opened, caches nothing and is retried by the next run. Two endings are stored instead and returned at once by every later run (no
lock, no git, no network) until a restart: `no-git` (the preflight's `NoGit`, or a cycle `Failed` of kind `NoGit`) and
`public-repo`. The public check runs once per runner (the cycle has none, `SyncNowService.cs:143`): the runner keeps its
result the moment the check returns, before the later setup steps (public: the stored ending; private, unknown or skipped: a
*new* `_publicChecked` flag), so a setup that stops after it (the embedder not created, a cancel) is retried without asking
again (a private verdict is also cached 24 h in `_meta`, `RepoGuard.Public.cs:64-70`). **The pause (`Timer` only, D6)** is read
first, before any setup step: while the setup is not cached, from `git_sync_last_error` through a short read-only open
(`ReadOnlyDatabase.Open` and `ReadOnlyMeta`, as `EarlyIdentityAsync`, `SyncNowService.cs:228-250`; no file or an `Unknown` open
reads as no pause), so a paused first tick opens no read-write connection, takes no lock, runs no git, caches nothing and the
next tick retries the whole setup; once cached, on the runner's connection. Per run after setup: the token; the cycle with a token
linked to the runner's lifetime token; the `afterCycle` hook; `RetryNotBefore` (D6); the ending (D5). The hook and the
last-error read each have their own `try` (logged; `RetryNotBefore` then null); the cycle catches everything itself, so nothing
after setup throws.

**D4. The gate and the lock waits.** A `SemaphoreSlim(1, 1)` (*new* `_gate`) is held around the whole run, setup and hook
included: `RunAsync` awaits it, `TryRunAsync` takes it with `Wait(0)`. The OS lock stays the cycle's (`GitSyncCycle.cs:139`,
`FileShare.None` at `SyncLock.cs:37`). `CycleSettings.LockWait`: `OneShot` 3 s (`SyncNowService.cs:22`); `LongLived`
`SyncRunner.backgroundLockWaitSeconds` (*new*, Core), `max 1 (min stall (max - 1))` over `SessionStartStallSeconds` and
`SessionStartMaxSeconds` (8 s by default). The preflight's 3 s wait (`SyncNowService.cs:122`) belongs to the setup, so for
`LongLived` the lock, legacy-probe and open steps run once and later runs wait only in the cycle. A lock wait as progress is Part
2/3.

**D5. The endings, one pure function.** *New* Core module `src/TotalRecall.Core/SyncRunner.fs` (after `SyncReport.fs`). Input
`RunFacts = Paused of line | Stopped of SyncSetup.Refusal * text | CycleDone | CycleNotJoined | CycleRefused of reason * step | CycleBusy of line |
CycleFailed of step * kind * message | CycleCancelled`, every text already sanitised by the runner
(`GitSyncStatusReader.Sanitise`, as `SyncNowService.cs:282-290`). Output `RunEnding = Done | NotJoined of reason | FormatTooNew of
reason | NeedsAuth of line | Skipped of line | Busy of line | PublicRepo of line | NoGit of line | Failed of step * kind * line | Refused of line
| Cancelled`; `endingOf`, `stateName` and `lineOf` (the field above; `done` and `cancelled` have none) (`done`, `not-joined`, `format-too-new`, `needs-auth`, `skipped` with reason `offline`,
`busy`, `public-repo`, `no-git`, `failed`, `refused`, `cancelled`) and `stopsRunner` (`PublicRepo`, `NoGit`). First match wins:

| Input | Ending |
|---|---|
| `CycleDone` | `done` |
| `Paused(l)` (D6) | `skipped` (offline), line `l` |
| `CycleNotJoined` (text `reasonText NeverJoined`); `Stopped(NotJoined, t)`; `CycleRefused(r, _)` with `SyncIdentity.isNotJoinedReason r` | `not-joined` |
| `CycleRefused(r, "fetch")` with `SyncCycle.isNewerFormatReason r` | `format-too-new` |
| `CycleFailed(_, "Auth", _)` | `needs-auth` |
| `CycleFailed(_, "Network"` or `"TimedOut", _)` | `skipped` (offline) |
| `CycleBusy l` (the runner passes `BusyText`); `Stopped(Busy, t)` | `busy`, line `l` or `t` |
| `Stopped(PublicRepo, t)` | `public-repo`, line `t` |
| `Stopped(NoGit, t)`; `CycleFailed(_, "NoGit", _)` | `no-git` |
| `CycleCancelled`; `Stopped(Cancelled, _)`; `CycleFailed(_, "Cancelled", _)` | `cancelled` (not reported, D10) |
| any other `CycleFailed(s, k, m)`: `RemoteNotFound`, `RemoteBranchMissing`, `NotARepository`, `OutputTooLarge`, `GitTooOld`, `Other`, `NonFastForward`, `Unexpected`, `NotReady`, `Store`, `Apply`, `CloneUnusable`, the push's `Busy`, `Clone`, `Write`, `Stage`, `StagedSet`, `Commit`, `Finalize`, `Meta`, `Ref` | `failed`, `s`, `k`, line `"<s> <k>: <m>"` |
| `Stopped(Failed, t)`: settings unreadable, no usable git version (`SyncNowService.cs:116`), legacy database, embedder not created, an unexpected exception | `failed`, step `preflight`, kind `Preflight` (*new* words) |
| any other `CycleRefused(r, _)`; any other `Stopped(_, t)`: `BadRemote`, `BadBranch`, `GitTooOld`, `HostUnverified`, `WrongMode` | `refused` with the line |

The newer-format row keeps `SyncReport.refusedEnding`'s step condition `fetch` (`SyncReport.fs:191-196`), which Shared decision 7
does not state: only the fetcher builds the text (`GitSyncFetcher.cs:238`) and only at step `fetch`, so no answer changes and both
functions agree on every input (tested). A push `Failed` of kind `Busy` (a busy database) is `failed`: only the lock is `busy`.
**The line of every ending** (what the scheduler prints after `<state>: `, so tests pin it; each case carries it, sanitised):
`needs-auth` and `failed`: `"<step> <kind>: <message>"`; `skipped` from `Network`/`TimedOut`: `"offline: <step> <kind>:
<message>"`; the paused `skipped`: the D6 line; `busy`: `BusyText` (`SyncNowService.cs:25`, moved to the runner) for a cycle's
lock, else the preflight's text; `public-repo`, `no-git`, `refused`: the `StopText` or refusal reason; `not-joined` and
`format-too-new`: their reason text. The scheduler prints that field and nothing else.
**`sync now` is unaffected:** it ignores `Ending` and builds `NowFacts` from `Stop` and `Cycle` as today (D7), so `Failed` of kind
`Auth` or `Network` still prints `refused: failed: <step> <kind>: ...`, exit 1 (`SyncNowService.cs:285-290`).

**D6. The ten-minute rule, from the store.** No parser of the stored line exists; the kind is the word after the 24-character time
and the step (`SyncCycle.errorLine`, `SyncCycle.fs:151`: `<okValue> <step> <kind>: <message>`). *New* in `SyncRunner.fs`:
`parseErrorHead : string -> (DateTimeOffset * string * string) option` (time via `SyncCycle.tryParseOkValue`, a space, the step to
the next space, a space, the kind to the first `:`; null, short, malformed or a bad time is `None`), `networkPauseMinutes = 10`
and `networkRetryAt (now) (line: string option) : DateTimeOffset option` = `Some (min (t + 10 min) (now + 10 min))` when the kind
is `Network` or `TimedOut` and `t + 10 min - 1 s > now`, else `None` (the cap keeps a future-dated line from stalling the timer;
the one-second tolerance keeps a timer that wakes a little early from being paused again and losing a whole interval). The
runner sets `RetryNotBefore` from it after each run, and a `Timer` run inside a pause (read as D3: read-only before the setup is
cached) is `RunFacts.Paused` with the line `offline: waiting until <RetryNotBefore, UTC, ISO-8601 to the second> after a network
failure`, ending `skipped`, `Stop` and `Cycle` null, `RetryNotBefore` that time, no setup and no cycle, so the rule survives a
restart (Shared decision 8). A `Manual` run never pauses, so `sync now` never sees it. `Auth` and the
other kinds retry at the next tick. Part 3 reuses it.

**D7. `sync now` over the runner.** `SyncNowService(ReviewEnvironment env, string? machineLabel = null)` keeps its shape.
`RunAsync` builds `new GitSyncRunner(env, new(OneShot, TimeSpan.FromSeconds(3), "sync now", machineLabel))`, calls
`RunAsync(Manual, ct, afterCycle: (c, s) => block = ReadBlock(c, s, ...))` (keeping the `ReadStatus` seam, `:30`, and
`ReadBlock`'s fallback) and maps: `Cycle` to `Facts(cycle, block)` (`:271-295`, unchanged); `Stop = NotJoined` to the
`NotJoinedEnd` form; any other `Stop` to `Stop(refusal, text)`. The hook runs only after a cycle, on the run's connection, inside
the gate, before a one-shot run closes the connection: today's step 10 (`:205-207`). The `Report` order (the start line after the
public check and the lock release, before the embedder, `:172-176`) and every phase text move unchanged. `SyncNowService.cs` keeps
the rendering and `SyncReport.nowExitCode` and no longer contains the word `GitSyncCycle`.

**D8. The setup factory moves to Infrastructure.** *New* `public static class SyncEnvironmentFactory`
(`src/TotalRecall.Infrastructure/GitSync/SyncEnvironmentFactory.cs`; renamed so the Cli class and call sites keep their name):
`Create(TotalRecallConfig? config, string? loadError, string databasePath, string configFilePath, string appVersion,
Action<string> report, string? pathVariable, out PublicRepoProbe probe)` and `CreateReview(..., Func<IEmbedder>? embedder, out
probe)`, with today's body of `SyncSetupFactory.cs:31-100` minus the reads (`SyncSetup.effectiveMode`, the `[git_sync]` defaults,
`HostIdentity.ForCurrentMachine` (lazy, `HostIdentity.cs:147-151`), `GitProcess`, `UserConfigFile`, clock, random source, hot and
pinned limits; a null `embedder` is `EmbedderFactory.CreateFromConfig(cfg.Embedding)`; a null config keeps today's load-error
environment, `:34-39`). No I/O at construction. The Cli `SyncSetupFactory` keeps its two methods and call sites
(`SyncCommandBase.cs:34`, `NowCommand.cs:48`, `ReviewCommand.cs:152`, `:160`) and only reads the configuration (`:58`) and paths
(`:72`) with today's error texts, passing `CliApp.CurrentVersion` (`:95`). The Server passes its loaded `cfg` and
`resolvedDbPath`.

**D9. One embedder, safely shared.** *New* `public sealed class NonOwningEmbedder(IEmbedder inner) : IEmbedder, IDisposable`
(`src/TotalRecall.Infrastructure/Embedding/NonOwningEmbedder.cs`) forwards `Embed`, `EmbedQuery` explicitly (the default interface
method, `IEmbedder.cs:25`, would drop `OnnxEmbedder`'s query prefix) and `Descriptor`; `Dispose` does nothing; it does not
implement `IEmbedderReadiness` (read only at `EmbedderInspection.cs:60` and `TranscriptSearchService.cs:509`). `OnnxEmbedder`: an
internal (not private: the seam exposes it) nested *new* `sealed record LoadedModel(InferenceSession Session, FSharpMap<string,
int> Vocab, ModelSpec Spec, IReadOnlyList<string> InputNames, string OutputName)` replaces the five fields (`:33-37`) with one `LoadedModel? _loaded`.
`EnsureLoaded()` returns it: `Volatile.Read(ref _loaded)`, else under `_loadLock` a second read, the load as today (`:188-219`)
and `Volatile.Write(ref _loaded, new LoadedModel(...))` last, instead of the five plain writes (`:220-224`). `Embed` calls it once
and uses only that local (today `:102`, `:117`, `:129`, `:139` read fields). `IsLoaded => Volatile.Read(ref _loaded) is not null`
(now covering `Spec`, which `:71` omits). `Dispose` is `Interlocked.Exchange(ref _loaded, null)?.Session.Dispose()`; a later
`Embed` loads again, as today. The production constructor (`OnnxEmbedder(ModelManager, string modelName, string? queryPrefix,
int? intraOpThreads)`, `:40`) is unchanged and loads as today. Test seam: a separate `internal OnnxEmbedder(Func<LoadedModel> load,
EmbedderDescriptor descriptor, string? queryPrefix = null)` with no `ModelManager` (`_modelManager` becomes nullable; `Descriptor`,
`:74-92`, returns the given descriptor and `CheckReady`, `:61`, reports ready without a `ModelManager`) and `EnsureLoaded` internal, so a
model-free test can race it; `Dispose` tolerates a fake's null `Session`. The composition never
disposes the request embedder (`ServerCompositionHandles.Dispose`, `:112-126`).

**D10. The scheduler.** *New* `public interface IGitSyncScheduler : IDisposable { GitSyncSchedulerRun? Start(); }` and `public
sealed class GitSyncScheduler : IGitSyncScheduler` (`src/TotalRecall.Infrastructure/GitSync/GitSyncScheduler.cs`), `(GitSyncRunner
runner, int intervalSeconds, Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null, TextWriter?
errors = null)` as `UpdateChecker.Start` takes them (`UpdateChecker.cs:116-158`), plus an internal constructor over an internal
*new* `IGitSyncRunner` (`TryRunAsync`, `Dispose`) for fakes; *new* `GitSyncSchedulerRun` (`IDisposable`, `Task Completion`)
mirrors `UpdateCheckerRun` (`:35-51`). `Start` returns null for `interval_seconds = 0` (`Config.fs:290` keeps 0), on a second call
and on a failure (one line, as `UpdateChecker.cs:151-157`); it never throws, writes nothing to stdout and returns at once
(`Task.Run`). The loop: wait one interval (never a tick at start); `TryRunAsync(Timer, token)`; null (any run holds the gate)
skips the tick, not queued; else one line `[total-recall] git sync: <state>: <line>` for every ending but `done` and `cancelled`;
a `stopsRunner` ending adds `the timer is stopped for this process` and ends the loop; the next wait is the interval, or until
`RetryNotBefore` when later. A tick's exception is logged and the loop goes on; a cancel ends it. **Shutdown:**
`GitSyncSchedulerRun.Dispose` cancels the loop token (linked into its run) and waits for `Completion` at most 5 s through the
injected `delay`, writing nothing. `GitSyncScheduler.Dispose` disposes the runner, whose `LongLived` `Dispose` cancels its
lifetime token and takes the gate with `Wait(0)`: free, it closes the connection and the owned probe; held, it closes nothing and
writes to `options.Errors` (D1) the one line `[total-recall] git sync: a sync was still running at shutdown; its database
connection is left open`. No connection is closed under a live run, a cancelled cycle records nothing
(`GitSyncCycle.cs:171-174`), and after `Dispose` runs are `cancelled`.

**D11. Composition and boot.** `OpenSqlite` (`ServerComposition.cs:507`) gains `string? gitPathVariable = null`, passed by
`OpenGit` (`:346`). In the exact-mode gate (`:648`), after `gitSyncStatus`, it builds the environment (D8: `cfg`,
`resolvedDbPath`, `Path.Combine(ConfigLoader.GetDataDir(), "config.toml")`, `McpServer.ResolveServerVersion()`, a report writing
`[total-recall] git sync: <line>` to standard error, `gitPathVariable`, `() => new NonOwningEmbedder(embedder)` over `:533`'s
embedder), a `LongLived` runner owning the probe, and the scheduler with `IntervalSeconds`; nothing is opened or run (the
boot-path rule, `Program.cs:192-198`). `ServerCompositionHandles` (`:58-131`) gains `public IGitSyncScheduler? GitSync { get; }`
and disposes it first, before `_resource` (`:125`). Cortex, Postgres, `sqlite`, the fallback `sqlite (git failed)` (`:311`) and
`OpenLocalForCatalog` (`:358-363`, `dump-catalog` via `CatalogDumper.cs:33`) build none. `ui` reaches `OpenProduction` too
(`WebUiServer.Run.cs:27`) and builds one it never starts, so the start site is the only protection: `Program.RunServeAsync`, after
the update checker (`:226-244`), does `gitSync = handles.GitSync?.Start()` in a `try`, and its `finally` (`:257-261`) becomes
`gitSync?.Dispose(); updateCheck?.Dispose(); handles.Dispose();`, so the run's wait comes before the handles close the connection.

**D12. Structure checks.** `GitSyncCycleCallerTests`: `CycleCaller` (`:24`) becomes `Composer = Dir + "GitSyncRunner.cs"`, and the
non-cycle set of `:67-82` is exactly `{GitSyncRunner.cs}`; the `SyncNowService` scan keeps `{SyncNowService.cs, NowCommand.cs}`
and drops "the only way to run a cycle" from its comment. Pitfall: the scan is an ordinal substring match, so `SyncNowService.cs`,
`GitSyncScheduler.cs`, `SyncEnvironmentFactory.cs`, `SyncRunner.fs`, `ServerComposition.cs` and `Program.cs` must not contain
`GitSyncCycle`, even in a comment or a name such as `GitSyncCycleCallerTests`, and `GitSyncRunner.cs` names neither
`SyncNowService` nor `GitSyncPusher`; the cycle's own comment (`GitSyncCycle.cs:59-60`, "its one caller is the `sync now` service
... nothing runs it automatically yet") is reworded. *New* `tests/TotalRecall.Server.Tests/GitSyncSchedulerIsolationTests.cs`
(source scans in the style of `ArchivePassIsolationTests`): `GitSync?.Start(` occurs once in `src/`, in the `RunServeAsync` slice
of `Program.cs`; `new GitSyncScheduler(` only in the `OpenSqlite` slice of `ServerComposition.cs`; `new GitSyncRunner(` only there
and in `SyncNowService.cs`; `src/TotalRecall.Web` and `src/TotalRecall.Cli` never name the scheduler.

**D13. Documents.** Root `AGENTS.md` lines 12 and 19 ("nothing syncs automatically yet"), rows 90 to 95 and 97 ("one caller is
`SyncNowService`") and a row for the new files; `src/TotalRecall.Infrastructure/AGENTS.md` rows 16, 27, 29 to 33, paragraphs 70 to
74, 83 and 85 and a *new* paragraph "Git sync runner and scheduler"; a `SyncRunner.fs` row in `src/TotalRecall.Core/AGENTS.md`.
`CHANGELOG.md` Added: in git mode the MCP server syncs in the background every `interval_seconds` (300; 0 is off), first one
interval after start; a public repository or a missing git stops it until a restart; after a network failure it waits ten minutes
(and line 12's "Nothing syncs automatically yet" goes). The criteria file gets `### 2 part 1. Runner and scheduler (#182)` after
the `## 2.` list; its 1b-iii part 6 line (`:306`) becomes "exactly one composer runs a sync cycle: `GitSyncRunner`".

## Tests

Each "Done when" line of the parent's Part 1 and its test. No test sleeps: clocks and delays are injected.

- **`sync now` unchanged:** `SyncNowServiceTests`, `SyncNowServiceCycleTests` and the Cli `SyncCommandTests` pass unedited (they
  pin every refusal, exit code, report line, phase text and the lock release).
- **One composer:** `GitSyncCycleCallerTests` as D12, with the existing planted-name matcher tests.
- **One test per row of D5:** Core `SyncRunnerTests.fs` (*new*): `endingOf` per row and per listed kind (`Paused` is
  `skipped` with its line), `lineOf` per row, `stateName` (`skipped` for the paused ending), `stopsRunner`, agreement with `refusedEnding` (a newer-format reason at step `identity` is `refused` in both).
  `GitSyncRunnerEndingTests.cs` (*new*, `NowRig` after `InitAsync`, `FakeEmbedder`): `RunCycle` returns each `CycleOutcome` (every
  `Failed` kind, with control characters in the message) and the runner returns state, step, kind and the sanitised line without
  throwing; preflight rows for real: an empty `PathVariable` is `no-git` and a second run calls no git; a GitHub remote with
  `StubProbe(() => 200)` is `public-repo` and a second run leaves `Probe.Calls` at 1; a private verdict followed by a failing
embedder factory, then a working one: the second run syncs and `Probe.Calls` stays 1; a held lock is `busy`; a never-joined
  database is `not-joined`; a legacy database is `failed` at step `preflight`; a cancelled token is `cancelled` and records
  nothing. Each case asserts `lineOf` (the exact text above, `BusyText` for `busy`). A cached `LongLived` runner after one successful run, whose next run finds another process holding the lock (`SyncLock.TryAcquireAsync` on `LockPath`), ends `busy` after `backgroundLockWaitSeconds`: the options' `CycleLockWait` is 1 s in the test, so no real wait is long.
- **The timer:** `GitSyncSchedulerTests.cs` (*new*), a `FakeClock` as `UpdateCheckerTests.cs:31-48` and a fake `IGitSyncRunner`:
  the first run comes after exactly one interval and none at start; interval 0 gives a null `Start`; a null result (gate held)
  skips the tick and the next wait is one interval; a paused result (`Stop` and `Cycle` null) writes the one line
  `[total-recall] git sync: skipped: offline: waiting until <time> after a network failure`; `public-repo` and `no-git` end the loop with one line; `skipped` with
  `RetryNotBefore = now + 10 min` makes the next wait ten minutes and an earlier one does not shorten the interval; a second
  `Start` is null. With the real runner (two `NowRig`s on one `BareRemote`): a memory stored on A reaches B at B's first tick; a
  stored `Network` error two minutes old makes B's first tick `skipped` with no git command at all (the tick adds no command to the rig's `Recorder`: its count before and after is equal, since B's join recorded some), the paused line,
  `SyncLock.TryAcquireAsync(LockPath, TimeSpan.Zero)` succeeding right after the tick (the file stays: the join created it,
  `SyncSetupService.cs:238`, and `SyncLock` never deletes it), `ConnectionOpen` false, and the next wait eight minutes; the next tick after it
  runs the whole setup. Core: `parseErrorHead` (lines from `errorLine`, an empty message, a missing kind, a bad
  time, null), `networkRetryAt` (`Network`, `TimedOut`; `Auth` and an old error give none; a future-dated line is capped;
  a line exactly 10 min - 0.5 s old is not paused),
  `backgroundLockWaitSeconds` (defaults 8; stall 3600 with max 20 gives 19; max 1 gives 1).
- **No timer outside the MCP server:** `ServerCompositionGitTests`: `GitSync` is set in git mode and null in `sqlite (git
  failed)`, `sqlite` and via `OpenLocalForCatalog`; building it runs no git (the rig's `git` is an empty file); the runner's embedder factory returns a `NonOwningEmbedder` over the composition's embedder (seam: an internal `EmbedderFactory` accessor on the runner, reached through an internal accessor on the handles' scheduler; the test checks the type and that disposing it leaves the embedder usable). `ui`: D12's scan.
- **Nothing on standard output:** `GitSyncSchedulerTests` set `Console.Out` to a `StringWriter` around runs of a fake runner returning every ending (and a throwing one) and a real-runner tick, and assert it is empty at the end (restored in `finally`).
- **Shutdown:** `GitSyncRunnerShutdownTests.cs` (*new*, `NowRig`): a pull whose embedder signals its first `Embed` and blocks
  until released; `GitSyncSchedulerRun.Dispose` on another task ends the cycle `Cancelled`, `git_sync_last_ok` and
  `git_sync_last_error` unchanged, and after `GitSyncScheduler.Dispose` `ConnectionOpen` is false. A `RunCycle` that ignores the
  token, with a `delay` that completes at once: `Dispose` returns, `ConnectionOpen` stays true and the runner's `Errors` writer (a
  `StringWriter` in the options) holds exactly that one `[total-recall]` line (the test then releases the run and closes the
  connection itself).
- **The wrapper:** `NonOwningEmbedderTests.cs` (*new*): `Embed`, `EmbedQuery` (a fake whose query vector differs) and `Descriptor`
  are forwarded; after `Dispose` the inner embedder answers and its own `Dispose` was not called. `OnnxEmbedderPublishTests.cs`
  (*new*, model-free, D9's seam): two threads race `EnsureLoaded` over a counting fake loader that blocks until the second
  thread is waiting on the lock (its `ThreadState` is `WaitSleepJoin`); the loader ran once and both got the same instance; after
  `Dispose` `IsLoaded` is false and the next call loads again. Extra: `OnnxEmbedderIntegrationTests` gains a cold first use from
  two threads giving the sequential vectors (`Integration` trait: it needs the model, so the standard verify skips it).
- **Reduced environment, real git, offline:** `GitSyncRunnerAuthTests.cs` (*new*, `[GitShFact]`: the marker script needs sh): `UnauthorizedServer`
  (`GitClientNetworkTests.cs:56`, loopback HTTP answering 401) as remote `http://127.0.0.1:<port>/x.git`, a `NowRig` in git mode
  with `SeedJoinedIdentity` (no network), and `GitClientOptions.EnvironmentOverrides` = the rig's with `HOME`, `USERPROFILE`,
  `SSH_AUTH_SOCK` and every `TOTAL_RECALL_*` name of the process set to null (`GIT_CONFIG_GLOBAL` and `GIT_CONFIG_NOSYSTEM` stay,
  so the test is hermetic). A `LongLived` run clones, gets 401 and ends `needs-auth` at step `clone` within 20 s;
  `git_sync_last_error` matches `clone Auth:`; the server saw no `Authorization` header; no askpass ran, made observable exactly as
  `AskPassOverride_StopsAGlobalAskpassProgram` (`GitClientNetworkTests.cs:279-303`): a marker-writing `MarkerFiles` script named
  only by `core.askPass` in the rig's `GIT_CONFIG_GLOBAL` (no `GIT_ASKPASS` in the overrides, and none in the process environment,
  which the test does not mutate), then `AssertNoneFired()`. The scrub's removal of `GIT_ASKPASS` is covered by the existing
  `GitProcessTests.cs:161-177`. The public check asks nothing (not github.com, `RepoGuard.Public.cs:57-60`). An ssh remote cannot
  reach `Auth` offline without an ssh server, so http stands in for the host's missing agent.

## Deviation from the parent design

- **Size:** about 1.9k lines against Shared decision 12's ~800, one pull request on this ticket (breakdown fixed; see Size).
- **A `cancelled` state** (D5): not in Shared decision 7; it names the shutdown and cancel endings, never reported (D10).
- **`ui` by a source scan** (D12): `ui` builds an unstarted scheduler in git mode (`WebUiServer.Run.cs:27`), so "no timer
  outside the MCP server" is proved by the scan that `Start` is called only from `Program.RunServeAsync`.
- **The shutdown split** (D10): the run handle waits, the runner's `Dispose` closes or writes the line (Shared decision 2).
- **The `fetch` condition** of the newer-format row (D5), which Shared decision 7 does not state; no answer changes.

## Risks and known limits

- Cycle and request embeddings share the CPU (Shared decision 3); non-`done` endings write a line per tick; only network pauses.
- The runner's `Dispose` does not wait itself: in Part 1 the timer's run is the only MCP run and the handle waits for it; Part 3
  must give its runs the same wait. The long-lived connection is never reopened (a removed database fails each tick).
- A push `Failed` of kind `Cancelled` with `Published = Yes` is recorded by the cycle (`GitSyncCycle.Push.cs:42-59`) but reported
  `cancelled`; an unknown public verdict is not asked again in the process; a `sync now` during a timer cycle waits 3 s and is
  `busy`; a tick facing `sync now`'s lock waits `LockWait`, then `busy`.

## Size

About 1.9k lines (parent ~800): production ~750 (runner 330, scheduler 150, `SyncRunner.fs` 100, factory 110 with the Cli one
~60 shorter, `SyncNowService` ~120 shorter, embedder 40, composition and boot 50), tests ~1,000, documents ~120; one pull request.
Should two be wanted at sign-off, the cut is D1 to D8 with D12 (no behaviour change, ~1.0k) before D9 to D11 (~0.9k).

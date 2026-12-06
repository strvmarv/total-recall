# Git sync runner and scheduler (milestone 2 part 1) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** In exact `git` mode the MCP server runs a full git sync cycle by itself every `interval_seconds` (first one interval after start) through one composer, `GitSyncRunner`, which `sync now` also uses with unchanged output, exit codes and tests; every ending has one name from a pure Core function, a public repository or a missing git stops the timer for the process, a network failure pauses it ten minutes, and nothing throws.

**Architecture:** A pure Core module `SyncRunner` (endings, their lines, the stored-error parser, the ten-minute rule, the background lock wait). Infrastructure gets `GitSyncRunner` (the preflight and composition moved out of `SyncNowService`, in a one-shot and a long-lived lifetime, behind a `SemaphoreSlim` gate), `GitSyncScheduler` (a loop shaped like `UpdateChecker`), `SyncEnvironmentFactory` (the setup environment, moved from the Cli), `NonOwningEmbedder`, and a safely published `OnnxEmbedder`. The Server builds the runner and scheduler in exact git mode; only `Program.RunServeAsync` starts it.

**Tech Stack:** .NET 10 NativeAOT, C# (Infrastructure, Server, Host, Cli) and F# (Core), xUnit (C#) and Expecto (Core: a `testList` name must contain the text the `--filter "FullyQualifiedName~..."` uses, e.g. `testList "SyncRunner.endingOf"`), SQLite with sqlite-vec, a bare git repository in tests.

**Spec:** `docs/superpowers/specs/2026-12-05-git-sync-runner-and-scheduler-design.md` (APPROVED, read-only; decisions quoted as "D<n>"). Parent: `docs/superpowers/specs/2026-12-03-git-sync-automatic-sync-design.md` (Part 1, Shared decisions 1 to 14). Shape of the previous part: `docs/superpowers/plans/2026-11-28-git-sync-now-and-status.md`.

## Global Constraints

- **Worktree setup (once, before Task 1):** `ln -s /home/gomanjoe/source/total-recall/node_modules node_modules` and `ln -s /home/gomanjoe/source/total-recall/models/bge-small-en-v1.5 models/bge-small-en-v1.5` from the worktree root (both paths are git-ignored).
- The spec is read-only: `git diff --quiet 872b497d -- docs/superpowers/specs/2026-12-05-git-sync-runner-and-scheduler-design.md` exits 0 at every commit.
- No AI attribution, `Co-Authored-By` or any other trailer in a commit message; messages are plain imperative sentences as in `git log` (e.g. `Add the count-only git sync status reader`). Implementers never run `git push` or `gh`. Never commit `TestResults` hang dumps.
- Every task leaves every earlier test green: run the task's own filter, then the dev-loop lines of every layer it touched. Known flakes in untouched code (rerun once, never "fix"): `Redact_AdversarialInputs_FinishWellUnderASecond`, `SyncSetupLeaveStatusTests.Status_ReadsTheManifestInTheClone_WithNoNetworkCommand`.
- `SyncNowServiceTests`, `SyncNowServiceCycleTests` and the Cli `SyncCommandTests` are never edited (D7, Tests "sync now unchanged").
- **Caller scan pitfall (D12):** `GitSyncCycleCallerTests` is an ordinal substring scan of every `.cs`/`.fs` under `src/`. After Task 5 only `GitSyncRunner.cs` (besides the cycle's four files) may contain `GitSyncCycle`, even in a comment or inside a longer word (`GitSyncCycleCallerTests`). So `SyncNowService.cs`, `GitSyncScheduler.cs`, `SyncEnvironmentFactory.cs`, `SyncRunner.fs`, `ServerComposition.cs` and `Program.cs` never contain it; `GitSyncRunner.cs` never contains `SyncNowService` or `GitSyncPusher`. All GitSyncRunner code that names the cycle stays in the single file `GitSyncRunner.cs` (no partial file).
- No new warning in the release build: `dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj --configuration Release` (baseline: the existing NU1903 and xUnit1031 lines). No schema, record format, tool, catalog or exit-code change.
- No test sleeps: clocks and delays are injected; a bounded spin or a `WaitAsync(TimeSpan.FromSeconds(30))` guard against a hang is allowed.
- Test projects: Core `tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj`; Infrastructure `tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj`; Server `tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj`; Cli `tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj`. Infrastructure internals are visible to `TotalRecall.Infrastructure.Tests` only (not to Server.Tests).
- Dev-loop lines: Core `dotnet test tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj --filter "FullyQualifiedName~Sync"`; Infrastructure `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSync|FullyQualifiedName~SyncNow|FullyQualifiedName~Embedd"`; Cli `dotnet test tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj --filter "FullyQualifiedName~Sync"`; Server `dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~ServerComposition|FullyQualifiedName~Isolation|FullyQualifiedName~DumpCatalog"`. Task 13 runs `dotnet test src/TotalRecall.sln --filter "Category!=Integration"`, `npm run test:shim` and the release build.

## Review Focus

1. **`sync now` against the timer, and the timer against `sync now`.** A tick facing another process's lock waits `CycleLockWait`, then ends `busy` with `BusyText`; a tick while a run holds the gate is skipped, not queued. Task 7: `ACachedRunner_FacingAHeldLock_EndsBusy_AfterTheCycleLockWait`, `TryRunAsync_WhileARunHoldsTheGate_IsNull_AndTheRunFinishes`.
2. **Shutdown during a live run.** No connection is closed under a running cycle; a cancelled cycle records nothing. Task 9: `Dispose_WhileARunIgnoresItsToken_WritesOneLine_AndLeavesTheConnectionOpen`; Task 10: `DisposingTheRun_DuringAPull_CancelsIt_RecordsNothing_AndTheRunnerClosesItsConnection`.
3. **A malformed or future-dated stored error line.** A garbled `git_sync_last_error` never pauses; a future-dated `Network` line pauses at most ten minutes from now. Task 3: `networkRetryAt` cases `"a future-dated line is capped at now + 10 min"`, `"a malformed line gives none"`; Task 8: `AMalformedStoredLine_DoesNotPause`.
4. **Control characters from the repository or git reaching standard error.** A cycle message with ESC, newline, U+2028 or a bidi override becomes one clean line. Task 6: `EveryFailedKind_GivesItsEnding_AndASanitisedLine`; Task 10: `EveryEnding_WritesAtMostOneLine_AndNothingOnStandardOutput`.
5. **`interval_seconds = 0` in a real composition.** The scheduler exists in git mode but `Start` returns null and nothing runs. Task 11: `IntervalZero_BuildsATimerWhoseStartIsNull`.

## Spec/code notes

1. **Line drift since b21de484 (verified on 872b497d).** `OnnxEmbedder.cs` and `SyncNowService.cs` match the spec's numbers (`RunCoreAsync` `:59-221`, `EarlyIdentityAsync` `:228-250`, `Facts` `:271-295`). `ServerComposition.cs` moved: `ServerCompositionHandles` `:58-134` (its `Dispose` `:119-133`, `_resource.Dispose()` `:132`), `OpenConfigured` fallback `:319`, `OpenGit` `:330` (calls `OpenSqlite` at `:354`), `OpenLocalForCatalog` `:366-371`, `OpenSqlite` `:518`, its embedder `:546`, the exact-mode gate `:668-679`, its `return new ServerCompositionHandles(...)` `:738`. `Program.cs`: the update checker `:226-245`, the `finally` `:257-261`. Cli `SyncSetupFactory.cs`: `CreateReview` `:31-44`, `Build` `:47-100` (config read `:58`, paths `:72-73`, version `:95`).
2. **Server tests cannot reach Infrastructure internals.** The spec's composition test reaches "an internal `EmbedderFactory` accessor on the runner ... through an internal accessor on the handles' scheduler", but `InternalsVisibleTo` of Infrastructure names only `TotalRecall.Infrastructure.Tests`. This plan keeps the seam on the Server side instead: `ServerCompositionHandles` gets `internal Func<IEmbedder>? GitSyncEmbedderFactory` holding the very delegate the composition put into the runner's `ReviewEnvironment` (Task 11). No production behaviour differs.
3. **Two exact texts the spec leaves open**, fixed here: the paused line's time is `yyyy-MM-dd'T'HH:mm:ss'Z'` (invariant, UTC), built by a new Core function `SyncRunner.pausedLine`; a stopping ending's one line is `[total-recall] git sync: <state>: <line>; the timer is stopped for this process`.
4. **F# union field names are lowercase in C#** (`rewrite.hash` in `ConflictItems.cs:87`): C# reads `RunEnding.Failed` as `.step`, `.kind`, `.line`.
5. **The newer-format row** keeps `SyncReport.refusedEnding`'s `fetch` condition (`SyncReport.fs:191-196`).
6. **An empty `PathVariable`** is no git: `GitExecutable.TryFind("")` returns null (`GitProcess.cs:60-62`).

## File Structure

| File | Responsibility | Task |
|---|---|---|
| `src/TotalRecall.Infrastructure/Embedding/OnnxEmbedder.cs`; test `tests/.../Embedding/OnnxEmbedderPublishTests.cs` (new), `tests/.../OnnxEmbedderIntegrationTests.cs` | One volatile `LoadedModel`, the model-free seam | 1 |
| `src/TotalRecall.Infrastructure/Embedding/NonOwningEmbedder.cs` (new); test `tests/.../Embedding/NonOwningEmbedderTests.cs` (new) | The borrowed embedder | 2 |
| `src/TotalRecall.Core/SyncRunner.fs` (new, after `SyncReport.fs`); `tests/TotalRecall.Core.Tests/SyncRunnerTests.fs` (new, after `SyncReportTests.fs`); both `.fsproj` | Endings, lines, the stored-error rule, the lock wait | 3 |
| `src/TotalRecall.Infrastructure/GitSync/SyncEnvironmentFactory.cs` (new), `src/TotalRecall.Cli/Commands/Sync/SyncSetupFactory.cs`; test `tests/.../GitSync/SyncEnvironmentFactoryTests.cs` (new) | The setup environment from a loaded config | 4 |
| `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs` (new), `SyncNowService.cs`; tests `tests/.../GitSync/GitSyncRunnerEndingTests.cs` (new), `NowTestSupport.cs`, `GitSyncCycleCallerTests.cs` | The one composer; `sync now` renders it | 5 |
| `GitSyncRunner.cs`; `GitSyncRunnerEndingTests.cs` | `RunCycle`/`ConnectionOpen` seams, every ending | 6 |
| `GitSyncRunner.cs`; `GitSyncRunnerEndingTests.cs`, `tests/.../GitSync/GitSyncRunnerLongLivedTests.cs` (new) | The long-lived lifetime | 7 |
| `GitSyncRunner.cs`; `tests/.../GitSync/GitSyncRunnerPauseTests.cs` (new) | The pause and `RetryNotBefore` | 8 |
| `GitSyncRunner.cs`; `tests/.../GitSync/GitSyncRunnerShutdownTests.cs` (new) | The runner's `Dispose` | 9 |
| `src/TotalRecall.Infrastructure/GitSync/GitSyncScheduler.cs` (new); tests `tests/.../GitSync/SchedulerTestSupport.cs` (new), `GitSyncSchedulerTests.cs` (new), `GitSyncRunnerShutdownTests.cs` | The timer | 10 |
| `src/TotalRecall.Server/ServerComposition.cs`, `src/TotalRecall.Host/Program.cs`; tests `tests/TotalRecall.Server.Tests/ServerCompositionGitTests.cs`, `GitSyncSchedulerIsolationTests.cs` (new) | Composition and boot | 11 |
| `tests/.../GitSync/GitSyncRunnerAuthTests.cs` (new) | Reduced environment, real git, `needs-auth` | 12 |
| `AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`, `src/TotalRecall.Core/AGENTS.md`, `CHANGELOG.md`, `GitSyncCycle.cs:59-60` comment, `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` | D13 | 13 |

(`tests/...` = `tests/TotalRecall.Infrastructure.Tests`.)

---

### Task 1: `OnnxEmbedder` publishes one loaded model (D9, embedder half)

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Embedding/OnnxEmbedder.cs:28-38` (fields), `:40-55` (constructors), `:61-94` (`CheckReady`, `IsLoaded`, `Descriptor`), `:97-166` (`Embed`), `:175-226` (`EnsureLoaded`), `:263-271` (`Dispose`)
- Create: `tests/TotalRecall.Infrastructure.Tests/Embedding/OnnxEmbedderPublishTests.cs`
- Modify (test): `tests/TotalRecall.Infrastructure.Tests/OnnxEmbedderIntegrationTests.cs` (one new `[Fact]`)

**Interfaces:**
- Produces:
  - `internal sealed record OnnxEmbedder.LoadedModel(InferenceSession Session, FSharpMap<string, int> Vocab, ModelSpec Spec, IReadOnlyList<string> InputNames, string OutputName)` (nested).
  - `internal OnnxEmbedder(Func<LoadedModel> load, EmbedderDescriptor descriptor, string? queryPrefix = null)`: no `ModelManager`; `_modelName = descriptor.Model`.
  - `internal LoadedModel EnsureLoaded()`; `public bool IsLoaded => Volatile.Read(ref _loaded) is not null`.
  - The production constructor `OnnxEmbedder(ModelManager, string modelName, string? queryPrefix = null, int? intraOpThreads = null)` is unchanged in signature and behaviour.

- [ ] **Step 1: Write the failing tests** in `OnnxEmbedderPublishTests` (namespace `TotalRecall.Infrastructure.Tests.Embedding`; a helper `static OnnxEmbedder.LoadedModel Fake() => new(null!, MapModule.Empty<string, int>(), new ModelSpec("fake", 384, "", 0, "", new Dictionary<string, string>()), ["input_ids", "attention_mask"], "last_hidden_state")`; descriptor `new EmbedderDescriptor("local", "fake", "r1", 384)`):
  - `TwoThreadsRacingTheFirstLoad_LoadOnce_AndGetTheSameInstance`: the loader increments `calls`, then spins (bounded by a 10 s `Stopwatch`; past it, throw) until the second thread's `ThreadState.HasFlag(ThreadState.WaitSleepJoin)`, then returns `Fake()`. Thread A starts; the test spins (bounded) until `calls == 1`; thread B starts; both `Join(TimeSpan.FromSeconds(20))` return true. `Assert.Equal(1, calls)`, `Assert.Same(a, b)`, `Assert.True(embedder.IsLoaded)`.
  - `Dispose_Unpublishes_AndTheNextUseLoadsAgain` (a fake with a null `Session`): `EnsureLoaded()`, `Dispose()` does not throw, `IsLoaded` false, `EnsureLoaded()` again, `calls == 2`.
  - `TheSeam_ReportsReady_AndItsDescriptor`: `CheckReady().Ready` true and `Descriptor` equals the given descriptor, with `calls == 0` (nothing loaded).
  In `OnnxEmbedderIntegrationTests` (class already `[Trait("Category", "Integration")]`): `Embed_ColdFirstUseFromTwoThreads_GivesTheSequentialVectors`: one embedder, `Parallel.Invoke` of `Embed("alpha")` and `Embed("beta")` on a cold instance; each equals the vector a second, fresh embedder returns sequentially.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~OnnxEmbedderPublish"`. Expected: FAIL (compile errors: no `LoadedModel`, no seam constructor).
- [ ] **Step 3: Implement.** Replace the five fields with `private LoadedModel? _loaded;`, add `private readonly Func<LoadedModel>? _load;` and `private readonly EmbedderDescriptor? _descriptor;`; `_modelManager` becomes `ModelManager?` (the production constructor still throws on null). `EnsureLoaded()`: `Volatile.Read(ref _loaded)` → return it; else `lock (_loadLock)`, read again, then `_load?.Invoke()` or today's load body (`:189-218`) producing a `LoadedModel`, and `Volatile.Write(ref _loaded, model)` as the last statement; return it. `Embed` calls `var model = EnsureLoaded();` once and reads only `model.Vocab`, `model.InputNames`, `model.Session`, `model.OutputName`, `model.Spec` (the error texts at `:135`, `:142` keep their wording with `model.OutputName`/`model.Spec.Dimensions`). `CheckReady`: no manager → `new EmbedderReadiness(true, null)`. `Descriptor`: `_descriptor` when set, else today's body. `Dispose()`: `Interlocked.Exchange(ref _loaded, null)?.Session?.Dispose();`. No new CS8602 once `_modelManager` is nullable (today it is dereferenced at `:63` `CheckReady`, `:83` `Descriptor` and `:189-190` `EnsureLoaded`): `CheckReady` takes a null branch (`if (_modelManager is null) return new EmbedderReadiness(true, null);`); `Descriptor` is `if (_descriptor is { } d) return d;` and then today's body over `var manager = _modelManager!;`; `EnsureLoaded`'s load is `_load is not null ? _load() : LoadFromManager(_modelManager!)` (a private method holding `:189-218`). The `!` is sound because the seam constructor always sets `_descriptor` and `_load` and the production constructor throws on a null manager, so exactly one of the two is set.
- [ ] **Step 4: Run** the Step 2 filter, then `--filter "FullyQualifiedName~Embedd"` on the Infrastructure project. Expected: PASS. If the model is present, also `--filter "FullyQualifiedName~OnnxEmbedderIntegration"` (it is `Integration`; the standard verify skips it). Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/Embedding/OnnxEmbedder.cs tests/TotalRecall.Infrastructure.Tests/Embedding/OnnxEmbedderPublishTests.cs tests/TotalRecall.Infrastructure.Tests/OnnxEmbedderIntegrationTests.cs && git commit -m "Publish the loaded ONNX model once so threads share it safely"`.

### Task 2: `NonOwningEmbedder` (D9, wrapper)

**Files:**
- Create: `src/TotalRecall.Infrastructure/Embedding/NonOwningEmbedder.cs`, `tests/TotalRecall.Infrastructure.Tests/Embedding/NonOwningEmbedderTests.cs`

**Interfaces:**
- Produces: `public sealed class NonOwningEmbedder(IEmbedder inner) : IEmbedder, IDisposable` (null `inner` throws `ArgumentNullException`): `Embed(text) => inner.Embed(text)`, `EmbedQuery(text) => inner.EmbedQuery(text)` (explicit: the interface default would drop `OnnxEmbedder`'s query prefix), `Descriptor => inner.Descriptor`, `Dispose()` does nothing. It does not implement `IEmbedderReadiness`. Class doc: lends the composition's embedder to the git sync runner, which may dispose what it is given; the owner keeps the real one.

- [ ] **Step 1: Write the failing tests** with a private fake inner (`Embed` → `[1f]`, `EmbedQuery` → `[2f]`, descriptor `("test", "inner", "", 1)`, `DisposeCalls` counter):
  - `Embed_EmbedQuery_AndDescriptor_AreForwarded` (`[1f]`, `[2f]` through `IEmbedder`-typed calls, the descriptor equal);
  - `Dispose_LeavesTheInnerEmbedderUsable` (after `Dispose`, `Embed` still `[1f]` and `DisposeCalls == 0`);
  - `ItIsNotAReadinessReporter` (`Assert.False(wrapper is IEmbedderReadiness)`);
  - `ANullInner_Throws`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~NonOwningEmbedder"`. Expected: FAIL (type missing).
- [ ] **Step 3: Implement** `NonOwningEmbedder.cs` as specified.
- [ ] **Step 4: Run** the Step 2 filter and the Infrastructure `Embedd` filter. Expected: PASS (Task 1 tests still green).
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/Embedding/NonOwningEmbedder.cs tests/TotalRecall.Infrastructure.Tests/Embedding/NonOwningEmbedderTests.cs && git commit -m "Add a non-owning embedder wrapper for the git sync runner"`.

### Task 3: Core `SyncRunner` (D4 wait, D5, D6)

**Files:**
- Create: `src/TotalRecall.Core/SyncRunner.fs` (in `TotalRecall.Core.fsproj` directly after `<Compile Include="SyncReport.fs" />`), `tests/TotalRecall.Core.Tests/SyncRunnerTests.fs` (in the test `.fsproj` directly after `SyncReportTests.fs`)

**Interfaces:**
- Consumes: `SyncSetup.Refusal`, `SyncIdentity.isNotJoinedReason`, `SyncIdentity.reasonText`, `SyncIdentity.NotJoinedReason.NeverJoined`, `SyncCycle.isNewerFormatReason`, `SyncCycle.tryParseOkValue`.
- Produces (`module TotalRecall.Core.SyncRunner`; doc: "Git sync, milestone 2 part 1 (#182): the name and line of every ending of a runner's run, the network pause read from the stored last error, and the lock wait of a background cycle. Pure and total."; it opens no other Core module and qualifies `SyncSetup.Refusal.*`):

```fsharp
type RunFacts =
    | Paused of line: string
    | Stopped of refusal: SyncSetup.Refusal * text: string
    | CycleDone
    | CycleNotJoined
    | CycleRefused of reason: string * step: string
    | CycleBusy of line: string
    | CycleFailed of step: string * kind: string * message: string
    | CycleCancelled

type RunEnding =
    | Done
    | NotJoined of reason: string
    | FormatTooNew of reason: string
    | NeedsAuth of line: string
    | Skipped of line: string
    | Busy of line: string
    | PublicRepo of line: string
    | NoGit of line: string
    | Failed of step: string * kind: string * line: string
    | Refused of line: string
    | Cancelled

val endingOf : facts: RunFacts -> RunEnding
val stateName : ending: RunEnding -> string     // done, not-joined, format-too-new, needs-auth, skipped, busy, public-repo, no-git, failed, refused, cancelled
val lineOf : ending: RunEnding -> string option // the case's field; None for Done and Cancelled
val stopsRunner : ending: RunEnding -> bool     // PublicRepo, NoGit
val parseErrorHead : line: string -> (DateTimeOffset * string * string) option
val networkPauseMinutes : int                   // 10
val networkRetryAt : now: DateTimeOffset -> line: string option -> DateTimeOffset option
val pausedLine : until: DateTimeOffset -> string
val backgroundLockWaitSeconds : stall: int -> max: int -> int   // max 1 (min stall (max - 1))
```

  `endingOf` is the D5 table, first match wins (`failedLine s k m = sprintf "%s %s: %s" s k m`):

```fsharp
let endingOf (facts: RunFacts) : RunEnding =
    match facts with
    | CycleDone -> Done
    | Paused line -> Skipped line
    | CycleNotJoined -> NotJoined (SyncIdentity.reasonText SyncIdentity.NotJoinedReason.NeverJoined)
    | Stopped (SyncSetup.Refusal.NotJoined, t) -> NotJoined t
    | CycleRefused (r, _) when SyncIdentity.isNotJoinedReason r -> NotJoined r
    | CycleRefused (r, "fetch") when SyncCycle.isNewerFormatReason r -> FormatTooNew r
    | CycleFailed (s, "Auth", m) -> NeedsAuth (failedLine s "Auth" m)
    | CycleFailed (s, ("Network" | "TimedOut" as k), m) -> Skipped ("offline: " + failedLine s k m)
    | CycleBusy l -> Busy l
    | Stopped (SyncSetup.Refusal.Busy, t) -> Busy t
    | Stopped (SyncSetup.Refusal.PublicRepo, t) -> PublicRepo t
    | Stopped (SyncSetup.Refusal.NoGit, t) -> NoGit t
    | CycleFailed (s, "NoGit", m) -> NoGit (failedLine s "NoGit" m)
    | CycleCancelled
    | Stopped (SyncSetup.Refusal.Cancelled, _)
    | CycleFailed (_, "Cancelled", _) -> Cancelled
    | CycleFailed (s, k, m) -> Failed (s, k, failedLine s k m)
    | Stopped (SyncSetup.Refusal.Failed, t) -> Failed ("preflight", "Preflight", failedLine "preflight" "Preflight" t)
    | CycleRefused (r, _) -> Refused r
    | Stopped (_, t) -> Refused t
```

  `parseErrorHead`: null or shorter than 26 → None; the first 24 characters through `SyncCycle.tryParseOkValue`; character 24 a space; the step = the text up to the next space (non-empty); then the kind = the text up to the first `:` after it (non-empty, no space); else None. `networkRetryAt now line`: `Some (min (t + 10 min) (now + 10 min))` when `parseErrorHead` gives kind `Network` or `TimedOut` and `t + 10 min - 1 s > now`, else None. `pausedLine until = sprintf "offline: waiting until %s after a network failure" (until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))`.

- [ ] **Step 1: Write the failing tests** (`[<Tests>] let tests = testList "SyncRunner" [ ... ]` with nested `testList "SyncRunner.endingOf"`, `"SyncRunner.lineOf"`, `"SyncRunner.stateName"`, `"SyncRunner.stopsRunner"`, `"SyncRunner.parseErrorHead"`, `"SyncRunner.networkRetryAt"`, `"SyncRunner.backgroundLockWaitSeconds"`; `t0 = DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero)`):
  - `endingOf`, one case per row: `CycleDone` → `Done`; `Paused "p"` → `Skipped "p"`; `CycleNotJoined` → `NotJoined (reasonText NeverJoined)`; `Stopped(Refusal.NotJoined, "x")` → `NotJoined "x"`; `CycleRefused(reasonText RemoteChanged, "identity")` → `NotJoined`; `CycleRefused(SyncCycle.newerFormatReason 4, "fetch")` → `FormatTooNew`; `CycleFailed("clone", "Auth", "m")` → `NeedsAuth "clone Auth: m"`; `Network` and `TimedOut` at `fetch` → `Skipped "offline: fetch Network: m"` / `"offline: fetch TimedOut: m"`; `CycleBusy "b"` → `Busy "b"`; `Stopped(Busy, "t")` → `Busy "t"`; `Stopped(PublicRepo, "t")` → `PublicRepo "t"`; `Stopped(NoGit, "t")` → `NoGit "t"`; `CycleFailed("fetch", "NoGit", "m")` → `NoGit "fetch NoGit: m"`; `CycleCancelled`, `Stopped(Cancelled, "t")`, `CycleFailed("push", "Cancelled", "m")` → `Cancelled`; every kind of `["RemoteNotFound"; "RemoteBranchMissing"; "NotARepository"; "OutputTooLarge"; "GitTooOld"; "Other"; "NonFastForward"; "Unexpected"; "NotReady"; "Store"; "Apply"; "CloneUnusable"; "Busy"; "Clone"; "Write"; "Stage"; "StagedSet"; "Commit"; "Finalize"; "Meta"; "Ref"]` → `Failed("push", k, "push " + k + ": m")`; `Stopped(Failed, "legacy")` → `Failed("preflight", "Preflight", "preflight Preflight: legacy")`; `CycleRefused("no manifest", "fetch")` → `Refused "no manifest"`; each of `BadRemote`, `BadBranch`, `GitTooOld`, `HostUnverified`, `WrongMode` with text `"t"` → `Refused "t"`.
  - `"newer format at identity is refused in both"`: `CycleRefused(newerFormatReason 4, "identity")` → `Refused`, and `SyncReport.refusedEnding (newerFormatReason 4) "identity"` is `Stopped(SyncSetup.Failed, _)`; plus agreement over three more inputs (a not-joined reason at `identity`, newer format at `fetch`, `"x"` at `fetch`): `NotJoined` ⇔ `NotJoinedEnd`, `FormatTooNew` ⇔ `FormatTooNewEnd`, `Refused` ⇔ `Stopped(Failed, _)`.
  - `lineOf`: `Done` and `Cancelled` → None; every other case → `Some` its field.
  - `stateName`: all eleven names as listed; `endingOf (Paused "p") |> stateName = "skipped"`.
  - `stopsRunner`: true only for `PublicRepo`, `NoGit`.
  - `parseErrorHead`: `SyncCycle.errorLine t0 "fetch" "Network" "could not resolve"` → `Some (t0, "fetch", "Network")`; an empty message (`errorLine t0 "push" "Busy" ""`) → `Some (t0, "push", "Busy")`; `"<okValue t0> fetch"` (no kind) → None; `"2026-13-45T99:00:00.000Z fetch Network: x"` → None; null → None; `""` → None.
  - `networkRetryAt`: a `Network` line 2 min old → `Some (t + 10 min)`; `TimedOut` likewise; an `Auth` line → None; a `Network` line 11 min old → None; a `Network` line dated `now + 1 h` → `Some (now + 10 min)` ("a future-dated line is capped at now + 10 min"); a line exactly `10 min - 0.5 s` old → None; `"garbage"` → None ("a malformed line gives none"); `None` → None.
  - `pausedLine (t0 + 13 min)` = `"offline: waiting until 2026-12-05T10:13:00Z after a network failure"`.
  - `backgroundLockWaitSeconds`: `8 20` → 8; `3600 20` → 19; `8 1` → 1.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj --filter "FullyQualifiedName~SyncRunner"`. Expected: FAIL (module missing).
- [ ] **Step 3: Implement** `SyncRunner.fs` as specified and add both `<Compile>` lines.
- [ ] **Step 4: Run** the Step 2 filter, then the Core dev-loop line. Expected: PASS (all earlier Core tests green).
- [ ] **Step 5: Commit** `git add src/TotalRecall.Core tests/TotalRecall.Core.Tests && git commit -m "Add the pure git sync runner endings, the network pause and the background lock wait"`.

### Task 4: `SyncEnvironmentFactory` moves to Infrastructure (D8)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/SyncEnvironmentFactory.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncEnvironmentFactoryTests.cs`
- Modify: `src/TotalRecall.Cli/Commands/Sync/SyncSetupFactory.cs:18-100`

**Interfaces:**
- Produces (`public static class SyncEnvironmentFactory`, namespace `TotalRecall.Infrastructure.GitSync`; must not contain `GitSyncCycle`):
  - `public static SyncSetupEnvironment Create(Core.Config.TotalRecallConfig? config, string? loadError, string databasePath, string configFilePath, string appVersion, Action<string> report, string? pathVariable, out PublicRepoProbe probe)`: `Settings` = `config.GitSync` when some, else `Core.Config.GitSyncSettings.defaults`; `EffectiveMode` = `SyncSetup.effectiveMode(storage?.Mode ?? None, storage?.ConnectionString ?? None)` with a config, `"local"` without; `CaseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()`; `PathVariable = pathVariable`; `new GitProcess()`; `GitOptions: null`; `probe = new PublicRepoProbe()`; `new UserConfigFile(configFilePath)`; `HostIdentity.ForCurrentMachine(databasePath)`; `() => DateTimeOffset.UtcNow`; `RandomNumberGenerator.GetBytes`; `appVersion`; `report`; `Fault: null`, `Move: null`; `LoadError = loadError`. No I/O.
  - `public static ReviewEnvironment CreateReview(<same first seven parameters>, Func<IEmbedder>? embedder, out PublicRepoProbe probe)`: a null `config` gives today's load-error environment (`() => throw new InvalidOperationException(loadError)`, hot limit 0, `PinnedTierLimits.DefaultMaxContentChars`); else `embedder ?? (() => EmbedderFactory.CreateFromConfig(config.Embedding))`, `config.Tiers.Hot.MaxContentChars`, and the pinned limit as `SyncSetupFactory.cs:40-42`.
  - Cli `SyncSetupFactory` keeps `Create(Action<string> report, out PublicRepoProbe probe)` and `CreateReview(Action<string> report, out PublicRepoProbe probe)`; a private `Read(out Core.Config.TotalRecallConfig? config, out string? loadError, out string dbPath, out string configPath)` keeps `:49-78` exactly (defaults, `new ConfigLoader().LoadEffectiveConfig()`, the two error texts, `ConfigLoader.GetDbPath()`, `Path.Combine(ConfigLoader.GetDataDir(), "config.toml")`), then both methods call the factory with `CliApp.CurrentVersion` and `pathVariable: null`.

- [ ] **Step 1: Write the failing tests** (configs through `new ConfigLoader().LoadEffectiveConfig(path)` over a TOML file in a temp directory, as `ServerCompositionGitTests.Config` does):
  - `ANullConfig_IsTheLoadErrorEnvironment`: `Create(null, "bad toml", db, cfg, "1.2.3", _ => {}, null, out var p)` → `Settings` equals `GitSyncSettings.defaults`, `EffectiveMode == "local"`, `LoadError == "bad toml"`, `AppVersion == "1.2.3"`; `CreateReview(null, "bad toml", ...)` → `Embedder()` throws `InvalidOperationException` with message `"bad toml"`, `HotMaxContentChars == 0`, `PinnedMaxContentChars == PinnedTierLimits.DefaultMaxContentChars`.
  - `AGitConfig_GivesGitModeItsSettingsAndThePath`: `[storage] mode = "git"` and `[git_sync] remote = "git@github.com:o/r.git"`, `interval_seconds = 120` → `EffectiveMode == "git"`, `Settings.Remote` some, `Settings.IntervalSeconds == 120`, `PathVariable == "/x"` when passed, `DatabasePath == db`, `LoadError` null.
  - `AGivenEmbedderFactory_IsUsed` (`CreateReview` with `() => new FakeEmbedder()`: the same delegate instance is returned) and `AConfigWithALoadError_KeepsTheConfiguredLimits` (config present and `loadError = "path"`: `LoadError == "path"`, `HotMaxContentChars == config.Tiers.Hot.MaxContentChars`).
  - `BuildingTouchesNoFile`: `SyncDb.Snapshot(root)` before and after `Create` equal, and `configFilePath` does not exist after.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~SyncEnvironmentFactory"`. Expected: FAIL (type missing).
- [ ] **Step 3: Implement** the factory and thin the Cli class (its file comment keeps its first paragraph and adds "the environment itself is built by `SyncEnvironmentFactory` in Infrastructure, which the MCP server uses too").
- [ ] **Step 4: Run** the Step 2 filter, the Cli dev-loop line (all `SyncCommandTests` unchanged and green) and `--filter "FullyQualifiedName~GitSyncCycleCaller"`. Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/SyncEnvironmentFactory.cs src/TotalRecall.Cli/Commands/Sync/SyncSetupFactory.cs tests/TotalRecall.Infrastructure.Tests/GitSync/SyncEnvironmentFactoryTests.cs && git commit -m "Move the git sync setup environment to Infrastructure so the server can build it"`.

### Task 5: `GitSyncRunner`, one-shot; `sync now` renders its result (D1, D2 one-shot, D3 steps, D7, D12 caller)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerEndingTests.cs`
- Modify: `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs` (whole file), `tests/TotalRecall.Infrastructure.Tests/GitSync/NowTestSupport.cs` (helpers), `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncCycleCallerTests.cs:5-11`, `:24`, `:69-85`, `:99-109`, `:124-135`

**Interfaces:**
- Consumes: Task 3 (`SyncRunner.RunFacts`, `RunEnding`, `endingOf`).
- Produces (all in `GitSyncRunner.cs`, namespace `TotalRecall.Infrastructure.GitSync`):

```csharp
public enum GitSyncRunKind { Manual, Timer }
public enum GitSyncRunnerLifetime { OneShot, LongLived }
public sealed record GitSyncRunnerOptions(
    GitSyncRunnerLifetime Lifetime, TimeSpan CycleLockWait, string LogLabel,
    string? MachineLabel = null, IDisposable? OwnedProbe = null, TextWriter? Errors = null);
public sealed record GitSyncRunResult(
    SyncRunner.RunEnding Ending, SyncSetup.Refusal? Stop, string? StopText, CycleOutcome? Cycle, DateTimeOffset? RetryNotBefore);
public sealed class GitSyncRunner(ReviewEnvironment env, GitSyncRunnerOptions options) : IDisposable
{
    internal const string CancelText = "the sync was stopped; nothing was recorded and the next sync starts over";
    internal const string BusyText = "another total-recall process is syncing this database: try again in a moment";
    internal static readonly TimeSpan PreflightLockWait = TimeSpan.FromSeconds(3);
    public Task<GitSyncRunResult> RunAsync(GitSyncRunKind kind, CancellationToken ct,
        Action<MsSqliteConnection, SyncStatusSource>? afterCycle = null);
    public void Dispose();
}
```

  Behaviour in this task (one-shot only; `LongLived` behaves as one-shot until Task 7):
  - `_gate = new SemaphoreSlim(1, 1)` is awaited (with `ct`; a cancelled wait is the cancelled result) and released in a `finally` around the whole run.
  - The run is `SyncNowService.RunCoreAsync` (`:59-221`) and `EarlyIdentityAsync` (`:228-250`) moved: same step order, the same `_phase` texts (`"starting"`, `"reading the settings"`, `"checking the storage mode"`, `"checking the remote"`, `"looking for the database"`, `"checking this machine's identity"`, `"looking for git"`, `"taking the sync lock"`, `"checking the database"`, `"opening the database"`, `"checking whether the repository is public"`, `"creating the embedder"`, `"running the sync"`, `"reading the sync state"`), the same refusal texts, `PreflightLockWait` for the preflight lock, `Report` order unchanged (the notice, then after the lock release `syncing with <displayRemote> (branch <b>)...`, then the embedder). The cycle gets `new CycleSettings(remote, branch, options.MachineLabel ?? Environment.MachineName, env.HotMaxContentChars, options.CycleLockWait, setup.Settings.DeleteGuardPercent)`.
  - A stop is `Result(Stopped(refusal, text))` with `Stop`/`StopText` set; a not-joined stop is `Stop = Refusal.NotJoined`, `StopText = SyncIdentity.reasonText(reason)`. After the cycle: `afterCycle?.Invoke(connection, new SyncStatusSource(remote, branch, paths.CloneDirectory))` in its own `try` (an exception → `ExceptionLogger.LogChain(errors, $"{options.LogLabel} (reading the sync state)", ex)`), then the one-shot `finally` disposes the embedder (`as IDisposable`) and the connection, as `:210-221`.
  - `Cycle` results map to facts: `Done` → `CycleDone`; `NotJoined` → `CycleNotJoined`; `Refused(r, s)` → `CycleRefused(Sanitise(r), s)`; `Busy` → `CycleBusy(BusyText)`; `Failed(s, k, m, _)` → `CycleFailed(s, k, Sanitise(m))`; `Cancelled` → `CycleCancelled`; `Ending = SyncRunner.endingOf(facts)`; `RetryNotBefore` null (Task 8).
  - Exceptions: `OperationCanceledException` → `Stopped(Cancelled, CancelText)`; any other but `OutOfMemoryException` → `ExceptionLogger.LogChain(options.Errors ?? Console.Error, $"{options.LogLabel} ({_phase})", ex)` and `Stopped(Failed, GitSyncStatusReader.Sanitise($"{_phase}: {ex.Message}"))`. `RunAsync` never throws otherwise.
  - `Dispose()` in this task: disposes `options.OwnedProbe` (Task 9 completes it).
  - `SyncNowService(ReviewEnvironment env, string? machineLabel = null)` keeps `internal const string CancelText = GitSyncRunner.CancelText;`, `ReadStatus`, `ReadBlock`, `Facts` (`:271-295`, using `GitSyncRunner.BusyText`/`CancelText`), `Summary`, `Stop`, `NotJoined`; `RunAsync(ct)` builds `using var runner = new GitSyncRunner(env, new GitSyncRunnerOptions(GitSyncRunnerLifetime.OneShot, TimeSpan.FromSeconds(3), "sync now", machineLabel));`, runs `RunAsync(GitSyncRunKind.Manual, ct, (c, s) => block = ReadBlock(c, s, s.Remote!, s.Branch!))`, and maps: `Cycle` → `Facts(cycle, block!)`; `Stop` `IsNotJoined` → `NotJoined`-form facts with `StopText`; any other `Stop` → `Stop(refusal, StopText)`; then the existing `SetupResult` rendering. Its class doc is rewritten without the word `GitSyncCycle` ("`sync now`: one sync run through the git sync runner, reduced to `SyncReport.NowFacts`...").
  - `NowRig` gains `public GitSyncRunner Runner(GitSyncRunnerLifetime lifetime = GitSyncRunnerLifetime.LongLived, ReviewEnvironment? env = null, TimeSpan? lockWait = null, TextWriter? errors = null, IDisposable? probe = null) => new(env ?? Env(), new GitSyncRunnerOptions(lifetime, lockWait ?? TimeSpan.FromSeconds(1), "test sync", null, probe, errors));` and `public void StoreLastError(DateTimeOffset at, string step, string kind, string message)` (writes `SyncCycle.errorLine(at, step, kind, message)` to `SyncIdentity.MetaKeys.LastError` through `SyncDb.OpenMigrated` and a borrowed `SqliteStore.SetMeta`).

- [ ] **Step 1: Change the caller test and write the failing runner test.**
  - `GitSyncCycleCallerTests`: `CycleCaller` → `private const string Composer = Dir + "GitSyncRunner.cs";` and every use renamed; `NothingOutsideTheCycleAndItsOneCallerNamesTheCycle` asserts `Composer` names the cycle and the non-cycle set equals `[Composer]`; `NothingButTheSyncNowCommandNamesTheSyncNowService` allows `{Dir + "SyncNowService.cs", NowCommand}` (a new `private const string NowService = Dir + "SyncNowService.cs";`) and its comment becomes "Criterion 18: only the `sync now` command may name the sync now service."; the planted-name tests use the new names; the class doc says "the cycle is named only by its own four files and its one composer, the git sync runner".
  - `GitSyncRunnerEndingTests` (`[GitFact]`, `using var now = new NowRig(); await now.InitAsync();`): `AOneShotRun_EndsDone_RunsTheHookOnItsConnection_AndClosesIt`: `now.Runner(GitSyncRunnerLifetime.OneShot).RunAsync(GitSyncRunKind.Manual, default, (c, s) => { captured = c; open = c.State == ConnectionState.Open; source = s; })` → `Ending.IsDone`, `Cycle is CycleOutcome.Done`, `Stop` null, `RetryNotBefore` null, `SyncRunner.lineOf(Ending)` is None, `open` true, `source.Remote == now.Remote.Url`, `captured.State == ConnectionState.Closed` after, the lock free (`SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero)` not null).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncRunnerEnding|FullyQualifiedName~GitSyncCycleCaller"`. Expected: FAIL (compile error: no `GitSyncRunner`).
- [ ] **Step 3: Implement** `GitSyncRunner.cs`, rewrite `SyncNowService.cs` over it, add the `NowRig` helpers.
- [ ] **Step 4: Run** the Step 2 filter, then `--filter "FullyQualifiedName~SyncNowService"` (both files unedited), the Infrastructure and Cli dev-loop lines. Expected: PASS. `grep -c GitSyncCycle src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs` prints `0`.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs tests/TotalRecall.Infrastructure.Tests/GitSync && git commit -m "Move the sync now composition into the git sync runner"` with a body naming the changed test (`GitSyncCycleCallerTests`: the one composer is now `GitSyncRunner.cs`).

### Task 6: Every ending through the runner (D1 seams, D5 runner side)

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerEndingTests.cs`

**Interfaces:**
- Consumes: Task 5.
- Produces: `internal Func<CancellationToken, Task<CycleOutcome>>? RunCycle { get; set; }` (when set, called with the cycle token instead of the built cycle's `RunAsync`, after the whole setup); `internal bool ConnectionOpen` (true while the runner holds an open read-write connection: during a one-shot run, and for a cached long-lived setup from Task 7). Both test seams, documented as such.

- [ ] **Step 1: Write the failing tests** (`[GitFact]`/`[GitTheory]`, one-shot runner unless stated; a helper `AssertEnding(GitSyncRunResult r, string state, string? line)` comparing `SyncRunner.stateName` and `lineOf`; and in `NowTestSupport.cs` a shared `internal static class RunnerOutcomes { public static CycleOutcome ZeroDone() => new CycleOutcome.Done(new CycleSummary(1, new ScanSummary(0, 0, 0, 0, 0, 0, 0, 0, [], [], [], []), null, null, null, null, false, null)); }`, which later tasks call "a zero `Done`"):
  - `EveryFailedKind_GivesItsEnding_AndASanitisedLine` (`[GitTheory]` over the D5 kinds: `Auth` → `needs-auth`, `Network`/`TimedOut` → `skipped` with `offline: `, `NoGit` → `no-git`, `Cancelled` → `cancelled` with no line, every kind of Task 3's failed list → `failed`): after `InitAsync`, `RunCycle = _ => Task.FromResult<CycleOutcome>(new CycleOutcome.Failed("fetch", kind, "bad\u001b[31m\nnext\u2028line\u202E!", SyncPush.Published.No))` → the expected state; the line (where there is one) equals `$"fetch {kind}: " + GitSyncStatusReader.Sanitise(message)` with `"offline: "` in front for the two network kinds (no literal expected text: `Sanitise` removes ESC, U+2028 and U+202E and turns the newline into a space, and the test pins that rule by calling it, not by copying its output); the line contains none of `'\u001b'`, `'\n'`, `'\u2028'`, `'\u202E'`; no character of the line is `char.IsControl`; for `failed` also `ending.step == "fetch"` and `ending.kind == kind`; nothing thrown.
  - `TheOtherCycleOutcomes_GiveTheirEndings`: `Done` (a `CycleSummary` built with zeros) → `done`; `NotJoined` → `not-joined`, line `reasonText NeverJoined`; `Refused(newerFormatReason 4, "fetch")` → `format-too-new`; `Refused("no manifest", "fetch")` → `refused`, line `"no manifest"`; `Busy` → `busy`, line `GitSyncRunner.BusyText`; `Cancelled` → `cancelled`.
  - Preflight rows for real: `APathWithNoGit_IsNoGit` (`now.Rig.PathVariable = ""` must be set before `now.Runner(...)` is called, because `SetupRig.Env()` copies `PathVariable` at that moment and a later assignment has no effect: `no-git`, line `"git was not found on the PATH: install git 2.28 or newer"`); `AHeldLock_IsBusy` (lock held by `SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero)`: `busy`, line `BusyText`); `ANeverJoinedDatabase_IsNotJoined` (set up exactly as `NowTestSupport.GitMode()` does, which is private, so the test sets the two members itself: `now.Rig.Mode = "git"; now.Rig.Settings = GuardSettings.For(now.Remote.Url);` then `SyncDb.CreateMigrated(now.DbPath)`: `not-joined`, line `reasonText NeverJoined`); `ALegacyDatabase_IsFailedAtPreflight` (after `InitAsync` the database carries the `migration_from_ts_complete` marker (`Schema.cs:274-285`), so a `.ts-backup` file alone makes `LegacyDatabaseProbe.Check` return null (`LegacyDatabaseProbe.cs:39-41`); the setup therefore also deletes the marker, the technique of `AutoMigrationGuardTests.cs:392`: `using (var conn = SyncDb.OpenMigrated(now.DbPath)) SyncDb.Exec(conn, "DELETE FROM _meta WHERE key = $k", ("$k", MigrationRunner.MigrationCompleteMarkerKey));` (schema version 18 stays, so the version checks pass and only the backup-without-marker row refuses), then `File.WriteAllText(now.DbPath + LegacyDatabaseProbe.BackupSuffix, "backup")`; first assert `LegacyDatabaseProbe.Check(now.DbPath) == LegacyDatabaseProbe.RefusalText`; then `failed`, `step == "preflight"`, `kind == "Preflight"`, line `"preflight Preflight: " + LegacyDatabaseProbe.RefusalText`); `ACancelledToken_IsCancelled_AndRecordsNothing` (`last_ok`/`last_error` unchanged, `Stop` is `Cancelled`, `StopText == GitSyncRunner.CancelText`).
  - `ConnectionOpen_IsTrueOnlyDuringAOneShotRun` (read inside `RunCycle`: true; after the run: false).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncRunnerEnding"`. Expected: FAIL (compile error: no `RunCycle`).
- [ ] **Step 3: Implement** the two seams.
- [ ] **Step 4: Run** the Step 2 filter and the Infrastructure dev-loop line. Expected: PASS. If a row disagrees with D5, fix the runner's fact mapping, not the test.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerEndingTests.cs && git commit -m "Test every git sync runner ending and its line"`.

### Task 7: The long-lived runner (D2, D3 cache and stored endings, D4 gate and lock wait)

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerLongLivedTests.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerEndingTests.cs`

**Interfaces:**
- Consumes: Tasks 5, 6.
- Produces:
  - `public Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, CancellationToken ct)`: `_gate.Wait(0)` false → null; else the same run as `RunAsync`, gate released at its end.
  - `LongLived`: a private nested `sealed class CachedSetup` (in `GitSyncRunner.cs`: `Paths`, `Client`, `Connection`, `Store`, `Guard`, `Embedder`, `Cycle`, `Remote`, `Branch`) kept after a setup that reaches the end; later runs skip straight to the cycle (no settings, identity, git version, preflight lock, migration, public check, start line or embedder again). A setup that stops disposes what it opened and caches nothing. The embedder is taken once from `env.Embedder()` and never disposed by a long-lived runner.
  - Stored endings (`private GitSyncRunResult? _stored`): set by a preflight `NoGit` stop, a cycle `Failed` of kind `NoGit` and the public-repo stop; every later run returns `_stored` at once. `private bool _publicChecked`: set (private, unknown or skipped verdict) the moment `CheckPublicAsync` returns; while set, the public check step is skipped (its `Report` of a notice too).
  - The cycle token: `CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token)` (`private readonly CancellationTokenSource _lifetime = new()`), for both lifetimes.
  - Every run of a disposed runner (`_disposed`, set in Task 9) is the cancelled result; a setup that completes after `Dispose` disposes itself and is the cancelled result.

- [ ] **Step 1: Write the failing tests.**
  In `GitSyncRunnerLongLivedTests` (`[GitFact]`, `InitAsync`, a counting embedder factory `env = now.Env() with { Embedder = () => { creations++; return new FakeEmbedder(); } }`):
  - `ALongLivedRunner_KeepsItsSetup_AndTheSecondRunGoesStraightToTheCycle`: two `RunAsync(Manual)` both `done`; `now.Rig.Recorder.Calls.Count(c => c.Command.IsVersion) == 1`; `creations == 1`; `now.Rig.Reported.Count(l => l.StartsWith("syncing with", StringComparison.Ordinal)) == 1`; `ConnectionOpen` true between and after the runs (the test disposes the runner at the end).
  - `ASetupThatStops_IsRetriedWhole_ByTheNextRun`: the factory throws `new InvalidOperationException("no endpoint")` on its first call; run 1 is `failed` at `preflight` with line `"preflight Preflight: the embedder could not be created: no endpoint"` and `ConnectionOpen` false; run 2 is `done`; version calls `== 2`.
  - `TryRunAsync_WhileARunHoldsTheGate_IsNull_AndTheRunFinishes`: `RunCycle` signals `started` and awaits `release` before returning a `Done`; start `RunAsync(Manual)`; await `started`; `await runner.TryRunAsync(Timer, default)` is null; release; the first run is `done`.
  - `ACachedRunner_FacingAHeldLock_EndsBusy_AfterTheCycleLockWait`: `now.Runner(lockWait: TimeSpan.FromSeconds(1))`; run 1 `done`; hold the lock (`SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero)`); run 2 → `busy`, line `BusyText`, `Cycle is CycleOutcome.Busy`; release; run 3 `done`.
  In `GitSyncRunnerEndingTests` (long-lived runners):
  - `NoGit_IsStored_AndASecondRunCallsNoGit`: `PathVariable = ""`; run 1 `no-git`; `var calls = now.Rig.Recorder.Calls.Count;` then delete the database file (`File.Delete(now.DbPath)`) so that a runner that did not store the no-git ending would reach `not-joined` at "looking for the database" (`SetupRig.Env()` copies `PathVariable` when the runner is built, so an unstored preflight would otherwise still see no git and the test would pass for the wrong reason); run 2 is `no-git` again with the same line and `Recorder.Calls.Count == calls`, and the database file still does not exist.
  - `ACycleFailedOfKindNoGit_IsStored`: `RunCycle` counts calls and returns `Failed("fetch", "NoGit", "git could not be started", No)`; run 2 is `no-git` with `RunCycle` calls `== 1`.
  - `APublicRepository_IsStored_AndTheProbeIsAskedOnce` (setup as `SyncNowServiceTests.APublicGitHubRepository_IsRefusedBeforeAnyCycle`: `SeedJoinedIdentity(GitHubRemote)`, git mode, `Probe = new StubProbe(() => 200)`): run 1 `public-repo`, line `"this repository is public: memories must not be synced to a public repository. Make it private, or use another one"`; run 2 the same, `Probe.Calls == 1`, no new `Recorder` call.
  - `AnUnknownVerdict_IsKept_AcrossASetupThatStoppedAfterIt` (GitHub remote as `APublicRepository_IsStored...`, `Probe = new StubProbe(() => null)` (no answer: `SyncPublic.ofStatus None` is `Unknown "no answer from GitHub"`, which `RepoGuard.CheckPublicAsync` never caches, `RepoGuard.Public.cs:74-83`), the factory throws once, `RunCycle` returns a zero `Done`): run 1 `failed` at `preflight`; run 2 `done`; `Probe.Calls == 1`; `now.Rig.Reported.Count(l => l == SyncPublic.unknownNotice("no answer from GitHub")) == 1` (each setup builds a new `RepoGuard`, so without `_publicChecked` the probe would be asked and the notice reported twice). This strengthens the spec's private-verdict test: a 404 is cached 24 h in `_meta` (`RepoGuard.Public.cs:64-77`), so `Probe.Calls == 1` holds for it even without `_publicChecked`.
  - `APrivateVerdict_IsKept_AcrossASetupThatStoppedAfterIt` (extra, the spec's case: the same with `StubProbe(() => 404)`): run 1 `failed` at `preflight`; run 2 `done`; `Probe.Calls == 1`; nothing reported for the public check.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncRunner"`. Expected: FAIL (compile error: no `TryRunAsync`; then the cache assertions).
- [ ] **Step 3: Implement** the cache, the stored endings, `_publicChecked`, `TryRunAsync` and the lifetime token. The one-shot path is unchanged (Task 5 and 6 tests).
- [ ] **Step 4: Run** the Step 2 filter, `--filter "FullyQualifiedName~SyncNowService"` and the Infrastructure dev-loop line. Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs tests/TotalRecall.Infrastructure.Tests/GitSync && git commit -m "Keep the git sync runner's setup for the life of the process"`.

### Task 8: The ten-minute pause and `RetryNotBefore` (D3 pause read, D6)

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerPauseTests.cs`

**Interfaces:**
- Consumes: Task 3 (`networkRetryAt`, `pausedLine`), Task 7.
- Produces:
  - A `Timer` run reads the pause first, before any setup step: not cached → `ReadOnlyDatabase.Open(setup.DatabasePath)`; `Unknown` or no connection → no pause; else `new ReadOnlyMeta(open.Connection).GetMeta(SyncIdentity.MetaKeys.LastError)`; the read-only connection always disposed; an exception (not OOM) → no pause. Cached → `new ReadOnlyMeta(cached.Connection).GetMeta(...)` on the runner's connection. `SyncRunner.networkRetryAt(setup.Clock(), line)` some `until` → result `Ending = endingOf(Paused(pausedLine until))`, `Stop` and `Cycle` null, `RetryNotBefore = until`; nothing else runs. A `Manual` run never reads the pause.
  - After every run that reached the cycle, and after every setup stop, `RetryNotBefore = networkRetryAt(clock(), <last error read the same way>)` in its own `try` (logged under `"<LogLabel> (reading the last error)"`, then null).

- [ ] **Step 1: Write the failing tests** (`[GitFact]`, long-lived, `InitAsync`; `T = now.Rig.Now`):
  - `ATimerRunInsideAPause_BeforeTheSetup_IsSkipped_AndOpensNothing`: `now.StoreLastError(T - 2 min, "fetch", "Network", "could not resolve host")`; `var calls = now.Rig.Recorder.Calls.Count;` `RunAsync(Timer)` → `skipped`, line `"offline: waiting until " + (T + 8 min) ISO + " after a network failure"` (build with `SyncRunner.pausedLine(T + TimeSpan.FromMinutes(8))`), `Stop` null, `Cycle` null, `RetryNotBefore == T + 8 min`, `Recorder.Calls.Count == calls`, `ConnectionOpen` false, the lock free.
  - `AManualRun_NeverPauses`: the same stored line; `RunAsync(Manual)` → `done`.
  - `ATimerRunInsideAPause_AfterTheSetupIsCached_ReadsTheRunnersConnection`: run 1 `Manual` `done`; then `StoreLastError(T - 1 min, "fetch", "TimedOut", "x")`; `RunAsync(Timer)` → `skipped`, no new `Recorder` call, `RetryNotBefore == T + 9 min`.
  - `AnAuthError_DoesNotPause` (`"clone", "Auth"` 1 min old: `Timer` run → `done`).
  - `APauseThatHasJustEnded_RunsTheWholeSetup` (`Network` line dated `T - (10 min - 0.5 s)`: `Timer` run → `done`, version calls `== 1`).
  - `AMalformedStoredLine_DoesNotPause` (`now.StoreRawLastError("garbage Network: x")`: `Timer` → `done`). `NowRig` gains `public void StoreRawLastError(string raw) { using var conn = SyncDb.OpenMigrated(DbPath); new SqliteStore(conn).SetMeta(SyncIdentity.MetaKeys.LastError, raw); }` (the borrowed-store write of `SeedJoinedIdentity`), and Task 5's `StoreLastError` becomes `StoreRawLastError(SyncCycle.errorLine(at, step, kind, message))`.
  - `AfterANetworkFailure_RetryNotBefore_IsTenMinutesAfterIt`: `RunCycle` writes `StoreLastError(T, "fetch", "Network", "down")` then returns `Failed("fetch", "Network", "down", No)` → `skipped`, `RetryNotBefore == T + 10 min`; with an `Auth` failure instead `RetryNotBefore` is null.
  - `NoDatabase_IsNotPaused_AndIsNotJoined` (a fresh `NowRig` in git mode, no database: `Timer` → `not-joined`, `RetryNotBefore` null, no database file created).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncRunnerPause"`. Expected: FAIL (the timer runs are not paused; `RetryNotBefore` null).
- [ ] **Step 3: Implement** the pause read and `RetryNotBefore`.
- [ ] **Step 4: Run** the Step 2 filter and `--filter "FullyQualifiedName~GitSyncRunner|FullyQualifiedName~SyncNowService"`. Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerPauseTests.cs && git commit -m "Pause timer syncs for ten minutes after a network failure, read from the store"`.

### Task 9: The runner's `Dispose` (D10, runner side)

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs`
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerShutdownTests.cs`

**Interfaces:**
- Consumes: Tasks 7, 8.
- Produces: `internal const string StillRunningText = "[total-recall] git sync: a sync was still running at shutdown; its database connection is left open";`. `Dispose()`: sets `_disposed` (`Volatile.Write`), cancels `_lifetime` (no throw); `_gate.Wait(0)`: free → dispose the cached setup's connection (once), `options.OwnedProbe?.Dispose()` (once), `_lifetime.Dispose()`, then `_gate.Release()` (so a later run gets the gate and returns the cancelled result); held → write `StillRunningText` to `options.Errors ?? Console.Error` (once per runner) and close nothing. A later `Dispose` with the gate free closes what an earlier held one left. Never throws.

- [ ] **Step 1: Write the failing tests** (`[GitFact]`, long-lived, `InitAsync`, `var errors = new StringWriter()`):
  - `Dispose_WithTheGateFree_ClosesTheConnection_AndTheOwnedProbe`: run `done`; `Dispose()`; `ConnectionOpen` false; a spy `IDisposable` probe `Disposed == 1`; `errors` empty; a second `Dispose()` does not throw and the spy stays at 1.
  - `Dispose_WhileARunIgnoresItsToken_WritesOneLine_AndLeavesTheConnectionOpen`: `RunCycle` signals `started`, awaits `release.Task` (ignoring the token) and then returns a zero `Done`; start `RunAsync(Timer)`; await `started`; `Dispose()` returns; `ConnectionOpen` true; `errors.ToString()` is exactly `StillRunningText + Environment.NewLine`; release; the run completes (`cancelled` or `done`: assert `stateName` is one of them); `Dispose()` again → `ConnectionOpen` false and `errors` unchanged.
  - `ARunAfterDispose_IsCancelled` (`RunAsync(Manual)` and `TryRunAsync(Timer)` after `Dispose()` → `cancelled`, `StopText == CancelText`, no new `Recorder` call).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncRunnerShutdown"`. Expected: FAIL (no `StillRunningText`; the connection stays open).
- [ ] **Step 3: Implement** `Dispose` as specified.
- [ ] **Step 4: Run** the Step 2 filter and `--filter "FullyQualifiedName~GitSyncRunner|FullyQualifiedName~SyncNowService"`. Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerShutdownTests.cs && git commit -m "Never close the runner's connection under a live sync at shutdown"`.

### Task 10: `GitSyncScheduler` (D10)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GitSyncScheduler.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/SchedulerTestSupport.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncSchedulerTests.cs`
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs` (implements `IGitSyncRunner`), `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerShutdownTests.cs`

**Interfaces:**
- Consumes: Tasks 3, 7, 8, 9.
- Produces (`GitSyncScheduler.cs`; never contains `GitSyncCycle`):

```csharp
internal interface IGitSyncRunner : IDisposable
{
    Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, CancellationToken ct);
}
public interface IGitSyncScheduler : IDisposable { GitSyncSchedulerRun? Start(); }
public sealed class GitSyncSchedulerRun : IDisposable
{
    public Task Completion { get; }
    internal CancellationToken Token { get; }   // test seam
    public void Dispose();                       // cancel, then wait for Completion at most ShutdownWait through the delay
}
public sealed class GitSyncScheduler : IGitSyncScheduler
{
    internal static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);
    public GitSyncScheduler(GitSyncRunner runner, int intervalSeconds, Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TextWriter? errors = null);
    internal GitSyncScheduler(IGitSyncRunner runner, int intervalSeconds, Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TextWriter? errors = null);
    public GitSyncSchedulerRun? Start();
    public void Dispose();                       // cancels the started run's token source, then disposes the runner (once)
}
```

  - `Start()`: null for `intervalSeconds <= 0`, on a second call, and on any exception (one line `[total-recall] git sync timer not started: <Type>: <message>` to `errors ?? Console.Error`, as `UpdateChecker.cs:151-157`); else `Task.Run(() => LoopAsync(token))` and the run handle; never throws, never writes to standard output.
  - The loop: `wait = interval`; repeat: `await delay(wait, token)` (an `OperationCanceledException` ends the loop); `token.IsCancellationRequested` ends it; `wait = interval`; `result = await runner.TryRunAsync(GitSyncRunKind.Timer, token)`; null → next iteration; else, for every ending but `done` and `cancelled`, one line `[total-recall] git sync: <stateName>: <lineOf>`, with `; the timer is stopped for this process` appended and the loop ended when `stopsRunner`; then `if (result.RetryNotBefore is { } r && r - now() > wait) wait = r - now();`. A tick's other exception: `ExceptionLogger.LogChain(errors ?? Console.Error, "[total-recall] git sync timer tick", ex)` and the loop goes on. Every line of the scheduler goes to `errors ?? Console.Error`, resolved at the write.
  - `GitSyncSchedulerRun.Dispose()`: `Cancel()`, then `Task.WhenAny(Completion, delay(ShutdownWait, CancellationToken.None)).GetAwaiter().GetResult()` in a `try`; writes nothing. `internal void Cancel()`: `_cts.Cancel()` in a `try` (no throw); the run never disposes `_cts`, so `Cancel` stays safe after `Dispose`. The shutdown wait is the only `delay` call made with `CancellationToken.None`; every loop delay passes the loop token.
  - `GitSyncScheduler.Dispose()`: once (an `Interlocked` flag); `_run?.Cancel()` (the handle `Start` returned, kept in `_run`), so a started loop ends even when the run handle was not disposed first, then `runner.Dispose()`; never throws, writes nothing itself.
  - Test support (`SchedulerTestSupport.cs`): `internal sealed class StepClock(DateTimeOffset start)` with `Now`, `List<TimeSpan> Delays` (loop delays), `List<TimeSpan> ShutdownDelays`, `int ParkAfter = int.MaxValue`, `TaskCompletionSource Parked`, `Action<int, TimeSpan>? BeforeDelay`, `Action<DateTimeOffset>? OnAdvance`, `bool ShutdownImmediately`, and `Func<TimeSpan, CancellationToken, Task> Delay`. `Delay(t, c)` tells the shutdown wait apart by its token, as D10 routes that wait through the injected delay with no token: when `!c.CanBeCanceled` it is the shutdown wait (asserted `t == GitSyncScheduler.ShutdownWait`), added to `ShutdownDelays` only (not `Delays`, no index, `Now` unchanged, no `OnAdvance`), and returns `Task.CompletedTask` when `ShutdownImmediately`, else `Task.Delay(t, CancellationToken.None)`. Otherwise it is a loop delay: `c.IsCancellationRequested` → throw `OperationCanceledException`; `index = Delays.Count`; add `t` (more than 1000 throws); `BeforeDelay?.Invoke(index, t)`; when `index == ParkAfter`, `Parked.TrySetResult()` and return `Task.Delay(Timeout.Infinite, c)`; else `Now += t`, `OnAdvance?.Invoke(Now)`, return `Task.CompletedTask` (so a loop delay advances `Now` by exactly the delay before the tick that follows it); `internal sealed class FakeRunner : IGitSyncRunner` with a queue of `Func<GitSyncRunResult?>` (an entry may throw), `Calls`, `Disposed`; `static GitSyncRunResult Result(SyncRunner.RunEnding e, DateTimeOffset? retry = null)`. Conventions: `FakeRunner` returns null once its queue is empty; every test that does not end the loop itself (by a `PublicRepo`/`NoGit` ending or a cancellation) sets `ParkAfter`, so the loop parks instead of running on; an exception from the injected `delay` other than a cancellation is outside the tick's `try` and faults `Completion`, so the 1000-delay guard fails the test instead of the loop spinning on log lines.

- [ ] **Step 1: Write the failing tests.** `GitSyncSchedulerTests` is `[Collection("process-environment")]` (it swaps `Console.Out`); interval 300; `T0 = 2026-12-05T10:00:00Z`:
  - `TheFirstRun_ComesAfterExactlyOneInterval_AndNoneAtStart` (`BeforeDelay` at index 0 sees `runner.Calls == 0`; `Delays[0] == 300 s`; park after 1; after `Parked`, `Calls == 1`).
  - `IntervalZero_GivesANullStart` and `ASecondStart_IsNull`.
  - `AGateHeldTick_IsSkipped_AndTheNextWaitIsOneInterval` (first result null, second `Done`: `Delays` `[300, 300, ...]`, no line).
  - `APausedResult_WritesItsOneLine` (`Result(Skipped(pausedLine(T0 + 13 min)), T0 + 13 min)` at `T0 + 5 min`: `errors` is exactly `"[total-recall] git sync: skipped: offline: waiting until 2026-12-05T10:13:00Z after a network failure\n"` (use `Environment.NewLine`), `Delays[1] == 8 min`).
  - `PublicRepoAndNoGit_EndTheLoop_WithOneLine` (`[Theory]`: `PublicRepo "p"` / `NoGit "n"` → one line `"[total-recall] git sync: public-repo: p; the timer is stopped for this process"` / `no-git: n; ...`; `Completion` finishes; `Calls == 1`).
  - `ARetryNotBefore_TenMinutesOut_MakesTheNextWaitTenMinutes_AndAnEarlierOneDoesNotShortenTheInterval` (two cases).
  - `DisposingTheScheduler_WithoutTheRun_EndsTheLoop_AndDisposesTheRunner` (park after 0; after `Parked`, `scheduler.Dispose()` without `run.Dispose()`; `Completion` finishes within the 30 s guard; `FakeRunner.Disposed == 1`; `Calls == 0`; a second `scheduler.Dispose()` leaves `Disposed` at 1).
  - `AThrowingTick_IsLogged_AndTheLoopGoesOn` (first entry throws `InvalidOperationException("boom")`, second `Done`: `Calls == 2`, `errors` contains `boom`).
  - `EveryEnding_WritesAtMostOneLine_AndNothingOnStandardOutput` (the name is the spec's; it asserts exactly one): `Console.SetOut(new StringWriter())` restored in `finally`; a fake queue `Done`, `Cancelled`, `NotJoined "n"`, `FormatTooNew "f"`, `NeedsAuth "a"`, `Skipped "s"`, `Busy "b"`, `Failed("push", "Other", "push Other: m")`, `Refused "r"`, a throw of `InvalidOperationException("boom")`, then `PublicRepo "p"` last (it ends the loop; `NoGit` is covered by `PublicRepoAndNoGit_EndTheLoop_WithOneLine`); await `Completion` (30 s guard). Split `errors` into lines: each expected line (`"[total-recall] git sync: not-joined: n"`, `format-too-new: f`, `needs-auth: a`, `skipped: s`, `busy: b`, `failed: push Other: m`, `refused: r`, `public-repo: p; the timer is stopped for this process`) occurs exactly once; no line starts with `"[total-recall] git sync: done"` or `"[total-recall] git sync: cancelled"`; the lines starting with `"[total-recall] git sync: "` number exactly 8 (the tick log's prefix `[total-recall] git sync timer tick` does not match); `errors` contains `boom`; the swapped standard output is empty at the end.
  - `TwoMachines_AMemoryStoredOnAReachesB_AtBsFirstTick` (`[GitFact]`, like every real-runner test in this task; real runners; `NowRig a`, `b = new NowRig(a.Remote) { Seed = 9 }`; `a.InitAsync()`, `a.Insert("5c4e0001", "Remember the timer test.")`, `a.Now()` done, `b.JoinAsync()`; `using var runner = b.Runner()`; `new GitSyncScheduler(runner, 300, () => clock.Now, clock.Delay, errors)`, park after 1, `OnAdvance = t => b.Rig.Now = t`; `Console.Out` swapped as above): after `Parked`, `b.Has("5c4e0001")`, `errors` empty, standard output empty.
  - `AStoredNetworkError_PausesBsFirstTick_WithNoGitCommand_AndTheTickAfterRunsTheWholeSetup` (`[GitFact]`): as above but no memory; after join, `b.StoreLastError(T + 5 min - 2 min, "fetch", "Network", "down")` with `T = b.Rig.Now` and `clock = new StepClock(T)`; park after 2; `BeforeDelay` at index 1 records `b.Rig.Recorder.Calls.Count`, whether `SyncLock.TryAcquireAsync(b.LockPath, TimeSpan.Zero)` gave a handle (disposed at once), `runner.ConnectionOpen`, and `errors.ToString()`. Assert: the recorded count equals the count before `Start`; the lock was free; `ConnectionOpen` was false; the line was `"[total-recall] git sync: skipped: " + SyncRunner.pausedLine(T + 13 min)`; `Delays[1] == 8 min`; after `Parked`, `Recorder.Calls.Count` grew and `runner.ConnectionOpen` is true.
  In `GitSyncRunnerShutdownTests`:
  - `DisposingTheRun_DuringAPull_CancelsIt_RecordsNothing_AndTheRunnerClosesItsConnection` (`[GitFact]`): A pushes a memory as above; B joins; B's embedder blocks on its first `Embed` (signals `firstEmbed`, then `release.Wait(TimeSpan.FromSeconds(30))`); the scheduler over `b.Runner(env: b.Env(blocking))` with a `StepClock` whose first delay completes; `run.Token.Register(() => release.Set())`; await `firstEmbed`; `await Task.Run(run.Dispose)`; `b.Meta(LastOk)` and `b.Meta(LastError)` unchanged from before `Start`; `run.Completion` is complete; `scheduler.Dispose()`; `runner.ConnectionOpen` false.
  - `DisposingDuringARunThatIgnoresItsToken_LeavesTheConnectionOpen_WithOneLine` (`[GitFact]`): `RunCycle` ignores the token (awaits `release`); `ShutdownImmediately = true`; runner `errors` a `StringWriter`; after the run started, `run.Dispose()` returns, `scheduler.Dispose()` returns, `ConnectionOpen` true, the runner's `errors` is exactly `StillRunningText` and a newline; then release, `await run.Completion`, `runner.Dispose()`, `ConnectionOpen` false.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncScheduler|FullyQualifiedName~GitSyncRunnerShutdown"`. Expected: FAIL (types missing).
- [ ] **Step 3: Implement** `GitSyncScheduler.cs`; `GitSyncRunner` declares `: IGitSyncRunner, IDisposable`.
- [ ] **Step 4: Run** the Step 2 filter, then the Infrastructure dev-loop line. Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync tests/TotalRecall.Infrastructure.Tests/GitSync && git commit -m "Add the git sync timer that runs a full cycle every interval"`.

### Task 11: Composition and boot (D11, D12 isolation)

**Files:**
- Modify: `src/TotalRecall.Server/ServerComposition.cs:58-134` (handles), `:330-355` (`OpenGit`), `:518` (`OpenSqlite` signature), `:663-679` (the exact-mode gate), `:738` (return); `src/TotalRecall.Host/Program.cs:226-261`
- Create: `tests/TotalRecall.Server.Tests/GitSyncSchedulerIsolationTests.cs`
- Test: `tests/TotalRecall.Server.Tests/ServerCompositionGitTests.cs`

**Interfaces:**
- Consumes: Tasks 2, 3, 4, 10.
- Produces:
  - `ServerCompositionHandles`: `public Infrastructure.GitSync.IGitSyncScheduler? GitSync { get; }` and `internal Func<IEmbedder>? GitSyncEmbedderFactory { get; }` (Spec/code note 2) and `internal IEmbedder? GitSyncSharedEmbedder { get; }` (the very `embedder` of `:544` that the handlers get and the factory wraps; null outside git mode), three new trailing constructor parameters `Infrastructure.GitSync.IGitSyncScheduler? gitSync = null, Func<IEmbedder>? gitSyncEmbedderFactory = null, IEmbedder? gitSyncSharedEmbedder = null`; `Dispose()` starts with `try { GitSync?.Dispose(); } catch { /* best-effort */ }`, before the archive pass and `_resource`.
  - `OpenSqlite(..., Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null, string? gitPathVariable = null)`; `OpenGit` passes `gitPathVariable: pathVariable`.
  - Inside the `storageMode == "git"` block, after `gitSyncStatus`:

```csharp
gitSyncEmbedder = () => new NonOwningEmbedder(embedder);
var gitEnv = Infrastructure.GitSync.SyncEnvironmentFactory.CreateReview(
    cfg, null, resolvedDbPath, Path.Combine(ConfigLoader.GetDataDir(), "config.toml"), McpServer.ResolveServerVersion(),
    line => Console.Error.WriteLine("[total-recall] git sync: " + line), gitPathVariable, gitSyncEmbedder, out var gitProbe);
var gitRunner = new Infrastructure.GitSync.GitSyncRunner(gitEnv, new Infrastructure.GitSync.GitSyncRunnerOptions(
    Infrastructure.GitSync.GitSyncRunnerLifetime.LongLived,
    TimeSpan.FromSeconds(Core.SyncRunner.backgroundLockWaitSeconds(gitSettings.SessionStartStallSeconds, gitSettings.SessionStartMaxSeconds)),
    "[total-recall] git sync", OwnedProbe: gitProbe));
gitSync = new Infrastructure.GitSync.GitSyncScheduler(gitRunner, gitSettings.IntervalSeconds);
```

    (`gitSync`, `gitSyncEmbedder` and `gitSyncShared` (set to `embedder` in the block) declared as null before the block and passed to the handles at `:738`; a comment says nothing is opened or run here, the boot-path rule, and only `Program.RunServeAsync` starts the timer.)
  - `Program.RunServeAsync`, after the update-check block: `GitSyncSchedulerRun? gitSync = null; try { gitSync = handles.GitSync?.Start(); } catch { gitSync = null; }` with a comment in the style of the update-check one (started here and nowhere else; `ui`, `dump-catalog` and tests reach the composition too); the `finally` becomes `gitSync?.Dispose(); updateCheck?.Dispose(); handles.Dispose();`; add `using TotalRecall.Infrastructure.GitSync;`.

- [ ] **Step 1: Write the failing tests.**
  In `ServerCompositionGitTests` (`Remote = GitMode + "[git_sync]\nremote = \"git@github.com:o/r.git\"\n"`):
  - `GitMode_BuildsTheTimer_WithoutRunningIt`: `Assert.IsType<GitSyncScheduler>(handles.GitSync)`; `_err.ToString() == ""`; no `sync` directory beside the database (`Path.Combine(_root, "sync")` absent); `var w = handles.GitSyncEmbedderFactory!();` is `NonOwningEmbedder`; `((IDisposable)w).Dispose()`; a second `handles.GitSyncEmbedderFactory!()` answers `Descriptor` equal to `w.Descriptor`, which equals `handles.GitSyncSharedEmbedder!.Descriptor`; `GitSyncSharedEmbedder` is null in the fallback, local and catalog compositions of the next test.
  - `GitMode_TheRunnersEmbedder_ReachesTheCompositionsInstance` (`[BgeModelFact]`, starting with `BgeModel.Require()` as `TranscriptSearchSessionStartAcceptanceTests.cs:108-111` does for a composition that builds its own embedder): `var shared = Assert.IsType<OnnxEmbedder>(handles.GitSyncSharedEmbedder)`; `Assert.False(shared.IsLoaded)` (building the composition loads no model); `var w = handles.GitSyncEmbedderFactory!(); w.Embed("probe");` → `shared.IsLoaded` true (only the composition's own instance can flip its flag, so the wrapper reached that instance, not a second copy); `((IDisposable)w).Dispose();` → `shared.IsLoaded` still true and `shared.Embed("probe")` still answers. Limit: `OpenSqlite` builds its embedder with `EmbedderFactory.CreateFromConfig(cfg.Embedding)` at `:544` and has no injection seam, so no counting fake can be put in; the model-backed `IsLoaded` flip stands in for the count (forwarding to a counted instance is pinned model-free by Task 2's fake).
  - `TheFallbackLocalAndCatalogCompositions_BuildNoTimer`: `NoGitOnThePath_FallsBack`'s setup → `GitSync` null; `[storage] mode = "local"` → null; `ServerComposition.OpenLocalForCatalog(Db("catalog"))` → null.
  - `IntervalZero_BuildsATimerWhoseStartIsNull` (`interval_seconds = 0`: `GitSync` not null; `GitSync.Start()` null).
  `GitSyncSchedulerIsolationTests` (source scans, helpers as `ArchivePassIsolationTests`: `RepoRoot`, `Sources`, `Rel`, `Slice`):
  - `TheTimer_IsStartedOnlyInRunServeAsync`: the files under `src/` containing `GitSync?.Start(` are exactly `src/TotalRecall.Host/Program.cs`, with one match, inside `Slice(program, "private static async Task<int> RunServeAsync()", "private static async Task<int> RunUiAsync(")`.
  - `TheScheduler_IsBuiltOnlyInOpenSqlite`: regex `new\s+(?:[A-Za-z_][\w.]*\.)?GitSyncScheduler\s*\(` matches only in `ServerComposition.cs`, once, inside `Slice(composition, "private static ServerCompositionHandles OpenSqlite(", "/// The per-call context of <c>transcript_search</c>")`.
  - `TheRunner_IsBuiltOnlyThereAndBySyncNow`: the same for `GitSyncRunner`: the sites are exactly that slice (once) and `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs`.
  - `NeitherTheWebUiNorTheCliNamesTheScheduler`: no file under `src/TotalRecall.Web` or `src/TotalRecall.Cli` contains `GitSyncScheduler`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~ServerCompositionGit|FullyQualifiedName~GitSyncSchedulerIsolation"`. Expected: FAIL (compile error: no `GitSync`).
- [ ] **Step 3: Implement** the handles, `OpenSqlite`/`OpenGit` and `Program.cs` changes.
- [ ] **Step 4: Run** the Step 2 filter, the Server dev-loop line (the catalog check unchanged), `--filter "FullyQualifiedName~GitSyncCycleCaller"` on the Infrastructure project, and the release build. Expected: PASS, no new warning. `grep -c GitSyncCycle src/TotalRecall.Server/ServerComposition.cs src/TotalRecall.Host/Program.cs` prints `:0` after each file name.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Server/ServerComposition.cs src/TotalRecall.Host/Program.cs tests/TotalRecall.Server.Tests && git commit -m "Start the git sync timer from the MCP server only"`.

### Task 12: A reduced environment ends `needs-auth` with no prompt (parent "Done when", needs-auth line)

**Files:**
- Create: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerAuthTests.cs`

**Interfaces:**
- Consumes: Tasks 7, 8 (`now.Runner`, `RunAsync(Timer)`), `UnauthorizedServer` (`GitClientNetworkTests.cs:56`), `MarkerFiles`, `Posix.Executable` (as `GitClientNetworkTests.cs:279-303`).
- Produces: a characterisation test of behaviour Tasks 5 to 8 already provide; it changes no production code. If it fails, stop and report: it means the runner or the client misreads an auth failure, which is a spec question.

- [ ] **Step 1: Write the test** `AnHttpRemoteThatAsksForCredentials_EndsNeedsAuth_WithNoPromptNoHeaderAndNoHang` (`[GitShFact]`): `using var server = new UnauthorizedServer(); var url = $"http://127.0.0.1:{server.Port}/x.git";` `using var now = new NowRig();` markers under `now.Rig.GitEnv.Root`; an askpass script `markers.Script("askpass", "echo hostile\n")` made executable; `now.Rig.GitEnv.WriteGitConfig($"[core]\n\taskPass = {askpass}\n")`; `now.SeedJoinedIdentity(url); now.Rig.Mode = "git"; now.Rig.Settings = GuardSettings.For(url);` the reduced overrides: a copy of `now.Rig.GitEnv.EnvironmentOverrides` with `HOME`, `USERPROFILE`, `SSH_AUTH_SOCK` and every `TOTAL_RECALL_*` name in `Environment.GetEnvironmentVariables()` set to null (`GIT_CONFIG_GLOBAL`, `GIT_CONFIG_NOSYSTEM`, `XDG_CONFIG_HOME` kept); `var env = now.Env(); env = env with { Setup = env.Setup with { GitOptions = new GitClientOptions { EnvironmentOverrides = reduced } } };` a `Stopwatch`; `using var runner = now.Runner(env: env); var result = await runner.RunAsync(GitSyncRunKind.Timer, default);`. Assert: elapsed under 20 s; `stateName == "needs-auth"`; the line starts with `"clone Auth: "`; `now.Meta(LastError)` contains `" clone Auth:"`; `server.Requests` not empty and none contains `Authorization:` (ordinal, ignore case); `markers.AssertNoneFired()`; the process environment is not changed by the test.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncRunnerAuth"`. Expected: PASS (on Windows: skipped with "needs a POSIX sh").
- [ ] **Step 3: Run** the Infrastructure dev-loop line. Expected: PASS.
- [ ] **Step 4: Commit** `git add tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerAuthTests.cs && git commit -m "Test that a git sync with no credentials ends needs-auth with no prompt"`.

### Task 13: Documents (D13) and the final checks

**Files:**
- Modify: `AGENTS.md` (lines 12, 19, the WHERE TO LOOK rows 90 to 95 and 97, one new row), `src/TotalRecall.Infrastructure/AGENTS.md` (rows 16, 27, 29 to 33; paragraphs 70, 72, 74, 83, 85; a new paragraph), `src/TotalRecall.Core/AGENTS.md` (a row after `SyncReport.fs`, line 36), `CHANGELOG.md` (line 12 and a new `### Added` bullet), `src/TotalRecall.Infrastructure/GitSync/GitSyncCycle.cs:59-60` (comment only), `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` (line 306 and a new section after the `## 2.` list, before `## 3. MCP progress`)

**Interfaces:**
- Consumes: the names of Tasks 1 to 12.

- [ ] **Step 1: Edit the documents.**
  - `AGENTS.md` line 12 and line 19: replace "nothing syncs automatically yet" with "in `git` mode the MCP server also syncs in the background every `interval_seconds` (`GitSyncScheduler`)". Rows 90, 91, 93 and the others that say the cycle's one caller is `SyncNowService`: "the cycle's one composer is `GitSyncRunner` (behind `sync now` and the MCP server's timer)". Row 97 keeps its files and adds `GitSyncRunner.cs`. New row: `| Git sync runner and timer (one composer for sync now and the MCP server; endings, the ten-minute network pause, the long-lived setup) | src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs, GitSyncScheduler.cs, SyncEnvironmentFactory.cs; src/TotalRecall.Core/SyncRunner.fs; src/TotalRecall.Infrastructure/Embedding/NonOwningEmbedder.cs; wiring in src/TotalRecall.Server/ServerComposition.cs (OpenSqlite) and src/TotalRecall.Host/Program.cs (RunServeAsync) |` (with backticks as the other rows).
  - `src/TotalRecall.Infrastructure/AGENTS.md`: row 16 adds `NonOwningEmbedder`; row 27 adds `GitSyncRunner`, `GitSyncScheduler`, `SyncEnvironmentFactory`; rows 29 to 33 and paragraphs 70, 72 and 74 replace "the cycle's one caller is `SyncNowService`" with the runner; paragraph 83 says `sync review` builds its environment with `SyncSetupFactory.CreateReview` over `SyncEnvironmentFactory`; paragraph 85 says `SyncNowService` renders a one-shot `GitSyncRunner` result. New paragraph "**Git sync runner and scheduler (`GitSync/GitSyncRunner.cs`, `GitSyncScheduler.cs`; rules in `Core/SyncRunner.fs`; #182).**" covering D1 to D6 and D10 in the existing paragraphs' style: the two lifetimes, the cached setup and its retry, the stored `no-git`/`public-repo` endings, the gate and `TryRunAsync`, the lock waits (3 s; `backgroundLockWaitSeconds`), the pause read before setup, `RetryNotBefore`, the scheduler loop and its one line per ending, the shutdown split and the line, the test seams (`RunCycle`, `ConnectionOpen`, `GitSyncSchedulerRun.Token`) and the test files.
  - `src/TotalRecall.Core/AGENTS.md`: `| SyncRunner.fs | TotalRecall.Core.SyncRunner | Git sync runner endings (milestone 2 part 1, #182): RunFacts, RunEnding, endingOf, stateName, lineOf, stopsRunner, parseErrorHead, networkRetryAt, pausedLine, backgroundLockWaitSeconds |` (backticks as its neighbours).
  - `CHANGELOG.md`: delete "Nothing syncs automatically yet." (line 12); add under `### Added`: "**Git sync now runs by itself in the MCP server.** In `git` mode the server runs a full sync in the background every `interval_seconds` (300 by default; 0 turns it off), the first one interval after start. A public repository or a missing git stops it until the next restart, and after a network failure it waits ten minutes. Each sync that does not finish cleanly writes one `[total-recall] git sync:` line to standard error; `sync now` is unchanged."
  - `GitSyncCycle.cs:59-60`: "Its one caller is the git sync runner (`GitSyncRunner`), behind `sync now` and the MCP server's timer." (the rest of the summary unchanged).
  - Criteria file line 306: "- [ ] Given the source tree, when the automated checks run, then exactly one composer runs a sync cycle: `GitSyncRunner`." New section `### 2 part 1. Runner and scheduler (#182)` after the `## 2.` list with one `- [ ]` line per parent Part 1 "Done when" item: `sync now` unchanged (its tests unedited); one composer; one ending name per D5 row; the first timer run one interval after start; `public-repo` and `no-git` stop the timer; ten minutes after a network failure, also after a restart; no timer outside the MCP server; nothing on standard output; shutdown never closes a connection under a live run; `needs-auth` with no `HOME` and no `SSH_AUTH_SOCK`, no prompt, no hang.
- [ ] **Step 2: Run** `dotnet test src/TotalRecall.sln --filter "Category!=Integration"`, `npm run test:shim` and `dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj --configuration Release`. Expected: all PASS (shim tests include `scripts/host-docs.test.js`), no new warning. Then `git diff --quiet 872b497d -- docs/superpowers/specs/2026-12-05-git-sync-runner-and-scheduler-design.md` exits 0.
- [ ] **Step 3: Commit** `git add AGENTS.md CHANGELOG.md src/TotalRecall.Infrastructure/AGENTS.md src/TotalRecall.Core/AGENTS.md src/TotalRecall.Infrastructure/GitSync/GitSyncCycle.cs docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md && git commit -m "Document the git sync runner and the background timer"`.

## Spec test ownership

| Spec Tests clause | Task |
|---|---|
| `sync now` unchanged (`SyncNowServiceTests`, `SyncNowServiceCycleTests`, Cli `SyncCommandTests` unedited) | 5 (and green after every later task) |
| One composer (`GitSyncCycleCallerTests`, planted-name tests) | 5 |
| Core `SyncRunnerTests` (every D5 row, `lineOf`, `stateName`, `stopsRunner`, `refusedEnding` agreement, `parseErrorHead`, `networkRetryAt`, `backgroundLockWaitSeconds`) | 3 |
| `GitSyncRunnerEndingTests`: every `CycleOutcome` and `Failed` kind with control characters; preflight rows (no-git, busy, not-joined, legacy, cancelled) | 6 |
| Stored `no-git` and `public-repo`, the private verdict (strengthened with an unknown one) across a stopped setup, the cached-run `busy` | 7 |
| Timer: `GitSyncSchedulerTests` (fake clock, interval 0, gate skip, paused line, stopping endings, `RetryNotBefore`, second `Start`, real-runner two-machine and paused ticks) | 10 (pause rule itself: 8) |
| No timer outside the MCP server (`ServerCompositionGitTests`, the embedder seam; `ui` by the scan) | 11 |
| Nothing on standard output | 10 |
| Shutdown (`GitSyncRunnerShutdownTests`) | 9 (runner), 10 (through the run handle) |
| The wrapper and the publication (`NonOwningEmbedderTests`, `OnnxEmbedderPublishTests`, the integration race) | 2, 1 |
| Reduced environment, real git, offline (`GitSyncRunnerAuthTests`) | 12 |

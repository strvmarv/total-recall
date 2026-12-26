# Git sync pull-only mode, progress and apply order Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a git sync cycle run as a pull only, report progress, apply removals first, then pins, hot, warm, cold, be held between entries, and keep a running record of arrivals (issue #183, Part 2 of #180).

**Architecture:** Pure rules go in `TotalRecall.Core` (F#: `pushGate`, the git progress parser, the arrivals value and its JSON). `TotalRecall.Infrastructure/GitSync` gets `SyncProgress`, the options the cycle takes, the applier's pre-read, order, hold and arrivals collection, and the runner's mode and `Pacing` property. Nothing a tool or the CLI calls changes.

**Tech Stack:** .NET 10, C#, F# (`--reflectionfree`, NativeAOT), xUnit; real git where a test starts it (`[GitFact]`, run with `TR_GITSYNC_TESTS=1`).

**Spec:** `docs/superpowers/specs/2026-12-18-git-sync-pull-only-progress-apply-order-design.md` (read-only; its decisions D1 to D8 are the requirements). Parent: `docs/superpowers/specs/2026-12-03-git-sync-automatic-sync-design.md`, Part 2.

## Global Constraints

- The approved spec is read-only for the whole run; never edit it.
- **Every existing test passes unedited.** A failing existing test is a finding to report (stop the task, say which test and why), never a test to change (Shared decision 11).
- The cycle's `OnStep` names (`lock`, `identity`, `locks`, `scan`, `fetch`, `apply`, `push`, `record`, ...) are asserted by existing tests: add no step, rename none.
- F# under `src/`: no `sprintf`, `printf` family, `failwithf`, interpolated strings or `%A`; no reflection JSON (use `Utf8JsonWriter` and `JsonDocument`); build the strings by concatenation and `string x`. `NoFormatStringsTests` guards it.
- No new source file may contain the text `GitSyncCycle` outside `GitSyncCycle*.cs` and `GitSyncRunner.cs` (`GitSyncCycleCallerTests` scans comments too). Put new public types in files whose text avoids that word.
- Errors go to standard error with the `[total-recall]` prefix through `ExceptionLogger.LogChain`; nothing here writes to standard output.
- Core tests are Expecto (`testList`/`testCase`, as in `SyncCycleTests.fs`), not xUnit: write a table of cases as a loop inside a `testCase`, and name cases in plain words. Infrastructure tests are xUnit.
- **Progress line prefix (a departure from spec D3, to be listed in the PR):** a progress line's text carries no prefix of its own (for example `fetching 9/20 objects, 1.2 MiB`). The runner chooses the prefix by lifetime: the long-lived (server) runner hands `SyncProgress` the environment's report action unchanged, whose own prefix is `[total-recall] git sync: `; the one-shot (`sync now`) runner wraps it to prepend `[total-recall] sync: `, because `sync now`'s report action prints bare. So both surfaces show `[total-recall]` lines, as the ticket says. Spec D3 wrote `[total-recall] sync: ` into the line itself, which would double the prefix in the server.
- Commit messages: one plain sentence in the repository's style, no `Co-Authored-By` or other AI attribution.
- Run dotnet tests from the worktree with the model files present (`models/bge-small-en-v1.5/model.onnx`, `tokenizer.json`; copy them from `/Users/strvmarv/source/total-recall/models/bge-small-en-v1.5/`, they are git-ignored). Git sync tests that start git need `TR_GITSYNC_TESTS=1`.

## Review Focus

Failure modes the spec implies, each pinned by a test in the task that owns the code:

1. A pull whose records are all unparseable or over the file limit: the pre-read must store the failed outcome and the loop must record the same failures as today (Task 8).
2. A git progress line with absurd numbers, a missing total, a CR-only line or plain garbage: the parser never throws (Task 3).
3. A pacing delegate that never completes while the run is cancelled (shutdown): the pass ends `Cancelled`, it does not hang (Task 7).
4. A stored `git_sync_arrivals` value that is corrupt, oversize or of another version: the pass still succeeds and the next value replaces it (Task 9).
5. A writer on another connection that changes `git_sync_arrivals` between the read and the write: the immediate transaction must not lose either update (Task 9).

---

### Task 1: Baseline

**Files:** none changed.

**Interfaces:** Produces: the fact that the existing applier, pull, cycle, runner and Core tests are green before any change.

- [ ] **Step 1:** In the worktree, copy the model files into `models/bge-small-en-v1.5/` and run `dotnet build src/TotalRecall.sln` (expect success, record the warning count).
- [ ] **Step 2:** Run `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~GitSync&Category!=Integration"` and `dotnet test tests/TotalRecall.Core.Tests`. Expected: 0 failures. Record the pass counts in the task report (they are the baseline for Task 8). Commit nothing.

### Task 2: `SyncCycle.pushGate` (Core)

**Files:**
- Modify: `src/TotalRecall.Core/SyncCycle.fs` (after `pushDecision`, `:70`)
- Test: `tests/TotalRecall.Core.Tests/SyncCycleTests.fs`

**Interfaces:**
- Produces: `SyncCycle.pushGate (pushAllowed: bool) (fetchWentOn: bool) (applyDone: bool) (complete: bool) : PushGate`. `pushDecision` and its test stay unchanged.

- [ ] **Step 1: Failing tests** `pushGate_NotAllowed_SkipsPullOnly_WhateverElse` (all 8 combinations of the other three booleans give `Skip "pull-only"`, including `complete = false`) and `pushGate_Allowed_EqualsPushDecision` (all 8 combinations equal `pushDecision` of the same three).
- [ ] **Step 2:** Run `dotnet test tests/TotalRecall.Core.Tests --filter "FullyQualifiedName~SyncCycle"`. Expected: compile failure, `pushGate` not defined.
- [ ] **Step 3:** Implement `pushGate`: `Skip "pull-only"` when `pushAllowed` is false, else `pushDecision fetchWentOn applyDone complete`.
- [ ] **Step 4:** Rerun. Expected: PASS, and the existing `pushDecision` tests untouched and green.
- [ ] **Step 5:** `git add src/TotalRecall.Core/SyncCycle.fs tests/TotalRecall.Core.Tests/SyncCycleTests.fs && git commit -m "Add the pull-only push gate to the cycle rules (#183)"`.

### Task 3: `SyncGitProgress.parse` (Core)

**Files:**
- Create: `src/TotalRecall.Core/SyncGitProgress.fs` (add to `TotalRecall.Core.fsproj` after `SyncGit.fs`)
- Create: `tests/TotalRecall.Core.Tests/SyncGitProgressTests.fs` (add to the tests fsproj)

**Interfaces:**
- Produces: `module TotalRecall.Core.SyncGitProgress`; `type ProgressLine = { Stage: string; Percent: int option; Done: int64 option; Total: int64 option; Bytes: int64 option; Finished: bool }`; `parse : string -> ProgressLine option`.

- [ ] **Step 1:** Capture real output once: in a scratch directory create a bare repository and a clone with a few hundred small commits, run `git fetch --progress origin 2>&1` from a second clone with a TTY-less stderr and save the lines (they use CR between updates; split on CR and LF). Paste 6 representative lines into the test file as string literals, with a comment saying how they were captured. Include one `remote: ` line and one with a size such as `1.20 MiB | 3.40 MiB/s`.
- [ ] **Step 2: Failing tests** over those literals: `Parse_ReceivingObjects_WithSize` (stage `Receiving objects`, percent, done, total, bytes), `Parse_ResolvingDeltas_Done` (`Finished` true), `Parse_RemotePrefix_IsTolerated`, `Parse_PercentOnly_HasNoCounts`, and the total-function case `Parse_Garbage_NeverThrows` (a loop in one `testCase` over: empty string, whitespace, `Receiving objects: abc%`, `Receiving objects: 99999999999999999999% (1/2)`, a unit it does not know `1.2 ZiB`, a 100 KB random string; each must return `None` or a value, never throw).
- [ ] **Step 3:** Run; expected FAIL (module missing).
- [ ] **Step 4:** Implement `parse` by hand (no regex built from format strings, no `sprintf`): strip `remote: `, split at the first `:`, read `NN%`, `(a/b)`, a size `<number> <unit>` with units `bytes`, `KiB`, `MiB`, `GiB` (case as git prints them), and a trailing `done`. Out-of-range numbers make that field `None`.
- [ ] **Step 5:** Rerun the Core tests, including `NoFormatStringsTests`. Expected PASS.
- [ ] **Step 6:** Commit `Parse git's fetch progress lines (#183)`.

### Task 4: `SyncArrivals` (Core)

**Files:**
- Create: `src/TotalRecall.Core/SyncArrivals.fs` (fsproj: after `SyncIdentity.fs`)
- Create: `tests/TotalRecall.Core.Tests/SyncArrivalsTests.fs`

**Interfaces:**
- Produces: `module TotalRecall.Core.SyncArrivals` with `type Preview = { Id: string; Tier: string; Project: string; Text: string }`, `type Arrivals = { Hot: int; Warm: int; Cold: int; Updated: int; Removed: int; Machines: string list; Previews: Preview list; PreviewsOmitted: int }`; values `empty`, `isEmpty : Arrivals -> bool`; functions `inserted (tier: Tier) (machine: string option) (preview: Preview) (a: Arrivals) : Arrivals`, `updated (machine: string option) (a: Arrivals) : Arrivals`, `removed (a: Arrivals) : Arrivals`, `merge (stored: Arrivals) (pass: Arrivals) : Arrivals` (spec D7 calls this function `add`; the plan's name is `merge`, and the PR notes it), `toJson : Arrivals -> string`, `ofJson : string -> Arrivals` (empty on anything unusable); constants `maxPreviews = 50`, `maxMachines = 8`, `maxMachineChars = 64`, `writeBound = 48 * 1024`, `readCap = 64 * 1024`.

- [ ] **Step 1: Failing tests:** `Inserted_CountsPerTier_AndStopsPreviewsAtFifty` (60 inserts: previews 50, `PreviewsOmitted` 10, counts 60), `Merge_AddsCounts_UnionsMachines_AppendsPreviewsUpToFifty`, `Machines_AreCappedAtEight_EachOneLineOfAtMost64Chars` (a name with a newline and 100 characters), `Json_RoundTrips`, `OfJson_CorruptOversizeOrOtherVersion_IsEmpty` (invalid JSON, 65 KiB, `"v":2`), `ToJson_WithLargeNonAsciiPreviews_StaysUnderTheWriteBound_AndKeepsCounts` (50 previews of 200 CJK characters: output at most 48 KiB, previews dropped from the end and counted in `PreviewsOmitted`, counts intact, `ofJson` reads it back non-empty).
- [ ] **Step 2:** Run; expected FAIL.
- [ ] **Step 3:** Implement with `Utf8JsonWriter` using `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` and `JsonDocument` (field `v` = 1; keys: `hot`, `warm`, `cold`, `updated`, `removed`, `machines`, `previews` of `{id, tier, project, text}`, `previewsOmitted`). No serializer, no reflection.
- [ ] **Step 4:** Rerun the Core suite. Expected PASS.
- [ ] **Step 5:** Commit `Add the arrivals value and its JSON (#183)`.

### Task 5: `SyncProgress` (Infrastructure)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/SyncProgress.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncProgressTests.cs`

**Interfaces:**
- Consumes: `SyncGitProgress.parse`.
- Produces: `public enum SyncPhase { Idle, Lock, Check, Fetch, Apply }`; `public readonly record struct SyncProgressSnapshot(SyncPhase Phase, long Done, long Total, long BytesReceived, DateTimeOffset LastProgressAt)`; `public sealed class SyncProgress(Func<DateTimeOffset> clock, Action<string>? report = null, TimeSpan? minInterval = null)` with `void Begin()`, `void Enter(SyncPhase phase, string stage)`, `void Counted(long done, long total)`, `void Bytes(long received)`, `void FetchLine(string stderrSegment)` (parses and feeds `Counted`/`Bytes`; an unparsable segment still counts as progress), `void End()`, `SyncProgressSnapshot Snapshot()`. Thread-safe (a lock; `Snapshot` never torn).

- [ ] **Step 1: Failing tests** with a fake clock: `Begin_Enter_Counted_Snapshot_ReportsPhaseCountsAndTime`; `Enter_ResetsCounters_AndCountsAsProgress`; `End_ReturnsToIdle`; `Lines_AreRateBounded_FirstOnlyAfterOneInterval_NoClosingLine` (a stage of 1 s prints nothing; of 7 s with updates every 100 ms prints exactly 3 lines at 2, 4 and 6 s; each line is `<stage> <done>/<total>` with no prefix, plus the received size for the fetch stage, per the Global Constraints); `FetchLine_FeedsCountsAndBytes` (a real-shaped `Receiving objects:  45% (9/20), 1.20 MiB | 3.40 MiB/s` sets done 9, total 20, bytes about 1,258,291) and `FetchLine_Garbage_StillAdvancesLastProgressAt_AndNeverThrows`; `Snapshot_UnderConcurrentWriters_IsNeverTorn` (two writer threads, a reader checking `Done <= Total` or `Total == 0`).
- [ ] **Step 2:** Run `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~SyncProgressTests"`. Expected: compile failure.
- [ ] **Step 3:** Implement. `report` is called outside the lock and a throwing `report` is swallowed. Default `minInterval` 2 s. The fetch is one stage for the rate rule: git's sub-stages only change `Done`, `Total` and the bytes.
- [ ] **Step 4:** Rerun. Expected PASS.
- [ ] **Step 5:** Commit `Add the sync progress object (#183)`.

### Task 6: Cycle plumbing: options, pull-only, progress phases, fetch callback

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/CycleRunOptions.cs` (holds `ApplyPacing` and `CycleRunOptions`; the text must not name the cycle class)
- Modify: `GitSyncCycle.cs` (constructor, `RunAsync` at `:128`, lock step `:138`), `GitSyncCycle.Attempt.cs` (`:160-175`), `GitSyncFetcher.cs` (`:48`, `:125`), `GitSyncApplier.cs` (two internal properties)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncCyclePullOnlyTests.cs`

**Interfaces:**
- Consumes: `SyncCycle.pushGate`, `SyncProgress`.
- Produces: `public delegate Task ApplyPacing(CancellationToken ct);` `public sealed record CycleRunOptions(bool PushAllowed = true, ApplyPacing? Pacing = null);` `RunAsync(CancellationToken cancellationToken = default, CycleRunOptions? run = null)`; the cycle constructor gains a trailing `SyncProgress? progress = null`; `GitSyncFetcher(GitClient client, RepoGuard guard, IMetaStore meta, string branch, Action<string>? onFetchStderr = null)` passing it to `FetchAsync(onStderr:)`; `GitSyncApplier` gains `internal ApplyPacing? Pacing { get; set; }` and `internal SyncProgress? Progress { get; set; }` (set by the cycle beside `ConfigureApplier`, used in Tasks 7 to 9).

- [ ] **Step 1: Failing tests** (rigs: `CycleRig`/`PullRig` in `CycleTestSupport.cs`, `PullTestSupport.cs`; real git, `[GitFact]`): `PullOnly_AppliesRemoteChanges_PushesNothing_PushSkippedIsPullOnly_RemoteUnchanged`; `FullCycleAfterPullOnly_PushesTheLocalChange`; `PullOnly_Incomplete_StillReportsPullOnly`; `PullOnly_RecordsLastOk_AsADoneCycleDoes`; `Default_RunAsync_IsUnchanged` (a cycle with no options pushes as today); `Progress_PhasesFollowTheSteps` (a `SyncProgress` passed to the cycle reads `Lock` at the `lock` step, `Check` after it, `Fetch` during the fetch, `Apply` during the apply, and `Idle` after, also after a cancelled run); `Progress_ReadsLock_WhileAnotherHandleHoldsTheLockFile` (hold the lock with `SyncLock.TryAcquireAsync` on `_paths.LockPath`, long `LockWait`, assert `Lock` mid-wait then `Check` once released); `FetchProgress_Callback_ReceivesGitStderr_AndFeedsTheProgress` (real fetch of a repository with a few hundred commits: `Done` equal to `Total` and above 0 at the end and `LastProgressAt` advanced; assert on `BytesReceived` only if the captured lines carried a size, because git prints one only after its throughput timer fires); `NothingNew_RunsNoFetchCommand_AndPrintsNoProgress` (a head equal to `L`: `PullRig.Recorder.Calls` holds no `fetch`, and a fake-clock `SyncProgress` with a report action prints no line); the existing step-list assertions stay green (run `GitSyncCycle*` tests).
- [ ] **Step 2:** Run the new class. Expected: compile failure.
- [ ] **Step 3:** Implement. `RunAsync` ends its progress in a `finally` (`End()`), enters `Lock` where `OnStep("lock")` fires, `Check` once the lock is held, `Fetch` around the fetch, `Apply` for the apply. `RunAsync` calls `progress.Begin()` first and passes the options to `AttemptAsync` as a parameter (or a field of its attempt state). The gate becomes `SyncCycle.pushGate(run?.PushAllowed ?? true, true, true, state.Apply.Complete)`. The cycle builds its fetcher with a callback that calls `progress.FetchLine` (null when no progress). The cycle sets `applier.Pacing` and `applier.Progress` where `ConfigureApplier` is invoked. No `OnStep` name changes.
- [ ] **Step 4:** Run the new class and every `GitSyncCycle*`, `GitSyncFetcher*` and `GitSyncApplier*` test. Expected PASS, 0 edited tests.
- [ ] **Step 5:** Commit `Run the cycle as a pull only and report its progress (#183)`.

### Task 7: The pacing hook in the apply loop

**Files:**
- Modify: `GitSyncApplier.Pull.cs` (top of the loop, `:143-154`)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncApplierPacingTests.cs` (rig: `PullRig` in `PullTestSupport.cs` with `[GitFact]` and the `GitSyncApplierPullTests` structure, records built with `ApplyRig.Rec`; `ApplyRig` itself never calls git and cannot drive `ApplyAsync` over a pulled tree)

**Interfaces:**
- Consumes: `GitSyncApplier.Pacing`.
- Produces: the apply awaits `Pacing(ct)` once per loop iteration, after the `stopped` and cancellation checks and before the id's work; null never waits.

- [ ] **Step 1: Failing tests:** `Pacing_Null_ApplyIsUnchanged`; `Pacing_Holds_NoEntryTouched_UntilReleased_ThenPassFinishes` (a `TaskCompletionSource` delegate; `BeforeTransaction` count stays 0 while held, then all entries apply); `Pacing_HeldThenTokenCancelled_EndsCancelled_RecordsNothingFurther` (no `L`, summary `Complete` false); `Pacing_NeverCompletes_AndTheRunTokenIsCancelled_DoesNotHang` (Review Focus 3: a delegate that ignores its token; wrap in a 5 s timeout); `HeldThenCancelled_ThroughTheCycle_EndsCancelled_RecordsNoLastOkOrLastError` (a `CycleRunOptions(Pacing: ...)` run held at the first entry, then cancelled: the outcome is `Cancelled`, and `git_sync_last_ok` and `git_sync_last_error` are both unchanged); `Pacing_ThrowsOtherException_IsLoggedOncePerPass_AndPassContinues`; `Pacing_ThrowsOperationCanceled_WithTokenNotCancelled_IsLoggedAndPassContinues`; `Pacing_IsCalledForEveryIteration_IncludingOneWithoutATransaction`.
- [ ] **Step 2:** Run; expected FAIL.
- [ ] **Step 3:** Implement. Await `Pacing(ct).WaitAsync(ct)`, so a delegate that ignores its token still ends when the run token is cancelled; that cancellation counts as the existing token check only when the token is cancelled (`everyIdProcessed = false; break`). Any other exception is caught, written once per pass through `ExceptionLogger.LogChain` with the `[total-recall]` prefix, and the pass goes on unheld.
- [ ] **Step 4:** Run the new class plus all `GitSyncApplier*` tests. Expected PASS.
- [ ] **Step 5:** Commit `Hold the apply between entries when asked (#183)`.

### Task 8: Pre-read, apply order and the summary sort

**Files:**
- Modify: `GitSyncApplier.Pull.cs` (after the visit set `:85-93`; the loop; the summary `:356-360`; the `(rejected records)` entry `:332`)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncApplierOrderTests.cs`

**Interfaces:**
- Consumes: `blobs` map, `RecordReader.Parse`, `SyncProgress` (`Enter(Apply, "reading records")`, `Counted`, then `Enter(Apply, "applying entries")` and `Counted` per entry), `pinIds`.
- Produces: `internal long PreReadBoundBytes { get; set; } = 64L * 1024 * 1024` on `GitSyncApplier` (a test seam); the loop visits removed, pin, hot, warm, cold, rest groups, ordinal inside each, the visit list built after `PrepareAliases`; `PrepareAliases` and `PreviewDeletions` keep the ordinal `ids`.

- [ ] **Step 1: Failing tests** (`PullRig` with `[GitFact]`, records built as the existing pull tests do): `Visits_PinsHotWarmCold_ThenTheRest_OrdinalInsideEachGroup` (ids chosen so ordinal order differs from group order; assert the order of transactions through `BeforeTransaction`); `AnIdWithAPinItemAndNoAcceptedRecord_IsVisitedInThePinGroup`; `StickyIncomingRecord_IsInThePinGroup`; `EachBlobIsReadOnce` (count `CatBlob` calls like `RecordReads()` in `GitSyncApplierPullTests`); `PreReadBound_RestIsVisitedOrdinal_ReadInTheLoop_AndApplied` (set `PreReadBoundBytes` small); `FailedBlobRead_IsStoredAndRecordedAsToday` and `UnparseableAndOversizeRecords_AreRecordedAsToday` (Review Focus 1); `CancelledPreReadRead_SkipsTheLoop_LikeACancelledLoopRead`; `NothingNewAndNothingWaiting_ReadsNoBlob`, `NothingNewWithAnEntryWaiting_ReadsItsBlobOnce`; `CutOffPass_ThenResume_SecondPassTransactionsAreTheRemainderInGroupOrder` (assert on transactions and inserts, not visits); `SummaryLists_AreOrderedById_AndRejectedRecordsDeferredStaysLast`; `Progress_CountsEachPreReadBlob_AndEachAppliedEntry`.
- [ ] **Step 2:** Run; expected FAIL.
- [ ] **Step 3:** Implement the pre-read before `PrepareAliases` over the ids of the visit set (`ids`) that have an accepted record and are not scan-skipped, in ordinal order (never over all of `view.Accepted`, which would read blobs for ids that are not visited); `gitCancelled` and `everyIdProcessed` are declared after that point today, so declare them before the pre-read: read each blob once into `blobs` (a failed outcome stored too; a cancelled read stored nowhere and sets `gitCancelled`/`everyIdProcessed = false` and skips the loop), classify by `pinIds` or sticky, then `Placement.Tier`; stop at `PreReadBoundBytes` held (the crossing blob kept). Build the loop's visit list from the groups; stably sort `Failed`, `ColderTier`, `Deleted`, `Held`, `PushDeletions`, `ClosedHeld`, `Notes`, `RepushMarked`, the loop-added tail of `Skipped`, and `Deferred` before the `(rejected records)` entry is appended.
- [ ] **Step 3a (spec amendment 2026-12-25, D6 removed group):** the first part of this task is already committed (57ec78b6) without the removed group, and a failing test for the defect is committed (d6fc160a: `RecordReplacedUnderAHigherId_SameOrigin_DeletesTheOldAndInsertsTheNew`, with its passing lower-id twin). Put a **removed** group ahead of the pin group: every visit-set id with no accepted record, not in `view.Present`, and not `aliases.Excludes(id)`, whether or not it is in `pinIds` or scan-skipped. Build the visit list after `PrepareAliases`; `PrepareAliases` and `PreviewDeletions` keep the ordinal `ids`; the loop's decision per id is unchanged. Tests written on this branch are updated to the new order (no test on origin/main is edited): `Visits_PinsHotWarmCold_ThenTheRest_...` expects the removed id first; `AnIdWithAPinItemAndNoAcceptedRecord_IsVisitedInThePinGroup` becomes a case whose record is rejected but present (pin group) plus a removed id with a pin item (removed group). Add `ARejectedButPresentRecord_IsNotInTheRemovedGroup` if the previous case does not already pin it. A rejected-but-present id never reaches `BeforeEntry` or `BeforeTransaction`: give it an approved held item and record `BeforeEntryStep(id, "close")` into the same list, so its position can be asserted. Also add a case with an alias-ignored or converging id that has a pin item, asserting it comes after the removed id and before hot. Update the now-stale order descriptions (the `ApplyAsync` doc comment, the order test class summary and its "remote deletions, visited after" comment), and commit this step as `Apply removals before arrivals (#183)`.
- [ ] **Step 4:** Run the new class, then **every** `GitSyncApplier*`, `GitSyncCycle*`, `GitSyncFetcher*`, `*Alias*`, `*PinReview*`, `*ConflictReview*` and `TwoMachine*` test with `TR_GITSYNC_TESTS=1`, comparing with the Task 1 baseline. Expected: all pass unedited. If an existing test fails, stop and report it with the reason (a mixed record and no-record visit order is the case the spec names).
- [ ] **Step 5:** Commit `Apply pins first, then hot, warm and cold memories (#183)`.

### Task 9: Arrivals collection and `GitSyncArrivals`

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GitSyncArrivals.cs`
- Modify: `GitSyncApplier.Pull.cs` (`Tally`, the pass `finally`)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncApplierArrivalsTests.cs` (`PullRig`, `[GitFact]`)

**Interfaces:**
- Consumes: `SyncArrivals`, `ReviewService.ShownField` (internal, one-line, 200 chars), the loop's `theirs` for tier, text, project and `written_by`.
- Produces: `public static class GitSyncArrivals { public static SyncArrivals.Arrivals Read(SqliteConnection connection); internal static void Add(SqliteConnection connection, SyncArrivals.Arrivals pass); }` (`Add` is one immediate transaction: read stored, `merge`, write `_meta git_sync_arrivals`).

- [ ] **Step 1: Failing tests:** `TwoPulls_AccumulateCountsMachinesAndPreviews` (counts add; previews stop at 50, `PreviewsOmitted` set); `InsertedColderEntry_CountsAsWarm_StickyIncomingAsHot`; `DeleteResult_CountsOnlyAsRemoved`; `ConvergenceThatChangedTheEntry_CountsAsUpdated`; `Preview_IsOneLine_At200Chars_AndMachineNameSanitised`; `CancelledPassMidWay_RecordsTheEntriesItApplied`; `ThrownPass_StillWritesInTheFinally` (a `BeforeEntryStep` seam that throws after the first entry has applied; the exception propagates and the value for that entry is still written); `NothingNewPull_WritesNoValue`; `CorruptOversizeOrFutureVersionStoredValue_IsReplaced_PassSucceeds` (Review Focus 4); `ConcurrentWriter_IsNeverSilentlyLost` (Review Focus 5: a second connection takes a write lock on the database while the pass's `Add` runs; assert the pass result is unchanged and the failure is logged once, and that after the lock is released a second `Add` merges with the value the other connection wrote, losing neither); `WriteFailure_IsLoggedOnce_AndDoesNotChangeTheResult`.
- [ ] **Step 2:** Run; expected FAIL.
- [ ] **Step 3:** Implement: `ApplyAsync` keeps a per-pass `Arrivals` value built through `SyncArrivals.inserted/updated/removed` from `Tally`; the `finally` calls `GitSyncArrivals.Add` only when the value is not `isEmpty`; a failure is logged through `ExceptionLogger.LogChain` and swallowed.
- [ ] **Step 4:** Run the new class and all `GitSyncApplier*` tests. Expected PASS.
- [ ] **Step 5:** Commit `Record what each pull brought in (#183)`.

### Task 10: Runner mode, `Pacing` property and `Progress`

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncRunner.cs` (`:11`, `:125`, `:152`, `:613-619`, constructor and setup)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncRunnerModeTests.cs`

**Interfaces:**
- Consumes: `CycleRunOptions`, `ApplyPacing`, `SyncProgress`.
- Produces: `public enum GitSyncRunMode { Full, PullOnly }`; `RunAsync(GitSyncRunKind kind, CancellationToken ct, Action<MsSqliteConnection, SyncStatusSource>? afterCycle = null, GitSyncRunMode mode = GitSyncRunMode.Full)`; `TryRunAsync(GitSyncRunKind kind, CancellationToken ct)` unchanged plus `TryRunAsync(GitSyncRunKind kind, GitSyncRunMode mode, CancellationToken ct)`; `public ApplyPacing? Pacing { get; set; }` (thread-safe); `public SyncProgress Progress { get; }` created in the constructor with the environment's clock and `Report`; `internal Func<CancellationToken, CycleRunOptions, Task<CycleOutcome>>? RunCycleWith { get; set; }` taking precedence over `RunCycle`.

- [ ] **Step 1: Failing tests** (existing runner rigs, `RunCycleWith` and a real `CycleRig` through the runner): `PullOnlyMode_PassesPushAllowedFalse_FullPassesTrue`; `TryRunAsync_TwoArgument_StillImplementsTheInterface_AndRunsFull`; `PacingSetAfterATimerRunStarted_HoldsThatRunAtItsNextEntry` (a `GitSyncScheduler`-style `TryRunAsync(Timer, ...)` run, then set `Pacing`; the entry loop blocks; release; the run ends `done`); `Pacing_Null_NeverWaits`; `Progress_ReadableBeforeTheFirstRun_AndIdleAfterACancelledOne`; `Progress_ReportLines_OneShotHasTheTotalRecallSyncPrefix_LongLivedLeavesItToTheReportAction`; the existing `GitSyncRunner*` and `GitSyncScheduler*` tests unedited.
- [ ] **Step 2:** Run; expected FAIL.
- [ ] **Step 3:** Implement: thread `mode` through `RunHoldingGateAsync` and `CycleAsync`; `CycleAsync` passes `new CycleRunOptions(mode == Full, fixedDelegate)` where `fixedDelegate` reads `Pacing` at each call and awaits it when non-null; the progress object is passed to every cycle the runner builds.
- [ ] **Step 4:** Run the new class and every `GitSyncRunner*`, `GitSyncScheduler*`, `SyncNowService*` and `GitSyncCycleCallerTests` test. Expected PASS.
- [ ] **Step 5:** Commit `Let the runner ask for a pull and hold a run (#183)`.

### Task 11: Guides, changelog and criteria

**Files:**
- Modify: `AGENTS.md` (the cycle, applier, runner and progress rows), `src/TotalRecall.Core/AGENTS.md` (`pushGate`, `SyncGitProgress`, `SyncArrivals`), `src/TotalRecall.Infrastructure/AGENTS.md` (the new files and the cycle's step note), `CHANGELOG.md` (one line), `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` (new heading `### 2 part 2. Pull-only mode, progress and apply order (#183)` after Part 1's, one `- [ ] Given ...` line per acceptance criterion of the ticket).

**Interfaces:** Consumes: the names from Tasks 2 to 10.

- [ ] **Step 1:** Write the edits. Keep each guide row to the form the neighbouring rows use; the criteria lines are the 13 ticket criteria in the file's Given/When/Then form, plus one: given a memory removed and added again under a higher id with the same import origin, when a pull applies it, then the old one is deleted and the new one is inserted. The applier guide row says removed, then pins, hot, warm, cold, rest.
- [ ] **Step 2:** Run `node scripts/host-docs.test.js` and `npm run test:shim` (docs checks). Expected PASS.
- [ ] **Step 3:** Commit `Document the pull-only mode, progress and apply order (#183)`.

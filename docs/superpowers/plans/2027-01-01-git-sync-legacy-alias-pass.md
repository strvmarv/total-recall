# Git sync legacy alias pass Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A pair of memories imported from one host file on two machines becomes one memory on every machine.

**Architecture:** A sync cycle that may push removes, after its ordinary push and in a second commit, the record of the higher id of each removable open alias pair, then applies once more. The shipped convergence (`GitSyncApplier.Converge.cs`) does the merge, here and on every other machine.

**Tech Stack:** .NET 10, F# core (`TotalRecall.Core`), C# infrastructure, SQLite, xUnit, real git in tests.

**Spec:** `docs/superpowers/specs/2027-01-01-git-sync-legacy-alias-pass-design.md`

## Global Constraints

- NativeAOT: no `sprintf`/`printf`/interpolated strings/`%A` in F# under `src/`; use concatenation and `string x`.
- No new tool, setting, command, schema migration, repository format change or `catalog.json` change.
- "Removable" is a pure function in `TotalRecall.Core`.
- A record this machine cannot read or prove is never removed: when in doubt, it stays.
- At most 20 records removed per cycle, in id order (ordinal). A pull-only run removes nothing.
- The removal never marks X's row `forgotten` and changes no local memory.
- Tests that start git carry `[GitFact]`/`[GitTheory]` and are run with `TR_GITSYNC_TESTS=1`.
- The spec file is read-only.
- No co-author or other trailer in commit messages.

## Review Focus

- X's row carries a held-back mark (`blocked_reason`, a token or private key): its record is not removed.
- C's record is in the tree but cannot be parsed (newer format, damaged): X's record stays.
- X was edited here but the edit is not yet pushed (pending stamps): not removed in that cycle.
- A group of three (C, X1, X2), also with C's record deleted: no record is removed without a surviving one.
- The removal push is rejected because another machine deleted C in between: nothing is removed, no memory lost.

---

### Task 1: The removable rule

**Files:**
- Modify: `src/TotalRecall.Core/SyncAlias.fs`
- Test: the existing test file of `SyncAlias` in `tests/TotalRecall.Core.Tests/` (find it with `grep -rl "SyncAlias" tests/TotalRecall.Core.Tests`)

**Interfaces:**
- Produces: `SyncAlias.removable : limit: int -> candidates: Candidate list -> string list` (C# sees `FSharpList<SyncAlias.Candidate>` in, `FSharpList<string>` out). `Candidate` is the existing `{ Id; Target: string option; TargetFree: bool }`. The caller passes only ids that meet rule 4 of the spec, with `Target` from the existing `SyncAlias.target` over **all** of the id's open rows.

- [ ] **Step 1: Write the failing tests** (ids `"a" < "b" < "c" < "d"`)

```fsharp
let cand id target free = { Id = id; Target = target; TargetFree = free }
// removes the higher of a pair
removable 20 [ cand "b" (Some "a") true ] = [ "b" ]
// no readable target
removable 20 [ cand "b" None false ] = []
// target not free
removable 20 [ cand "b" (Some "a") false ] = []
// reversed row: target sorts after the id
removable 20 [ cand "a" (Some "b") true ] = []
// a reversed candidate does not displace a lower-target winner
removable 20 [ cand "a" (Some "c") true; cand "d" (Some "c") true ] = [ "d" ]
// one per target: the lowest id
removable 20 [ cand "c" (Some "a") true; cand "b" (Some "a") true ] = [ "b" ]
// limit, ordinal order
removable 2 [ cand "d" (Some "c3") true; cand "b" (Some "a1") true; cand "c" (Some "a2") true ] = [ "b"; "c" ]
removable 0 [ cand "b" (Some "a") true ] = []
```

- [ ] **Step 2:** `dotnet test tests/TotalRecall.Core.Tests` — fails to compile (`removable` not defined).
- [ ] **Step 3:** Implement: drop candidates whose `Target` does not sort before `Id` (`String.CompareOrdinal`), then `(choose rest).Converging` keys, ordinal, `List.truncate limit`.
- [ ] **Step 4:** Same command passes, `NoFormatStringsTests` included.
- [ ] **Step 5:** Commit `feat: decide which duplicate records git sync may remove (#424)`.

---

### Task 2: Finding and removing the records

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GitSyncPusher.Alias.cs`
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncPusher.Plan.cs` (`PlanResult.Planned`), `GitSyncPusher.Finalize.cs`, `GitSyncApplier.Alias.cs` (share the "is free" check)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncPusherAliasTests.cs`

**Interfaces:**
- Consumes: `SyncAlias.removable`, `SyncAlias.target`; `GitSyncAliases.ReadAll/MemoryExists`; `PullTree.ReadAsync(client, head, last, unproven, ct)` and `RecordReader.Parse(bytes, path).Parsed`; `WriteAsync`, `FinalizeAsync`.
- Produces: `internal Task<PushOutcome?> GitSyncPusher.RemoveAliasedAsync(string head, CancellationToken ct)`: null when there is nothing removable (no commit); otherwise `Pushed` (its `Summary.Removed` holds the X ids), `NonFastForward` or `Failed`. `head` is the commit the last synced `L` (`_meta git_sync_last_sha`) names. `internal const int AliasRemovalLimit = 20`.

The facts, per id X that is the `other_id` of at least one `open` row (spec "Behaviour", rules 1 to 5):

- X is a memory here (`GitSyncAliases.MemoryExists`).
- X's `git_sync_entry` row is `active`, has a `BaseJson`, no pending content/sticky/tier stamp, no `pushing_stamps`, no `repush_groups`, no `blocked_reason`.
- X's record is in the tree at `head`, parses, and says what `BaseJson` says.
- No local change is waiting (also one the ordinary push deferred or skipped): live text, project and scope equal the
  base; normalised live tags equal the base tags (tag changes carry no stamp); live sticky and tier equal the **row's**
  scanned `LocalSticky`/`LocalTier` (as `LocalEntryReader.AgreesWithRow` does), not the base's. A move to a colder tier
  or a declined pin is local only and does not block.
- No open or approved `held-delete` item of X, no pin item of X in state `open`, no open apply-failed issue of X.
- `Target` = `SyncAlias.target` over the canonical ids of all X's open rows, with "parses" = accepted at `head` and parsing.
- `TargetFree` = no local memory, no knowledge entry, no sync row, no review item under the target (the applier's `IsFree`; move it to one static helper both use; a check that throws means not free).
- If `SyncAlias.removable` returns an id, it is removed.

`Planned` gains `bool ForgetRemovals = true`; `FinalizeAsync` calls `Forget` only when it is true. The removal plan has no entries, `Removals` = the ids, `ForgetRemovals = false`. Before writing, reset the clone to `head` as the other write paths do.

- [ ] **Step 1: Write the failing tests** on `TwoMachineRig` with `AliasTestSupport.SeedLegacy` (as `AliasCycleTests` does), building the pair **without** full cycles (which, from Task 3 on, would remove and merge): on each rig
`PushRig.PullAsync()` then `PushRig.Push(apply, scan)`, which never runs the removal, in the order A, B, A. Then call `RemoveAliasedAsync` on B (the holder of the higher id):

```csharp
[GitFact] Removes_TheHigherIdsRecord_AndKeepsItsRowActive
// outcome is Pushed, Summary.Removed == [IdB]; remote has IdA's record only;
// B's row IdB: State active, BaseJson not null; B's memories unchanged; L == the new commit
[GitFact] AnEntryMovedToColdAfterItsPush_IsStillRemoved
[GitFact] Nothing_OnTheHolderOfTheLowerId            // A: returns null, no push call
[GitTheory] Nothing_WhenTheOtherIsNotClean
// cases: pending content stamp; a local tag change with no stamp; blocked_reason set; open pin item; held-delete item; apply-failed issue
[GitFact] Nothing_WhenTheCanonicalRecordIsAbsent
[GitFact] Nothing_WhenTheCanonicalRecordDoesNotParse
[GitFact] Nothing_WhenTheCanonicalIsHeldHere          // a memory under IdA inserted on B
[GitFact] Nothing_ThroughAHigherRow_WhenTheLowerTargetIsNotFree   // two open rows for one X
[GitFact] RemovesAtMostTwenty_InIdOrder               // 21 pairs: Removed.Count == 20
[GitFact] ARejectedPush_RemovesNothing                // BeforePush moves the remote: NonFastForward; remote keeps both; L unmoved
```

- [ ] **Step 2:** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter GitSyncPusherAliasTests` — fails to compile.
- [ ] **Step 3:** Implement. Read blobs only for X records and candidate canonical records. A failed blob read means "does not parse".
- [ ] **Step 4:** Same command passes; then `--filter "FullyQualifiedName~GitSyncPusher|FullyQualifiedName~Alias"` passes.
- [ ] **Step 5:** Commit `feat: remove the record of a duplicate memory (#424)`.

---

### Task 3: The step in the cycle

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncCycle.Push.cs`, `GitSyncCycle.Attempt.cs`, `GitSyncApplier.cs` (`ApplySummary`), `GitSyncApplier.Pull.cs` (count convergences)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/AliasPassCycleTests.cs`; update expectations in `AliasCycleTests.cs` where a second cycle now merges

**Interfaces:**
- Consumes: `GitSyncPusher.RemoveAliasedAsync`.
- Produces: `ApplySummary.Merged` (`int`, last record parameter, default 0): convergences that committed in the pass.

Behaviour:

- After an ordinary push that ends `Pushed` or `NothingToPush`, when `Options.PushAllowed`, `Apply.Complete` and `Apply.Proven`, call `RemoveAliasedAsync` with the new `L`.
- `null`: done, as today.
- `Pushed`: run a second apply with a `FetchResult(Head: removal commit, Last: previous head, Proven: true, NothingNew: false)`, built like the first (pacing, progress, `ConfigureApplier`). `Failed` ends the cycle with step apply and `Published.Yes`. Merge the two summaries into `state.Apply`: counts added, lists merged by id (rejected items by key) with the later entry winning, `Failed`, `Deferred` and `NotAttempted` from the second apply alone (it retries them), `Rejected` and `Skipped` taken so that no standing item is counted twice, `Head` from the second, `Complete` and `Proven` both. The removal commit is not added to `PushSummary`; when the ordinary push had nothing to push, the report drops its "nothing to push" line if `Merged > 0` (Task 4).
- `NonFastForward`: retry from the scan through `SyncCycle.nextAfterPush` as the ordinary push does, but when no tries are left the cycle is `Done` (the ordinary push already succeeded).
- `Failed`: `Fail` with step push and its `Published`.
- A retry must not lose what an earlier attempt pushed or merged: keep it in `RunState` and add it to the final summary (`PushSummary` counts of records written and removed added, their id lists united, latest commit; blocked, deferred and skipped from the latest attempt; `Merged` added). When the latest attempt ended before its apply, the summary uses the kept `ApplySummary`.
- Once a push has succeeded in the cycle, a later cancellation ends it as `Done`, and a later failure (second apply, removal, retry) is reported with `Published.Yes` (decision 11 in `GitSyncCycle.Push.cs`).

- [ ] **Step 1: Write the failing tests** (`IdA < IdB`; text "Use bun, not npm."; helpers as in `AliasCycleTests`):

```csharp
[GitTheory] APair_EndsAsOneMemory_UnderTheLowerId(bool lowerOnA)
// after two cycles each: both machines hold [IdA]; remote has one record; no review item
[GitFact] TagsTierAndALocalPin_AreKept
[GitFact] AnEditToTheMergedAwayCopy_BecomesAConflictOnTheSurvivor   // text is IdA's, one conflict item holding the edit
[GitFact] AStopAfterTheRemovalPush_IsFinishedByTheNextCycle         // ConfigureApplier runs for both applies: arm the fault on the second call only; run again: [IdA], no held item
[GitFact] TheCanonicalDeletedAndSyncedFirst_TheOtherStays
// order: B full run (publishes IdB); A full run; B pull-only run (records the row); A deletes IdA and runs; B full run.
// B keeps IdB, no held item
[GitFact] ACanonicalDeletedDuringARejectedRemoval_LosesNothing      // BeforePush on the removal: A deletes and pushes IdA; B keeps its memory
[GitFact] AfterTheRemoval_DeletingTheSurvivor_OnAMachineThatNeverSawIt_DeletesTheOther
[GitFact] TwoHoldersOfTheOther_EndWithOneMemoryEach
[GitTheory] AThirdMachine_EndsWithOneMemory(bool joinsBeforeTheMerge)   // no held item, id IdA
[GitFact] ANewMachineThatReceivesTheHigherIdFirst_EndsUnderTheLowerId
// publish IdB before IdA; IdB's record hot and not pinned, IdA's warm, so IdB is applied first (a pinned record would
// open a new-pin item and rightly block the removal)
[GitFact] AGroupOfThree_EndsAsOne
[GitFact] AGroupOfThree_WithTheCanonicalRecordDeleted_RemovesNoLastRecord
[GitFact] APullOnlyRun_RemovesNothing                                // PushAllowed false
[GitFact] TheSummaryCountsTheMerge                                   // summary.Apply!.Merged == 1
```

- [ ] **Step 2:** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter AliasPassCycleTests` — fails.
- [ ] **Step 3:** Implement. For an attempt that ran no removal, behaviour is exactly as today.
- [ ] **Step 4:** Same command passes; then `--filter "FullyQualifiedName~GitSync|FullyQualifiedName~Alias"` passes. A test in `AliasCycleTests` that asserted a pair stays split after more cycles is updated to the merged result, not deleted. In `AThirdMachine...`, the third machine now removes the record itself in a full run: make its runs after the skip pull-only, or drop the manual `RemoveOnRemote` and assert the merge it performs.
- [ ] **Step 5:** Commit `feat: merge duplicate memories during git sync (#424)`.

---

### Task 4: The report and the documents

**Files:**
- Modify: `src/TotalRecall.Core/SyncReport.fs` (`NowSummary`, `summaryLines`), `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs`, `src/TotalRecall.Cli/Commands/Sync/SyncJson.cs` (`NowCountsJson`), `docs/git-sync.md`, `AGENTS.md` (the git sync alias row and the cycle row of "WHERE TO LOOK")
- Test: the `SyncReport` tests in `tests/TotalRecall.Core.Tests/` and `SyncNowService` tests (update every `NowSummary` construction)

**Interfaces:**
- Consumes: `ApplySummary.Merged`.
- Produces: `NowSummary.Merged: int`.

- [ ] **Step 1: Write the failing tests**

```fsharp
// renderNow with Merged = 2 contains "merged 2 duplicate memories"
// Merged = 1 contains "merged 1 duplicate memory"
// Merged = 0: no line starting with "merged "
// Merged = 1 and PushReport NothingPushed: no "nothing to push" line
// and in the Cli tests: `sync now --json` counts carry "merged": 2
```

- [ ] **Step 2:** `dotnet test tests/TotalRecall.Core.Tests` — fails.
- [ ] **Step 3:** Add the field, the line after the whole `if s.NothingNew ... else` block (a cycle that finishes a stopped merge has nothing new to fetch; one render test sets `NothingNew = true`), `merged: apply?.Merged ?? 0` in `SyncNowService`, and `merged` in `NowCountsJson.Of`. In `docs/git-sync.md`, say in the person's words: duplicates from the same imported file are merged by a sync (not at session start), at most 20 per sync; tags, the warmer tier and the pin are kept; differing texts are asked about; the merged memory has the lower id; deleting it before every machine has merged can delete or keep the other copy as the spec's "Consequences" says. Replace any sentence there or in `AGENTS.md` that says nothing removes an alias record or that the background pass is not built.
- [ ] **Step 4:** `dotnet build src/TotalRecall.sln` with no warnings added; the two test projects' `Sync` tests pass; `npm run test:shim` passes (document checks).
- [ ] **Step 5:** Commit `feat: report merged duplicate memories in sync now (#424)`.

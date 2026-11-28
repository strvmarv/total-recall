# Git sync `sync now`, the `sync` block and the verbs (milestone 1b-iii part 6) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `total-recall sync now` runs one full git sync cycle in the foreground for the real local store and reports it in counts with stable exit codes (0, 1, 2, 3 `deletions-held`, 4 `format-too-new`, 5 `not-joined`); `sync status` and the MCP `status` tool show one `sync` block read by one reader; the `sync` verbs appear in help; `sync review show` prints an item uncut; and a merged or swapped text that the review accepts always gives a record the push accepts.

**Architecture:** Pure Core module `SyncReport` (block record, exit-code reduction, the `sync now` report and the status block lines) plus small Core additions (`SyncSetup.Refusal.NotJoined`/`Cancelled`, `SyncCycle.newerFormatReason` and its recognisers, `SyncIdentity.isNotJoinedReason`). Infrastructure gets a public count-only `GitSyncStatusReader` used by three callers (`sync status` on a read-only connection, `SyncNowService` after the cycle, the MCP `status` handler on the server's connection), the production composition `SyncNowService` (the only caller of `GitSyncCycle`, with a read-only early identity check before anything is created), `ReviewService.Show`, and a record-size check in `SetConflictText` built with the push's own code (`PushPatch.ToPatch` moved out of the pusher unchanged). The CLI adds `NowCommand` with an awaited Ctrl-C scope (`CancelKeyScope`), `sync review show`, and un-hides the verbs.

**Tech Stack:** .NET 10 NativeAOT, C# (Infrastructure, Server, Cli) and F# (Core), xUnit (C# tests) and Expecto (Core tests: a `testList` name must contain the text the `--filter "FullyQualifiedName~..."` uses, e.g. `testList "SyncReport.nowExitCode"`), System.Text.Json source generation, SQLite with sqlite-vec, a bare git repository in tests.

**Spec:** `docs/superpowers/specs/2026-11-28-git-sync-now-and-status-design.md` (APPROVED, read-only; read it first; decisions quoted as "D<n>", owner decisions "O1", "O2"). Parent: `2026-11-21-git-sync-review-secrets-design.md` (Part 6). Umbrella: `2026-11-15-git-sync-design.md`. Cycle: `2026-11-18-git-sync-cycle-design.md`. Store rule: `2026-11-16-git-sync-verbs-design.md`. Format and neighbours: `docs/superpowers/plans/2026-11-27-git-sync-alias-detection.md`, `docs/superpowers/plans/2026-11-24-git-sync-conflict-review.md`.

## Global Constraints

- .NET 10, C# imperative shell + F# functional core; NativeAOT: no reflection serialization (System.Text.Json source-gen contexts only: new DTOs go in `src/TotalRecall.Server/JsonContext.cs`, each with its `[JsonSerializable(typeof(...))]` line); the release build (`dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj --configuration Release`) must show NO new warning (baseline: existing NU1903 plus one xUnit1031 in `SyncSetupPreconditionTests.cs`).
- Nothing in `src/` outside the cycle's and the pusher's own files and the ONE caller `SyncNowService.cs` may name `GitSyncCycle` or `GitSyncPusher` (even in a comment): `GitSyncCycleCallerTests` (today it allows any file whose NAME starts with `GitSyncCycle`/`GitSyncPusher`; it must keep passing at every commit, so Task 7, which adds `SyncNowService`, tightens that test in the same commit). The new helper `PushPatch.cs`, `SyncReport.fs` (an `.fs` file is scanned too), `GitSyncStatusReader.cs`, `NowCommand.cs`, `CancelKeyScope.cs` and the Server code must not name them either (`SyncNowService.cs` names `GitSyncCycle` but never `GitSyncPusher`, so it must not copy D1's "as `GitSyncPusher`'s constructor documents" into a comment).
- The sync verbs stay HIDDEN (`SyncCommandBase.Hidden`, `ReviewCommand.Hidden`) until Task 8; `HiddenCommandTests` must pass at every commit (today it asserts hidden and no user-facing document naming them; Task 8 flips it). Until Task 8 no `.cs` file under `src/` outside `src/TotalRecall.Cli/Commands/Sync/`, `src/TotalRecall.Infrastructure/GitSync/` and `Storage/Schema.cs` may contain the phrase `sync init|join|leave|status|unblock|review` (the regex of `NoUserFacingDocumentNamesTheSyncCommands`), so `StatusHandler.cs`, `JsonContext.cs` and `ServerComposition.cs` comments say "the git sync block", never "sync status"; and `CHANGELOG.md` / `PRIVACY.md` are edited only in Task 9.
- Never `new SqliteStore(dbPath)` for a sync verb (its orphan sweep deletes rows): `SqliteConnection.Open(path, pooling: false)`, `MigrationRunner.RunMigrations`, then a borrowed `new SqliteStore(connection)`, as `ReviewService.RunAsync` and `SyncSetupService.PrepareAsync` do.
- The spec file is read-only: `git diff --quiet 0b3309ad -- docs/superpowers/specs/2026-11-28-git-sync-now-and-status-design.md` exits 0 at every commit. Tests are the verification.
- No change to `GitSyncCycle`'s behaviour, the record format, `SyncMerge.decide`, the schema or the meaning of an existing exit code. The pusher's tests (`GitSyncPusher*Tests`) stay unchanged and green (Task 5 moves `ToPatch` byte-for-byte).
- No AI attribution, co-author or other trailer in any commit message (plain imperative sentences). Implementers never run `git push` or `gh`. Never commit `TestResults` hang dumps.
- Test projects: Core `tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj`; Infrastructure `tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj`; Cli `tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj`; Server `tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj`. The Cli project has no `InternalsVisibleTo`: everything a Cli test calls is `public`.
- Dev loop (each task, the relevant lines; all four at the end of a task that touches several layers): `dotnet test tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj --filter "FullyQualifiedName~Sync"`; `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSync|FullyQualifiedName~ReviewService|FullyQualifiedName~Storage"`; `dotnet test tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj --filter "FullyQualifiedName~Sync|FullyQualifiedName~HiddenCommand"`; `dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~Status"`; the full solution before the end (Task 9). The controller runs the profile verify at Finish, not the tasks. Known flakes in untouched code (rerun once, never "fix"): `Redact_AdversarialInputs_FinishWellUnderASecond`, `SyncSetupLeaveStatusTests.Status_ReadsTheManifestInTheClone_WithNoNetworkCommand`.
- Where a task changes behaviour an existing test pins, it changes that test in the same task and names it in the commit body.

## Review Focus

1. **Exit-code precedence.** A cycle `Done` whose only held deletions are `approved` exits 0, and a refused, failed, busy or cancelled ending exits 1 even with open held deletions (O1). Task 1: `SyncReport.nowExitCode` cases `"Done with only approved held deletions is 0"`, `"a failure with open held deletions is 1"`; Task 7: `AGuardTrippedRemoteDeletion_ExitsThree_AndAfterAcceptAndAnotherSync_ExitsZero`.
2. **A false `not-joined` or a creation before the refusal.** The early identity check must never read an unopenable database as never-joined, and a never-joined machine with a database must get nothing created, migrated or locked; `sync now` after `sync leave` is `wrong-mode` and touches nothing. Task 7: `ADatabaseWithOnlyAWalSidecar_SkipsTheEarlyCheck_AndStillSyncs`, `ANeverJoinedMachineWithADatabase_IsNotJoined_ExitFive_AndCreatesNothing`, `AfterLeave_IsWrongMode_AndCreatesOrLocksNothing`.
3. **Concurrency and cancellation.** A second `sync now` while the lock is held is `busy` (exit 1) and leaves no row; Ctrl-C while the embedder loads is `cancelled`, records nothing and leaves the lock free. Task 7: `ALockHeldByAnotherProcess_IsBusy_ExitOne_AndLeavesNoRow`, `ACancelDuringTheFirstEmbed_IsCancelled_RecordsNothing_AndFreesTheLock`; Task 8: `CancelKeyScopeTests`.
4. **Text from the repository or the config as data.** A `last error` holding control characters, line separators or bidi marks is one sanitised line of at most 500 characters; a remote with embedded credentials is never printed by the CLI, the MCP block or the report. Task 2: `TheLastError_IsSanitisedToOneLine_AndCapped`, `ARemoteWithCredentials_IsShownMasked`; Task 4: `TheSyncBlock_NeverCarriesACredentialOfTheRemote`; Task 7: `ARemoteWithCredentials_IsNeverInTheReportOrTheNotices`.
5. **The reader never fails the caller.** A database without the `git_sync_*` tables, a read error or a throwing reader gives `Unreadable` / `error`, never an exception. Task 2: `ADatabaseWithoutTheSyncTables_IsUnreadable_AndDoesNotThrow`; Task 4: `AThrowingReader_SetsError_AndTheToolSucceeds`; Task 7: `AnUnreadableBlockAfterDone_ExitsZero_WithANote`.
6. **The damaged-clone count and its newest copy.** `-10` is newer than `-9` (numeric, not text order). Task 1: `SyncReport.sidelinedClones` case `"-10 is newer than -9"`; Task 2: `TheSidelinedClones_AreCountedByLabel_AndTheNewestIsNumeric`.
7. **The record size of an accepted text.** A merge of exactly the limit, one made over by `"` escapes, and a swap of a long local loser. Task 5: `AMergedTextAtTheComputedLimit_IsAccepted_AndOneByteOverIsBadMergeText`, `QuoteEscapes_MakeAMergedTextOver_AndItIsBadMergeText`, `ASwapOfALongLocalLoser_OverTheRecordLimit_IsBadMergeText`, `ConflictReviewCycleTests.AMergeAtTheComputedLimit_IsPushedWhole_NotBlockedAsTooLarge`.
8. **Eight losers.** `show` prints all eight uncut and `--loser 8` the oldest. Task 6: `Review_Show_AConflictWithEightLosers_PrintsEveryLoserUncut`, `Review_Show_Loser8_PrintsTheOldestOnly`.
9. **The hot limit on a pulled memory.** The cycle receives `env.HotMaxContentChars`. Task 7: `AHotMemoryOverTheHotLimit_IsPulledIntoWarm_AndReportedAsColder`.

## Spec test ownership

| Spec Tests clause | Task |
|---|---|
| Core: `nowExitCode` every ending and the precedence; `renderNow` per field and dropped zeros; `renderBlock` never/age/unreadable/format/waiting; `newerFormatReason` equals today's text, both recognisers; the five `renderStatus` tests; the new refusal names | 1 (renderStatus: 3) |
| Reader: each count, non-counting states, max attempts, last-ok parse, sanitised capped error, clock kinds, sideline count and newest among `broken`/`partial`/`left`, no tables, a read-only connection | 2 |
| Status: the block replaces the fixed line (`SyncSetupLeaveStatusTests.cs:142`, `:363`, `:371`), still creates nothing | 3 |
| Server: `storage` echoes the option, `sync` null without a reader, every field with one, a throwing reader gives `error`, composition wires the reader in git mode only | 4 |
| Pusher unchanged; merge and swap size (pending unpin, tier move, changed source; just under accepted; one byte over and `"` escapes refused; patch failure `failed`) | 5 |
| CLI `sync review show` (uncut, delimited, `--loser`, `unknown-loser`); a merge at the old cap is `bad-merge-text` (`SyncCommandTests.cs:1437-1450`) | 6 (show), 5 (merge cap CLI test) |
| Service: wal-sidecar skip; two machines; each D1 refusal creates nothing; after leave; busy; newer manifest code 4; damaged clone reported and counted; guard-tripped 3 then 0; cancelled; public check; Caller: D9 and the planted-name check | 7 |
| init/join line names `sync now` (`SyncSetupInitTests:74`, `SyncSetupJoinTests:109`); CLI end to end (init, now, status; extra argument 2); Help (top-level lists `sync`, seven verbs, `NoUserFacingDocumentNamesTheSyncCommands` removed); Cancel scope | 8 |

## Spec/code notes

1. **Where `SyncReport.fs` goes.** After `SyncCycle.fs` in `src/TotalRecall.Core/TotalRecall.Core.fsproj` (it uses `SyncSetup`, `SyncIdentity`, `SyncCycle`); `tests/TotalRecall.Core.Tests/SyncReportTests.fs` after `SyncCycleTests.fs`.
2. **Two new union cases.** `SyncSetup.Refusal` gains `NotJoined` (`not-joined`) and `Cancelled` (`cancelled`), appended after `BadMergeText` and in `refusalName`. `SyncSetup.fs` opens no other Core module, so no case name is shadowed there; `SyncReport.fs` qualifies them (`SyncSetup.Refusal.NotJoined`) because `SyncIdentity.JoinState.NotJoined` and `SyncGit.FailureKind.Cancelled` exist.
3. **The newer-format text has one owner.** `GitSyncFetcher.FullRefusal` (`GitSyncFetcher.cs:238`) builds `$"the repository uses a newer format (version {manifest.NewerVersion}): update total-recall"` (`NewerVersion` is `int`); Task 1 makes it call `SyncCycle.newerFormatReason manifest.NewerVersion`. `SyncSetupService.LeaveStatus.cs:267` ("manifest written by a newer total-recall (format N)") is a different status line and stays.
4. **What the cycle can end with** (`GitSyncCycle.cs:28-52`): `Done(CycleSummary)`, `NotJoined` (no reason), `Refused(Reason, Step)`, `Busy`, `Failed(Step, Kind, Message, Published)`, `Cancelled`. A `Done` push is `PushOutcome.Pushed`, `PushOutcome.NothingToPush`, or null with `CycleSummary.PushSkipped` set (`NotReady` and `NonFastForward` end in `Failed`). `CycleSummary.Fetch` and `.Apply` are nullable.
5. **A cycle `Refused` that is neither not-joined nor newer-format** (host unverified, no manifest, invalid manifest, ...) is reported as `refused: failed: <reason>` (D2 table names `failed`, `busy`, `cancelled` for cycle endings; no free-text parsing to choose another name).
6. **`ReadOnlyDatabase.Open`** (`ReadOnlyDatabase.cs:21`): no file is `(null, null)`; exactly one of `-wal`/`-shm` is `Unknown = PendingWalText`; both present opens `Mode=ReadOnly`; an open error is `Unknown = ex.Message`. `ReadOnlyMeta(connection)` reads `_meta` on any connection (a missing `_meta` table reads null), so the reader uses it on read-write connections too.
7. **`EvaluateIdentityAsync` with no client** (`RepoGuard.cs:69`) reads no manifest (`ManifestRead.NoClone`), so the early check sees `NotConfigured`, `NeverJoined`, `RemoteChanged` and `DataDirectoryMoved`, never `RepositoryReplaced`; the cycle's own check under the lock does that (D2, cycle `Refused(..., "fetch")` with `SyncIdentity.reasonText RepositoryReplaced`).
8. **The status reader's tables.** Migration 18 (`Schema.cs:884-905`): `git_sync_review.kind IN ('new-pin','pin-edit','conflict','held-delete')`, `state IN ('open','unseen','approved','declined','resolved')`; `git_sync_issue.kind IN ('apply-failed','rejected-record','ineligible-id')` with `attempts INTEGER`. A database without `git_sync_entry`, `git_sync_issue` or `git_sync_review` is `Unreadable` with `SyncSetupService.NoSyncStateText` (`internal const`, same assembly).
9. **`StatusFacts` is built positionally in C#** (`SyncSetupService.LeaveStatus.cs:131`): the new last field `Sync: string list` is passed there; `renderStatus` (`SyncSetup.fs:314-349`) replaces its fixed last line with `facts.Sync`.
10. **`StatusResultDto` is positional** (`JsonContext.cs:329-337`); `storage` and `sync` are appended after `BackgroundTasks` (`string Storage = "sqlite"`, `SyncStatusDto? Sync = null`), so the wire order is the parameter order and the three existing construct sites compile. The context's `DefaultIgnoreCondition = Never` (`JsonContext.cs:931`) emits `"sync": null`.
11. **`ToPatch`** is `private static RecordPatch ToPatch(SyncPush.GroupPlan plan, SyncMerge.LocalEntry local, SyncPush.RepushPlan? repush, ParsedRecord baseRecord)` at `GitSyncPusher.Plan.cs:342-387`, called once at `:262`. It moves byte-for-byte to `internal static class PushPatch` (same namespace, its doc comment rewritten so it names neither the pusher nor the cycle: "The patch that writes a group plan and a repush plan: ...").
12. **`ConflictFacts.Base`** is `SyncRecord?` today (`ReviewService.Conflicts.cs:24-26`); it becomes `ParsedRecord? Base`, set from `parsed.Parsed` at `:180`, and every `facts.Base` use that needs the record reads `facts.Base.Record` (`DropBeatenTierStamp` takes a `SyncRecord`).
13. **`TranscriptsCommandBase.WithCancelKey`** (`:355-371`) is synchronous; `KeepProcessOnCancelKey(CancellationTokenSource)` (`:379`) is `public static`. `ConsoleCancelEventArgs` has no public constructor, so `CancelKeyScope` hands the subscriber a `Func<bool>` press callback (returns "keep the process") and adapts it to `Console.CancelKeyPress` only in its default.
14. **Line hints checked:** `SyncCommandBase.cs:21-22` and `ReviewCommand.cs:76-77` (`Hidden => true`); `CliApp.cs:233-238` (sync registrations); `SyncSetupService.Init.cs:157`, `SyncSetupService.Join.cs:90` (the line to replace); `SyncSetupService.cs:193-269` (the preconditions copied by D1 steps 6 to 8: `GitExecutable.TryFind`, `new GitClient(env.Process, executable, paths, env.GitOptions)`, `VersionAsync`, `SyncLock.TryAcquireAsync(paths.LockPath, LockWait, ct)`, `LegacyDatabaseProbe.Check`, `RepoGuard(...)`, `CheckPublicAsync(ct)` returning `PublicCheckResult(Verdict, Notice, FromCache)`); `ServerComposition.cs:139-162` (`BuildRegistry`), `:234` (`StatusHandler`), `:344` (`OpenGit` → `OpenSqlite(..., "git", ...)`), `:309` (fallback `sqlite (git failed)`), `:505` (`OpenSqlite`), `:636`, `:859`, `:1082` (the three `StatusOptions`); `StatusHandler.cs:58-61`, `:89-101`, `:242-250`.

## File Structure

| File | Responsibility | Task |
|---|---|---|
| `src/TotalRecall.Core/SyncReport.fs` (new), `tests/TotalRecall.Core.Tests/SyncReportTests.fs` (new) | The block record and its parsers, the `sync now` facts, exit code, report lines and notes, the status block lines | 1 |
| `src/TotalRecall.Core/SyncSetup.fs`, `SyncCycle.fs`, `SyncIdentity.fs`; `tests/.../SyncSetupTests.fs`, `SyncCycleTests.fs`, `SyncIdentityTests.fs`; `src/TotalRecall.Infrastructure/GitSync/GitSyncFetcher.cs` | New refusals, the newer-format text owner and recognisers, the not-joined recogniser | 1 |
| `src/TotalRecall.Infrastructure/GitSync/GitSyncStatusReader.cs` (new: `SyncStatusSource`, `GitSyncStatusReader`), `tests/.../GitSync/GitSyncStatusReaderTests.cs` (new) | The one count-only reader and the sanitiser | 2 |
| `SyncSetup.fs` (`StatusFacts.Sync`, `renderStatus`), `SyncSetupService.LeaveStatus.cs`, `Cli/Commands/Sync/StatusCommand.cs`; tests `SyncSetupTests.fs`, `SyncSetupLeaveStatusTests.cs`, `SyncCommandTests.cs:180` | `sync status` prints the block | 3 |
| `src/TotalRecall.Server/JsonContext.cs`, `Handlers/StatusHandler.cs`, `ServerComposition.cs`; tests `StatusHandlerTests.cs`, `ServerCompositionGitTests.cs` | MCP `status`: `storage`, `sync` | 4 |
| `src/TotalRecall.Infrastructure/GitSync/PushPatch.cs` (new), `GitSyncPusher.Plan.cs`, `ReviewService.Conflicts.cs`; tests `ReviewServiceConflictTests.cs`, `ConflictReviewCycleTests.cs`, `SyncCommandTests.cs:1437-1450` | D11 merge cap headroom | 5 |
| `ReviewService.List.cs` (`Show`), `Cli/Commands/Sync/ReviewCommand.cs` (`show`); tests `ReviewServiceConflictTests.cs` or `ReviewServiceTests.cs`, `SyncCommandTests.cs` | D10 | 6 |
| `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs` (new), `tests/.../GitSync/SyncNowServiceTests.cs` (new), `tests/.../GitSync/NowTestSupport.cs` (new: `NowRig`), `tests/.../GitSync/GitSyncCycleCallerTests.cs` | D1, D2, D3, D9 | 7 |
| `src/TotalRecall.Cli/Commands/Sync/NowCommand.cs` (new), `CancelKeyScope.cs` (new), `SyncCommandBase.cs`, `ReviewCommand.cs`, `CliApp.cs`, `SyncSetupService.Init.cs`, `SyncSetupService.Join.cs`; tests `HiddenCommandTests.cs`, `Commands/Sync/CancelKeyScopeTests.cs` (new), `SyncCommandTests.cs`, `SyncSetupInitTests.cs`, `SyncSetupJoinTests.cs` | D8, D12, un-hiding | 8 |
| `AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`, `src/TotalRecall.Core/AGENTS.md`, `src/TotalRecall.Server/Handlers/AGENTS.md`, `CHANGELOG.md`, `PRIVACY.md`, `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` | Documentation section of the spec | 9 |

---

### Task 1: Core `SyncReport` and the Core text owners (D2, D3, D4, D5 rendering, D6 lines)

**Files:**
- Create: `src/TotalRecall.Core/SyncReport.fs` (after `SyncCycle.fs` in the fsproj), `tests/TotalRecall.Core.Tests/SyncReportTests.fs` (after `SyncCycleTests.fs`)
- Modify: `src/TotalRecall.Core/SyncSetup.fs:15-94` (two cases), `src/TotalRecall.Core/SyncCycle.fs` (append), `src/TotalRecall.Core/SyncIdentity.fs` (append after `reasonText`), `src/TotalRecall.Infrastructure/GitSync/GitSyncFetcher.cs:238`
- Test: `tests/TotalRecall.Core.Tests/SyncSetupTests.fs:8-30`, `SyncCycleTests.fs`, `SyncIdentityTests.fs`

**Interfaces:**
- Produces:
  - `SyncSetup.Refusal` cases `NotJoined` (doc: "`sync now` (#166): this machine has not joined the configured repository, or has no remote or no database.") and `Cancelled` (doc: "`sync now`: the person stopped the run."); `refusalName` `"not-joined"`, `"cancelled"`.
  - `SyncCycle.newerFormatReason (version: int) : string` = exactly `sprintf "the repository uses a newer format (version %d): update total-recall" version`; `SyncCycle.isNewerFormatReason (reason: string) : bool` (null-safe: starts with `the repository uses a newer format (version `, ends with `): update total-recall`, and the text between is an optional `-` and one or more ASCII digits); `SyncCycle.isNewerFormatError (line: string) : bool` (null-safe: at least 24 characters, the first 24 parse with the exact `okValue` format, followed by ` fetch Refused: ` and a reason that `isNewerFormatReason` accepts).
  - `SyncIdentity.isNotJoinedReason (reason: string) : bool` = the reason equals (ordinal) `reasonText` of one of the five `NotJoinedReason` cases.
  - `module TotalRecall.Core.SyncReport` (module doc: "Git sync, milestone 1b-iii part 6 (#166): the `sync` block that `sync status` and the MCP `status` tool show, and what `sync now` prints and exits with. Pure and total: no I/O, no clock."):

```fsharp
type Block =
    { Remote: string option              // already through SyncSetup.displayRemote
      Branch: string option
      LastSuccess: DateTimeOffset option
      LastError: string option           // sanitised, at most SyncCycle.maxErrorLineChars
      FormatTooNew: bool
      Blocked: int
      Rejected: int
      Ineligible: int
      ApplyFailed: int
      ApplyFailedMaxAttempts: int
      PinsAwaitingReview: int
      Conflicts: int
      HeldDeletions: int                 // held-delete items in `open`
      HeldDeletionsAccepted: int         // held-delete items in `approved`
      ClockWarnings: string list
      SidelinedClones: int
      NewestSidelinedClone: string option
      Unreadable: string option }        // Some reason: the counts are zero and unused

val unreadable : remote: string option -> branch: string option -> reason: string -> Block   // every count 0, lists empty
val parseLastOk : value: string option -> DateTimeOffset option   // exact "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", invariant, UTC; else None
val clockWarningKinds : value: string option -> string list
    // None/empty -> []; "clock: a,b" -> each name that is one of clock-reset, clock-unreadable, far-future, exhausted kept,
    // any other name becomes "unknown"; a text without the "clock: " prefix -> ["unknown"]; distinct, ordinal
val sidelinedClones : cloneName: string -> siblingNames: string list -> int * string option
    // counts names starting with "<cloneName>.broken-"; newest by the 14-digit stamp, then the numeric suffix
    // (no suffix = 1); a name whose rest does not parse counts but sorts lowest
val ageText : now: DateTimeOffset -> at: DateTimeOffset -> string
    // negative: "in the future"; < 60 s: "just now"; < 1 h: "N minute(s) ago"; < 1 d: "N hour(s) ago"; else "N day(s) ago"
    // (whole units, floor; "1 minute ago", "12 minutes ago")
val renderBlock : now: DateTimeOffset -> block: Block -> string list

type NowEnding =
    | Finished
    | NotJoinedEnd of reason: string
    | FormatTooNewEnd of reason: string
    | Stopped of refusal: SyncSetup.Refusal * text: string

/// A cycle `Refused(reason, step)`: a SyncIdentity.isNotJoinedReason reason -> NotJoinedEnd (any step); step "fetch"
/// with a SyncCycle.isNewerFormatReason reason -> FormatTooNewEnd; anything else -> Stopped(Failed, reason).
val refusedEnding : reason: string -> step: string -> NowEnding

type PushReport =
    | PushedCommit of commit: string
    | NothingPushed
    | PushNotRun                         // CycleSummary.PushSkipped set

type NowSummary =
    { Cloned: bool; SidelinedClone: string option
      LocalNew: int; LocalContent: int; LocalTags: int; LocalSticky: int; LocalTier: int; LocalDeleted: int
      NewlyBlocked: int
      NothingNew: bool
      PulledNew: int; PulledUpdated: int; PulledDeleted: int; PulledColder: int
      Held: int; GuardTripped: bool; Proven: bool
      ApplyFailed: int; Rejected: int; PullDeferred: int
      Push: PushReport
      PushedNew: int; PushedChanged: int; PushedRemoved: int
      PushBlocked: int; PushDeferred: int
      Attempts: int }

type NowFacts =
    { Ending: NowEnding
      Summary: NowSummary option         // Some only with Finished
      MayBePublished: bool               // a Failed push whose Published is Yes or Unknown
      Block: Block option }              // read after the cycle; None for a preflight refusal

val nowExitCode : NowFacts -> int
val nowRefusal : NowFacts -> (SyncSetup.Refusal * string) option
val renderNow : NowFacts -> string list   // standard output
val nowNotes : NowFacts -> string list    // standard error, each "note: ..."
```

  Fixed copy (D2, D3, D6):
  - `nowExitCode`: `NotJoinedEnd` 5; `FormatTooNewEnd` 4; `Stopped` 1; `Finished` 3 when `Block` is `Some b` with `b.Unreadable = None` and `b.HeldDeletions > 0`, else 0.
  - `nowRefusal`: `NotJoinedEnd r` → `(NotJoined, r)`; `FormatTooNewEnd r` → `(FormatTooNew, r)`; `Stopped(x, t)` → `(x, t)`; `Finished` → `None`.
  - `renderNow`, in this order, a zero count drops its part (parts joined by `, `), a line with no part left is not printed: `cloned the repository` (`Cloned` and no sideline) or `the local copy of the repository was damaged: moved aside to <path>, nothing deleted; cloned again`; `this machine: <New> new, <Content> text, <Tags> tags, <Sticky> pin, <Tier> tier changes, <Deleted> deleted` or `this machine: no changes`; `held back from the push: <n> newly blocked (a token or private key): total-recall sync status lists them`; `the repository: nothing new` when `NothingNew`, else `pulled: <n> new, <n> updated, <n> deleted, <n> moved to a colder tier`; `<n> deletions held for your answer` plus ` (the delete guard stopped them)` when `GuardTripped`; `the repository's history could not be proven: nothing was deleted` when not `Proven`; `<n> could not be applied and are tried again next sync`; `<n> records were rejected`; `<n> changed while syncing and wait for the next sync`; `pushed <first 12 characters of the commit>: <n> new, <n> changed, <n> removed` (no `:` when every part is zero), `nothing to push`, or `not pushed: the pull is not complete; the next sync pushes`; `<n> not pushed: total-recall sync status lists them`; `<n> changed during the push and wait for the next sync`; `pushed after <n> tries (another machine pushed at the same time)` when `Attempts > 1`; last, on every ending with a readable block, `waiting for you: <n> pins, <n> conflicts, <n> held deletions: total-recall sync review list`.
  - `nowNotes`: `Finished` with readable block and held > 0: `note: deletions-held: <n> deletions wait for your answer: total-recall sync review list`; `MayBePublished`: `note: the commit may have reached the repository; the next sync checks`; `Finished` with `Block = Some b` and `b.Unreadable = Some r`: `note: the waiting counts could not be read: <r>`.
  - `renderBlock now b`: `Unreadable = Some r` → `[ "last sync: unknown (<r>)" ]` alone. Otherwise, in order: `last sync: never` or `last sync: <UTC yyyy-MM-ddTHH:mm:ssZ> (<ageText now at>)`; `last error: none` or `last error: <line>`; `repository format: newer than this build: update total-recall` when `FormatTooNew`; `rejected records: <n>`; `ineligible ids: <n>`; `apply failures: <n>` plus ` (most attempts: <m>)` when `n > 0`; `pins awaiting review: <n>`; `conflicts: <n>`; `held deletions: <n> waiting for you` plus ` (<k> accepted, carried out by the next sync)` when `k > 0`; `clock warnings (ever seen): none` or the kinds joined by `, `; `damaged clones kept: <n>` plus ` (newest: <path>)` when a newest is known; `waiting for you: total-recall sync review list` when pins + conflicts + open held deletions > 0. Remote, branch and the blocked list are not printed (they are above in `sync status`).

- [ ] **Step 1: Write the failing tests.**
  - `SyncSetupTests.fs`: `allRefusals` gains `NotJoined; Cancelled` at the end, the expected names gain `"not-joined"; "cancelled"`.
  - `SyncCycleTests.fs`, `testList "SyncCycle.newerFormat"`: `newerFormatReason 2 = "the repository uses a newer format (version 2): update total-recall"`; `isNewerFormatReason` true for versions 2, 999, -1, false for `""`, null, `"the repository uses a newer format (version x): update total-recall"`, `"the repository has no manifest.json"`; `isNewerFormatError (errorLine (DateTimeOffset(2026,11,28,10,0,0,TimeSpan.Zero)) "fetch" "Refused" (newerFormatReason 3))` true; the same line with step `"identity"`, with kind `"Failed"`, a line shorter than 24 characters, null and a line whose first 24 characters are not an `okValue` are false.
  - `SyncIdentityTests.fs`, `testList "SyncIdentity.isNotJoinedReason"`: true for `reasonText` of each of the five reasons; false for `""`, null, `newerFormatReason 2` and `reasonText NeverJoined + "."`.
  - `SyncReportTests.fs` (ids and paths plain literals; a helper `summary` = every count 0, `Proven = true`, `Push = NothingPushed`, `Attempts = 1`; `block` = `unreadable` fields zeroed with `Unreadable = None`):
    - `testList "SyncReport.nowExitCode"`: Finished with no block → 0; Finished with block held 0 → 0; `"Done with only approved held deletions is 0"` (held 0, accepted 3 → 0); Finished held 3 → 3; Finished with an unreadable block whose `HeldDeletions` is 3 → 0; NotJoinedEnd → 5; FormatTooNewEnd → 4; Stopped Busy/Failed/Cancelled/WrongMode → 1; `"a failure with open held deletions is 1"` (Stopped(Failed, "x") with block held 3 → 1); `nowRefusal` for each ending.
    - `testList "SyncReport.refusedEnding"`: a `reasonText RepositoryReplaced` at step `"fetch"` → `NotJoinedEnd`; at step `"identity"` → `NotJoinedEnd`; `newerFormatReason 2` at `"fetch"` → `FormatTooNewEnd`; at `"identity"` → `Stopped(Failed, _)`; `"host identity could not be determined"` → `Stopped(Failed, "host identity could not be determined")`.
    - `testList "SyncReport.renderNow"`: an all-zero `summary` with `NothingNew = true` → `[ "this machine: no changes"; "the repository: nothing new"; "nothing to push" ]`; `Cloned` → first line `cloned the repository`; a sideline `/d/sync/a/b/repo.broken-20261128094501` → its line; local `New 2, Content 1, Deleted 1` → `this machine: 2 new, 1 text, 1 deleted`; `NewlyBlocked 1` line; pulled `3 new, 1 moved to a colder tier`; `Held 2, GuardTripped` → `2 deletions held for your answer (the delete guard stopped them)`; `Proven = false` line; failed/rejected/deferred lines; `PushedCommit "0123456789abcdef0123"` with `PushedNew 2` → `pushed 0123456789ab: 2 new`; a commit shorter than 12 characters printed whole; `PushNotRun` line; `Attempts 3` line; the waiting line with block pins 1, held 2 → `waiting for you: 1 pins, 2 held deletions: total-recall sync review list`; no waiting line for an unreadable block; `Stopped(Busy, _)` with no summary and no block → `[]`; no line contains a memory text (the facts carry none: assert every line is one of the fixed shapes by prefix).
    - `testList "SyncReport.nowNotes"`: Finished held 4 → `[ "note: deletions-held: 4 deletions wait for your answer: total-recall sync review list" ]`; `MayBePublished` on a Stopped ending → the published note; Finished with unreadable `"disk I/O error"` → `[ "note: the waiting counts could not be read: disk I/O error" ]`; Stopped with unreadable block → `[]`.
    - `testList "SyncReport.renderBlock"`: never (the full list of D6 lines with zeros, exactly); `LastSuccess = 2026-11-28T10:15:02.123Z`, `now` 12 minutes later → first line `last sync: 2026-11-28T10:15:02Z (12 minutes ago)`; age words for 30 s, 1 min, 2 h, 3 d, -5 s; unreadable → `[ "last sync: unknown (no database)" ]`; `FormatTooNew` → the format line right after `last error`; apply failures `2 (most attempts: 3)`; held `3 waiting for you (1 accepted, carried out by the next sync)`; clock `[ "clock-reset"; "far-future" ]` → `clock warnings (ever seen): clock-reset, far-future`; sidelined 2 with newest path → `damaged clones kept: 2 (newest: <path>)`; the waiting line present for conflicts 1 and absent when only `HeldDeletionsAccepted` is above zero; the D6 example (pins 1, conflicts 1, held 3, accepted 1, ineligible 1, apply failures 2/3, sidelined 2) renders exactly the spec's example lines.
    - `testList "SyncReport.parsers"`: `parseLastOk (Some (SyncCycle.okValue t)) = Some t` (millisecond t); `Some "2026-11-28T10:15:02Z"`, `Some "garbage"`, `None` → `None`; `clockWarningKinds`: `None` → `[]`, `Some "clock: far-future,clock-reset"` → `[ "clock-reset"; "far-future" ]`, `Some "clock: bogus,exhausted"` → `[ "exhausted"; "unknown" ]`, `Some "odd"` → `[ "unknown" ]`; `sidelinedClones "repo" [ "repo.broken-20261128094501-9"; "repo.broken-20261128094501-10"; "repo.left-20261128100000"; "repo.partial-20261128100000"; "repo" ]` → `(2, Some "repo.broken-20261128094501-10")` (`"-10 is newer than -9"`); a later stamp without suffix beats an earlier stamp with `-5`; `"repo.broken-x"` counts and sorts lowest; `[]` → `(0, None)`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Core.Tests/TotalRecall.Core.Tests.fsproj --filter "FullyQualifiedName~Sync"`. Expected: FAIL (compile errors: no `SyncReport`, no `NotJoined`, no `newerFormatReason`).
- [ ] **Step 3: Implement** the cases, the three Core functions and `SyncReport` as specified; register `SyncReport.fs` and `SyncReportTests.fs` in the two fsproj files. In `GitSyncFetcher.FullRefusal` replace the interpolated string with `SyncCycle.newerFormatReason(manifest.NewerVersion)`.
- [ ] **Step 4: Run** the step 2 command, then `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncFetcher|FullyQualifiedName~GitSyncCyclePull"` (unchanged, green: same bytes) and the release build. Expected: PASS, no new warning.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Core src/TotalRecall.Infrastructure/GitSync/GitSyncFetcher.cs tests/TotalRecall.Core.Tests && git commit -m "Add the pure git sync report, its exit codes and the newer-format text owner"`.

### Task 2: The status reader (D4 damaged clones, D5)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GitSyncStatusReader.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncStatusReaderTests.cs`

**Interfaces:**
- Consumes: Task 1 (`SyncReport.Block`, `unreadable`, `parseLastOk`, `clockWarningKinds`, `sidelinedClones`, `SyncCycle.isNewerFormatError`, `SyncCycle.maxErrorLineChars`, `SyncSetup.displayRemote`).
- Produces:
  - `public sealed record SyncStatusSource(string? Remote, string? Branch, string? CloneDirectory);`
  - `public static class GitSyncStatusReader` with `public static SyncReport.Block Read(MsSqliteConnection connection, SyncStatusSource source)` and `internal static string Sanitise(string text)` (`ReviewService.ShownText(text, int.MaxValue).Text`, then `\n` and `\t` → space, then cut at `SyncCycle.maxErrorLineChars` UTF-16 units, one fewer when the last kept unit is a high surrogate). Class doc: count-only statements on the given connection, no review text read, no transaction, no lock, no write, nothing created; never throws.
  - `Read`: `Remote` = `source.Remote` through `SyncSetup.displayRemote`; `Branch` as given. In one `try`: if any of `git_sync_entry`, `git_sync_issue`, `git_sync_review` is missing from `sqlite_master` → `SyncReport.unreadable(remote, branch, SyncSetupService.NoSyncStateText)`; `_meta` through `new ReadOnlyMeta(connection)` (`git_sync_last_ok` → `parseLastOk`; `git_sync_last_error` → `Sanitise`, empty → None, `FormatTooNew = SyncCycle.isNewerFormatError(raw line)`; `git_sync_clock_warning` → `clockWarningKinds`); `SELECT count(*) FROM git_sync_entry WHERE state = 'active' AND blocked_reason IS NOT NULL`; `SELECT kind, count(*), max(attempts) FROM git_sync_issue GROUP BY kind` (`rejected-record`, `ineligible-id`, `apply-failed`, max attempts of `apply-failed`); `SELECT kind, state, count(*) FROM git_sync_review GROUP BY kind, state` (pins = `new-pin`+`pin-edit` in `open`/`unseen`; conflicts = `conflict` in `open`/`unseen`; held = `held-delete`/`open`; accepted = `held-delete`/`approved`); sidelines: when `CloneDirectory` is set and its parent exists, `Directory.EnumerateDirectories(parent)` names into `SyncReport.sidelinedClones(Path.GetFileName(clone), names)`, the newest joined back to the parent; a file-system exception there leaves `SidelinedClones = 0` and no newest (the counts stay readable). Any other exception (not `OutOfMemoryException`) → `SyncReport.unreadable(remote, branch, Sanitise(ex.Message))`.

- [ ] **Step 1: Write the failing tests** (`[Fact]`, a migrated database from `SyncDb.CreateMigrated` / `SyncDb.OpenMigrated` in a temporary directory, rows by plain SQL with `PRAGMA ignore_check_constraints` only where a state outside the CHECK is needed, clone directories created under `<root>/sync/x/y/repo`):
  - `EachCount_IsReadFromSeededRows`: 2 active blocked rows, 1 rejected-record, 1 ineligible-id, 2 apply-failed (attempts 1 and 3), a `new-pin` open, a `pin-edit` unseen, a `conflict` open, a `conflict` unseen, 3 `held-delete` open, 1 `held-delete` approved → `Blocked 2, Rejected 1, Ineligible 1, ApplyFailed 2, ApplyFailedMaxAttempts 3, PinsAwaitingReview 2, Conflicts 2, HeldDeletions 3, HeldDeletionsAccepted 1`, `Unreadable` None.
  - `StatesThatDoNotCount_AreLeftOut`: `resolved` conflict, `declined` new-pin, `approved` new-pin and pin-edit, a `forgotten` row with a `blocked_reason`, an active row with none → every count 0.
  - `TheLastOk_IsParsed_AndAnUnparsableOneIsNone` (`SyncCycle.okValue` of a fixed instant; then `"yesterday"`).
  - `TheLastError_IsSanitisedToOneLine_AndCapped`: a stored line holding `\u0007`, `\n`, `\t`, `\u2028`, `\u202E`, `\u2066` and 700 characters → no control, separator or bidi character, no newline, length 500; a line whose 500th unit is a high surrogate is cut at 499.
  - `TheNewerFormatStop_SetsFormatTooNew` (`git_sync_last_error` = `SyncCycle.errorLine(t, "fetch", "Refused", SyncCycle.newerFormatReason(4))` → true; a `fetch Failed` line → false).
  - `TheClockWarning_GivesItsKinds` (`clock: clock-reset,far-future` → both; `odd text` → `["unknown"]`; none → `[]`).
  - `TheSidelinedClones_AreCountedByLabel_AndTheNewestIsNumeric`: directories `repo.broken-20261128094501-9`, `repo.broken-20261128094501-10`, `repo.partial-20261128100000`, `repo.left-20261128100000` and a file `repo.broken-20261128110000` (a file, not a directory) → `SidelinedClones 2`, newest `<parent>/repo.broken-20261128094501-10`; `CloneDirectory` null → 0.
  - `ADatabaseWithoutTheSyncTables_IsUnreadable_AndDoesNotThrow` (a plain database with only `_meta`, `SyncDb.CreatePlain`): `Unreadable = NoSyncStateText`, counts 0, `Remote`/`Branch` still set.
  - `AReadError_IsUnreadable` (the connection disposed before `Read`: `Unreadable` is set, no exception).
  - `OnAReadOnlyConnection_ReadsTheSame_AndWritesNothing` (seed as in the first test, close, `ReadOnlyDatabase.Open`, read: same counts; `SyncDb.Snapshot` of the directory unchanged).
  - `ARemoteWithCredentials_IsShownMasked` (`https://user:tokenSECRET@host/o/r` → `Remote = Some "https://***@host/o/r"`).
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncStatusReader"`. Expected: FAIL (compile errors).
- [ ] **Step 3: Implement** `GitSyncStatusReader.cs` as specified (plain `CreateCommand`, no transaction).
- [ ] **Step 4: Run** the step 2 filter, then the Infrastructure dev-loop line and `--filter "FullyQualifiedName~GitSyncCycleCaller"`. Expected: PASS.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/GitSyncStatusReader.cs tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncStatusReaderTests.cs && git commit -m "Add the count-only git sync status reader"`.

### Task 3: `sync status` prints the block (D6)

**Files:**
- Modify: `src/TotalRecall.Core/SyncSetup.fs:298-349`, `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.LeaveStatus.cs:52-135`, `src/TotalRecall.Cli/Commands/Sync/StatusCommand.cs`
- Test: `tests/TotalRecall.Core.Tests/SyncSetupTests.fs:200-270`, `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncSetupLeaveStatusTests.cs:142`, `:363`, `:371-397`, `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs:180`

**Interfaces:**
- Consumes: Task 1 (`SyncReport.renderBlock`, `SyncReport.unreadable`), Task 2 (`GitSyncStatusReader.Read`, `SyncStatusSource`).
- Produces: `SyncSetup.StatusFacts` gains a last field `Sync: string list`; `renderStatus` returns `... @ blocked @ facts.Sync` (the fixed line is gone; doc updated). `StatusAsync` sets `Sync` to `SyncReport.renderBlock(env.Clock(), block)` where `block` is: a load error → `unreadable(remote, branch, loadError)`; `open.Unknown` → `unreadable(..., open.Unknown)`; no database (`open.Connection` null, no `Unknown`) → `unreadable(..., "no database")`; else `GitSyncStatusReader.Read(connection, new SyncStatusSource(remote, branch, pathsError is null && remote is not null ? paths.CloneDirectory : null))` on the same read-only connection, before it is disposed. `StatusCommand.Description` = `Show this machine's git sync setup and state (read-only): sync status`.

- [ ] **Step 1: Change the tests.**
  - `SyncSetupTests.fs`: base `facts` gains `Sync = [ "last sync: never"; "last error: none" ]`; the label test expects the labels to end `...; "blocked"; "last sync"; "last error" ]` and the last line `"last error: none"`; `blockedSection` becomes the lines from `blocked:` up to, not including, the first line starting `last sync:`; the four last-line assertions become `Expect.equal (List.last lines) "last error: none"`; a new case `"the sync lines follow the blocked section unchanged"` (`Sync = [ "a"; "b" ]` → the last two lines are `a`, `b`).
  - `SyncSetupLeaveStatusTests.cs`: `:142` → `Assert.Equal("last sync: unknown (no database)", result.Lines[^1])`; `:363` → `Assert.Equal("last sync: unknown (config.toml is malformed)", result.Lines[^1])`; `LastSyncLine` is removed and `BlockedSection` returns `lines[start..end]` with `end` the index of the first line starting `last sync:` (asserted ≥ 0). New `[GitFact]`s: `Status_OfAMigratedDatabase_PrintsTheBlock_AfterTheBlockedSection` (lines after `blocked: 0` are exactly `SyncReport.renderBlock` of a never block: `last sync: never`, `last error: none`, `rejected records: 0`, ... `damaged clones kept: 0`); `Status_ShowsTheSeededCounts_AndTheNewestDamagedClone` (`_meta` last ok and a `held-delete` open row, a `repo.broken-...` directory beside `rig.PathsFor(Remote).CloneDirectory`: `held deletions: 1 waiting for you`, `waiting for you: total-recall sync review list`, `damaged clones kept: 1 (newest: ...)`, and `SyncDb.Snapshot(rig.Root)` unchanged); `Status_WithAPendingWal_PrintsLastSyncUnknown` (the existing wal test setup: last line `last sync: unknown (a write-ahead log is pending: start total-recall once)`).
  - `SyncCommandTests.cs:180` → `Assert.Contains("last sync: unknown (no database)", Out);` (see Spec questions 1).
- [ ] **Step 2: Run** the Core dev-loop line and `--filter "FullyQualifiedName~SyncSetupLeaveStatus"`. Expected: FAIL (compile error on `Sync`; the old fixed line).
- [ ] **Step 3: Implement** `StatusFacts.Sync`, `renderStatus`, the block in `StatusAsync` and the description.
- [ ] **Step 4: Run** the Core, Infrastructure and Cli dev-loop lines. Expected: PASS (`HiddenCommandTests` unchanged and green).
- [ ] **Step 5: Commit** `git add src tests && git commit -m "Show the git sync block in sync status"` with a body naming the changed tests (`SyncSetupTests` renderStatus cases, `SyncSetupLeaveStatusTests` 142/363/371, `SyncCommandTests` 180).

### Task 4: MCP `status`: `storage` and `sync` (D7, O2)

**Files:**
- Modify: `src/TotalRecall.Server/JsonContext.cs:329-337` and the `[JsonSerializable]` list near `:991`, `src/TotalRecall.Server/Handlers/StatusHandler.cs`, `src/TotalRecall.Server/ServerComposition.cs` (`BuildRegistry` signature `:139-162` and `:234`, `OpenSqlite` `:505-693`, the three `StatusOptions` at `:636`, `:859`, `:1082`)
- Test: `tests/TotalRecall.Server.Tests/StatusHandlerTests.cs`, `tests/TotalRecall.Server.Tests/ServerCompositionGitTests.cs`

**Interfaces:**
- Consumes: Task 1 (`SyncReport.Block`), Task 2 (`GitSyncStatusReader`, `SyncStatusSource`, `Sanitise` is internal to Infrastructure, so the handler sanitises an exception message with its own one-line rule: control characters to a space, cut at 500).
- Produces:
  - `public sealed record SyncStatusDto(` with `[property: JsonPropertyName(...)]` `remote` (string?), `branch` (string?), `lastSuccess` (string?, `SyncCycle.okValue` of the instant), `lastError` (string?), `formatTooNew` (bool), `blocked`, `rejected`, `ineligible`, `applyFailed`, `applyFailedMaxAttempts`, `pinsAwaitingReview`, `conflicts`, `heldDeletions`, `heldDeletionsAccepted` (int), `clockWarnings` (string[]), `sidelinedClones` (int), `error` (string?)`)` with `[JsonSerializable(typeof(SyncStatusDto))]`; no sideline path.
  - `StatusResultDto` gains `[property: JsonPropertyName("storage")] string Storage = "sqlite"` and `[property: JsonPropertyName("sync")] SyncStatusDto? Sync = null` after `BackgroundTasks`.
  - `StatusOptions(string DbPath, string EmbeddingModel, int EmbeddingDimensions, string StorageMode = "sqlite")`; `OpenSqlite` passes `storageMode`, `OpenPostgres` and `OpenCortex` theirs.
  - `StatusHandler(IStore store, ISessionLifecycle sessionLifecycle, StatusOptions options, SyncBacklogReader? syncBacklog = null, ReindexProgress? reindexProgress = null, Func<SyncReport.Block>? gitSyncStatus = null)`: `Storage = _options.StorageMode`; `Sync` = null without a reader; with one, the block mapped field by field (`Unreadable` → `error`, counts as read); a reader that throws → a DTO with zero counts, empty `clockWarnings`, null remote/branch/lastSuccess/lastError and `error` = the one-line message; the tool never fails.
  - `BuildRegistry(..., Func<SyncReport.Block>? gitSyncStatus = null)` (last parameter) passed to `StatusHandler`. In `OpenSqlite`, only when `storageMode == "git"` (ordinal): `settings = cfg.GitSync` (else `GitSyncSettings.defaults`), `remote = settings.Remote.Value` (OpenGit guarantees it), `branch` = the configured branch or null, `clone = Infrastructure.GitSync.GitSyncPaths.For(resolvedDbPath, remote, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()).CloneDirectory`, `gitSyncStatus = () => GitSyncStatusReader.Read(conn, new SyncStatusSource(remote, branch, clone))`. Comments say "the git sync block", never the CLI phrase (Global Constraints).

- [ ] **Step 1: Write the failing tests.** In `StatusHandlerTests` (a helper `RunAsync` overload taking `Func<SyncReport.Block>?`):
  - `Storage_EchoesTheOption` (`Options()` → `"sqlite"`; `StorageMode: "sqlite (git failed)"` → that string);
  - `Sync_IsLiteralNull_WithoutAReader` (`root.GetProperty("sync").ValueKind == JsonValueKind.Null`);
  - `Sync_CarriesEveryField_WithAReader` (a block with every field distinct and non-zero, `LastSuccess` 2026-11-28T10:15:02.123Z, two clock kinds, a newest sideline path: each JSON property equals its value, `lastSuccess` = `"2026-11-28T10:15:02.123Z"`, no property holds the sideline path, the property names are exactly the D7 list);
  - `AnUnreadableBlock_SetsError` (`Unreadable = Some "no such table"` → `error` = that, counts 0);
  - `AThrowingReader_SetsError_AndTheToolSucceeds` (`() => throw new InvalidOperationException("boom\nsecond line")` → `IsError` false, `error` = `"boom second line"`);
  - `TheSyncBlock_NeverCarriesACredentialOfTheRemote` (a real migrated database and `GitSyncStatusReader.Read` over `https://user:tokenSECRET@host/o/r`: the JSON text has no `tokenSECRET`, `remote` = `https://***@host/o/r`).
  In `ServerCompositionGitTests`: `GitMode_WiresTheSyncBlock_AndTheFallbackDoesNot` (call the `status` tool through `handles.Registry.TryGet("status", ...)` on `Open(GitMode + "[git_sync]\nremote = \"git@github.com:o/r.git\"\n")`: `storage` = `"git"`, `sync` is an object with `remote` = `"git@github.com:o/r.git"`, `branch` = `"main"`, `error` null and `blocked` 0 (the server migrated its database, so the tables exist); `NoGitOnThePath_FallsBack`'s setup → `storage` = `"sqlite (git failed)"`, `sync` null; a local mode → `storage` = `"sqlite"`, `sync` null).
- [ ] **Step 2: Run** the Server dev-loop line and `--filter "FullyQualifiedName~ServerCompositionGit"`. Expected: FAIL (compile errors).
- [ ] **Step 3: Implement** the DTOs, options, handler, `BuildRegistry` parameter and the wiring.
- [ ] **Step 4: Run** the step 2 commands, `dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~DumpCatalog|FullyQualifiedName~ServerComposition"` (the catalog is unchanged: names, descriptions and input schemas only), the Cli `HiddenCommand` filter, and the release build. Expected: PASS, no new warning.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Server tests/TotalRecall.Server.Tests && git commit -m "Add the storage mode and the git sync block to the status tool"`.

### Task 5: Merge cap headroom (D11)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/PushPatch.cs`
- Modify: `src/TotalRecall.Infrastructure/GitSync/GitSyncPusher.Plan.cs:262`, `:336-387`, `src/TotalRecall.Infrastructure/GitSync/ReviewService.Conflicts.cs:18-26`, `:170-207`, `:266-316`
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/ReviewServiceConflictTests.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/ConflictReviewCycleTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs:1437-1450`

**Interfaces:**
- Produces:
  - `internal static class PushPatch { internal static RecordPatch ToPatch(SyncPush.GroupPlan plan, SyncMerge.LocalEntry local, SyncPush.RepushPlan? repush, ParsedRecord baseRecord) }` (Spec/code note 11); `GitSyncPusher.Plan.cs:262` calls `PushPatch.ToPatch(plan, local, repush, info.Base!)` and its private copy is deleted.
  - `ConflictFacts(ConflictItem Item, FSharpList<SyncConflict.Loser> Losers, LocalRead.Present Entry, GitSyncRow? Row, ParsedRecord? Base, string? Text)` (note 12).
  - In `SetConflictText`, after `ApplyText` and the row value `written = ApplyPlanning.DropBeatenTierStamp(ApplyPlanning.WithComparison(row, applied) with { ContentStamp = stamp.Value }, applied.Tier, parsed.Record, appliedColder)` is computed and before `GitSyncRows.Write`:

```csharp
var pending = new SyncMerge.GroupStamps(
    FSharpOption<SyncStamp.Stamp>.Some(stamp.Value), Opt(written.StickyStamp), Opt(written.TierStamp));
var plan = SyncPush.planChanged(parsed.Record, parsed.UnknownSource is not null, applied, pending);
var patched = RecordPatcher.Patch(parsed, PushPatch.ToPatch(plan, applied, null, parsed));
if (patched.Failure != PatchFailure.None || patched.Record is null || patched.Bytes is null)
    return Failed("the record for the chosen text could not be written (" + patched.Failure + "); nothing changed");
if (SyncValidation.checkWritable(patched.Record, patched.Bytes.Length) is { } block && block.Value.IsTooLarge)
    return Refuse(SyncSetup.Refusal.BadMergeText,
        $"the chosen text would make the memory's record {patched.Bytes.Length} bytes, over the 262144-byte limit; nothing changed");
```

  (`Opt` is a local `FSharpOption` helper like `ApplyPlanning`'s private one; `RunAsync` commits only a result with exit code 0, so these returns roll back the stamp and `ApplyText`; other blocks of `checkWritable` are not this check's to judge.) `MaxMergeTextBytes` and the CLI's `MaxTextFileBytes` stay.

- [ ] **Step 1: Write the failing tests.** In `ReviewServiceConflictTests` (items from `Fc4()`; the service clock is fixed, so a refused attempt rolls its stamp back and the next one issues the same stamp; `Overhead(result)` parses `<n>` from the refusal text and returns `n - textBytes`):
  - `AMergedTextAtTheComputedLimit_IsAccepted_AndOneByteOverIsBadMergeText`: merge 262144 `y` → `bad-merge-text`, `NonReview()` and the item unchanged; with `o = Overhead`, merge `262144 - o + 1` `y` → `bad-merge-text` with `262145 bytes` in the text, unchanged; merge `262144 - o` `y` → exit 0 and the entry holds it.
  - `QuoteEscapes_MakeAMergedTextOver_AndItIsBadMergeText` (140000 `"` characters, under the 262144-byte pre-check: `bad-merge-text`, stamp and item unchanged).
  - `ASwapOfALongLocalLoser_OverTheRecordLimit_IsBadMergeText` (a `local` loser of 262000 characters written into the item by `ConflictItems`/plain SQL as `SeedConflicts` does, swapped: `bad-merge-text`, nothing changed).
  - `APendingUnpinATierMoveAndAChangedSource_CountInTheSize` (theory over `unpin`, `tier`, `source`: the state is set on the entry and stamped by a scan before the answer (`ScanRig` scan; the source case sets the entry's source to `claude-code` where the base has none); the probe merge at 262144 `y` reports `n_state`; a merge at `262144 - (n_state - 262144)` is accepted and `n_state` for `source` is larger than the plain `Fc4` probe's `n`).
  - `APatchFailure_IsFailed_AndChangesNothing` (a base whose record is in a colder tier with a pending pin and no tier stamp, so `RecordPatcher.Patch` returns `MissingTierStamp`: `failed`, nothing changed).
  - `ConflictReviewCycleTests.AMergeAtTheComputedLimit_IsPushedWhole_NotBlockedAsTooLarge` (after `BsLaterEditMeetsAs()`, B merges `262144 - o` `y` with `o` found by the probe; `RunB`: the pushed summary's `Blocked` is empty and the record file of `Id` in the remote is exactly 262144 bytes).
  - `SyncCommandTests.Review_Merge_OfExactlyTheLimit_IsReadWhole_AndOneByteMoreIsAUsageError` (`:1437-1450`) becomes `Review_Merge_OfTheOldCap_IsBadMergeText_AndOneByteMoreIsAUsageError`: 262145 bytes → exit 2, database unchanged; 262144 bytes → exit 1, `refused: bad-merge-text:` on standard error, `DatabaseBytes()` unchanged.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~ReviewServiceConflict|FullyQualifiedName~ConflictReviewCycle"` and the Cli `Sync` filter. Expected: FAIL (the old cap accepts these texts).
- [ ] **Step 3: Implement** `PushPatch.cs` (a move: `git diff` shows the method body identical), the pusher call, `ConflictFacts.Base` and the check.
- [ ] **Step 4: Run** the step 2 commands, `--filter "FullyQualifiedName~GitSyncPusher"` (unchanged, green), `--filter "FullyQualifiedName~GitSyncCycleCaller"` and the release build. Expected: PASS.
- [ ] **Step 5: Commit** `git add src tests && git commit -m "Refuse a merged or swapped text whose record the push would block as too large"` with a body naming the renamed CLI test.

### Task 6: `sync review show` (D10)

**Files:**
- Modify: `src/TotalRecall.Infrastructure/GitSync/ReviewService.List.cs:86-136` (`List` over a shared reader; `PinListItem` and `ConflictListItem` take `int cap`), `src/TotalRecall.Cli/Commands/Sync/ReviewCommand.cs` (usage, description, `show`)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/ReviewServiceConflictTests.cs` (service), `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs`

**Interfaces:**
- Produces:
  - `public ReviewListing Show(string entryId)`: the items `List()` gives, restricted to `entryId` (ordinal), built with the cap `int.MaxValue` for every text (`ShownText(text, int.MaxValue)`; every other rule stays; the shown hashes are the same live hashes). `List()` keeps `env.PinnedMaxContentChars`. Shared private `ReviewListing Read(string? onlyId, int cap)`.
  - CLI: usage and description gain `show <id> [--loser <n>]`. `show` parses `<id>` (required) and `--loser <n>` (an integer ≥ 1; else, or an unknown option or an extra argument, usage error exit 2, the value never echoed). Read-only through `RunWithService` (no lock, nothing created). `listing.Failed` → `PrintFailed`. No item → `nothing to review for this id`, exit 0. Without `--loser`: `ItemLines(item)` for each item. With `--loser n`: no `conflict` item → `refused: no-conflict-item: ` + `ReviewService.NoConflictItemText`, exit 1; `n` > the loser count → `refused: unknown-loser: loser <n> does not exist: this review has <count> (1 is the newest)`, exit 1; else the conflict header line of `ConflictLines`, the `loser <n>  <side>  machine <m|->  stamp <s|->` line and that loser's `TextBlock`.

- [ ] **Step 1: Write the failing tests.**
  - Service: `Show_PrintsALoserOverTheCapUncut_WithTheListsHash` (a loser of 2000 characters with pinned cap 500: `List()` cuts it, `Show(Id)` does not, `TextCut` false, `ShownHash` equal to the list's); `Show_StillSanitises` (a loser holding `\u202E`: removed); `Show_OfAnIdWithoutItems_IsEmpty`; `Show_WritesNothing` (a service from `ReviewServices.For(..., syncDirectory: false)`: `SyncDb.Snapshot` of the data directory unchanged and no sync directory created).
  - CLI (`SeedConflicts` with a `Conflict` record whose losers are built in the test): `Review_Show_PrintsALoserOverTheCapUncut_BetweenTheDelimiters` (a 2000-character loser of `x` holding one line `----- end of memory text -----`: printed behind `| ` whole, the delimiter line is a `| ` line, exit 0); `Review_Show_AConflictWithEightLosers_PrintsEveryLoserUncut` (eight losers `l1`..`l8`: `loser 1` .. `loser 8` headers, newest first); `Review_Show_Loser8_PrintsTheOldestOnly` (only `loser 8` and the oldest text, no other loser header); `Review_Show_LoserOutOfRange_IsUnknownLoser_ExitOne` (`--loser 9`); `Review_Show_LoserWithoutAConflict_IsNoConflictItem` (an id with only a held deletion); `Review_Show_OfAnIdWithNothing_SaysSo`; `Review_Show_TheShownHashAnswersKeepSwapAndMerge` (the `shown` of `show` answers `keep` with exit 0); usage cases `["review","show"]`, `["review","show","a","b"]`, `["review","show","a","--loser"]`, `["review","show","a","--loser","0"]`, `["review","show","a","--loser","x"]` added to `ArgumentErrors_ExitTwo_WithUsageOnStandardError`.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~ReviewService"` and the Cli `Sync` filter. Expected: FAIL.
- [ ] **Step 3: Implement** `Show` and the verb.
- [ ] **Step 4: Run** the step 2 commands. Expected: PASS; every existing `ReviewService*` and `Review_*` test green with values unchanged; `HiddenCommandTests` green.
- [ ] **Step 5: Commit** `git add src tests && git commit -m "Add sync review show to print one item uncut"`.

### Task 7: `SyncNowService` and the tightened caller test (D1, D2, D3, D9)

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncNowServiceTests.cs` (`[GitFact]`), `tests/TotalRecall.Infrastructure.Tests/GitSync/NowTestSupport.cs`
- Modify: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncCycleCallerTests.cs`

**Interfaces:**
- Consumes: Task 1 (`SyncReport.*`, `SyncSetup.Refusal.NotJoined`/`Cancelled`), Task 2 (`GitSyncStatusReader.Read`, `Sanitise`, `SyncStatusSource`), `ReviewEnvironment(SyncSetupEnvironment Setup, Func<IEmbedder> Embedder, int HotMaxContentChars, int PinnedMaxContentChars)`, `CycleSettings`, `GitSyncCycle(GitClient, RepoGuard, SqliteStore, IEmbedder, GitSyncPaths, CycleSettings, Func<DateTimeOffset>, Func<long>)`.
- Produces:
  - `public sealed class SyncNowService(ReviewEnvironment env, string? machineLabel = null)` with `public Task<SetupResult> RunAsync(CancellationToken ct = default)` and the test seam `internal Func<MsSqliteConnection, SyncStatusSource, SyncReport.Block> ReadStatus { get; set; } = GitSyncStatusReader.Read;`. Class doc: D1 in short; names `GitSyncCycle`, never the pusher.
  - Steps and texts (each a refusal before anything is created unless noted; a preflight refusal is reduced through `SyncReport` with `Summary = None`, `Block = None`, so the exit code comes from `nowExitCode`):
    1. `env.Setup.LoadError` → `Stopped(Failed, loadError)`.
    2. `env.Setup.EffectiveMode != "git"` (ordinal) → `Stopped(WrongMode, $"sync now runs only in git mode; storage.mode is \"{mode}\": `total-recall sync join <address>` turns it on")`.
    3. no `Settings.Remote` → `NotJoinedEnd(SyncIdentity.reasonText NotConfigured)`; `SyncGit.validateRemote(OperatingSystem.IsWindows(), remote)` error → `Stopped(BadRemote, error)`; no `Settings.Branch` → `Stopped(BadBranch, "the configured git_sync.branch is not a usable branch name")`.
    4. `!File.Exists(env.Setup.DatabasePath)` → `NotJoinedEnd(reasonText NeverJoined)`.
    5. `ReadOnlyDatabase.Open`; `Unknown` set → skip to 6; else, inside `try` (a throw skips to 6), `new RepoGuard(env.Setup.Settings, new ReadOnlyMeta(connection), null, env.Setup.Host, env.Setup.Probe, env.Setup.Clock).EvaluateIdentityAsync(null, ct)`: `Join` `NotJoined r` → `NotJoinedEnd(reasonText r)`; else `HostUnverified` → `Stopped(HostUnverified, "this machine's identity could not be determined, so it could never sync")`. The connection is disposed before step 7.
    6. `GitExecutable.TryFind(env.Setup.PathVariable)` null → `Stopped(NoGit, "git was not found on the PATH: install git 2.28 or newer")`; `paths = GitSyncPaths.For(db, remote, ci)`; `client = new GitClient(env.Setup.Process, executable, paths, env.Setup.GitOptions)`; `VersionAsync(ct)`: a cancelled token → `Stopped(Cancelled, CancelText)`; `GitTooOld` → `Stopped(GitTooOld, "git is older than 2.28: update git")`; `NoGit` → `Stopped(NoGit, "git could not be started: install git 2.28 or newer")`; other → `Stopped(Failed, "git did not report a usable version")`.
    7. `paths.EnsureCreated()`; `SyncLock.TryAcquireAsync(paths.LockPath, 3 s, ct)` (an `OperationCanceledException` → `Stopped(Cancelled, CancelText)`; null → `Stopped(Busy, "another total-recall process is syncing this database: try again in a moment")`); `LegacyDatabaseProbe.Check` → `Stopped(Failed, text)`; `TotalRecall.Infrastructure.Storage.SqliteConnection.Open(db, pooling: false)`, `MigrationRunner.RunMigrations`, borrowed `new SqliteStore(connection)`, `guard = new RepoGuard(env.Setup.Settings, store, client, env.Setup.Host, env.Setup.Probe, env.Setup.Clock)`.
    8. `pub = await guard.CheckPublicAsync(ct)`; `pub.Notice` → `env.Setup.Report`; `pub.Verdict.IsPublic` → `Stopped(PublicRepo, "this repository is public: memories must not be synced to a public repository. Make it private, or use another one")`.
    9. the lock handle disposed; `env.Setup.Report($"syncing with {SyncSetup.displayRemote(remote)} (branch {branch})...")`; `embedder = env.Embedder()` (a throw → `Stopped(Failed, "the embedder could not be created: " + Sanitise(ex.Message))`, nothing runs); `new GitSyncCycle(client, guard, store, embedder, paths, new CycleSettings(remote, branch, machineLabel ?? Environment.MachineName, env.HotMaxContentChars, TimeSpan.FromSeconds(3), env.Setup.Settings.DeleteGuardPercent), env.Setup.Clock, () => env.Setup.Clock().ToUnixTimeMilliseconds()).RunAsync(ct)`.
    10. `block = ReadStatus(connection, new SyncStatusSource(remote, branch, paths.CloneDirectory))`; the ending: `Done` → `Finished` with `Summary` mapped from `CycleSummary` (Fetch null → `NothingNew = false`; Apply null → zeros and `Proven = true`; `Push` `Pushed` → `PushedCommit(summary.Commit ?? "")` and its counts, `NothingToPush` → `NothingPushed` with its blocked/deferred counts, null → `PushNotRun`; `LocalDeleted = Scan.LocalDeletions.Count`, `NewlyBlocked = Scan.Blocked.Count`, `Held = Apply.Held.Count`, `GuardTripped = Apply.GuardTripped.Count > 0`); `NotJoined` → `NotJoinedEnd(reasonText NeverJoined)`; `Refused(r, s)` → `SyncReport.refusedEnding(Sanitise(r), s)`; `Busy` → `Stopped(Busy, <step 7 text>)`; `Failed(step, kind, msg, pub)` → `Stopped(Failed, Sanitise($"{step} {kind}: {msg}"))` and `MayBePublished = pub.IsYes || pub.IsUnknown`; `Cancelled` → `Stopped(Cancelled, CancelText)`. `CancelText` = `the sync was stopped; nothing was recorded and the next sync starts over`. Result: `new SetupResult(SyncReport.nowExitCode(facts), refusal?.Item1, refusal?.Item2, SyncReport.renderNow(facts), SyncReport.nowNotes(facts))`. The embedder (`as IDisposable`) and the connection are disposed in `finally`.
    An `OperationCanceledException` before the cycle runs (the lock wait, `VersionAsync`, the public check) → `Stopped(Cancelled, CancelText)`, nothing recorded. Any other exception → `ExceptionLogger.LogChain(Console.Error, $"sync now ({phase})", ex)` and `Stopped(Failed, $"{phase}: {ex.Message}")`.
  - Test support `NowRig : IDisposable` (`NowTestSupport.cs`): wraps a `SetupRig` (`Seed` settable so two machines get different machine ids) over a shared `BareRemote`; `Task InitAsync()` / `Task JoinAsync()` (through `rig.Service()`, then `rig.Mode = "git"`, `rig.Settings = GuardSettings.For(remote.Url)`); `ReviewEnvironment Env(IEmbedder? embedder = null, int hotMax = 0)` (`new ReviewEnvironment(rig.Env(), () => embedder ?? new FakeEmbedder(), hotMax, 500)`); `Task<SetupResult> Now(CancellationToken ct = default, Action<SyncNowService>? configure = null)`; `void Insert(string id, string text, Tier? tier = null)` (borrowed store over `SyncDb.OpenMigrated`); `bool Has(string id)`; `string? Meta(string key)`; `string ClonePath`; `void CorruptClone()` (as `CycleRig.CorruptClone` on `ClonePath`); `void ReplaceManifestOnRemote(byte[] bytes)` (a scratch clone under the rig root: `git clone <url>`, write `manifest.json`, commit, `git push origin HEAD:main`, through `rig.GitEnv.RunGit`); `void SeedJoinedIdentity(string remote)` (the four `_meta` keys as `PullRig.SeedIdentity` does, host = `rig.Host.Fingerprint`, without a network call).
  - `GitSyncCycleCallerTests`: `CycleFiles` = the four `src/TotalRecall.Infrastructure/GitSync/GitSyncCycle{,.Attempt,.Clone,.Push}.cs`; `CycleCaller` = `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs`; `PusherFiles` = the five `GitSyncPusher{,.Finalize,.Plan,.Prepare,.Write}.cs` plus `GitSyncCycle.Push.cs`; a pure `internal static List<string> Offenders(IEnumerable<(string Relative, string Text)> files, string word, IReadOnlySet<string> allowed)`.

- [ ] **Step 1: Write the failing tests.** `GitSyncCycleCallerTests`: `NothingOutsideTheCycleAndItsOneCallerNamesTheCycle` (no offenders with `allowed = CycleFiles ∪ {CycleCaller}`; every listed file exists; `CycleCaller`'s text contains `GitSyncCycle`; the set of non-cycle files naming it equals `{CycleCaller}`); `NothingButThePushersFilesAndTheCyclePushNamesThePusher` (allowed `PusherFiles`; each exists; `GitSyncCycle.Push.cs` names it); `TheMatcher_FindsAPlantedName` (in-memory files `src/.../GitSyncCycleFactory.cs` naming `GitSyncCycle` and `src/.../Other.cs` without it → `["src/.../GitSyncCycleFactory.cs"]`). `SyncNowServiceTests` (each asserts exit code, refusal name and text where relevant, and never `tokenSECRET`):
  - `TwoMachines_PushAndPullThroughSyncNow` (A init, insert `m1`; B join (`Seed = 9`), insert `m2`; A now → 0, a line `pushed ...: 1 new`; B now → 0, `pulled: 1 new`, `pushed`; A now → `pulled: 1 new`; both `Has` both ids, no duplicate; the start line in `Reported` is `syncing with <url> (branch main)...`);
  - `ADatabaseWithOnlyAWalSidecar_SkipsTheEarlyCheck_AndStillSyncs` (after init and one sync, an empty `<db>-wal` file is written: exit 0, never `not-joined`);
  - `ANeverJoinedMachineWithADatabase_IsNotJoined_ExitFive_AndCreatesNothing` (`SyncDb.CreateMigrated`, mode git, a remote configured: 5, `refused` `not-joined` with `reasonText NeverJoined`, `SyncDb.Snapshot(root)` unchanged, no sync directory);
  - `EachEarlyRefusal_CreatesNothing` (theory: load error → `failed` 1; mode `local` → `wrong-mode` 1; no remote → `not-joined` 5 with the `NotConfigured` text; remote `"-x"` (`validateRemote` refuses; the settings are built with the positional `Core.Config.GitSyncConfig` constructor as `SyncSetupService.PrepareAsync` builds `guardSettings`, because `GuardSettings.For` normalises an unusable remote away) → `bad-remote` 1; no database → `not-joined` 5; a copied data directory (stored host differs) → `not-joined` 5 with `DataDirectoryMoved`; a changed remote → 5 with `RemoteChanged`; host unverified (`SeedJoinedIdentity`, then `MachineIdKind.Failed`, so the host check is skipped and the join state is `Joined`) → `host-unverified` 1; `PathVariable` with no git → `no-git` 1: each with `rig.AssertNothingCreated()` or a snapshot equal to before where the database or sync directory existed);
  - `AfterLeave_IsWrongMode_AndCreatesOrLocksNothing` (init, sync, `LeaveAsync`, `rig.Mode = "local"`: 1, `wrong-mode`, snapshot unchanged);
  - `ALockHeldByAnotherProcess_IsBusy_ExitOne_AndLeavesNoRow` (init, a memory inserted, the lock held by `SyncLock.TryAcquireAsync`: 1, `busy`, no `git_sync_entry` row for the memory, `git_sync_last_error` absent);
  - `ANewerManifest_ExitsFour_AndChangesNothing` (init, sync, `ReplaceManifestOnRemote(PullRig.ManifestBytes(format: "total-recall/v999"))`, a local edit: 4, `refused: format-too-new` with `update total-recall`; the entries and remote head unchanged, `git_sync_last_ok` unchanged; the reader's block `FormatTooNew` true; status lines contain `repository format: newer than this build: update total-recall`);
  - `ARecreatedRepository_IsNotJoined_ExitFive` (`ReplaceManifestOnRemote(PullRig.ManifestBytes(repoId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"))`: 5 with `reasonText RepositoryReplaced`);
  - `ADamagedClone_IsMovedAside_ClonedAgain_ReportedAndCounted` (`CorruptClone`: 0, the damaged line with the moved path, the directory exists with its content, `NowRig` entries all present, the block (`ReadStatus` default) has `SidelinedClones 1`);
  - `AGuardTrippedRemoteDeletion_ExitsThree_AndAfterAcceptAndAnotherSync_ExitsZero` (A and B with 11 synced memories, B deletes all 11 and syncs, A now → 3, note `note: deletions-held: 11 deletions wait for your answer: total-recall sync review list`, line `11 deletions held for your answer (the delete guard stopped them)`; every id accepted through `ReviewServices`-style `ReviewService.AcceptAsync(id, null)` over A's environment; A now → 0);
  - `ACancelledToken_IsCancelled_AndRecordsNothing` (a cancelled token: 1, `cancelled`, the D12 text, `_meta` last ok/error unchanged);
  - `ACancelDuringTheFirstEmbed_IsCancelled_RecordsNothing_AndFreesTheLock` (B pulls with an embedder that cancels the token source on its first `Embed`: 1, `cancelled`, last ok/error unchanged, a following `Now()` is not `busy`);
  - `APublicGitHubRepository_IsRefusedBeforeAnyCycle` (`SeedJoinedIdentity("git@github.com:o/r.git")`, the sync directory created, `Probe = new StubProbe(() => 200)`: 1, `public-repo`, no `git` command other than `--version` in `rig.Recorder.Argvs`);
  - `AnEmbedderFactoryThatThrows_IsFailed_AndNothingRuns` (`Embedder = () => throw new InvalidOperationException("no endpoint")`: 1, `refused: failed: the embedder could not be created: no endpoint`, no row stamped);
  - `AnUnreadableBlockAfterDone_ExitsZero_WithANote` (the guard-tripped setup with `configure: s => s.ReadStatus = (_, _) => SyncReport.unreadable(null, null, "disk I/O error")`: 0, note `note: the waiting counts could not be read: disk I/O error`);
  - `AHotMemoryOverTheHotLimit_IsPulledIntoWarm_AndReportedAsColder` (A pushes a hot memory of 80 characters; B now with `hotMax: 50`: the entry is warm, line `pulled: 1 new, 1 moved to a colder tier`);
  - `ARemoteWithCredentials_IsNeverInTheReportOrTheNotices` (remote `https://user:tokenSECRET@127.0.0.1:1/o/r` configured on a joined database: whatever the ending, no `tokenSECRET` in `Lines`, `RefusalText`, `Notes` or `Reported`).
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~SyncNowService|FullyQualifiedName~GitSyncCycleCaller"`. Expected: FAIL (compile errors).
- [ ] **Step 3: Implement** `SyncNowService.cs`, `NowTestSupport.cs` and the tightened caller test.
- [ ] **Step 4: Run** the step 2 filter, the Infrastructure dev-loop line and the release build. Expected: PASS, no new warning; `GitSyncCycle*Tests` unchanged and green.
- [ ] **Step 5: Commit** `git add src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs tests/TotalRecall.Infrastructure.Tests/GitSync && git commit -m "Add the sync now service as the one caller of the sync cycle"`.

### Task 8: `sync now`, the Ctrl-C scope and the advertised verbs (D8, D12)

**Files:**
- Create: `src/TotalRecall.Cli/Commands/Sync/NowCommand.cs`, `src/TotalRecall.Cli/Commands/Sync/CancelKeyScope.cs`, `tests/TotalRecall.Cli.Tests/Commands/Sync/CancelKeyScopeTests.cs`
- Modify: `src/TotalRecall.Cli/Commands/Sync/SyncCommandBase.cs:1-22` (remove `Hidden` and the "hidden" comments), `ReviewCommand.cs:1-26`, `:76-77` (same), `src/TotalRecall.Cli/CliApp.cs:234` (register `NowCommand` after `JoinCommand`), `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.Init.cs:157`, `SyncSetupService.Join.cs:90`; the four other sync command summaries that say "(hidden)" (`InitCommand.cs`, `JoinCommand.cs`, `LeaveCommand.cs`, `StatusCommand.cs`, `UnblockCommand.cs`)
- Test: `tests/TotalRecall.Cli.Tests/HiddenCommandTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncSetupInitTests.cs:74`, `SyncSetupJoinTests.cs:109`

**Interfaces:**
- Consumes: Task 7 (`SyncNowService(ReviewEnvironment, string?)`, `RunAsync`), `SyncSetupFactory.CreateReview(Action<string>, out PublicRepoProbe)`, `SyncCommandBase.Print(SetupResult)` (internal static), `TranscriptsCommandBase.KeepProcessOnCancelKey(CancellationTokenSource)`.
- Produces:
  - `public static class CancelKeyScope { public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> run, Action<Func<bool>>? subscribe = null, Action<Func<bool>>? unsubscribe = null) }`: creates a `CancellationTokenSource`, `Func<bool> press = () => TranscriptsCommandBase.KeepProcessOnCancelKey(cts)`; subscribes (default: `ConsoleCancelEventHandler h = (_, e) => e.Cancel = press(); Console.CancelKeyPress += h`, unsubscribe `-= h`; with both parameters given, `subscribe(press)` / `unsubscribe(press)`), then `try { return await run(cts.Token).ConfigureAwait(false); } finally { unsubscribe; cts.Dispose(); }`.
  - `public sealed class NowCommand : ICliCommand` (`Name "now"`, `Group "sync"`, `Description` = `Run one git sync in the foreground and report what changed: sync now`, usage `Usage: total-recall sync now`): constructors `public NowCommand()` and `public NowCommand(Func<IEmbedder>? embedder, CancellationToken? cancellation)`. `RunAsync(args)`: any argument → `sync now: unexpected extra argument` and the usage on standard error, exit 2 (the argument is never echoed); else `env = SyncSetupFactory.CreateReview(line => Console.Error.WriteLine(line), out var probe)` (disposed at the end), `env with { Embedder = embedder }` when injected, `result` = injected token ? `service.RunAsync(token)` : `CancelKeyScope.RunAsync(service.RunAsync)`; `SyncCommandBase.Print(result)`; return `result.ExitCode`.
  - The init/join line becomes ``this machine is set up for git sync (storage.mode = "git"); run `total-recall sync now` to sync your memories`` at both sites.

- [ ] **Step 1: Write the failing tests.**
  - `CancelKeyScopeTests`: `TheHandler_StaysSubscribedUntilTheAwaitedRunEnds_AndIsRemovedAfter` (a `TaskCompletionSource<int>` run: after the scope starts, `subscribed` and not `unsubscribed`; after completing the source and awaiting the scope, `unsubscribed`); `TheHandler_IsRemovedWhenTheRunThrows`; `TheFirstPress_CancelsTheToken_AndKeepsTheProcess_ASecondEndsIt` (the captured `press()` returns `true` and the run's token is cancelled; a second `press()` returns `false`).
  - `HiddenCommandTests`: `SyncVerbs` gains `"now"`; `TopLevelHelp_IsTheSameWithoutTheSyncCommands` becomes `TopLevelHelp_ListsTheSyncGroup` (`Assert.Contains("sync", withSync.Out)` and the help without the sync commands differs); `TheGroupHelp_ListsTheSixCommands_AndEachAnswersItsOwnHelp` becomes `TheGroupHelp_ListsTheSevenCommands_AndEachAnswersItsOwnHelp`; the two stub tests unchanged; `NoUserFacingDocumentNamesTheSyncCommands` and its helpers (`RepositoryRoot`, `Phrase`) removed; class doc: "the `Hidden` mechanism, and the sync group in help".
  - `SyncCommandTests`: usage cases `["now", "x"]` and `["now", "--branch", "x"]` added to `ArgumentErrors_ExitTwo_WithUsageOnStandardError` (stderr starts `sync now: unexpected extra argument`); `[GitAvailableFact] InitThenNow_AgainstARealRepository_ExitsZero_AndStatusShowsALastSync` (registry = the production list with `NowCommand` replaced by `new NowCommand(() => new TotalRecall.Cli.Tests.Commands.Transcripts.FakeEmbedder(), CancellationToken.None)`; `init --url <bare>`; a memory inserted through a borrowed store on `ConfigLoader.GetDbPath()`; `now` → 0, stdout has `this machine: 1 new` and a `pushed ` line, stderr has `syncing with`; `status` → `Fact("last sync")` matches `^last sync: \d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ \(`); `Now_InTheDefaultMode_IsWrongMode_ExitOne` (fresh data directory: 1, `refused: wrong-mode:`, the data directory not created); `Now_WithNoDatabaseInGitMode_IsNotJoined_ExitFive` (config `[storage] mode = "git"` and a remote, no database: 5, `refused: not-joined:`).
  - `SyncSetupInitTests:74`, `SyncSetupJoinTests:109`: `Assert.Contains(result.Lines, l => l.Contains("run `total-recall sync now` to sync your memories"))`.
- [ ] **Step 2: Run** the Cli dev-loop line and `--filter "FullyQualifiedName~SyncSetupInit|FullyQualifiedName~SyncSetupJoin"`. Expected: FAIL.
- [ ] **Step 3: Implement** `CancelKeyScope`, `NowCommand`, the registration, the un-hiding and the line.
- [ ] **Step 4: Run** the Cli, Infrastructure and Core dev-loop lines and the release build. Expected: PASS, no new warning.
- [ ] **Step 5: Commit** `git add src tests && git commit -m "Add sync now and show the sync commands in help"` with a body naming the changed tests (`HiddenCommandTests` flipped, the document scan removed, the init/join line tests).

### Task 9: Documentation and the final sweep

**Files:**
- Modify: `AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`, `src/TotalRecall.Core/AGENTS.md`, `src/TotalRecall.Server/Handlers/AGENTS.md`, `CHANGELOG.md`, `PRIVACY.md`, `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md`

**Interfaces:**
- Consumes: everything above (names as Tasks 1 to 8 define them).

- [ ] **Step 1: Update the guides** (spec "Documentation").
  - `AGENTS.md`: line 12 ("syncs nothing yet" → `sync now` runs one cycle by hand; nothing syncs automatically yet); line 19 (the `sync init|join|leave|now|status|unblock|review` commands; no longer hidden); lines 88, 89, 90, 91 (drop "nothing calls it" / "which nothing calls yet" / "until a later part of 1b-iii adds `sync now`": the cycle's one caller is `SyncNowService`); line 95 (no longer hidden; add `now` and `review show`); a new WHERE TO LOOK row "Git sync `sync now` and the `sync` block (#166)" → `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs`, `GitSyncStatusReader.cs`, `src/TotalRecall.Core/SyncReport.fs`, `src/TotalRecall.Cli/Commands/Sync/NowCommand.cs`, `CancelKeyScope.cs`.
  - `src/TotalRecall.Infrastructure/AGENTS.md`: rows 24 to 31 (add `SyncNowService`, `GitSyncStatusReader`/`SyncStatusSource`, `PushPatch`; drop "hidden"); paragraphs 68, 70, 72 (the cycle's one caller is `SyncNowService`; replace "Nothing calls the cycle until a later part ..."); paragraph 140 (no longer hidden; `HiddenCommandTests` now checks the group help; the `last sync` line is the block); new paragraphs **"Git sync now (`GitSync/SyncNowService.cs`, `Cli/Commands/Sync/NowCommand.cs`, `CancelKeyScope.cs`; rules in `Core/SyncReport.fs`; #166)"** (D1 order with the read-only early check and its skip rule, D2 table and precedence, D3 lines, D12) and **"Git sync status block (`GitSync/GitSyncStatusReader.cs`; #166)"** (D4, D5: one reader, three callers, the sanitiser, sidelines from the file system, `formatTooNew` from the stored line, MCP `sync` only in real git mode); the review paragraph gains `show <id> [--loser <n>]` and the merge rule (D11: the record built with the push's code, `bad-merge-text` when it would be too large).
  - `src/TotalRecall.Core/AGENTS.md`: line 31 (`SyncSetup` serves the sync verbs, no longer hidden; refusals gain `not-joined`, `cancelled`); a `SyncReport.fs` row after `SyncCycle.fs`: "Git sync, `sync now` and the `sync` block (milestone 1b-iii part 6, #166): `Block` and its parsers (`parseLastOk`, `clockWarningKinds`, `sidelinedClones`), `renderBlock`, `NowEnding` / `refusedEnding`, `NowFacts`, `nowExitCode` (0, 1, 3 `deletions-held`, 4 `format-too-new`, 5 `not-joined`), `nowRefusal`, `renderNow`, `nowNotes`. Pure and total."; the `SyncCycle.fs` row gains `newerFormatReason` / `isNewerFormatReason` / `isNewerFormatError`, the `SyncIdentity.fs` row `isNotJoinedReason`.
  - `src/TotalRecall.Server/Handlers/AGENTS.md`: the `status` row (search `status, import_host`) notes `storage` (the mode string) and `sync` (the git sync block, only when the mode is exactly `git`, else null).
  - `CHANGELOG.md` `## Unreleased` → `### Added`: one bullet: git sync can now be run by hand (`total-recall sync init`, `join`, `now`, `status`, `review`, `unblock`, `leave`), with the exit codes 0, 1, 2, 3 (`deletions-held`), 4 (`format-too-new`), 5 (`not-joined`) and the `sync` block of `sync status` and the `status` tool; part of #93.
  - `PRIVACY.md`: section 4 says "Four optional configurations" and gains a git sync bullet (memories, pins and this machine's name in commit messages go to the repository you choose); "Cross-device sync" names git sync as the second opt-in exception instead of saying total-recall provides no sync.
  - `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md`: after the `### 1b-iii part 5. Alias detection and skip-insert (#165)` section, the heading `### 1b-iii part 6. sync now, the sync block and the verbs (#166)` and the spec's 19 acceptance criteria copied verbatim.
  - No README or `docs/` page (milestone 4).
- [ ] **Step 2: Sweep for stale phrases:** `rg -n "nothing calls (it|the cycle)|which nothing calls|until a later part of 1b-iii adds|hidden until milestone 1b-iii|syncs nothing yet|this build does not run the sync cycle|not part of this build yet|are \*\*hidden\*\*" AGENTS.md src tests CHANGELOG.md PRIVACY.md`. Expected: no match outside `CHANGELOG.md` history entries of earlier releases.
- [ ] **Step 3: Verify everything:** the release build (no new warning); `dotnet test src/TotalRecall.sln --filter "Category!=Integration"`; `npm run test:shim`; the catalog drift guard (`dotnet build src/TotalRecall.Host/TotalRecall.Host.csproj --configuration Release -nologo -v q` then `dotnet run --project src/TotalRecall.Host --configuration Release --no-build -- dump-catalog | diff -u catalog.json -`); `git diff --quiet 0b3309ad -- docs/superpowers/specs/2026-11-28-git-sync-now-and-status-design.md`. Expected: all pass (the two known flakes rerun once), no diff.
- [ ] **Step 4: Commit** `git add AGENTS.md src/TotalRecall.Infrastructure/AGENTS.md src/TotalRecall.Core/AGENTS.md src/TotalRecall.Server/Handlers/AGENTS.md CHANGELOG.md PRIVACY.md docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md && git commit -m "Document sync now, the sync block and the advertised sync commands"`.

## Spec questions

1. **`SyncCommandTests.cs:180` cannot show a time.** The spec's Tests (CLI end to end) say "then `sync status` shows `last sync:` with a time (`:180` updated)". Line 180 is in `Status_InAFreshDataDirectory_PrintsTheFacts_AndCreatesNothing`, which runs with no database; under D6 that prints `last sync: unknown (no database)` (D6: "`last sync: unknown (<reason>)` alone when the block is unreadable or there is no database"), never a time. Recommended handling (what Tasks 3 and 8 do): update `:180` to `Assert.Contains("last sync: unknown (no database)", Out)` and assert the time in the new end-to-end test `InitThenNow_AgainstARealRepository_ExitsZero_AndStatusShowsALastSync`.

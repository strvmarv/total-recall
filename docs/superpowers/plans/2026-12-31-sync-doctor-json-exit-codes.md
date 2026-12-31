# sync doctor, JSON output and distinct exit codes: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** every `total-recall sync` command has a named status with its own exit code and a `--json` object, and `total-recall sync doctor` says why sync does not work while changing nothing.

**Architecture:** One table of statuses, the `next` texts and doctor's rules are pure F# in `TotalRecall.Core`. The Infrastructure services attach typed facts to the `SetupResult` they already return, and a new `SyncDoctor` gathers doctor's facts from existing pieces. The CLI alone turns a result into text or into one JSON object.

**Tech Stack:** .NET 10 NativeAOT, C# shell, F# core, xUnit and Expecto; Node tests for the panel; a POSIX shell smoke script.

**Spec:** `docs/superpowers/specs/2026-12-31-sync-doctor-json-exit-codes-design.md` (read it whole; section numbers below are its). Parent, for context: `docs/superpowers/specs/2026-12-30-git-sync-setup-experience-design.md`. Read `AGENTS.md`.

## Global Constraints

- The spec files are read-only.
- No `sprintf`, `printf` family, `failwithf`, interpolated string or `%A` in F# under `src/`; Core unions are printed only through explicit name functions, never `.ToString()` (also not from C#).
- New JSON uses a source-generated `JsonSerializerContext`; no reflection-based serialisation.
- Tests use no network and no real GitHub. A CLI test never uses a github.com address with the production probe.
- A test that starts git carries `[GitFact]` / `[GitTheory]` / `[GitShFact]` (`TotalRecall.Cli.Tests`: `[GitAvailableFact]`), and is run with `TR_GITSYNC_TESTS=1`.
- Existing status names do not change. Text output without `--json` stays as it is, except the `refused:` names named in Tasks 1 and 2.
- An address is shown only through `SyncSetup.displayRemote`; no usage text or JSON field repeats a refused argument value.
- Never force-push, delete a clone or repair anything. `doctor` writes nothing in the data directory, `config.toml` or the remote.
- Commit messages are conventional, with no Co-Authored-By and no attribution trailer of any kind.

## Review Focus

- `--json` between an option and its value (`init --url --json <repo>`), given twice, or before a `review` subcommand (Task 4).
- A configured remote that holds a credential, or an address with a space or quote: never printed, no git started for it by `doctor`, and `next` is a sentence, not a broken or `***` command (Tasks 2, 6).
- Standard output closed before the JSON is written: the exit code is still the command's (Task 4).
- `doctor` while another process holds the sync lock, or with no data directory at all: `held`, or nothing created (Task 6).
- Control and non-ASCII characters in a memory text, machine name or git message: still one valid single-line JSON object (Task 4).

---

### Task 1: One table of statuses, and network names in `sync now`

**Files:**
- Create: `src/TotalRecall.Core/SyncOutcome.fs` (in `TotalRecall.Core.fsproj` directly after `SyncSetup.fs`)
- Modify: `src/TotalRecall.Core/SyncReport.fs` (`nowExitCode`), `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.cs` (`SetupResult.Refused`), `src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs` (`Facts`), `scripts/aot-sync-smoke.sh`
- Test: create `tests/TotalRecall.Core.Tests/SyncOutcomeTests.fs` (add to that fsproj after `SyncSetupTests.fs`); modify `SyncReportTests.fs`, `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncNowServiceTests.cs`, `SyncSetupCreateTests.cs` and the other sync tests that fail, `hooks/panel/logic.test.js`, `hooks/panel/sync-logic.test.js`

**Interfaces:**
- Consumes: `SyncSetup.Refusal`, `SyncSetup.refusalName`, `SyncReport.NowFacts`, `CycleOutcome.Failed(Step, Kind, Message, Published)`.
- Produces:

```fsharp
module TotalRecall.Core.SyncOutcome
[<Literal>] val StatusOk: string = "ok"
[<Literal>] val StatusDeletionsHeld: string = "deletions-held"
[<Literal>] val StatusUsage: string = "usage"
val exitCodeOf: status: string -> int            // section 1's table; an unlisted name is 1
val refusalExitCode: SyncSetup.Refusal -> int    // exitCodeOf (refusalName r)

// SyncReport
val failedEnding: step: string -> kind: string -> text: string -> NowEnding
val nowStatus: NowFacts -> string                // "ok", "deletions-held", else the refusal's name
val nowExitCode: NowFacts -> int                 // exitCodeOf (nowStatus facts)
```

`failedEnding` returns `Stopped`: kind `Cancelled` gives `Cancelled` at any step (as `SyncRunner.endingOf` does). At step `clone`, `fetch` or `push`, `Auth` gives `NeedsAuth` and `Network`, `TimedOut`, `RemoteNotFound` give `Unreachable`. Everything else is `Failed`. The text is unchanged (`<step> <kind>: <message>`), and `GitSyncRunner` and `SyncRunner` are not touched.

- [ ] **Step 1: Write failing tests.**
  - `SyncOutcomeTests`: "every status has the exit code of the table" (0, 2, 3, 4, 5, 6, 7, 8, 9, 9 for `ok`, `usage`, `deletions-held`, `format-too-new`, `not-joined`, `repo-exists`, `needs-auth`, `public-repo`, `no-git`, `git-too-old`); "every other refusal is 1", over a list of all refusals.
  - `SyncReportTests`: "failedEnding names the network failures" (three steps by four kinds); "failedEnding keeps failed elsewhere" (`push Other`, `apply Network`, `scan Unexpected`); "a cancelled kind is cancelled". Replace the old "every Stopped is 1" expectation with `refusalExitCode r`.
  - `SyncNowServiceTests`: `AFetchTheRemoteRefusesForCredentials_IsNeedsAuth_ExitSeven` and `AMissingRemote_IsUnreachable_ExitOne`, through `rig.Fault` with `FaultingGitProcess.Failure` and `NowRig.MoveRemoteAway`; both assert the text still starts `fetch `.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Core.Tests`: expect a compile failure (`SyncOutcome` missing).
- [ ] **Step 3: Implement.** `SetupResult.Refused` uses `SyncOutcome.refusalExitCode`; `SyncNowService.Facts` uses `failedEnding` for `CycleOutcome.Failed`.
- [ ] **Step 4: Update expectations that encode the old codes.** `SyncNowServiceTests` lines 194 (`no-git`: 9) and 308 (`public-repo`: 8); `SyncSetupCreateTests.AssertRefused` compares with `SyncOutcome.refusalExitCode(refusal)`. Change a failing assertion only when the table explains it. In the smoke script the lines after "an unreachable remote" become `says "refused: unreachable: fetch RemoteNotFound: "` and `says "refused: unreachable: clone RemoteNotFound: "`; the exit stays 1 and `failed: push Other` stays.
- [ ] **Step 5: Pin the panel (no panel code changes).** In `logic.test.js`, `syncEndText` for exits 7, 8 and 9 with a `refused:` line gives `FAILED_SYNC`; in `sync-logic.test.js`, `setupEnding` for exits 6 to 9 shows the `refused:` text as it does for exit 1.
- [ ] **Step 6: Run** `dotnet test tests/TotalRecall.Core.Tests`, `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~GitSync&Category!=Integration"`, `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Cli.Tests` and `npm run test:shim`: expect PASS.
- [ ] **Step 7: Commit** `feat: give each sync refusal its own exit code (#401)`.

### Task 2: Typed facts and `next` from init, join, leave and unblock

**Files:**
- Modify: `src/TotalRecall.Core/SyncOutcome.fs`; in `src/TotalRecall.Infrastructure/GitSync/`: `SyncSetupService.cs`, `.Init.cs`, `.Join.cs`, `.Create.cs`, `.Record.cs`, `.LeaveStatus.cs` (`LeaveAsync`), `.Unblock.cs`
- Create: `src/TotalRecall.Infrastructure/GitSync/SyncFacts.cs`
- Test: `SyncOutcomeTests.fs`; create `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncSetupFactsTests.cs`; modify `SyncSetupCreateTests.cs`, `SyncSetupJoinTests.cs`

**Interfaces:**
- Consumes: Task 1; `SyncGitHub.initCommand` / `joinCommand` / `suggest`; the private `Target` and `ReadFactsAsync` of `.Create.cs`.
- Produces:

```fsharp
// SyncOutcome
val printableArgument: string -> bool   // displayRemote a = a, no leading '-', only [A-Za-z0-9@:/._~+%=\-] and '\'
val joinNext: address: string -> branch: string option -> string        // command, or a sentence without the address
val initUrlNext: address: string -> branch: string option -> string     // likewise
val updateTotalRecall: string           // sentences for format-too-new, no-git, git-too-old
val installGit: string
val updateGit: string
val gitAuth: string                     // sentence: set up an ssh key, or run `gh auth setup-git`
// one sentence each: install gh (or run `gh auth login`), then run `<initCommand name branch useExisting>` again,
// or run `total-recall sync init --url <repository>`, plus ` --branch b` when a branch was given
val noGhNext: name: string option -> branch: string option -> useExisting: bool -> string
val ghSignInNext: name: string option -> branch: string option -> useExisting: bool -> string
val SyncNow: string                     // "total-recall sync now"
val ReviewList: string                  // "total-recall sync review list"
```

```csharp
public abstract record SyncFacts;
public sealed record RepositoryFacts(string? Address, string? Owner, string? Name, bool? Created,
    string? Visibility, bool? Empty, SyncGitHub.ManifestFact? Manifest, DateTimeOffset? LastCommit);
public sealed record SetupFacts(string? Account, RepositoryFacts? Repository, string? Branch, string? MachineId,
    IReadOnlyList<string> Warnings) : SyncFacts;
public sealed record LeaveFacts(bool Changed) : SyncFacts;
public sealed record UnblockFacts(string Id, IReadOnlyList<string>? SecretsFound, IReadOnlyList<string> Warnings) : SyncFacts;
// SetupResult gains
public SyncFacts? Facts { get; init; }
public string? Next { get; init; }
public string? Finding { get; init; }   // a report's status (sync status, doctor); null elsewhere
public string Status { get; }           // Finding, else the refusal's name, else "deletions-held" at exit 3, else "ok"
```

`--branch` appears in a command when it was given or is not `main`, as `SyncGitHub.joinCommand` decides. `next`, set where the refusal is made and never parsed from text:

| refusal | next |
|---|---|
| `repo-exists`, `--url` | `joinNext` of that address |
| `repo-exists`, gh | per `suggest`: `UseExisting` or `Join` command; `UpdateThenJoin`: one sentence with the join command; `OtherName`, and a redirected or taken name: "choose another name with --name" |
| `not-empty` | one sentence: use an empty repository (`--url`), or choose another name with `--name` (gh) |
| `nothing-to-join` | `initUrlNext` of the same address and branch |
| `already-set-up` | `total-recall sync now` |
| `no-gh` | `noGhNext` with the given name, branch and `--use-existing` |
| `needs-auth` | gh signed out: `ghSignInNext` with the same three; git: `gitAuth` |
| `format-too-new`, `no-git`, `git-too-old` | the constants |
| anything else | null |

A cancel of `init` or `join` becomes `Refusal.Cancelled` at the six `Failed("cancelled")` sites and in the `IsCancelled` arm of `ClassifyFailure`. Other steps can also end on a Ctrl-C with another refusal (`SetOriginAsync`, the probe after a failed fetch, `ReadManifestAsync` and `ResetHardAsync` in `AcquireCloneAsync`), so `InitAsync`, `InitCreateAsync` and `JoinAsync` pass their final result through one private `CancelledIfAsked(SetupResult, CancellationToken)`: a refusal while `ct.IsCancellationRequested` becomes `Cancelled` with exit 1 and a null `Next`, and keeps its text, notes and facts. It runs last, after the steps that choose notes from the refusal; a success is not rewritten. The texts and notes stay.

Warnings are the result lines that start `warning:` or `note:` or that advise a next step, collected where they are added; on a refusal the list is empty, because those notes go to standard error. `LastCommit` carries the full instant beside the date `SyncGitHub.Facts` prints.

- [ ] **Step 1: Write failing tests.**
  - Core: `joinNext` for an ssh address, for branch `dev`, and for `https://user:pw@example.com/r` and `/tmp/a b/repo.git`, where the result is a sentence that contains neither the address nor `***`; `initUrlNext` likewise. `noGhNext (Some "notes") (Some "dev") true` holds both `total-recall sync init --use-existing --name notes --branch dev` and `total-recall sync init --url <repository> --branch dev`; with nothing given neither option appears; `ghSignInNext` likewise.
  - `SyncSetupFactsTests`: `InitByUrl_CarriesAddressBranchAndMachineId`; `InitCreate_CarriesAccountAndCreated`; `InitCreate_OnAnExistingRepository_CarriesWhatTheNotesSay` (one row per `suggest` result, asserting `Facts`, `Next`, and that the command in `Next` occurs in `Notes`); `EachRefusalWithARemedy_HasItsNext` (each table row; a named command also occurs in the text or notes, up to the `total-recall ` prefix and the address); `Join_NothingToJoin_NextKeepsAddressAndBranch`; `InitCreate_NoGhOrSignedOut_NextKeepsNameAndBranch` (`--name notes`, `--branch dev`); `Leave_CarriesChanged` (true, then false); `Unblock_CarriesTheCategories`, and null when they could not be checked.
  - Change the cancel tests of `SyncSetupCreateTests` (567, 588, 698) and `SyncSetupJoinTests` (380, 708, 722, 744) to expect `Refusal.Cancelled` with the same text. Add `Join_CancelledAtTheResetStep_IsCancelled_AndKeepsTheClone` and `Join_CancelledWhileReadingTheManifest_IsCancelled`: `rig.Fault` cancels the token and returns `FailureKind.Cancelled`; each asserts the refusal, exit 1, the kept text and note, and a null `Next`.
- [ ] **Step 2: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~SyncSetup"`: expect a compile failure (`SetupFacts` missing).
- [ ] **Step 3: Implement.** Thread the facts through a `SetupFacts` field of the service that each step fills, and attach it to every result `InitAsync`, `InitCreateAsync` and `JoinAsync` return. No line, note or refusal text changes.
- [ ] **Step 4: Run** the same command, `dotnet test tests/TotalRecall.Core.Tests` and `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Cli.Tests`: expect PASS.
- [ ] **Step 5: Commit** `feat: typed facts and next step from the sync setup services (#401)`.

### Task 3: Typed facts from now, status and review

**Files:**
- Modify: `src/TotalRecall.Core/SyncSetup.fs` (`StatusFacts`, `renderStatus`), `src/TotalRecall.Core/SyncOutcome.fs`; in `src/TotalRecall.Infrastructure/GitSync/`: `SyncFacts.cs`, `SyncNowService.cs`, `SyncSetupService.LeaveStatus.cs`, `ReviewService.Accept.cs`, `.Restore.cs`, `.Pins.cs`, `.Conflicts.cs`
- Test: `SyncSetupTests.fs`, `SyncOutcomeTests.fs`; create `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncReportFactsTests.cs`

**Interfaces:**
- Consumes: Tasks 1 and 2; `SyncIdentity.NotJoinedReason`; `SyncReport.Block`.
- Produces:

```fsharp
// SyncSetup; StatusFacts.Mode and .Clone become Fact, .Git a GitFact, .Join a JoinFact
type GitFact = | GitVersion of major: int * minor: int | GitNotFound | GitOld | GitNoVersion | GitUnknown of string
type JoinFact = | Joined | NotJoinedFor of SyncIdentity.NotJoinedReason | JoinUnknown of string
val gitText: GitFact -> string      // the texts `sync status` prints today
val joinText: JoinFact -> string
// SyncOutcome
val statusFinding: facts: SyncSetup.StatusFacts -> hostVerified: bool -> formatTooNew: bool -> string
val notJoinedNext: mode: string -> remote: string option -> branch: string option -> string
/// `next` of every status `sync now` and `sync status` can end with.
val reportNext: status: string -> mode: string -> remote: string option -> branch: string option -> waiting: bool -> string option
```

```csharp
public sealed record NowSyncFacts(SyncReport.NowFacts Now) : SyncFacts;
public sealed record StatusSyncFacts(SyncSetup.StatusFacts Status, SyncReport.Block Block) : SyncFacts;
public sealed record ReviewFacts(string Id, string Kind, bool AlreadyDone, IReadOnlyList<string> Warnings) : SyncFacts;
// SyncSetupService: the reading StatusAsync does today, so that doctor can share it
internal sealed record LocalSyncFacts(SyncSetup.StatusFacts Status, SyncReport.Block Block, bool HostVerified, ManifestRead? Manifest);
internal Task<LocalSyncFacts> ReadLocalAsync(CancellationToken ct);
```

`statusFinding` follows the order in section 2: `no-git`, `git-too-old`, `wrong-mode` (mode neither `local` nor `git`, or `Unknown` because the config cannot be read), `host-unverified` (`hostVerified` false), `not-joined` (mode `local`, or `NotJoinedFor`), `format-too-new`, else `ok`. An unknown fact is no finding. `notJoinedNext`: with a remote, `joinNext`; without one, `total-recall sync init` in `local` mode and `total-recall sync leave` in `git` mode. Both `SyncNowService` and `StatusAsync` take `Next` from `reportNext` and nowhere else:

| status | next |
|---|---|
| `ok` | `ReviewList` when items wait (pins, conflicts or open held deletions), else null |
| `deletions-held` | `ReviewList` |
| `not-joined` | `notJoinedNext` |
| `needs-auth` | `gitAuth` |
| `format-too-new` | `updateTotalRecall` |
| `no-git` / `git-too-old` | `installGit` / `updateGit` |
| any other (`wrong-mode`, `host-unverified`, `public-repo`, `unreachable`, `busy`, `failed`, `cancelled`, ...) | null |

A `ReviewFacts` has the first result line as its result and the later lines as `Warnings`; `AlreadyDone` only for "already accepted".

- [ ] **Step 1: Write failing tests.**
  - Core: `statusFinding` one case per status, one per adjacent pair of the order, and "an unknown join state is no finding"; `notJoinedNext`'s three outcomes; `reportNext` one case per table row, `ok` with and without waiting items, and null for every other refusal name. The existing `renderStatus` cases keep their expected lines and change only how the facts are built.
  - `SyncReportFactsTests`: `Now_CarriesItsFacts`; `Now_EachStatus_HasItsNext` (theory: `ok`, `ok` with a waiting pin, `deletions-held`, `not-joined` with and without a remote, `needs-auth`, `format-too-new`, `no-git`, `git-too-old`, `wrong-mode`, `unreachable`); `Status_EachFinding_HasItsNext` (theory: `ok`, `ok` with a waiting pin, `not-joined` in both modes, `no-git`, `git-too-old`, `format-too-new`, `wrong-mode`, `host-unverified`); `Status_AfterLeave_IsNotJoined_ExitZero`; `Status_WithAnUnreadableConfig_IsWrongMode_ExitZero`; `Status_AfterANewerFormatStop_IsFormatTooNew`; `Review_EachVerb_CarriesIdKindAndOutcome`; `Accept_Twice_IsAlreadyDone`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Core.Tests`: expect a compile failure.
- [ ] **Step 3: Implement.** Extract `ReadLocalAsync` from `StatusAsync` without changing a printed line; `StatusAsync` sets `Finding`, `Next` and `Facts` and keeps exit 0.
- [ ] **Step 4: Run** the Core tests and `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~GitSync&Category!=Integration"`: expect PASS, with no change to an existing expected status line.
- [ ] **Step 5: Commit** `feat: typed facts from sync now, status and review (#401)`.

### Task 4: `--json` on every existing sync command

**Files:**
- Create: in `src/TotalRecall.Cli/Commands/Sync/`: `SyncOutput.cs`, `SyncJson.cs` (records, context, mapping)
- Modify: `SyncCommandBase.cs`, `SetupCommandBase.cs`, `FirstSync.cs`, `InitCommand.cs`, `JoinCommand.cs`, `LeaveCommand.cs`, `NowCommand.cs`, `StatusCommand.cs`, `UnblockCommand.cs`, `ReviewCommand.cs` (same folder; every usage line gains `[--json]`)
- Test: create `tests/TotalRecall.Cli.Tests/Commands/Sync/SyncJsonTests.cs`; modify `SyncCommandTests.cs` only to share its rig (make its helpers reachable by a base class)

**Interfaces:**
- Consumes: `SetupResult.Status`, `.Facts`, `.Next`; `ReviewItem`, `ConflictLoser`; `SyncOutcome`.
- Produces:

```csharp
internal sealed class SyncOutput
{
    public static Task<int> RunAsync(string command, string usage, string[] args, Func<SyncOutput, string[], Task<int>> run);
    public bool Json { get; }
    public string Command { get; set; }                       // "review list" once the subcommand is known
    public void Line(string text);                            // standard output; dropped with --json
    public int Usage(string message);                         // stderr as today; status "usage", exit 2
    public int Refused(SyncSetup.Refusal refusal, string text);
    public int Finish(SetupResult result, SyncJson? body = null);  // SyncCommandBase.Print without --json
    public int Write(SyncJson body, int exitCode);            // --json only
}
internal abstract record SyncJson { string Status; string Command; string? Next; string? Message; }
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
internal partial class SyncJsonContext : JsonSerializerContext;   // one [JsonSerializable] per command's record
internal static Task<SetupResult> FirstSync.RunAsync(SyncOutput output, Func<IEmbedder>? embedder, CancellationToken? cancellation);
```

`RunAsync` removes every `--json` before the command sees its arguments. With `--json` it writes exactly one single-line object, catches an unexpected exception (not `OutOfMemoryException`) as status `failed`, exit 1, logged through `ExceptionLogger.LogChain` on standard error, and ignores an `IOException` from the write. Without `--json` exceptions pass through as today. One record per row of the field table in section 2, with all fields present and null on a refusal or usage error; a status fact is written by a small `JsonConverter` as its value, null, or `{"unknown": reason}`. Keep the default (escaping) encoder. Times are UTC ISO 8601 with `Z`; `ReviewItem.ArrivedAt` is converted from milliseconds.

`firstSync` is null with `--no-sync` or a refusal, else its status, message and the `now` fields; a first sync skipped by Ctrl-C has status `cancelled`. The setup's own status and exit code never change. After `ok`, `next` is `SyncNow` with `--no-sync` or when the first sync ended other than `ok` or `deletions-held`, `ReviewList` when that sync left items waiting, else null. The setup object is written after the first sync.

`review show --loser <n>` gives the conflict item with that one loser. A bulk form's top status is `ok` or the first failed item's; its exit code, also without `--json`, is `exitCodeOf` of that status.

- [ ] **Step 1: Write failing tests** in `SyncJsonTests`. A helper `JsonOf()` asserts that standard output is one line and one object with the four common fields.
  - `EveryCommand_OnAUsageError_WritesOneObject_ExitTwo` (theory: all seven commands and every `review` form, the bulk forms refused for want of a terminal included; status `usage`, no refused value in `message`).
  - `EveryCommand_OnARefusal_WritesOneObject_WithTheTextExitCode` (runs each once with and once without `--json`).
  - `EachReachableStatus_HasItsExitCode_AndNext` (theory; asserts the exit code, JSON `status` and `next`, null included): `ok`, `deletions-held`, `usage`, `wrong-mode`, `bad-remote`, `bad-branch`, `repo-exists`, `not-empty`, `nothing-to-join`, `not-a-sync-repo`, `format-too-new`, `not-joined`, `already-set-up`, `no-gh`, `needs-auth` (a signed-out stub through the `Gh` seam of `InitCommand`), `unreachable` (a local path that is gone), `cancelled`, `not-blocked`, `no-held-item`, `no-pin-item`, `no-conflict-item`, `unknown-loser`, `stale-item`; and every other exit-1 status a seeded store or stub reaches cheaply (`invalid-manifest`, `busy`, `failed`, `unknown-entry`, `unreadable-entry`, `changed-since-blocked`, `edited-locally`, `shown-hash-required`, `over-pin-cap`, `unshowable-text`, `bad-merge-text`), each with `next` null. `public-repo` is added to `Now_EachStatus_HasItsNext` with a stub public check. `public-repo`, `no-git`, `git-too-old` and `host-unverified` need the network or a changed `PATH` or machine id here; Tasks 1 to 3 and 6 assert their exit code and `next` on `SetupResult`.
  - `Json_IsAcceptedAnywhere` (`--json init --url r`, `init --url --json r`, `init --url r --json --json`, `review --json list`).
  - `Help_WithJson_PrintsText`.
  - `Init_WithAFirstSync_HasEveryField`; `Init_WithNoSync_NextIsSyncNow`; `Init_WhoseFirstSyncFails_IsOk_AndNamesTheFailure`; `Join_...` for the first of these; `Now_HasEveryCount`; `Now_Cancelled_IsCancelled` (injected cancelled token); `Leave_`, `Unblock_`, `Status_HasEveryField`; `Status_WithAnUnreadableConfig_WritesUnknownObjects`.
  - `ReviewList_`, `ReviewShow_`, `ReviewShowLoser_HoldsOneLoser`, `ReviewShow_OfAnUnknownId_IsEmpty`, one case per answer verb, and the bulk form through `UseBulkTerminalCommand`.
  - `HostileText_StaysOneValidLine`: a seeded conflict text with a newline, `\u001b`, a lone quote and an emoji; the parsed value equals what the text output's sanitising gives.
  - `AClosedPipe_KeepsTheExitCode`: an output writer that throws `IOException`.
  - `AnUnexpectedFailure_WritesOneFailedObject_ExitOne`: `SyncOutput.RunAsync` called directly with `--json` and a delegate that throws (once before and once after an `await`); without `--json` the same exception passes through. An embedder factory that throws does not test this: `GitSyncRunner` catches it.
  - `AConfiguredCredential_IsNeverWritten`: `status --json` and `now --json` with `https://user:pw@example.invalid/r`; neither stream holds `pw`.
- [ ] **Step 2: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Cli.Tests --filter SyncJsonTests`: expect FAIL (`unexpected extra argument` for `--json`).
- [ ] **Step 3: Implement.** Pass the `SyncOutput` into `ReviewCommand`'s static helpers in place of `Console.Out`, `PrintRefused` and `UsageError`.
- [ ] **Step 4: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Cli.Tests`: expect PASS, with the existing text assertions of `SyncCommandTests` unchanged.
- [ ] **Step 5: Commit** `feat: --json on every sync command (#401)`.

### Task 5: Doctor's rules

**Files:**
- Create: `src/TotalRecall.Core/SyncDoctorRules.fs` (in the fsproj directly after `SyncOutcome.fs`)
- Test: `tests/TotalRecall.Core.Tests/SyncDoctorRulesTests.fs` (add to the fsproj)

**Interfaces:**
- Consumes: `SyncOutcome`, `SyncSetup.Fact` / `GitFact` / `JoinFact` / `HostCheck`, `SyncGitHub.ManifestFact`, `SyncGitHub.initCommand`.
- Produces:

```fsharp
module TotalRecall.Core.SyncDoctorRules
type Check<'T> = | Value of 'T | NotKnown of reason: string
type GhCheck = | GhMissing | GhSignedOut | GhSignedIn of account: string * protocol: string option | GhNotKnown of string
type Source = | ByName | Configured | Default
type AuthCheck = | AuthOk | AuthNeeded | AuthUnreachable | AuthNotKnown of string | AuthNotRun
type LockCheck = | LockFree | LockHeld | LockNotKnown of string
type Visibility = | VisiblePublic | VisiblePrivate
type Repository =
    { Source: Source
      Address: string option              // None: it could not be formed
      Owner: string option
      Name: string option
      GivenName: string option            // --name as normalised
      IsOwnGitHub: bool                  // github.com, under the gh account
      Exists: Check<bool>
      Visibility: Check<Visibility>
      Empty: Check<bool>
      Manifest: SyncGitHub.ManifestFact }
type Facts =
    { Mode: SyncSetup.Fact; Git: SyncSetup.GitFact; Gh: GhCheck; Join: SyncSetup.JoinFact; Host: SyncSetup.HostCheck
      HostVerified: bool; Branch: string option; Repository: Repository; Auth: AuthCheck; Lock: LockCheck
      Clone: SyncSetup.Fact; LastSyncNewerFormat: bool }
val sourceName: Source -> string          // "name" | "configured" | "default"
val status: Facts -> string
val next: Facts -> string option          // for `status facts`
val render: Facts -> string list          // the check lines, "status: <name>", then "next: <text>" when there is one
```

`status` and `next` are section 3, in its order. Points the spec leaves open, decided here:
- An empty repository under the gh account gives `initCommand` with `--use-existing` and `--name <Repository.Name>` whenever that name is not `SyncGitHub.DefaultRepositoryName`, whatever the source; without it the command would act on `total-recall-sync`. `GivenName` only decides the `--name` of an absent repository.
- `no-gh` / gh's `needs-auth` hold when `Repository.Address` is `None` and `Gh` is `GhMissing` / `GhSignedOut`, whichever source was chosen.
- `format-too-new` holds for a `Newer` manifest, and for `LastSyncNewerFormat` when the source is `Configured`, so that doctor agrees with `sync status`.
- Every command holding an address goes through `joinNext` / `initUrlNext`, so an unprintable one gives a sentence.

- [ ] **Step 1: Write failing tests**, from one all-good `facts` value with `{ facts with ... }`.
  - "status: one case per name" (all of `no-git`, `git-too-old`, `wrong-mode` twice, `host-unverified`, `no-gh`, `needs-auth` twice, `unreachable` twice, `public-repo`, `format-too-new` twice, `not-joined` twice, `ok`).
  - "status: the earlier finding wins" (each adjacent pair).
  - "an unknown check is no finding" (every check unknown, joined, git mode: `ok`).
  - "next in local mode", one case per sentence of section 3: manifest readable; refs with manifest unknown; absent by default, by `--name`, configured; empty own repository: the default, one given by `--name`, and a configured one named `notes` (the command holds `--name notes`); empty elsewhere; refs without manifest; existence unknown, configured and default.
  - "next in git mode": with an address, `sync join`; without, `sync leave`; never contains `sync init`.
  - "next is null only for ok", and "every next starts with total-recall or is one line ending without a newline".
  - "render" exact lines for one facts value, with an address holding a credential shown as `***`.
- [ ] **Step 2: Run** `dotnet test tests/TotalRecall.Core.Tests`: expect a compile failure.
- [ ] **Step 3: Implement** with concatenation only.
- [ ] **Step 4: Run** the same command: expect PASS (`NoFormatStringsTests` included).
- [ ] **Step 5: Commit** `feat: rules of sync doctor (#401)`.

### Task 6: `SyncDoctor` gathers the checks and writes nothing

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/SyncDoctor.cs`
- Modify: `SyncLock.cs`, `GitSyncPaths.cs`, `SyncSetupService.LeaveStatus.cs` (`ReadLocalAsync`), `SyncSetupService.Create.cs` (`ManifestOf` becomes `internal static`), `SyncFacts.cs` (same folder)
- Test: create `tests/TotalRecall.Infrastructure.Tests/GitSync/SyncDoctorTests.cs`; modify `SyncLockTests.cs`

**Interfaces:**
- Consumes: Task 5; `SyncSetupEnvironment`, `IGhClient`, `RepoGuard.CheckPublicAsync`, `GitClient.LsRemoteRefsAsync`, `SyncSetupService.CheckAddress`, `LocalSyncFacts`.
- Produces:

```csharp
public sealed record DoctorSyncFacts(SyncDoctorRules.Facts Doctor) : SyncFacts;
public sealed class SyncDoctor(SyncSetupEnvironment env)
{
    public Task<SetupResult> RunAsync(string? name, CancellationToken ct = default); // name already normalised
}
// exit 0, Finding = status, Next, Lines = render; a cancel is Refusal.Cancelled (exit 1)
internal enum LockState { Free, Held }
internal static LockState SyncLock.Probe(string path);      // no file or no directory: Free, nothing created; throws when it cannot tell
internal GitSyncPaths GitSyncPaths.WithSyncDirectory(string syncDirectory);   // same database and clone directories
internal Task<LocalSyncFacts> ReadLocalAsync(CancellationToken ct, string? scratchDirectory = null);
```

Rules:
- One temporary folder from `Directory.CreateTempSubdirectory`, removed in `finally`, also on a cancel. Version and `ls-remote` calls use `GitSyncPaths.For(<scratch>/x.db, "none", ...)`, whose ceiling directory is then the scratch folder. The clone's manifest is read with `WithSyncDirectory(scratch)`, so doctor reads it even when the two helper files are missing. `status` passes no scratch directory and behaves as before.
- `SyncLock.Probe` opens an existing file with `FileMode.Open`, `FileShare.None` and closes it at once; a sharing violation is `Held`. It calls `EnsureLockingWorks`, so disabled locking is `unknown`.
- A configured address is checked with `CheckAddress` first. One it refuses starts no git, gh or public check: the repository facts and `auth` are unknown with that reason.
- The public check runs over `new ReadOnlyMeta(null)`, so the cache is neither read nor written. It runs only for a github.com address. It can only set `Visibility` to `VisiblePublic`; `VisiblePrivate` comes from gh alone, because an unauthenticated 404 also means an absent repository. Without either, visibility is unknown.
- gh `NotFound`: absent only for a repository of the gh account; for another owner it may mean no access, so git is asked.
- `ls-remote` has a 30 s limit. Refs or an empty answer: `auth` ok, and existence and emptiness where gh did not give them. `Auth`: `needs-auth`. `Network`, `TimedOut`: `unreachable`. `RemoteNotFound`: when gh has seen the repository, `needs-auth` (git is signed in as someone else, as `sync init` decides); otherwise the repository is absent and `auth` is `unknown`, so that `local` mode reaches its `not-joined` advice and `git` mode is `unreachable`.
- The manifest comes from gh, else from the clone when the source is `Configured`, else unknown.
- Every check has its own `catch`: a failure is `unknown` with its sanitised message (`GitSyncStatusReader.Sanitise`), never `failed`.

- [ ] **Step 1: Write failing tests** (`SetupRig`, `FakeGh`, `StubProbe`, `Redirect`, `BareRemote`; `[GitFact]`/`[GitTheory]`).
  - `EachState_IsByteIdenticalAfterwards` (theory: no gh, no git, not joined, joined, public): `SyncDb.Snapshot` of the whole rig, data directory, config and bare remote, equal before and after; no scratch folder left.
  - `EachStatus_ComesFromARealState` (theory: `no-git`, `git-too-old`, `wrong-mode`, `host-unverified`, `no-gh`, `needs-auth` from gh and from git, `unreachable`, `public-repo`, `format-too-new`, `not-joined`, `ok`; each asserts `Status`, `Next` and exit 0).
  - `WithNoDataDirectory_CreatesNothing`.
  - `APublicCheckOf404_WithoutGh_LeavesVisibilityUnknown`, and `GhSaysPrivate_VisibilityIsPrivate`.
  - `WhileAnotherHolderHasTheLock_SaysHeld`, and `Probe_ReleasesAtOnce` in `SyncLockTests`.
  - `ACredentialInTheRemote_StartsNoGit_AndIsNotShown`.
  - `ThePublicCheck_IgnoresAndKeepsTheCache` (a stored private answer, probe 200: `public-repo`, row unchanged).
  - `ANameOverridesTheConfiguredRemote`; `AnotherOwnersRepository_ThatGhCannotSee_IsAskedOfGit`; `AMissingLocalRemote_IsAbsent` (local mode `not-joined`, git mode `unreachable`); `AMissingHelperFile_StillReadsTheClone`; `ACancel_RemovesTheScratchFolder`.
- [ ] **Step 2: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests --filter "FullyQualifiedName~SyncDoctorTests|FullyQualifiedName~SyncLockTests"`: expect a compile failure.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the same command, then the `FullyQualifiedName~GitSync&Category!=Integration` filter: expect PASS.
- [ ] **Step 5: Commit** `feat: gather the checks of sync doctor (#401)`.

### Task 7: The `sync doctor` command, the smoke test and the documents

**Files:**
- Create: `src/TotalRecall.Cli/Commands/Sync/DoctorCommand.cs`
- Modify: `src/TotalRecall.Cli/CliApp.cs` (`BuildRegistry`, after `StatusCommand`), `src/TotalRecall.Cli/Commands/Sync/SyncJson.cs`, `scripts/aot-sync-smoke.sh`, `docs/commands.md`, `PRIVACY.md`, `AGENTS.md`, `src/TotalRecall.Core/AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`, `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md`
- Test: create `tests/TotalRecall.Cli.Tests/Commands/Sync/DoctorCommandTests.cs`; modify `tests/TotalRecall.Cli.Tests/HiddenCommandTests.cs`, `SyncJsonTests.cs`

**Interfaces:**
- Consumes: `SyncDoctor.RunAsync`, `SyncOutput`, `CancelKeyScope.RunAsync`, `SyncSetupFactory.Create`, `SyncGitHub.normalizeName`.
- Produces: `public sealed class DoctorCommand : ICliCommand` (`Name` `doctor`, `Group` `sync`), usage `total-recall sync doctor [--name <repo>] [--json]`, with `internal Func<SyncSetupEnvironment, SyncSetupEnvironment>? Adjust { get; init; }` as the test seam for gh and the probe. Its JSON fields beside the common ones: `git` {`found`, `version`}, `gh` {`found`, `signedIn`, `account`, `protocol`}, `mode`, `join`, `host`, `repository` {`address`, `source`, `exists`, `visibility`, `empty`, `manifest` {`present`, `format`}}, `auth`, `lock`, `clone`; an unknown one is `{"unknown": reason}`.

- [ ] **Step 1: Write failing tests.** `DoctorCommandTests` (no gh through `Adjust`, a small local `IGhClient` stub where one is needed):
  - `Doctor_OnAFreshMachine_SaysNoGh_ExitZero_AndCreatesNothing`
  - `Doctor_WhenJoined_IsOk_WithEveryField`
  - `Doctor_Text_EndsWithStatusAndNext`
  - `Doctor_UsageErrors` (`--name` without a value, twice, or not a name; an extra argument): exit 2
  - `Doctor_Cancelled_IsCancelled_ExitOne`
  - `Doctor_WithAConfiguredCredential_NeverWritesIt`: `doctor` and `doctor --json` with `https://user:pw-secret@example.invalid/r` configured; neither standard output nor standard error holds `pw-secret`

  `HiddenCommandTests` lists eight verbs (rename the test to `TheGroupHelp_ListsTheEightCommands_...`). Add `doctor` to the usage theory of `SyncJsonTests`.
- [ ] **Step 2: Run** `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Cli.Tests --filter "FullyQualifiedName~DoctorCommandTests|FullyQualifiedName~HiddenCommandTests"`: expect a compile failure.
- [ ] **Step 3: Implement** the command and register it.
- [ ] **Step 4: Extend the smoke script** on the published binary: `run 0 b sync doctor --json` says `"status":"ok"` and `"command":"doctor"`; `run 0 b sync status --json` says `"joinState":"joined"`; beside the existing `run 5 unjoined sync now`, the same with `--json` says `"status":"not-joined"`. Put a stub `gh` that exits 4 (signed out) first on the script's `PATH`, so that no real `gh` is asked and nothing uses the network. `run` merges the two streams, so use `says`, not a parse of the whole output.
- [ ] **Step 5: Write the documents.**
  - `docs/commands.md`: `sync doctor` (what it checks, that it changes nothing), `--json` (one object, common fields, empty output means cancelled), the exit-code table in place of "**Refusals** exit with 1", and the changes: own codes for statuses that exited 1, `needs-auth` / `unreachable` from `sync now`, and `cancelled` in place of `failed` for a cancelled `init` or `join`. Correct any other page that `grep -rn "exits\? .*1" docs README.md | grep -i sync` finds to be wrong.
  - `PRIVACY.md`, git sync bullet: `doctor` contacts GitHub through `gh`, the repository through `git ls-remote`, and GitHub's unauthenticated public check.
  - The three contributor guides: rows for `SyncOutcome.fs`, `SyncDoctorRules.fs`, `SyncDoctor.cs`, `SyncOutput.cs` / `SyncJson.cs`, and the verb lists that omit `doctor`.
  - Acceptance criteria: `### 4 part 2. sync doctor, JSON output and distinct exit codes (#401)` after the part 1 section, one unchecked box per behaviour: the exit table; one object for every command and ending; `next` never acts on another repository; doctor's statuses; doctor changes nothing; unchanged text and panel; the published binary.
- [ ] **Step 6: Run** the verify commands of `.github/develop.md` with `TR_GITSYNC_TESTS=1`, then publish for this machine (`dotnet publish src/TotalRecall.Host/TotalRecall.Host.csproj -c Release -r linux-x64 -p:PublishAot=true`) and `sh scripts/aot-sync-smoke.sh <published binary>`: expect PASS and no new trimming or AOT warning.
- [ ] **Step 7: Commit** `feat: sync doctor says why sync does not work (#401)`.

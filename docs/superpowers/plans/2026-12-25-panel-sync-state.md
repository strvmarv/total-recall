# Panel Sync Tab, Part 1 (state and Sync now) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `Sync` tab in the panel shows git sync and transcript archive state and runs one sync.

**Architecture:** A new read-only engine command, `total-recall panel sync [--json]`, reuses the logic behind `sync status` and `transcripts status`. The panel reads it only while the tab is shown, through its own module (`sync.ts`, with its own atom), pure rules (`sync-logic.js`) and drawing (`sync-draw.tsx`).

**Tech Stack:** .NET 10 NativeAOT (C#, xUnit), Claude Code mod API (TSX), plain ESM rules tested with `node --test`.

**Spec:** `docs/superpowers/specs/2026-12-25-panel-sync-state-design.md` (read-only; parent `2026-12-25-panel-sync-tab-design.md`). Read it with this plan.

## Global Constraints

- All paths are relative to the worktree `.claude/worktrees/feat-panel-sync-state`. Run everything there.
- `panel sync` exits 0 whatever it could read; an unread value is `null`. It writes nothing, creates nothing, migrates nothing, takes no lock, uses no network. A `git` call is limited to 3 s; the join check as a whole to 4 s.
- No output of the command or the tab holds: a repository credential, a sync error's text, memory, review or session text, a session or project name or path, exception text.
- `panel status`, `sync status`, `transcripts status`, `Overview`, the line bar, and how sync and the archive behave: unchanged.
- The tab needs Claude Code 2.1.355 (`canDrawBars`), terminal and desktop app, never a `widget` seat.
- Nothing the tab shows or does reaches the model; nothing is logged but error names.
- No F# `sprintf`/interpolation/`%A` in `src/` (NativeAOT); this plan adds C# only there. JSON is built with `Json/JsonWriter`, no reflection.
- A test that starts git carries `[GitFact]`/`[GitTheory]`; run with `TR_GITSYNC_TESTS=1`. A fake `IGitProcess` test needs neither.
- `dotnet test` needs `npm ci` once in the worktree (sqlite-vec natives).
- The mod loader refuses an atom imported from another file: each atom is read and written only in the file that declares it.
- Commits use conventional titles and carry no `Co-Authored-By` or other AI attribution.

## Review Focus

1. A server is writing while the tab reads (`-wal` and `-shm` present): the archive is counted and no file is added or changed (test in Task 2).
2. The configured remote holds a token: it appears nowhere in the JSON (test in Task 3).
3. An engine without the command versus one that times out: `not available here` versus the earlier figures kept (tests in Task 5).
4. `Sync now` ends while a tab read is already out: one more read follows, so the old state does not stay (test in Task 5).
5. `/clear` while a read is out: its late answer is not shown in the new session (test in Task 5).

---

### Task 1: Shared git sync checks

**Files:**
- Create: `src/TotalRecall.Infrastructure/GitSync/GitSyncStartupCheck.cs`
- Modify: `src/TotalRecall.Server/ServerComposition.cs` (`OpenGit`), `src/TotalRecall.Infrastructure/Panel/PanelSyncReader.cs`, `src/TotalRecall.Infrastructure/GitSync/SyncSetupService.LeaveStatus.cs` (name the literal)
- Test: `tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncStartupCheckTests.cs` (new), `tests/TotalRecall.Infrastructure.Tests/Panel/PanelSyncReaderTests.cs`

**Interfaces (Produces):**

```csharp
// namespace TotalRecall.Infrastructure.GitSync
public static class GitSyncStartupCheck
{
    // null: a sync can be attempted. Otherwise the exact message OpenGit throws today. Runs no git.
    public static string? Problem(Core.Config.GitSyncConfig settings, bool windows, string? pathVariable);
}
// SyncSetupService
internal const string GitTooOldText = "found, but older than 2.28";

// namespace TotalRecall.Infrastructure.Panel
public enum SyncCheckKind { NoRepository, NotJoined, Joined, Unreadable }
public sealed record SyncCheck(SyncCheckKind Kind, SyncReport.Block? Block); // Block only when Joined
public static SyncCheck PanelSyncReader.Check(connection, settings, databasePath, env); // same parameters as Read
public static bool PanelSyncReader.GitTooOld(Core.Config.GitSyncConfig settings, string databasePath, PanelSyncEnvironment env);
```

`PanelSyncReader.Read` keeps its signature and results and is built on `Check` (`NoRepository`, `Unreadable` -> null). `GitTooOld` asks `GitClient.VersionAsync` (the version command creates no directory) with `LocalTimeout` 3 s; true only for `FailureKind.GitTooOld`; no `git`, another failure or a thrown call is false. `GitSyncPaths.For(databasePath, remote ?? "none", env.CaseInsensitive)` gives its paths.

- [ ] **Step 1: Write the failing tests**
  - `Problem_NoRemote_IsStartupText`: equals `"[git_sync] remote is not set or is not a usable repository address"`.
  - `Problem_RefusedRemote_StartsWithPrefixAndHidesAddress`: starts `"[git_sync] remote: "`, does not contain the password given in the address.
  - `Problem_NoBranch_IsStartupText`: `"[git_sync] branch is not a usable branch name"`.
  - `Problem_NoGit_IsStartupText` (empty-directory `pathVariable`): `"no git executable was found on the PATH"`.
  - `Problem_UsableSettingsAndAGitFile_IsNull` (a temp directory holding a file `git`/`git.exe`).
  - `Check_NoRepositoryRecorded_IsNoRepository` (and `Read` still null); `Check_UnjoinedRecord_IsNotJoined`; `Check_JoinedWithoutGitSyncTables_IsUnreadable`; `[GitFact] Check_Joined_CarriesTheCounts` (`Block.Blocked` and `Block.Conflicts` equal the seeded rows).
  - `GitTooOld_Git220_IsTrue`, `GitTooOld_Git240_IsFalse`, `GitTooOld_FailedCall_IsFalse`: fake `IGitProcess` returning `git version 2.20.0` / `2.40.0` / a failure; `pathVariable` points at the temp `git` file.
- [ ] **Step 2: Run and see them fail**

  Run: `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~GitSyncStartupCheckTests|FullyQualifiedName~PanelSyncReaderTests"`
  Expected: build errors for the missing types.
- [ ] **Step 3: Implement** the above. `OpenGit` calls `Problem` and throws `InvalidOperationException(problem)`; its warnings loop stays.
- [ ] **Step 4: Run again, plus the composition tests**

  Run: the Step 2 command, then `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Server.Tests/TotalRecall.Server.Tests.csproj --filter "FullyQualifiedName~ServerCompositionGitTests"`
  Expected: PASS, no existing test changed.
- [ ] **Step 5: Commit** `refactor: Share the git sync startup and join checks`

### Task 2: Read-only archive open and shared embed gate

**Files:**
- Modify: `src/TotalRecall.Infrastructure/Transcripts/TranscriptStore.cs`, `src/TotalRecall.Infrastructure/Storage/SqliteConnection.cs`, `src/TotalRecall.Cli/Commands/Transcripts/TranscriptsCommandBase.cs` (`CheckEmbedGate`, `EvaluateOwned`), `.../StatusCommand.cs`
- Create: `src/TotalRecall.Infrastructure/Transcripts/ArchiveGateCheck.cs`
- Test: `tests/TotalRecall.Infrastructure.Tests/Transcripts/TranscriptStoreReadOnlyTests.cs`, `ArchiveGateCheckTests.cs` (new)

**Interfaces (Produces):**

```csharp
public static TranscriptOpenResult TranscriptStore.OpenReadOnly(TranscriptLocation location);
internal static void SqliteConnection.LoadVectorExtension(MsSqliteConnection conn); // Open uses it too

public sealed record ArchiveGate(EmbedGateResult Gate, FingerprintState? Fingerprint, ArchiveFingerprint? Stored);
public static class ArchiveGateCheck
{
    // rules 1 and 2 from config; no embedder needed
    public static EmbedGateResult Preliminary(string provider, bool allowRemote, bool archiveActive, bool postgres);
    public static ArchiveGate Evaluate(ITranscriptStore store, string provider, bool allowRemote,
        bool archiveActive, bool postgres, EmbedderInspectionResult inspected); // does not dispose
    public static EmbedGateResult WithRecordedRefusal(EmbedGateResult gate, ArchiveFingerprint? current, EmbedRunRecord? record);
}
```

`OpenReadOnly` statuses match `Open(create: false)`: `Absent`, `Outdated`, `Refused` (archive-only file at the main path), `Failed` (including `ReadOnlyDatabase.PendingWalText`), `Opened`. The opened connection comes from `ReadOnlyDatabase.Open` plus `LoadVectorExtension`: no pragma, no migration. The store is used only for `Status`, `CountEmbedding`, `ReadEmbedRun`, `CheckFingerprint`, `ReadEmbedFingerprint`.

- [ ] **Step 1: Write the failing tests** (seed with `TranscriptStore.Open(create: true)` and the helpers beside `TranscriptStoreTests`)
  - `OpenReadOnly_NoFile_IsAbsentAndCreatesNothing` (directory listing empty before and after).
  - `OpenReadOnly_CleanlyClosedArchive_CountsAndLeavesBytesAlone`: `Status().Sessions`/`Chunks` equal the seed; file bytes and directory listing identical; no `-wal`/`-shm`.
  - `OpenReadOnly_LiveWriter_CountsAndAddsNoFile`: a second read-write connection held open; same counts, same listing.
  - `OpenReadOnly_OneSidecar_IsFailed`; `OpenReadOnly_OlderVersion_IsOutdatedAndNotMigrated` (version row unchanged).
  - `OpenReadOnly_WithVectors_AnswersCheckFingerprint`: returns `Match` for the seeded fingerprint (proves the extension is loaded).
  - `OpenReadOnly_Writing_Throws`: `Assert.ThrowsAny<Exception>(() => store.ForgetAll(now))`.
  - `Evaluate_OtherModelVectors_IsFingerprintMismatch`; `Preliminary_RemoteNotAllowed_IsRemoteNotAllowed`; `WithRecordedRefusal_SameProviderAndModel_IsDimensionRefused`, other model unchanged.
- [ ] **Step 2: Run and see them fail**

  Run: `dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~TranscriptStoreReadOnlyTests|FullyQualifiedName~ArchiveGateCheckTests"`
  Expected: build errors.
- [ ] **Step 3: Implement**, moving (not copying) the evaluation out of the command base and `StatusCommand`'s refusal override into `ArchiveGateCheck`. The base keeps `EmbedCheck`, disposal and the `NotReady` fallback for a null embedder (move that fallback into `Evaluate`).
- [ ] **Step 4: Run again, plus the command tests**

  Run: the Step 2 command, then `dotnet test tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj --filter "FullyQualifiedName~Commands.Transcripts"`
  Expected: PASS; `StatusCommandTests` unchanged.
- [ ] **Step 5: Commit** `refactor: Read the transcript archive without write access`

### Task 3: The `panel sync` command

**Files:**
- Create: `src/TotalRecall.Infrastructure/Panel/PanelSyncViewReader.cs`, `src/TotalRecall.Cli/Commands/Panel/PanelSyncCommand.cs`
- Modify: `src/TotalRecall.Cli/CliApp.cs` (`BuildRegistry`, beside `PanelStatsCommand`), `scripts/aot-sync-smoke.sh` (beside the `panel status --json` step, run `panel sync --json` and expect `"state":"joined"`)
- Test: `tests/TotalRecall.Infrastructure.Tests/Panel/PanelSyncViewReaderTests.cs`, `tests/TotalRecall.Cli.Tests/Commands/PanelSyncCommandTests.cs` (new)

**Interfaces:**
- Consumes: Task 1 (`Problem`, `Check`, `GitTooOld`), Task 2 (`OpenReadOnly`, `ArchiveGateCheck`).
- Produces:

```csharp
public sealed record PanelSyncView(PanelGitSection? Git, PanelArchiveSection? Archive);
public static PanelSyncView PanelSyncViewReader.Read(Func<TomlTable> loadTable, Func<string> dbPath,
    PanelSyncEnvironment? sync = null, Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect = null);
public static string PanelSyncViewReader.ToJson(PanelSyncView view);
```

One line of JSON (`PanelGitSection`/`PanelArchiveSection` mirror it). Times are Unix ms.

```
{"git":null|
  {"state":"unavailable","storage":"cortex"|"postgres"}
 |{"state":"broken","reason":s}
 |{"state":"notSetUp"}
 |{"state":"notJoined","remote":s|null,"branch":s|null}
 |{"state":"joined","remote":s|null,"branch":s|null,"lastSuccess":n|null,"lastError":bool,"waiting":n,"blocked":n},
 "archive":null|
  {"enabled":bool,"supported":bool,
   "counts":null|{"sessions":n,"chunks":n,"waiting":n,"failed":n},
   "uncounted":null|"absent"|"upgrade"|"unreadable",
   "embedder":null|{"ready":bool,"reason":s|null},
   "lastRun":null|{"at":n,"embedded":n,"remaining":n,"how":s}}}
```

Rules:
- The config table is loaded once (`ConfigLoader.ConfigFrom`, `TranscriptsSettingsFrom`); if that throws, both sections are null. Each section then has its own `try`.
- Git state, in this order: effective mode `cortex`/`postgres` -> `unavailable`; mode `git` and `Problem` -> `broken` with that text; mode `git` and `GitTooOld` -> `broken`, reason `"git: " + SyncSetupService.GitTooOldText`; mode not `git` -> `notSetUp`; missing database file or `NoRepository` or `NotJoined` -> `notJoined`; `Unreadable`, a `ReadOnlyOpen.Unknown` or a bad database path -> section null; else `joined`, `waiting` = pins + conflicts + held deletions, `lastError` = `Block.LastError is not null`.
- `remote` is `SyncSetup.displayRemote`; `remote`, `branch`, `reason` pass through `GitSyncStatusReader.Sanitise`.
- `supported` is false only for `postgres`; then nothing is opened and `counts`, `uncounted`, `embedder`, `lastRun` are null.
- `uncounted`: `Absent` -> `absent`; `Outdated` -> `upgrade`; `Refused`, `Failed`, a location error or a thrown read -> `unreadable`.
- `failed` is `EmbeddingCounts.GaveUp`.
- `embedder` only when `enabled` and counted. Preliminary gate first (no embedder built); then `inspect` (default `EmbedderInspection.InspectWithoutSideEffects`, disposed after), `Evaluate`, `WithRecordedRefusal`. `ready` = `CanEmbed`; `reason` is fixed by `EmbedState`: `RemoteNotAllowed` "the embedding provider is remote and allow_remote_embedding is off"; `DimensionRefused` "the provider's vectors do not fit the archive"; `FingerprintMismatch` "vectors were made by another embedding model"; any other not ready "the embedding model is not ready". Never `EmbedGateResult.Text`.
- `how` from `EmbedRunRecord.StoppedBy`: `done` "finished", `budget` "stopped by budget", `cancelled` "cancelled", anything else "stopped". Never `State`.
- Plain text form, in order, printing the same facts: `git sync: <state>` then one `  name: value` line per field; `transcripts: on|off|unknown` likewise. Null prints `unknown`.
- Usage `Usage: total-recall panel sync [--json]`; any other argument returns 2.

- [ ] **Step 1: Write the failing reader tests** (temp config, database and archive; assert on `ToJson` as parsed JSON)
  - `Cortex_IsUnavailable`, `Postgres_IsUnavailableAndArchiveUnsupported`.
  - `LocalMode_IsNotSetUp`; `GitModeNoRemote_IsBrokenWithStartupText`; `OldGit_IsBroken` (fake process, reason `git: found, but older than 2.28`).
  - `GitModeNoDatabase_IsNotJoined` and the database still does not exist.
  - `GitModeOneSidecar_GitIsNullArchiveUnreadable`.
  - `[GitFact] Joined_GivesCounts` (seeded conflicts, held deletion, pin, blocked row: `waiting` 3, `blocked` 1); `[GitFact] RecreatedRepositoryError_IsNotJoined`; in both, the error text is not in the JSON.
  - `[GitFact] RemoteWithCredentials_NeverAppears`: `https://user:s3cretToken@host/o/r` -> JSON lacks `s3cretToken`.
  - `UnreadableConfig_BothNull`; `UnreadableArchive_GitStillRead`.
  - `ArchiveAbsent_Outdated_Corrupt` -> `uncounted` `absent`/`upgrade`/`unreadable`, `counts` null.
  - `ArchiveOff_WithRows_HasCountsNoEmbedder`; `ArchiveOn_Ready`; `ArchiveOn_InspectionFails_FixedReason` (the thrown message and any path absent); `LastRunFailedState_SaysStopped` (record `State` text absent).
  - `NothingIsWritten`: every file under the temp root has the same bytes and no file was added, for a joined-not-git config and a full archive.
- [ ] **Step 2: Write the failing command tests** (seams as `PanelStatsCommandTests`): `Json_PrintsOneLineAndExits0`, `Plain_PrintsBothSections`, `UnknownArgument_Returns2`, `IsRegisteredAsPanelSync`.
- [ ] **Step 3: Run and see them fail**

  Run: `TR_GITSYNC_TESTS=1 dotnet test tests/TotalRecall.Infrastructure.Tests/TotalRecall.Infrastructure.Tests.csproj --filter "FullyQualifiedName~PanelSyncViewReaderTests"` and `dotnet test tests/TotalRecall.Cli.Tests/TotalRecall.Cli.Tests.csproj --filter "FullyQualifiedName~PanelSyncCommandTests"`
  Expected: build errors.
- [ ] **Step 4: Implement** the reader, the command (production constructor: `LoadEffectiveTable`, `ConfigLoader.GetDbPath`), registration and smoke step.
- [ ] **Step 5: Run again**, the Step 3 commands. Expected: PASS.
- [ ] **Step 6: Commit** `feat: Add panel sync, the read-only sync and archive state`

### Task 4: The tab's pure rules

**Files:**
- Create: `hooks/panel/sync-logic.js`, `hooks/panel/sync-logic.test.js` (picked up by `scripts/run-shim-tests.js` through `hooks/panel/`)

**Interfaces:**
- Consumes: Task 3's JSON; `jsonObject`, `isObject`, `syncAgeText` from `logic.js`; `drawable` from `now-logic.js`.
- Produces:

```js
export function readPanelSync(stdout) // {state:'ready', git, archive} (a half-formed section is null) | {state:'failed'}
export function syncViewModel({ read, unavailable, ending, isSyncing, now })
// { notice: string|null,
//   sections: [{ key:'git'|'transcripts', title:'GIT SYNC'|'TRANSCRIPTS', note: string|null, lines: string[], button: boolean }] }
```

`read` is null before the first read ends (`notice` `reading…`, no sections). `read.state` `unavailable` -> `notice` `not available here`; `failed` -> `notice` `could not read the sync state`.

Every engine string is made plain: `drawable`, then bidirectional controls and line separators (`\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069`) removed, newline and tab to a space.

Git section (`note`; `lines`; `button`):

| State | Model |
|---|---|
| `joined` | note `synced <syncAgeText>` or `not synced yet`; `last try failed`; `<remote> · <branch>`; `<n> waiting for you`, `<n> held back` when above 0; `syncing…` while `isSyncing`; then `ending`; button unless `isSyncing` |
| `notJoined` | `not joined on this machine`; repository when known; `total-recall sync join <address>`; hint |
| `notSetUp` | `share memories between machines through a private git repository you own`; `total-recall sync join <address>`; `for an empty repository:`; `total-recall sync init --url <address>`; hint |
| `broken` | `sync cannot run here`; the reason |
| `unavailable` | `git sync is not available with <storage> storage` |
| null | `unknown` |

`ending` shows in whatever state is drawn. A null `remote` or `branch` is left out. `HINT` is exactly `not on your PATH on a plugin install: ask Claude for the command`. `<address>` stays literal.

Transcripts section:

| Archive | Model |
|---|---|
| `supported` false | `not available with postgres storage` |
| off | note `off`; `stores your prompts and the replies, on this machine only, never synced`; `<n> sessions, <n> chunks` when sessions or chunks above 0; the uncounted line; `run in a terminal:`; `total-recall transcripts enable`; hint |
| on | note `on`; `<n> sessions, <n> chunks`; `<n> waiting for embedding`, `<n> could not be embedded` when above 0; `embedder ready` or `words only: <reason>`; `last embed <age> ago: <n> embedded, <how>` or `no embed run yet` |
| on, not counted | note `on`; the uncounted line |
| null | `unknown` |

Uncounted lines: `absent` `nothing stored yet`; `upgrade` `not counted: needs an upgrade`; `unreadable` `not counted: could not be read`.

- [ ] **Step 1: Write the failing tests**, `deepEqual` on the model, one per table row, plus:
  - `before the first read it says reading`; `an unavailable and a failed read give their notice`.
  - `a half-formed section is unknown and keeps the other`; `output that is not one object is failed`.
  - `a missing count is left out, never 0`.
  - `bidi and control characters are removed from remote, branch and reason` (input `a\u202eb\u0007c` -> `abc`).
  - `while syncing there is no button`; `the ending is one line under the joined state`.
- [ ] **Step 2: Run and see them fail**: `node --test hooks/panel/sync-logic.test.js` -> module not found.
- [ ] **Step 3: Implement `sync-logic.js`** (pure, no mod API).
- [ ] **Step 4: Run**: `node --test hooks/panel/*.test.js` -> PASS.
- [ ] **Step 5: Commit** `feat: Add the panel Sync tab's rules`

### Task 5: The tab in the panel, and docs

**Files:**
- Create: `hooks/panel/sync.ts`, `hooks/panel/sync-draw.tsx`
- Modify: `hooks/panel/register.tsx`, `hooks/panel/draw.tsx` (`VIEWS`, its filter), `hooks/panel/now.ts` (`showsPins` stays false for `sync`, no other change expected), `types/index.d.ts`, `hooks/panel/register.test.ts`, `docs/panel.md`, `AGENTS.md`

**Interfaces:**
- Consumes: Task 4; `viewOf` from `now.ts`; `findEngine`, `isDocked`, `logError`; `syncEndText`; `drawRule`, `insetOf`.
- Produces:

```ts
// types/index.d.ts: PanelNow['view'] gains 'sync'; PluginState gains syncTab: PanelSyncTab
export type PanelSyncTab = { read: PanelSyncRead | null; ending: string | null }
// PanelSyncRead: readPanelSync's answer, or { state: 'unavailable' }

// sync.ts, which alone reads and writes the syncTab atom; none of these rejects
export async function refreshSyncTab($): Promise<void>
export async function setSyncEnding($, ending: string | null): Promise<void>
export async function resetSyncTab($): Promise<void>
export async function syncDrawing($, isSyncing: boolean): Promise<SyncModel>
// sync-draw.tsx
export function drawSync({ Box, Button, Text }, model: SyncModel, press: { sync(): unknown },
  style: { isScrolling: boolean; isLined: boolean; width: number })
```

Behaviour:
- `refreshSyncTab` runs `<engine> panel sync --json` with `timeoutMs: 10000`, only while the view is `sync` and the pane is placed. One at a time; a call while one is out makes one more read follow it. Exit 2 (unknown command) -> `unavailable`; another exit, a throw or unreadable output -> `failed`, which does not replace a `ready` read; engine missing -> nothing stored.
- `resetSyncTab` empties the atom and gives up a read still out (a counter, as `resets` in `now.ts`). Call it wherever `register.tsx` calls `resetNow`.
- Triggers: `pressView('sync')` (and no `owePins` there), the end of `openPane`, a main-loop `turn.complete`, `tickMinute`, the end of `submitSync`.
- `submitSync` clears the ending when it starts and sets `syncEndText(result)` when it ends, unless a reset came between. The button calls the same `submitSync` through `$.clock.after(0, …)`.
- The tab is listed with `Search`'s condition (`hasSearch`), after `Stats`, labelled `Sync`, key `view-sync`. Its body draws the two sections and no command buttons; `Sync now` has key `sync-now`.

- [ ] **Step 1: Write the failing tests** in `register.test.ts` (version `2.1.355`; extend `joinedEngine` to answer `panel sync`)
  - `the Sync tab follows Stats on 2.1.355, and is not there before`.
  - `no panel sync run while another view is shown` (after turns and `clock` advanced 60 s).
  - `a press reads it once; a turn's end and a minute read again`; `not while the pane is closed`.
  - `opening the sidebar with Sync selected reads it`.
  - `before the answer it says reading…`; `a failed read keeps what was shown`; `with nothing kept it says could not read the sync state`; `exit 2 says not available here`.
  - `Sync now runs one sync, shows syncing… with no button, then the ending` (two presses, one `sync now` run; toast as `FINISHED`).
  - `a sync that ends while a read is out is followed by another read`.
  - `/clear while a read is out drops its answer and the ending`.
  - `the Sync tab submits nothing`: `submits` is `[]` and `mcp` calls are unchanged after all presses.
- [ ] **Step 2: Run and see them fail**

  Run: `d=$(mktemp -d)/copy && node scripts/panel-mod-copy.js "$d" && claude plugin test "$d"`
  Expected: the new tests fail.
- [ ] **Step 3: Implement** the files above.
- [ ] **Step 4: Docs.** `docs/panel.md`: a `## The Sync view` section after `## The Stats view` (the states of Task 4, when it reads, `Sync now`, the two differences from `sync status`); name `panel sync --json` under `## What it runs`; add `Sync` and `Sync now` to `## Buttons and what they send`; correct any sentence that counts the views. `AGENTS.md`: a `panel sync` row in WHERE TO LOOK beside `Panel stats command`, and in the panel-mod row "Five views" with a short `Sync` entry naming `sync.ts`, `sync-logic.js`, `sync-draw.tsx` and the `syncTab` atom.
- [ ] **Step 5: Verify**

  Run: `node --test hooks/panel/*.test.js`; `npm run test:shim`; `d=$(mktemp -d)/copy && node scripts/panel-mod-copy.js "$d" && claude plugin validate "$d" && claude plugin test "$d"`; `TR_GITSYNC_TESTS=1 dotnet test src/TotalRecall.sln --filter "Category!=Integration"`
  Expected: all pass. Existing tests on 2.1.355 that list every view tab get `Sync` added; no other expectation changes.
- [ ] **Step 6: Commit** `feat: Show git sync and archive state in a Sync tab`

## Plan review amendments (binding for the tasks named)

- **Task 5, wrapping:** every `lines` entry of the `Sync` view is drawn with `wrap="wrap"`, never truncated; `register.test.ts` asserts it on the command and hint texts.
- **Task 5, reset during a sync:** `sync.ts` returns a token when a run starts and `setSyncEnding` takes it, so an ending is dropped when a reset came between. Test: `/clear` while `sync now` is held, then release it; no ending line appears.
- **Task 4, signature:** `syncViewModel` takes no `unavailable` parameter; that case is `read.state === 'unavailable'`.
- **Task 3, tests:** `NothingIsWritten` runs on a joined git-mode machine, also with the `no-hooks` directory and the empty file removed, as a `[GitFact]`; every other git-mode case passes a fake `PanelSyncEnvironment`, so no plain test starts the machine's git.

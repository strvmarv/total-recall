# Git sync, milestone 1b-iii part 6: `sync now`, the `sync` block and the verbs

Parent: #159, Part 6 (docs/superpowers/specs/2026-11-21-git-sync-review-secrets-design.md)

Date: 2026-11-28. Status: draft for review. Part of #93 (git sync); sub-ticket #166 of the parent #159. The parent spec
(`2026-11-21-git-sync-review-secrets-design.md`) governs: this document is the engineering design of its Part 6 and follows its
"Shared decisions" (one item store, answers per item, approval through the pin path, text from the repository is data, nothing deleted
that the rules do not prove, tests are the verification). The umbrella design is `2026-11-15-git-sync-design.md` ("Setup flow" for
`sync now` and `sync status`, "Safety checks", "Failure handling", "Observability"); the cycle is `2026-11-18-git-sync-cycle-design.md`
and the store opening rule (never `new SqliteStore(dbPath)`, whose orphan sweep deletes rows) is `2026-11-16-git-sync-verbs-design.md`.
Parts 1 to 5 are merged (#167, #170, #171, #174, #175). Where this document is more precise it wins for this part; every departure is
listed under "Departures".

## Goal

This part gives the cycle its first caller and makes git sync visible. After it:

- `total-recall sync now` runs **one full cycle in the foreground** for the real local store and prints what changed, in plain lines
  and counts (no memory text). It exits `0` when done, `3` (`deletions-held`) when done with any held deletion still waiting for the
  person, `4` (`format-too-new`) on a repository written by a newer total-recall, `5` (`not-joined`) on a machine that has not joined,
  `1` on any other refusal or failure and `2` on a usage error;
- `sync status` and the MCP `status` tool show **one `sync` block** read by one reader: remote, branch, last success, last error,
  blocked entries, rejected records, ineligible ids, apply failures, pins awaiting review, conflicts, held deletions, clock warnings,
  the newer-format stop and the damaged clones kept aside. The MCP `status` result also gains `storage` (the mode string the server runs
  in), and its `sync` field is `null` unless that string is exactly `git`;
- the existing stop on a newer repository format and the existing sideline of a damaged clone (once per process, nothing deleted) are
  **reported** by `sync now` and `status`; their behaviour and tests are kept;
- the `sync` verbs (`init`, `join`, `leave`, `now`, `status`, `unblock`, `review`) **appear in help**; `GitSyncCycleCallerTests` allows
  exactly one caller of the cycle, `SyncNowService.cs`;
- Part 4's two deferrals are closed: `sync review show <id> [--loser <n>]` prints an item **uncut** (still delimited as data), and a
  merged text that `sync review merge` accepts always gives a record the push accepts.

Success: with a database, a local bare repository and an injected embedder, `sync now` on two machines moves memories both ways and
reports them; a newer manifest makes `sync now` exit 4 and leaves rows, entries and the repository as they were; a damaged clone is
moved aside, re-cloned and reported; both status forms show the same counts; the existing checks, the shim tests, the catalog check and
the release build pass with no new warning.

## Non-goals

- Any automatic run: the scheduler, `session_start` and `session_end` integration, the `sync` block of `session_start`, the arrivals
  text, hints, the `sync_review` MCP tool and MCP progress notifications (milestones 2 and 3). The MCP process still never runs a cycle.
- `--json`, the full exit-code table (`repo-exists`, `needs-auth`, `public-repo`, `no-git` as distinct codes), `sync doctor`, `gh`
  repository creation, the `sync-setup` skill, `docs/git-sync.md` and host manifests (milestone 4).
- Running the first cycle from `init` or `join`, and live per-step progress (milestones 4 and 3).
- The legacy alias pass and the withhold rule (milestone 5).
- A web UI badge, a "Sync now" button or a Config page block (the data rides on `status`; showing it is later work).
- Any change to `GitSyncCycle`'s behaviour, the record format, `SyncMerge.decide`, the schema or the meaning of an existing exit code.

## Decisions the owner made (recorded, not reopened)

- **O1.** The `deletions-held` exit code is **3**, given when a cycle ends `Done` and **any** `held-delete` item is `open` after it
  (not only one held in this run). A refused, failed, busy, not-joined or cancelled cycle always wins with its own code. 0, 1 and 2 keep
  their meaning.
- **O2.** The MCP `status` tool carries the `sync` block only when the engine really runs in git mode. When git mode failed and the
  server fell back (`sqlite (git failed)`), or the mode is `sqlite`, `cortex` or `postgres`, the field is `null`, and the mode string
  says the rest.

## Design

### D1. `SyncNowService`: the production composition of one cycle

A new `public sealed class SyncNowService(ReviewEnvironment env, string? machineLabel = null)` in
`src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs` with one `Task<SetupResult> RunAsync(CancellationToken ct)`. It is not named
`GitSyncCycle*` so the caller test can name it exactly (D9). It reuses `ReviewEnvironment` (setup environment, lazy embedder, hot limit,
pinned limit; built by `SyncSetupFactory.CreateReview`) because a cycle needs exactly what an answer needs. Reason: one environment, one
factory, and the store pattern of `ReviewService.RunAsync` and `SyncSetupService` (`SyncSetupService.cs:239-270`) is copied, not
re-invented. In order, refusing before it creates anything when a check fails:

1. a settings load error is `failed`;
2. the effective mode (`env.Setup.EffectiveMode`, the `SyncSetup.effectiveMode` reduction) must be exactly `git`, else `wrong-mode`
   (`sync now runs only in git mode; storage.mode is "<mode>"`; `sync join <address>` turns it on). This is what stops `sync now`
   after `sync leave`, which keeps the identity (the cycle itself never reads the mode);
3. `[git_sync] remote` absent is `not-joined`; a remote `SyncGit.validateRemote` refuses is `bad-remote`; no branch is `bad-branch`;
4. no database file is `not-joined` (nothing is opened or created);
5. **the local identity, read-only, before anything is created:** `ReadOnlyDatabase.Open` and `ReadOnlyMeta` (as `sync status` does,
   `SyncSetupService.LeaveStatus.cs`), a `RepoGuard` built with no git client, and `EvaluateIdentityAsync(null)`: a `NotJoined` join
   state is `not-joined` with `SyncIdentity.reasonText`, an unverified host is `host-unverified`. A machine that never joined, whose
   remote changed or whose data directory was copied therefore ends here, with no sync directory, no lock file and no migration
   (acceptance criterion 5). The read-only handle is closed before step 7. When `ReadOnlyDatabase.Open` reports `Unknown` (a pending write-ahead log, an open error) or a read throws, the early check is **skipped**, never read as `NeverJoined`: the service goes on to step 6, and the cycle's own identity check under the lock stays the authority (its read-write open repairs the log);
6. `GitExecutable.TryFind` and `GitClient.VersionAsync`: `no-git`, `git-too-old`;
7. `GitSyncPaths.For(db, remote, ci)`, `EnsureCreated`, the sync lock with the verbs' 3 s wait (`busy`), `LegacyDatabaseProbe.Check`
   (`failed`), `SqliteConnection.Open(path, pooling: false)`, `MigrationRunner.RunMigrations`, a **borrowed** `new SqliteStore(connection)`,
   and `new RepoGuard(env.Setup.Settings, store, client, env.Setup.Host, env.Setup.Probe, env.Setup.Clock)`. The cycle repeats the identity
   check under its own lock and stays the authority (a change between step 5 and the cycle, or a repository recreated on the remote, is
   reported as the cycle reports it, D2);
8. `guard.CheckPublicAsync()`: its notice goes to `env.Setup.Report` (standard error); a public repository is `public-repo`. The
   umbrella's "first cycle of every process" check is this one: the cycle has no public check (verified: only `init` and `join` call
   `CheckPublicAsync`, `SyncSetupService.cs:271`), and a `sync now` process runs exactly one cycle;
9. the lock handle is released, the start line `syncing with <displayRemote> (branch <b>)...` goes to `Report`, the embedder is made
   (`env.Embedder()`: building `OnnxEmbedder` is cheap, its model loads on the first `Embed`; a factory that throws, such as `openai`
   without an endpoint, is `failed` with its message and nothing runs), and
   `new GitSyncCycle(client, guard, store, embedder, paths, new CycleSettings(remote, branch, machineLabel ?? Environment.MachineName,
   env.HotMaxContentChars, LockWait: 3 s, Settings.DeleteGuardPercent), clock, nowMs)` runs `RunAsync(ct)` once. The cycle takes the
   lock itself (`GitSyncCycle.cs:139`); the service cannot hold it across the call (a second `FileShare.None` open in one process fails),
   so the gap is microseconds and a taker in it makes the cycle `Busy`, which is the honest answer;
10. after the cycle, the status reader (D5) runs on the same connection, and the outcome, the summary and the block are reduced to
    `SyncReport.NowFacts` (counts, a few strings) and rendered by Core (D3). A reader that fails after a `Done` leaves the block
    unread: the exit code is then 0 (the held count is unknown) and a note says `the waiting counts could not be read: <reason>`. The
    embedder and the connection are disposed.

A cancellation before step 9 (the lock wait, `VersionAsync`) is `cancelled`, exit 1, nothing recorded.

The machine label is the OS machine name, as `GitSyncPusher`'s constructor documents (`GitSyncPusher.cs:70`); the recorded machine id is
not a label. Nothing else in the cycle's contract changes: the service passes values, the cycle reads no configuration.

### D2. Refusal names and exit codes

`SyncSetup.Refusal` gains `NotJoined` (`not-joined`) and `Cancelled` (`cancelled`); `FormatTooNew`, `Busy`, `WrongMode`, `PublicRepo`,
`NoGit`, `GitTooOld`, `HostUnverified`, `BadRemote`, `BadBranch` and `Failed` exist and are reused. A pure `SyncReport.nowExitCode`
maps the ending to the code; the service returns a `SetupResult` with that `ExitCode` and the CLI prints it with
`SyncCommandBase.Print` (results on standard output, then `refused: <name>: <text>`, then `note:` lines on standard error).

| Ending | Code | Standard error |
|---|---|---|
| usage error (any argument) | 2 | `sync now: unexpected extra argument` and the usage |
| preflight `not-joined` (D1 steps 3, 4, 5), cycle `NotJoined`, or cycle `Refused` whose reason is a not-joined text (D4) | 5 | `refused: not-joined: <reason>` (a cycle `NotJoined` carries none: the text of `SyncIdentity.reasonText NeverJoined`) |
| cycle `Refused(reason, "fetch")` whose reason is the newer-format text (D4) | 4 | `refused: format-too-new: <reason>` |
| any other preflight refusal; cycle `Refused` (other), `Failed`, `Busy`, `Cancelled` | 1 | `refused: <name>: <text>` (`failed`, `busy`, `cancelled`) |
| cycle `Done` and at least one `open` `held-delete` item after it (read by D5) | 3 | `note: deletions-held: <n> deletions wait for your answer: total-recall sync review list` |
| cycle `Done`, no open held deletion | 0 | notices only |

Precedence is the table's order from the top: the first row that holds decides. A cycle `Refused` at any step (`identity`, or `fetch` for a repository recreated on the remote) whose reason is a
`SyncIdentity.reasonText` value is `not-joined`,
code 5, as the umbrella names a different `repo_id`; any other `Refused` is 1. A `Failed` push whose `Published` is `Yes` or `Unknown` adds
`note: the commit may have reached the repository; the next sync checks`. `approved` held deletions (accepted, carried out by the next
sync) do not count for code 3: they wait for the sync, not the person. These codes are stable: milestone 4 adds codes for the names the
umbrella lists and keeps 3, 4 and 5. The codes 4 and 5 are this part's own choice (the owner's O1 fixes only 3): the umbrella names
`format-too-new` and `not-joined` for `sync now`, and nothing else is added here (Departures).

### D3. What `sync now` prints

A pure `SyncReport.renderNow : NowFacts -> string list` (Core, the project's habit for `renderStatus`), fed by the service from these
fields only; a zero count drops its part, and a line with nothing left is not printed:

- `cloned the repository` (`CycleSummary.Cloned`, no sideline); `the local copy of the repository was damaged: moved aside to <path>,
  nothing deleted; cloned again` (`SidelinedClone`);
- `this machine: <New> new, <Content> text, <Tags> tags, <Sticky> pin, <Tier> tier changes, <LocalDeletions.Count> deleted` or
  `this machine: no changes` (`ScanSummary`); `held back from the push: <Scan.Blocked.Count> newly blocked (a token or private key):
  total-recall sync status lists them`;
- `the repository: nothing new` (`FetchResult.NothingNew`), else `pulled: <Inserted> new, <Updated> updated, <Deleted.Count> deleted,
  <ColderTier.Count> moved to a colder tier` (`ApplySummary`); `<Held.Count> deletions held for your answer` with
  `(the delete guard stopped them)` when `GuardTripped` is not empty; `the repository's history could not be proven: nothing was
  deleted` when `Proven` is false; `<Failed.Count> could not be applied and are tried again next sync`, `<Rejected.Count> records were
  rejected`, `<Deferred.Count> changed while syncing and wait for the next sync`;
- `pushed <first 12 of Commit>: <New> new, <Changed> changed, <Removed.Count> removed` (`PushOutcome.Pushed`), `nothing to push`
  (`NothingToPush`), `not pushed: the pull is not complete; the next sync pushes` (`PushSkipped`); `<Blocked.Count> not pushed: total-recall
  sync status lists them`, `<Deferred.Count> changed during the push and wait for the next sync` (`PushSummary`); `pushed after <Attempts>
  tries (another machine pushed at the same time)` when `Attempts > 1`;
- `waiting for you: <pins> pins, <conflicts> conflicts, <held> held deletions: total-recall sync review list`, from the block read after
  the cycle (D5), on every ending that read it.

Nothing prints memory text, tags, project, scope or ids; the only repository-derived text is a refusal or failure reason, already one
line (`GitSyncFetcher.OneLine`, `SyncCycle.errorLine` rules) and passed through the reader's sanitiser (D5) before printing. A first
sync of a large store prints the start line, then nothing until the cycle ends; no per-entry output and no per-step progress (`OnStep`
stays internal; progress is milestone 3).

### D4. Reporting the newer-format stop and the damaged clone

**Newer format.** The cycle returns `Refused(reason, "fetch")` with the text `GitSyncFetcher.FullRefusal` builds
(`GitSyncFetcher.cs:238`) and records `<time> fetch Refused: <reason>` (`GitSyncCycle.cs:188`). To recognise it without parsing free
text in two places, Core owns the text: `SyncCycle.newerFormatReason (version: int) : string` returns exactly today's text, the fetcher
calls it (same bytes, so `GitSyncFetcherTests` and `GitSyncCyclePullTests` are untouched), `SyncCycle.isNewerFormatReason` recognises a
reason and `SyncCycle.isNewerFormatError` a stored line (`<okValue> fetch Refused: ` followed by such a reason). `SyncIdentity.isNotJoinedReason`
recognises a reason equal to `SyncIdentity.reasonText` of any `NotJoinedReason`, so `sync now` maps a cycle `Refused` carrying one to
`not-joined` (D2) without parsing free text. `sync now` maps it to
`format-too-new` (code 4); the reader sets `formatTooNew` from `git_sync_last_error`, so it shows until the next `Done` deletes the
line, i.e. after the update. "Writes nothing" is read as the existing test reads it (`GitSyncCyclePullTests.cs:56-90`): no apply, no
push, no clone change and `last_ok` kept; the scan before the fetch may stamp rows and the error line is written, as today.

**Damaged clone.** The cycle moves a damaged clone to `repo.broken-<UTC>` (`CloneSideline.Move`, once per instance) and reports the path
only in `Done`'s `SidelinedClone`; a second damage in the process is `Failed("clone", "CloneUnusable", ...)`, recorded as the last
error. The persistent record is the directory itself: the reader counts the directories beside the clone whose name starts with
`<clone name>.broken-` and keeps the newest by stamp, then numeric suffix (the stamp is `yyyyMMddHHmmss`, then `-2`, `-3`, ... so `-10` is newer than `-9`). Reason: no new write, no
schema or `_meta` key, and it stays true until the person removes a copy by hand. Many copies show as a count and the newest path; status
never deletes one. `sync init`/`join` sidelines of an unreadable clone use the same label and are counted too (they are damaged clones
as well). A `sync now` process builds one cycle, so "once per process" is once per `sync now`.

### D5. One `sync` block, one reader

A Core record `SyncReport.Block` and a public reader `GitSyncStatusReader.Read(MsSqliteConnection, SyncStatusSource)` in
`src/TotalRecall.Infrastructure/GitSync/GitSyncStatusReader.cs` (`SyncStatusSource(string? Remote, string? Branch, string?
CloneDirectory)`). Count-only statements on the given connection, no review text read, no transaction, no lock, no write, nothing
created; used by `sync status` (read-only connection), by `SyncNowService` (after the cycle) and by the MCP `status` handler (the
server's connection), so the three never disagree. Fields:

| Field | Meaning, unit | Source |
|---|---|---|
| `Remote`, `Branch` | configured remote through `SyncSetup.displayRemote`; branch | `[git_sync]` (the source) |
| `LastSuccess` | UTC instant of the last `Done`; the age is computed by each renderer | `_meta git_sync_last_ok`, exact `okValue` format; unparsable is none |
| `LastError` | the stored line, sanitised (D5 note), at most `SyncCycle.maxErrorLineChars` (500) | `_meta git_sync_last_error` |
| `FormatTooNew` | the last error is the newer-format stop | `SyncCycle.isNewerFormatError` |
| `Blocked` | active rows with a `blocked_reason` | `git_sync_entry` (the `ReadBlocked` predicate) |
| `Rejected`, `Ineligible`, `ApplyFailed` | issue rows of each kind (every row is open: a fixed one is deleted) | `git_sync_issue` grouped by `kind` |
| `ApplyFailedMaxAttempts` | the largest `attempts` of the `apply-failed` rows | same statement |
| `PinsAwaitingReview` | `new-pin` and `pin-edit` items in `open` or `unseen` | `git_sync_review` grouped by `kind, state` |
| `Conflicts` | `conflict` items in `open` or `unseen` | same |
| `HeldDeletions` | `held-delete` items in `open` (waiting for the person; drives code 3) | same |
| `HeldDeletionsAccepted` | `held-delete` items in `approved` (answered, carried out by the next sync) | same |
| `ClockWarnings` | kind names of this machine's clock that were ever seen (`clock-reset`, `clock-unreadable`, `far-future`, `exhausted`); the status line reads `clock warnings (ever seen)` | `_meta git_sync_clock_warning` (`clock: a,b`; another text is one kind `unknown`) |
| `SidelinedClones`, `NewestSidelinedClone` | damaged copies kept beside the clone; the newest path | the file system (D4) |
| `Unreadable` | why the counts could not be read (no `git_sync_*` table, a read error); counts are then zero and unused | the reader |

The sanitiser is the review list's (`ReviewService.ShownText` with no cap, then newline and tab to a space): control characters, line and
paragraph separators and bidirectional controls removed. The last error can quote a git stderr line or a remote's message (for example a
push-protection refusal); it is shown as data, one line, capped, and never as an instruction. The MCP block carries counts plus this one
sanitised line; the CLI also lists blocked ids as today (`ReadBlocked`).

### D6. `sync status`

`SyncSetup.StatusFacts` gains `Sync: string list`; `renderStatus` prints it where the fixed line
`last sync: never (this build does not run the sync cycle)` was (`SyncSetup.fs:349`), after the `blocked` section. The lines come from
`SyncReport.renderBlock now block` (the remote, branch and blocked list are already printed above and are not repeated). Example:

```
last sync: 2026-11-28T10:15:02Z (12 minutes ago)
last error: none
rejected records: 0
ineligible ids: 1
apply failures: 2 (most attempts: 3)
pins awaiting review: 1
conflicts: 1
held deletions: 3 waiting for you (1 accepted, carried out by the next sync)
clock warnings (ever seen): none
damaged clones kept: 2 (newest: /home/me/.total-recall/sync/3f.../9a.../repo.broken-20261128094501)
waiting for you: total-recall sync review list
```

`last sync: never` when there is no `git_sync_last_ok`; `repository format: newer than this build: update total-recall` after
`last error` when `FormatTooNew`; `last sync: unknown (<reason>)` alone when the block is unreadable or there is no database. The
`waiting for you` line appears when pins, conflicts or open held deletions are above zero. `sync status` keeps its contract: read-only,
no lock, no network, creates nothing, exit 0.

### D7. MCP `status`

`StatusResultDto` gains `storage` (string) and `sync` (`SyncStatusDto?`), both in `JsonContext.cs`. `StatusOptions` gains
`StorageMode` (default `"sqlite"`), set by each `Open*` from the storage string it already builds (`ServerComposition.cs:296-309`).
`StatusHandler` gains an optional `Func<SyncReport.Block>?`; `OpenSqlite` passes one, over `GitSyncStatusReader` on the server's own connection (`conn`)
with the source from `cfg.GitSync` and `GitSyncPaths.For(resolvedDbPath, remote, ci)`, **only when its `storageMode` is exactly
`"git"`** (`OpenGit` ends in `OpenSqlite(..., "git", ...)`, `ServerComposition.cs:344`; the fallback passes `"sqlite (git failed)"`).
Wire form: the context's `DefaultIgnoreCondition = Never` emits `"sync": null` in every other mode, as it already does for
`lastCompaction`, `syncBacklog` and `backgroundTasks`; no per-field `WhenWritingNull`, so the shape stays uniform. Reason: one
convention, and `StatusHandlerTests` already asserts literal nulls.

```json
"storage": "git",
"sync": { "remote": "git@github.com:me/memories.git", "branch": "main", "lastSuccess": "2026-11-28T10:15:02.123Z",
  "lastError": null, "formatTooNew": false, "blocked": 0, "rejected": 0, "ineligible": 1, "applyFailed": 2,
  "applyFailedMaxAttempts": 3, "pinsAwaitingReview": 1, "conflicts": 1, "heldDeletions": 3, "heldDeletionsAccepted": 1,
  "clockWarnings": [], "sidelinedClones": 2, "error": null }
```

The MCP block omits the sideline path. A reader exception sets `error` (one sanitised line) and never fails the tool. `catalog.json`
holds only names, descriptions and input schemas, and neither changes, so the catalog check is unaffected; the web UI type `StatusResult`
ignores the new fields.

### D8. Advertising the verbs

`SyncCommandBase.Hidden` and `ReviewCommand.Hidden` are removed (the interface default is `false`; `ICliCommand.Hidden` stays for other
uses). A new `src/TotalRecall.Cli/Commands/Sync/NowCommand.cs` (`Group "sync"`, `Name "now"`, no arguments, description `Run one git sync
in the foreground and report what changed: sync now`) is registered in `CliApp` after `JoinCommand`. Its constructors inject an
`IEmbedder` factory and a `CancellationToken` for tests, as `ReviewCommand` injects its terminal test and `BackfillCommand` its token.
`init` and `join` keep their behaviour and do not run a cycle; their second line
`this machine is set up for git sync (storage.mode = "git"), but syncing memories is not part of this build yet`
(`SyncSetupService.Init.cs:157`, `.Join.cs:90`) becomes ``this machine is set up for git sync (storage.mode = "git"); run
`total-recall sync now` to sync your memories``. `StatusCommand`'s description becomes `Show this machine's git sync setup and state
(read-only): sync status`.

### D9. `GitSyncCycleCallerTests`, tightened

Today the test allows any file whose **name starts with** `GitSyncCycle` (`GitSyncCycleCallerTests.cs:36-43`), so a new
`GitSyncCycleFactory.cs` would pass silently. After this part it lists repo-relative paths exactly: the cycle's four files
(`GitSyncCycle.cs`, `.Attempt.cs`, `.Clone.cs`, `.Push.cs`) plus the one caller
`src/TotalRecall.Infrastructure/GitSync/SyncNowService.cs` for `GitSyncCycle`; the pusher's five files plus `GitSyncCycle.Push.cs` for
`GitSyncPusher`. It asserts that no other `.cs`/`.fs` file under `src/` names either word, that every listed file exists, that the caller
file names `GitSyncCycle` (so the allow-list cannot rot into an empty rule) and that the set of non-cycle files naming it is exactly
`{SyncNowService.cs}`. Consequence for authors: `SyncReport.fs`, `NowCommand.cs`, the reader and the server code must not name the cycle
or the pusher, not even in a comment.

### D10. One item in full: `sync review show`

`ReviewService.Show(string entryId) : ReviewListing` returns the items of one id built by the list's code with the cap lifted
(`ShownText(text, int.MaxValue)`; every other sanitising rule stays), so the shown hash is the same live hash and the `--shown` rules of
`keep`, `swap`, `merge`, `approve` and `decline` are unchanged. `sync review show <id> [--loser <n>]` prints them with the list's
`ItemLines` (every text line behind `| ` between the delimiter lines, so a text cannot end its block); `--loser <n>` (an integer of 1 or
more, else usage, exit 2) prints the conflict header and only loser `n`'s block. No item for the id prints `nothing to review for this
id` (exit 0, as `list`); `--loser` without a conflict item is `no-conflict-item`, an out-of-range `n` is `unknown-loser` (exit 1).
Read-only like `list`: no lock, nothing created. Reason: one verb in the existing family, no new refusal name, data stays delimited.

### D11. Merge cap headroom

`MaxMergeTextBytes` (262144) equals `SyncValidation.maxRecordBytes`, so a maximum merge gives a record the push blocks as `too-large`
(a `swap` can do the same with a long local loser). A fixed lower cap cannot be proven safe (the writer escapes `"` and `\` to two bytes
and the record's other fields vary), so the rule checks the record itself, in `SetConflictText` (the one place both `swap` and `merge`
write a text, `ReviewService.Conflicts.cs:260-300`): after the fresh stamp is issued (`:294`), the record the push would write is built **with the push's own code**: `SyncPush.planChanged`
over the row's parsed base (`ParsedRecord`: `ConflictFacts` carries `parsed.Parsed` instead of only its `Record`, so the unknown content
and the stored tier stay in), the entry as it stands after `ApplyText` (the scan's local view) and the row's stamps with the fresh content
stamp (`GroupStamps(fresh, row.StickyStamp, row.TierStamp)`, the row as it is written, after `DropBeatenTierStamp`), so the source change and any pending pin or tier stamp are in it too; the plan
is mapped to a `RecordPatch` by the pusher's `ToPatch` (non-repush branch), which moves unchanged into an internal helper
`PushPatch.cs` (it names neither the cycle nor the pusher, D9) that the pusher and the answer both call, and applied by
`RecordPatcher.Patch`; a stale sticky or tier group is left out as the push leaves it (not a refusal), and `nothingToWrite` cannot occur because the fresh stamp is above the base's; `SyncValidation.checkWritable(result.Record, result.Bytes.Length)` runs on what the patcher returns (the push's
check at `GitSyncPusher.Plan.cs:271-275`, no separate `RecordWriter.Write`). `TooLarge` refuses with the existing `bad-merge-text`
(`the chosen text would make the memory's record <n> bytes, over the 262144-byte limit; nothing changed`), exit 1, rolled back with the
stamp. A patch failure (`MissingTierStamp`, `NotEncodable`) is `failed`, nothing changed. A row flagged for a repush after a reset is outside the
guarantee (the push then writes the base's groups). The 262144-byte pre-check and the CLI's
`MaxTextFileBytes` stay as cheap early limits. Other blocks (tag count, a token: Part 1) are not this check's to judge. The guarantee is
exactly: an accepted text is never blocked as `too-large` by the next push while the memory's tags, project, scope, source, pin and tier are unchanged (a
later pin or tier move adds stamps and is an ordinary edit under the push's own limit).

### D12. Ctrl-C

`TranscriptsCommandBase.WithCancelKey` (`:355-371`) is synchronous: its `finally` removes the handler and disposes the token source when
`run` returns, which for an async cycle is when the task is created, not when it ends. `NowCommand` therefore has its own async scope,
`CancelKeyScope.RunAsync<T>(Func<CancellationToken, Task<T>> run, ...)`, which subscribes the handler, **awaits** `run` inside the `try`
and removes the handler and disposes the source only after the awaited task ended. It takes the subscribe and unsubscribe actions as
optional parameters (default `Console.CancelKeyPress`), so a test can prove the lifetime, and it reuses the public
`KeepProcessOnCancelKey` decision: the first press cancels the token and keeps the process, the cycle returns `Cancelled` at its next
check (per step and per applied entry, `GitSyncApplier.Pull.cs:413`), which records nothing, and the command prints
`refused: cancelled: the sync was stopped; nothing was recorded and the next sync starts over` and exits 1. A second press ends the
process: the operating system releases the lock, SQLite rolls back an open transaction, and a push cut after its command is repaired by
the next apply (the cycle design's guarantee). Once the push command succeeded the cycle is `Done` whatever the token says. A test
token injected into the command skips the scope, as in the other commands.

## Failure and edge behaviour

| Case | Result |
|---|---|
| another `sync now`, or a review answer, holds the lock (the MCP process takes no lock until milestone 2) | preflight or cycle `busy`, exit 1, nothing recorded |
| network or auth failure mid-cycle | `Failed(fetch|push, <kind>, ...)`, exit 1, error line recorded; entries applied before it stay applied; stamps stay pending |
| Ctrl-C | D12 |
| `Refused` / `Failed` / `Busy` / `NotJoined` / `Cancelled` | D2 |
| config not in git mode, or after `sync leave` | `wrong-mode`, exit 1, nothing created or locked |
| no database file, no remote, never joined, copied data directory | `not-joined`, exit 5 |
| the clone directory is missing | the cycle clones it (`cloned the repository`); its existing proof rules apply |
| the embedder cannot load its model | each pulled insert or update fails as `apply-failed` with the embedder's message, is reported and retried next sync; the push still runs |
| the MCP server writes while `sync now` runs | SQLite serialises; an entry that changed between plan and transaction is deferred (existing) |
| a public GitHub repository | `public-repo`, exit 1, before any cycle; an unknown answer warns once and proceeds |

## Safety review

`sync now` can delete local memories (proven remote deletions), remove records, publish memories and pins, and overwrite text by the
clock. Every one already has its guard, all merged: the delete guard and the proof rule (1b-ii; an unproven or guard-tripped deletion
becomes a `held-delete` item), the secret scan in the scan and again in the push (Part 1, #167), held deletions answered only per item
(Part 2, #170), pins and pin edits held for approval (Part 3, #171), conflict losers kept (Part 4, #174), aliases never duplicated or read
as deletions (Part 5, #175). The only new gates are the mode check and the public-repository check (D1 steps 2 and 8); the cycle,
`SyncMerge` and the pusher are unchanged. The block exposes counts, a display-safe remote and one sanitised error line, never memory
text.

## Tests (what proves it)

- **Core** (`tests/TotalRecall.Core.Tests/SyncReportTests.fs`, new; `SyncSetupTests.fs`, `SyncCycleTests.fs`): `nowExitCode` for every
  ending and the precedence (a failure with open held deletions is 1; `Done` with only `approved` held deletions is 0); `renderNow`
  lines per summary field and the dropped zeros; `renderBlock` for never, an age, an unreadable block, the format line and the waiting
  line; `newerFormatReason` equals today's text, and both recognisers; the five `renderStatus` tests now expect the block lines instead
  of `last sync: never (this build ...)` (`SyncSetupTests.fs:208-269`); the new refusal names.
- **Reader** (`tests/TotalRecall.Infrastructure.Tests/GitSync/GitSyncStatusReaderTests.cs`): each count from seeded rows, states that
  do not count (`resolved`, `declined`, `approved` pins, a `forgotten` blocked row), max attempts, the last-ok parse, the sanitised and
  capped error, clock kinds, sideline count and newest among `broken`, `partial` and `left` directories, no tables, a read-only connection.
- **Service** (`SyncNowServiceTests.cs`, with `SetupRig`, a `BareRemote` and the test `FakeEmbedder`): a database with only a `-wal` sidecar
  skips the early identity check and still syncs (never a false `not-joined`); two machines push and pull through
  `sync now`; each refusal of D1 creates nothing (a database, the sync directory or a lock file) where the table says so; after `sync
  leave` it refuses; busy when the lock is held; a newer manifest gives code 4, rows and entries unchanged, the remote unchanged and the
  block's `FormatTooNew`; a damaged clone is moved aside, re-cloned, reported and counted by the reader, nothing deleted; a guard-tripped
  remote deletion gives code 3 and a later `accept` plus `sync now` gives 0; a cancelled token records nothing; a damaged clone twice in one process is already covered by `GitSyncCycleCloneTests` (kept unchanged); the public check refuses a
  public GitHub slug through a fake probe; the init/join line names `sync now` (`SyncSetupInitTests`, `SyncSetupJoinTests` updated).
- **Status** (`SyncSetupLeaveStatusTests.cs`): the block replaces the fixed line (`:142`, `:363`, `:371`), and status still creates
  nothing.
- **CLI end to end** (`tests/TotalRecall.Cli.Tests/Commands/Sync/SyncCommandTests.cs`): `sync init` then `sync now` against a local bare
  repository with an injected embedder: exit 0, the report lines, then `sync status` shows `last sync:` with a time (`:180` updated);
  extra argument exits 2; `sync review show` prints a loser over the pinned cap uncut and delimited, `--loser` picks one, out of range is
  `unknown-loser`; a merge at the old cap whose record would exceed 262144 bytes is `bad-merge-text` (`:1437-1450` updated) and one
  just under the computed limit is accepted and later pushed.
- **Help** (`tests/TotalRecall.Cli.Tests/HiddenCommandTests.cs`, kept under its name: it still tests the `Hidden` mechanism with stubs):
  the top-level help lists the `sync` group; the group help lists seven verbs, `now` included, and each answers its own help; the
  stub tests stay; `NoUserFacingDocumentNamesTheSyncCommands` is **removed** (the verbs are now meant to be named; inverting it would
  pin which documents mention them, which milestone 4 changes).
- **Cancel scope** (`CancelKeyScopeTests.cs`, Cli): the handler stays subscribed until the awaited run ends and is removed after it, also
  when the run throws; the handler the scope gives out cancels the token on the first call and keeps the process; a second call ends it.
- **Caller** (`GitSyncCycleCallerTests.cs`): D9's assertions, plus a planted-name check of the matcher on an in-memory list.
- **Pusher** (existing `GitSyncPusher*Tests`, unchanged): the move of `ToPatch` changes no byte it writes.
- **Merge and swap size** (`ReviewServiceConflictTests.cs`): a pending unpin, a pending tier move and a changed source count in the size; a merged and a swapped text just under the computed limit are accepted and a
  text one byte over, or made over by `"` escapes, is `bad-merge-text` with nothing changed (stamp and item rolled back); a patch failure is `failed`.
- **Server** (`tests/TotalRecall.Server.Tests/StatusHandlerTests.cs`): `storage` echoes the option; `sync` is literal null without a
  reader; with a reader it carries every field; a throwing reader gives `error` and the tool succeeds; a composition test that git mode
  wires the reader and `sqlite (git failed)` does not.

## Documentation

- Root `AGENTS.md`: line 12 ("syncs nothing yet" becomes: `sync now` runs one cycle; no automatic sync yet), line 19 (verbs no longer
  hidden, `now` added), lines 88, 89 and 91 ("nothing calls it", "which nothing calls yet"), line 95 (hidden verbs; add `now` and
  `review show`), and a "where to look" row for `SyncNowService`, `GitSyncStatusReader`, `SyncReport.fs` and `NowCommand.cs`.
- `src/TotalRecall.Infrastructure/AGENTS.md`: rows 24 to 31 and paragraphs 68, 70, 72 ("Nothing calls the cycle until a later part ...")
  and 140 ("hidden until milestone 1b-iii", the `HiddenCommandTests` scan, the `last sync` line); new paragraphs "Git sync now" (D1, D2,
  D12) and "Git sync status block" (D4, D5); the review paragraph gains `show` and the merge rule.
- `src/TotalRecall.Core/AGENTS.md`: line 31 (`SyncSetup` no longer for hidden commands; new refusals) and a `SyncReport.fs` row.
- `src/TotalRecall.Server/Handlers/AGENTS.md`: the status row (`storage`, `sync` only in git mode).
- `CHANGELOG.md` Unreleased, Added: git sync can now be run by hand (`sync init`, `join`, `now`, `status`, `review`, `unblock`,
  `leave`), with the exit codes and the `status` block, part of #93. `PRIVACY.md`: section 4 says "Four optional configurations" and gains a git
  sync bullet (memories, pins and this machine's name in commit messages go to the repository you choose), and "Cross-device sync"
  names git sync as the second opt-in exception instead of saying total-recall provides no sync. No README or `docs/` page (milestone 4).
- The acceptance-criteria draft `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` gets
  `### 1b-iii part 6. sync now, the sync block and the verbs (#166)` with the criteria below.

## Size

About 2.5k lines: Core (renderers, exit codes, text helpers) 250 plus 250 of tests; `SyncNowService` and the reader 450 plus 550; CLI
(`NowCommand`, `review show`, un-hiding) 230 plus 350; Server 90 plus 130; merge cap 40 plus 80; caller test 60; documents 150. D10 and D11 are Part 4's deferrals (PR #174 left them for "before the verbs are un-hidden", and un-hiding is this part), so they stay here: leaving them would advertise a `sync review merge` that can accept a text the push then refuses. If the change grows past 3k, they are the cut line and can move to a ticket that merges first, without touching the rest.

## Departures from the earlier designs

- **`init` and `join` do not run the first cycle** (umbrella "Setup flow"); they print a hint to run `sync now`. Running it there is
  milestone 4's setup flow.
- **Only two new exit codes beyond the owner's 3** (`format-too-new` 4, `not-joined` 5, both named by the umbrella for `sync now`); the umbrella's other distinct codes and
  `--json` are milestone 4's. `busy`, `public-repo`, `no-git` and `cancelled` exit 1 with their names on standard error.
- **No live progress** in `sync now` (the umbrella's "in the foreground with live progress" is for `join`); one start line only.
- **The MCP `sync` field is `null` outside git mode, including the fallback**, and `status` gains a `storage` field so the mode is visible
  there (the umbrella names `storage: git` for `status`; the owner's O2 relies on it).
- **The Config page does not show the block yet** (umbrella "Observability"); the data is in `status`.
- **The damaged-clone record is the directory, not a stored flag**, and the newer-format flag is derived from the stored error line.
- **`deletions-held` counts open items after the cycle, not those held in this run** (O1); the umbrella says "a `sync now` that held
  deletions".
- **The block's clock warnings are this machine's clock kinds**: `git_sync_clock_warning` holds kinds, not other machines' ids.

## Known limits

- A `Failed` cycle carries no summary, so `sync now` reports the failure and the waiting counts but not what the apply did before it.
- An embedder that cannot load makes pulled entries fail until it can; the failures are counted, not explained per entry.
- A never-joined machine whose database has a pending write-ahead log (or cannot be opened read-only) skips the early check (D1 step 5), so the sync
  directory, the lock and the migration happen before the cycle refuses it with `not-joined`.
- A clock warning is only ever added to (`SyncScan.fs:184`): status shows it until the person edits `_meta` by hand; clearing it is later work.
- A `sync leave` that finishes between the mode check (D1 step 2) and the cycle's lock still lets one cycle run: `leave` writes only the mode
  and the cycle reads none. The window is the preflight; the next `sync now` refuses.
- The newer-format flag clears only with the next successful cycle; a clone that is fixed by hand still shows it until then.

## Open questions

None.

## Acceptance criteria (draft)

- [ ] Given a joined machine with local changes and a reachable repository, when `sync now` runs, then the changes are pushed, other machines' memories are applied, the report names the counts, and it exits 0.
- [ ] Given a second machine on the same repository, when both run `sync now`, then each ends with the other's memories and no duplicate.
- [ ] Given a pull that holds a deletion (guard or unproven), when `sync now` ends, then it exits 3 and says how many deletions wait; after the deletion is answered and `sync now` runs again, it exits 0.
- [ ] Given a repository whose manifest has a newer format, when `sync now` runs, then it exits 4 with "update total-recall", nothing is applied or pushed, no memory changes, the repository is unchanged and the last success is kept.
- [ ] Given a machine that never joined, has no remote or no database, or whose repository was recreated, when `sync now` runs, then it exits 5, and where nothing was joined (and the database has no pending write-ahead log) it creates, migrates and locks nothing.
- [ ] Given `storage.mode` is not `git` (also after `sync leave`), when `sync now` runs, then it refuses with `wrong-mode`, exits 1 and creates or locks nothing.
- [ ] Given another process holds the sync lock, when `sync now` runs, then it exits 1 with `busy` and records nothing.
- [ ] Given a public GitHub repository, when `sync now` runs, then it refuses with `public-repo` before any cycle.
- [ ] Given Ctrl-C during `sync now`, when the cycle stops, then nothing is recorded as a success or an error and it exits 1 with `cancelled`.
- [ ] Given a damaged clone, when `sync now` runs, then the clone is moved aside (nothing deleted), cloned again, the report names where it went.
- [ ] Given any state, when `sync status` runs, then it shows last success, last error, rejected records, ineligible ids, apply failures, pins awaiting review, conflicts, held deletions, clock warnings and damaged clones kept, after the existing setup lines, and creates nothing.
- [ ] Given git mode, when the `status` tool runs, then its `sync` field carries the same counts as `sync status`, and its `storage` field says `git`.
- [ ] Given any other mode or a failed git mode, when the `status` tool runs, then `sync` is null and `storage` names the mode.
- [ ] Given a last error that quotes repository text, when either status form shows it, then it is one sanitised line of at most 500 characters, and no memory text appears in either form or in the `sync now` report.
- [ ] Given a conflict loser longer than the review cap, when `sync review show <id> --loser <n>` runs, then the whole text prints between the data delimiters, and its shown hash answers `keep`, `swap` and `merge` as before.
- [ ] Given a merged or swapped text that would make the memory's record exceed the size limit, when `sync review merge` or `swap` runs, then it refuses with `bad-merge-text` and changes nothing; a text it accepts is never blocked as too large by the next `sync now` while the memory's tags, project, scope, source, pin and tier are unchanged.
- [ ] Given the top-level help, when it is printed, then the `sync` group appears, and `sync --help` lists `init`, `join`, `leave`, `now`, `status`, `unblock` and `review`.
- [ ] Given the source tree, when the automated checks run, then exactly one place in the product can run a sync cycle: the `sync now` command.
- [ ] Given the existing automated checks, the shim tests, the tool catalog check and the release build, when they run, then they pass and the release build shows no new warning.

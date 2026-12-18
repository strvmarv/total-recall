# Git sync, milestone 2 part 2: pull-only mode, progress and apply order

Parent: #180, Part 2 (docs/superpowers/specs/2026-12-03-git-sync-automatic-sync-design.md)

Date: 2026-12-18. Status: draft for review. Issue #183, sub-ticket of the parent #180, part of #93 (git sync). The parent spec
governs: this is the engineering design of its Part 2, under its Shared decisions 1 to 14 (owner decisions, not reopened), on top
of Part 1 (#182, merged: `GitSyncRunner`, `GitSyncScheduler`, `NonOwningEmbedder`). References are to `main` at e368d13; *new*
marks a name that does not exist yet. The parent spec was written before Part 1 landed, and where it describes the code
differently from `main` this document follows `main` and lists the difference under "Deviation from the parent design".

## Goal

After this part the cycle can run as a pull only, the apply visits what matters first and can be held between entries, and what
a pull brought in is counted. Nothing a user can call consumes the new pieces yet (Part 3 does); what is visible is:

- `sync now` and the timer print `[total-recall]` progress lines on standard error while a large fetch, a pre-read or an apply
  runs, and nothing for a pull with nothing new;
- a pull that is cut off and resumed continues pins first, then hot, warm, cold;
- `_meta git_sync_arrivals` holds a running count of what pulls applied, which nothing reads or clears until Part 3.

Success: the tests below, the existing checks (every existing apply, pull, review and cycle test passes **unedited**, Shared
decision 11), the shim tests, the catalog check (no tool change) and the release build pass with no new warning.

## Non-goals

Part 3 and later: the `session_start` and `session_end` wiring, the object that holds a handed-over pull until the response is
built and its 120 s safety timeout (this part only offers the seam it holds through), the stall timer, the `sync` block,
reading or clearing arrivals, hints, `sync_review`, startup texts, docs. MCP `notifications/progress` and any rate or ETA
(milestone 3): `SyncProgress` is a C# type and is not on the wire. No schema change, no migration, no record-format change, no
change to `SyncMerge.decide`, to any decision the apply takes, to the exit codes of `sync now`, or to the names of the cycle's
steps (`OnStep` names are pinned by tests and stay exactly as they are).

## Approaches

Apply order: the tier is not in the path (`memories/<shard>/<id>.json`), so the order can only come from reading the records.
Reading them lazily inside the loop cannot order anything; sorting by path is arbitrary. **Chosen (the parent's decision 13):**
a counted pre-read of the changed records, then a visit in group order. Pull-only: skip the push in the cycle's own gate; the
alternative of a second code path or a second cycle class duplicates the lock, identity, scan, clone and fetch steps and was not
considered further. Where the skip rule lives and how the runner offers the mode were decided with the owner on 2026-12-18
(D1, D2).

## Decisions

**D1. Pull-only in the cycle.** `GitSyncCycle.RunAsync(CancellationToken ct = default, CycleRunOptions? run = null)` (*new*
second parameter; every existing call, `RunAsync(ct)` or `RunAsync()`, keeps compiling and behaving as before). `CycleRunOptions`
(*new*, public sealed record): `PushAllowed` (default true) and `Pacing` (D5, default null). With `PushAllowed` false the cycle
runs lock, identity, stale locks, scan, clone check, fetch and apply exactly as today, then at the push gate ends `Done` with
`PushSkipped = "pull-only"`. The gate is a *new* pure function in `SyncCycle.fs`, `pushGate (pushAllowed) (fetchWentOn)
(applyDone) (complete) : PushGate`, which is `Skip "pull-only"` when `pushAllowed` is false (before any other reason, also for an
incomplete pull) and otherwise `pushDecision`. `pushDecision` and its Core test are unchanged; `GitSyncCycle.Attempt.cs:170`
calls `pushGate`. The recording is unchanged: a pull-only `Done` deletes `git_sync_last_error` and sets `git_sync_last_ok`, as
a `Done` with `PushSkipped = "pull-incomplete"` already does today. `L` is written by the applier on a complete pull
(`GitSyncApplier.Pull.cs:340-355`) and is therefore recorded with no change.

**D2. The runner offers the mode.** *New* public enum `GitSyncRunMode { Full, PullOnly }`, beside `GitSyncRunKind` (which says who
started a run; the mode says what it does). `GitSyncRunner.RunAsync` and `TryRunAsync` gain trailing optional parameters
`GitSyncRunMode mode = GitSyncRunMode.Full` and `ApplyPacing? pacing = null`; `IGitSyncRunner.TryRunAsync(kind, ct)` and so the
scheduler are unchanged (a timer tick is a full cycle). `CycleAsync` calls `setup.Cycle.RunAsync(token, new
CycleRunOptions(mode == Full, pacing))`; the existing `RunCycle` test seam keeps its shape and keeps working for the callers that
use it, and a *new* internal seam `RunCycleWith` (token and options) takes precedence when set, so a runner test can see the mode
and the pacing the runner passes. Nothing else of the runner changes: one gate, one connection, the endings of Shared decision 7. A pull-only run ends
`done` like any other.

**D3. `SyncProgress` (*new*, public sealed class, `GitSync/SyncProgress.cs`).** Phases (`SyncPhase`): `Idle`, `Lock`, `Check`,
`Fetch`, `Apply`. The writer side (the cycle, the fetch's stderr callback, the applier) calls `Begin()`, `Enter(phase)`,
`Counted(done, total)` and `Bytes(received)`; each call stores the clock's now as `LastProgressAt`. `Snapshot()` returns one
immutable `SyncProgressSnapshot(Phase, Done, Total, BytesReceived, LastProgressAt)`, read under a lock so a reader never sees a
torn value. `Done` and `Total` belong to the counted stage that is running: fetch objects (or deltas), pre-read records, applied
entries; entering a stage resets them to 0 and counts as progress. The cycle enters `Lock` where `OnStep("lock")` fires (before
the lock wait, so a run waiting for another process's lock reads `Lock` for the whole wait), `Check` after the lock is held
until the fetch begins, `Fetch` around the fetch, `Apply` for the pre-read and the entries, and calls `End()` (`Idle`) when the
run ends. The cycle takes the object as an optional trailing constructor parameter (`SyncProgress? progress = null`; null does
nothing and every existing construction is unchanged) and `GitSyncRunner` owns one per cached setup and exposes it as
`Progress`. The clock and the report action are constructor arguments (the runner passes its clock and `setup.Report`; tests pass
a fake clock). Lines (`[total-recall] sync: ...`, through the report action, never to standard output): while a counted stage runs,
at most one line per `minInterval` (default 2 s), the first no sooner than one interval after the stage began, plus a closing
line for a stage that printed any; so a stage that is over in less than two seconds, and a pull with nothing new, print nothing.
A line names the stage and `done/total` (fetch also the received size). The wording is the builder's; a test pins the prefix and
the rate.

**D4. The fetch progress parser (*new*, Core, `SyncGitProgress.fs`).** `SyncGitProgress.parse : string -> ProgressLine option`
where `ProgressLine` holds the stage name, the percent, the done and total counts when the line has `(a/b)`, the received bytes
when it has a size (`1.20 MiB`, `13 KiB`, `512 bytes`), and whether the line ends with `done`. It reads one segment (the
`GitClient.FetchAsync` `onStderr` callback already delivers one segment per CR or LF, redacted), tolerates a `remote: ` prefix,
and is total: any other text, an empty string or a malformed number is `None`, never an exception. It uses no format string
(AGENTS.md, NativeAOT rule). `GitSyncFetcher` gains an optional trailing constructor parameter `Action<string>? onFetchStderr =
null` and passes it to `FetchAsync(onStderr:)`; the cycle builds the fetcher with a callback that parses and feeds
`SyncProgress.Counted`/`Bytes` (null when the cycle has no progress object, so existing behaviour is untouched). `git fetch` is
already run with `--progress` (`SyncGit.fs:250`). The remote-head-equals-`L` path (`GitSyncFetcher.cs:92-121`) makes no fetch
call, so no progress line can come from it.

**D5. The pacing hook.** *New* public delegate `ApplyPacing(CancellationToken ct) : Task`. `CycleRunOptions.Pacing` reaches the
applier through a *new* internal settable property on `GitSyncApplier` that the cycle sets beside `ConfigureApplier`'s seam
(the applier is built per attempt, `GitSyncCycle.Attempt.cs:160`, so the hook cannot be applier state). At the top of each
iteration of the entry loop (`GitSyncApplier.Pull.cs:143`), after the `stopped` and cancellation checks and before the id's
work, the applier awaits `Pacing(ct)` when it is not null; null never waits. Every iteration is held, also one that finishes
without a transaction, so "held" means no entry is touched. A hold that ends by cancellation (the delegate throws
`OperationCanceledException`, or the token is cancelled afterwards) ends the pass exactly as the existing cancellation check
does (`everyIdProcessed = false`, the cycle then returns `Cancelled` and records nothing further). The pre-read (D6) and the fetch
are never held. Any other exception from the delegate is caught, written once to standard error with the `[total-recall]` prefix
through `ExceptionLogger.LogChain`, and the pass continues unheld: a defect in a hold must never wedge or fail a sync.

**D6. Apply order and the pre-read.** In `ApplyAsync`, after the visit set is built (`GitSyncApplier.Pull.cs:85-93`, still
ordinal and still the set of ids to decide) and before `PrepareAliases`, a counted pre-read walks, in ordinal order, the ids that
have an accepted record (`view.Accepted`) and are not scan-skipped. For each it reads the blob once with `CatBlobAsync` into the
existing `blobs` map (the map the alias pass and the delete-guard preview already consult with `TryGetValue` and the loop empties
with `Remove`, so no blob is read twice) and parses it with `RecordReader.Parse` to classify the id; the parsed record may be kept
beside the blob, but the loop's decision stays exactly what it is today. The only change a test can see is the order of the
git reads; the count of reads per blob stays one. Groups, in this order: **pin** (the id has a pin item
in any state, `pinIds`, whether or not it has an accepted record, or the incoming record is sticky), **hot**, **warm**, **cold**
(the incoming `Placement.Tier`), and **the rest**: every other id with no accepted record, scan-skipped ids, ids whose blob
could not be parsed, and ids beyond the bound. The visit list is the groups concatenated, ordinal inside each group. The pre-read keeps
at most 64 MiB of blob bytes: it stops reading when the bytes held reach the bound (the blob that crosses it is kept), and the
unread ids join the rest, so they are read in the loop as today. It reads nothing for a pull whose visit set is empty (a head
equal to `L`), and a read that fails is stored in `blobs` as the failed outcome, exactly as the delete-guard preview stores one, so the loop
consumes the same failure it would have met and records it as today (one read per blob, so a fault that fires once is not hidden
by a second read); a read that reports cancellation is stored nowhere and ends the pass before the first entry, as a cancelled
pass does today. It advances `SyncProgress.Counted` per blob. Only
the visit order changes. Every list the summary exposes stays ordered by id (ordinal): `Rejected` already is (`:359`); `Deferred`,
`Failed`, `ColderTier`, `Deleted`, `Held`, `PushDeletions`, `ClosedHeld`, `Notes` (ties in occurrence order) and `RepushMarked`
are stably sorted by id before the summary is built (which restores the order they have today, so no consumer sees a change), and `Skipped` keeps the scan's items first and sorts only the items the loop
added; `GuardTripped` comes from the preview over the ordinal ids and `Postponed` is empty, so both are unchanged. A resumed pass
needs no state: after a cut-off the visit set holds the remainder and the same rule orders it.

**D7. Arrivals (*new*).** Core `SyncArrivals.fs`: the value (`v` = 1; inserted counts per tier `hot`, `warm`, `cold`; `updated`;
`removed`; `machines`, at most 8 names, each one line of at most 64 characters; `previews`, at most 50 of `{id, tier, project,
text}`; `previewsOmitted`), `add` (counts add, machines union, previews append while fewer than 50, the rest counted in
`previewsOmitted`) and hand-written JSON read and write with `Utf8JsonWriter` and `JsonDocument` (Core is reflection-free;
no serializer). A stored value that is missing, over 64 KiB, not valid JSON or of another `v` reads as empty. In the applier, an
entry result counts when it is `Carried`: `Inserted` by the tier the entry now holds (a `Colder` entry counts as warm, a sticky
incoming record as hot), `Updated`, and a result whose effects say `Deleted` as `removed`; an `Inserted` entry also contributes a
preview (the memory text and project in the one-line form `ReviewService.ShownField` uses, at most 200 characters; updated
entries add a count only) and the record's `written_by` as a machine name (data, sanitised the same way). `ApplyAsync` collects
this and writes it **once per pass in a `finally`**, so a pass cancelled or failed mid-way records what it applied: one immediate
transaction on the store's connection that reads the stored value, adds, and writes `_meta git_sync_arrivals`. An entry counts as an arrival when it landed in this store, whoever wrote the record: a record this machine wrote that comes
back after a clone recovery or a rejoin is an insert here and counts. Nothing is written
when the pass added nothing, so a timer tick over an unchanged repository writes nothing. A failure to write is logged once
(`ExceptionLogger.LogChain`) and never changes the pass's result. A *new* `GitSyncArrivals` class (Infrastructure) holds the
read-modify-write and a `Read(connection)` that Part 3 and the tests use; clearing is Part 3's.

**D8. Guides, changelog, criteria.** This part updates the guides it touches (root `AGENTS.md` rows for the cycle, the applier,
the runner and the new files; `src/TotalRecall.Core/AGENTS.md`, `src/TotalRecall.Infrastructure/AGENTS.md`), adds one
`CHANGELOG.md` line, and adds its criteria to `docs/superpowers/specs/2026-11-15-git-sync-acceptance-criteria.md` under
`### 2 part 2. Pull-only mode, progress and apply order (#183)`.

## Tests

Core (`TotalRecall.Core.Tests`): `pushGate` (a row per input, `pull-only` first, `pushDecision` unchanged); `SyncGitProgress.parse`
over **real** git output captured in the test project (a `git fetch --progress` of a local repository, with and without `remote:`
lines and sizes) plus hand-written edge cases (empty, a percent only, a missing total, a huge number, a unit it does not know,
random text): total, no exception, expected fields; `SyncArrivals` (add, the two caps, `previewsOmitted`, JSON round trip, corrupt
and oversize input read as empty). `NoFormatStringsTests` stays green.

Infrastructure (`TotalRecall.Infrastructure.Tests`, the existing rigs: `CycleRig`, `PullRig`, `ApplyRig`, `TwoMachineRig`,
`NowRig`, `GitFact` where git starts): a pull-only run applies and does not push (`PushSkipped = "pull-only"`, nothing pushed, the
remote unchanged) and a later full run pushes the local change; a head equal to `L` makes no fetch (no `fetch` command reaches the
client; counting the client's commands) and reads no blob; a pull cut off after k entries (`BeforeTransaction` or a cancelled token)
resumes with exactly the remainder, and a mixed repository (pins, hot, warm, cold, unreadable) is visited pins, hot, warm, cold,
then the rest; past a lowered pre-read bound (an internal setting the test sets) the remainder is visited ordinal, read in the loop
and applied, and no blob is read twice; progress: `Fetch` advances on fetch lines, `Counted` per pre-read blob and per applied
entry, `Phase` reads `Lock` while a second handle holds the lock file with a long `LockWait` (then `Check` once released), the lines
obey the rate with a fake clock and a quick stage prints none; a holding pacing delegate stops the apply before the next entry's
transaction (a recorded `BeforeTransaction` count stays flat), nothing is applied until it is released and then the pass finishes,
a hold cancelled by the token ends `Cancelled` and records nothing further, a faulting delegate does not fail the pass, and with
no delegate the apply is unchanged; two pulls accumulate arrivals (counts add, previews stop at 50 with `previewsOmitted` set), a
pass cancelled after some entries records those entries, a NothingNew pull writes no value, and a failing write is logged and does
not change the result; the runner's pull-only and full modes reach the cycle with the options (through `RunCycleWith`), and the fetch-progress
callback and the runner's progress object are the ones the cycle uses; an id with a pin item and no accepted record is visited in
the pin group. **No existing test is edited** (Shared decision 11): the ones that
assert a visit order use ids of one tier, which the new rule leaves ordinal. If one fails for another reason, that is a defect to
report in the PR, not a test to change. `GitSyncCycleCallerTests` stays as it is (no new file names the cycle or the pusher).
Real git where it starts is `[GitFact]`-gated and runs under `TR_GITSYNC_TESTS=1`.

## Deviation from the parent design

1. **The pre-read fills `blobs`; it does not reuse a filled map.** The parent says the pre-read puts blobs "into the `blobs` map
   the preview already shares". On `main` the preview and the alias pass fill it only for local-deletion and alias candidates
   (`GitSyncApplier.Pull.cs:422-431`, `GitSyncApplier.Alias.cs:107`), so for an ordinary catch-up it is empty and the pre-read is
   the only reader that fills it for every changed record. The map's other users already read through it, so none changes.
2. **The summary sort is new work.** The parent says the lists "are stably sorted by id before the summary is built (`:356-360`)".
   Only `Rejected` is sorted today; the others are ordinal because the loop is. D6 adds the sort.
3. **Pull-only skips through a new `pushGate`, not a changed `pushDecision`** (owner decision, 2026-12-18). The parent says "through
   `SyncCycle.pushDecision` (reason `pull-only`)"; `pushDecision` takes three booleans and has a Core test, which stay unchanged.
   `pull-only` wins over `pull-incomplete`.
4. **The runner's mode is a parameter beside `GitSyncRunKind`** (owner decision, 2026-12-18), not a new kind and not a second method.
5. **"A remote whose head equals `L` costs one `ls-remote` and no fetch" already holds** (`GitSyncFetcher.cs:92-121`; the local
   `rev-parse`, identity check and proof run, no network call beyond the `ls-remote`). This part adds a test, no code.
6. **Previews are for inserted entries; progress lines never print at stage start.** The parent says "previews" and "a bounded
   rate"; D7 and D3 fix both.
7. **The pacing delegate's failure mode is specified:** cancellation ends the pass; any other exception is logged and the pass
   continues (D5). The parent leaves it open.

## Risks and known limits

- The pre-read holds up to 64 MiB of record bytes in memory for the duration of a pass; the bound is the parent's.
- A pin is recognised by the incoming record's sticky flag or an existing pin item. A remote edit of an entry that is pinned only
  locally is ordinary-tier ordered; its `pin-edit` item is written during the apply, as today.
- `git_sync_arrivals` grows to at most about 64 KiB and is never cleared in this part; a machine that pulls for a long time before
  Part 3 lands keeps its first 50 previews and counts everything else. `init` and `join` already clear it.
- Progress lines are best effort text; no test or tool may depend on their wording.

## Size

About 900 lines with tests (the parent's estimate): Core parser, arrivals and gate about 250, cycle, runner and progress about
250, applier about 150, tests the rest.

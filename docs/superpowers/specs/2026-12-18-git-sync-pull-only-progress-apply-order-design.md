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

**D2. The runner offers the mode, and owns the pacing.** *New* public enum `GitSyncRunMode { Full, PullOnly }`, beside
`GitSyncRunKind` (which says who started a run; the mode says what it does). `GitSyncRunner.RunAsync` gains a trailing optional
`GitSyncRunMode mode = GitSyncRunMode.Full`. `TryRunAsync(kind, ct)` stays as it is (the `IGitSyncRunner` member the scheduler
uses; a timer tick is a full cycle) and a *new* overload `TryRunAsync(kind, mode, ct)` is the one that takes a mode, the two-argument
one calling it with `Full`, so the class still implements the interface. **Pacing is the runner's, not a call's:** the runner has a
*new* public settable property `Pacing` (`ApplyPacing?`, null by default, thread-safe to set and read), and every cycle it starts,
whoever started it (a caller, or the timer through `TryRunAsync`), is given one fixed delegate that, at each entry, reads the
property and awaits what it finds (nothing when null). A holder, Part 3, arms a run that is already in flight by setting `Pacing`
and releases it by completing the delegate's task or clearing the property; nothing about the run's start changes. `CycleAsync` calls
`setup.Cycle.RunAsync(token, new CycleRunOptions(mode == Full, thatDelegate))`; the existing `RunCycle` test seam keeps its shape,
and a *new* internal seam `RunCycleWith` (token and options) takes precedence when set, so a runner test can see the mode and call the
delegate. Nothing else of the runner changes: one gate, one connection, the endings of Shared decision 7. A pull-only run ends `done`
like any other.

**D3. `SyncProgress` (*new*, public sealed class, `GitSync/SyncProgress.cs`).** Phases (`SyncPhase`): `Idle`, `Lock`, `Check`,
`Fetch`, `Apply`. The writer side (the cycle, the fetch's stderr callback, the applier) calls `Begin()`, `Enter(phase)`,
`Counted(done, total)` and `Bytes(received)`; each call stores the clock's now as `LastProgressAt`. `Snapshot()` returns one
immutable `SyncProgressSnapshot(Phase, Done, Total, BytesReceived, LastProgressAt)`, read under a lock so a reader never sees a
torn value. `Done` and `Total` belong to the counted stage that is running: fetch objects (or deltas), pre-read records, applied
entries; entering a stage resets them to 0 and counts as progress. The fetch is one stage for the rate rule below and for
`Enter`; git's own sub-stages (counting, compressing, receiving, resolving deltas) only move `Done`, `Total` and the bytes to the
latest line's values and count as progress. The cycle enters `Lock` where `OnStep("lock")` fires (before
the lock wait, so a run waiting for another process's lock reads `Lock` for the whole wait), `Check` after the lock is held
until the fetch begins, `Fetch` around the fetch, `Apply` for the pre-read and the entries, and calls `End()` (`Idle`) when the
run ends. The cycle takes the object as an optional trailing constructor parameter (`SyncProgress? progress = null`; null does
nothing and every existing construction is unchanged); `GitSyncRunner` creates one object in its constructor (so a reader can poll
it from before the first setup, and a one-shot runner has one too), passes it to every cycle it builds and exposes it as `Progress`.
The cycle ends its run with `End()` in a `finally`, so a cancelled or failed run never leaves a stale phase. The clock and the report action are constructor arguments (the runner passes its clock and `setup.Report`; tests pass
a fake clock). Lines (`[total-recall] sync: ...`, through the report action, never to standard output): while a counted stage runs,
at most one line per `minInterval` (default 2 s), the first no sooner than one interval after the stage began, and no closing line;
so a stage that is over in less than two seconds, and a pull with nothing new, print nothing, and a stage of n seconds prints at
most n/2 lines.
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
without a transaction, so "held" means no entry is touched. A hold that is cancelled (the delegate throws
`OperationCanceledException` **and the run's token is cancelled**) ends the pass exactly as the existing cancellation check
does (`everyIdProcessed = false`; the cycle, which checks only the token, then returns `Cancelled` and records nothing further). An
`OperationCanceledException` while the run's token is not cancelled is a hold bug like any other exception: it is caught, written
once per pass to standard error with the `[total-recall]` prefix through `ExceptionLogger.LogChain`, and the pass continues unheld,
so a defect in a hold can neither wedge a sync nor leave an incomplete pull recorded as done. The pre-read (D6) and the fetch are
never held.

**D6. Apply order and the pre-read.** In `ApplyAsync`, after the visit set is built (`GitSyncApplier.Pull.cs:85-93`, still
ordinal and still the set of ids to decide) and before `PrepareAliases`, a counted pre-read walks, in ordinal order, the ids that
have an accepted record (`view.Accepted`) and are not scan-skipped. For each it reads the blob once with `CatBlobAsync` into the
existing `blobs` map (the map the alias pass and the delete-guard preview already consult with `TryGetValue` and the loop empties
with `Remove`, so no blob is read twice) and parses it with `RecordReader.Parse` to classify the id; the parsed record may be kept
beside the blob, but the loop's decision stays exactly what it is today. The only change a test can see is the order of the
git reads; the count of reads per blob stays one. Groups, in this order: **pin** (the id has a pin item in any state, `pinIds`,
whether or not it has an accepted record, or the incoming record is sticky), **hot**, **warm**, **cold** (the incoming
`Placement.Tier`), and **the rest**: every other id (an id with no accepted record that is not in the removed group below, scan-skipped ids whose
record the tree still holds, ids whose blob could not be parsed, and ids beyond the bound). **Ahead of all of these comes the removed group**: every id the pulled tree no longer holds at all (no
accepted record and not in `view.Present`, so a record that exists but was rejected is not one) and that the alias pass does not
handle (`aliases.Excludes(id)` is false), whether or not it has a pin item. The loop's decision for such an id is unchanged (it may
delete, hold or close), but it must be taken before any arrival is decided: an arriving record that shares an import origin with a
memory this pull removes would otherwise be skipped as its alias and then lose it too (#183, found in review). The visit list is
the groups concatenated, ordinal inside each group, built after `PrepareAliases`, and **only the entry loop uses it**:
`PrepareAliases` and `PreviewDeletions` keep the ordinal list they have today (alias detection depends on that order). The
pre-read keeps at most 64 MiB of blob bytes: it stops reading when the bytes held reach the bound (the blob that crosses it is
kept), and the unread ids join the rest, so they are read in the loop as today. It reads only the visit set's accepted records,
so a pull whose visit set is empty (a head equal to `L` with nothing waiting: no failed or deferred entry, held, pin or conflict
item, or `repush` row, and a proven proof) reads no blob; with such work waiting, the visit set has those ids and they are read as
today. A read that fails is stored in `blobs` as the failed outcome, exactly as the delete-guard preview stores one, so the loop
consumes the same failure it would have met and records it as today (one read per blob, so a fault that fires once is not hidden
by a second read). A read that reports cancellation is stored nowhere and sets `gitCancelled` and `everyIdProcessed = false`, and
the loop is skipped, exactly as a cancelled blob read in the loop does today. It advances `SyncProgress.Counted` per blob. Only
the visit order changes. Every list the summary exposes stays ordered by id (ordinal): `Rejected` already is (`:359`); `Failed`,
`ColderTier`, `Deleted`, `Held`, `PushDeletions`, `ClosedHeld`, `Notes` (ties in occurrence order) and `RepushMarked` are stably
sorted by id before the summary is built, `Deferred` is sorted before the loop-independent `"(rejected records)"` entry is appended
(`Pull.cs:332`), so that entry stays last as today, and `Skipped` keeps the scan's items first and sorts only the items the loop added;
`GuardTripped` comes from the preview over the ordinal ids and `Postponed` is empty, so both are unchanged. A resumed pass needs no
state: a cut-off pass did not move `L`, so the next pass's changed set still holds the entries already applied, which it re-reads and
decides as no-ops (no transaction, no insert), and the group rule orders what remains.

**D7. Arrivals (*new*).** Core `SyncArrivals.fs`: the value (`v` = 1; inserted counts per tier `hot`, `warm`, `cold`; `updated`;
`removed`; `machines`, at most 8 names, each one line of at most 64 characters; `previews`, at most 50 of `{id, tier, project,
text}`; `previewsOmitted`), `add` (counts add, machines union, previews append while fewer than 50, the rest counted in
`previewsOmitted`) and hand-written JSON read and write with `Utf8JsonWriter` and `JsonDocument` (Core is reflection-free;
no serializer). The writer uses relaxed escaping and checks the length first: a value over 48 KiB drops previews from the end (counted in
`previewsOmitted`) until it fits, so a value this code wrote is always below the 64 KiB read cap. A stored value that is missing,
over 64 KiB, not valid JSON or of another `v` reads as empty. In the applier, an
entry result counts when it is `Carried`: `Inserted` by the tier the entry now holds (a `Colder` entry counts as warm, a sticky
incoming record as hot), `Updated` (but a result whose effects say `Deleted` counts only as `removed`, never also as updated; a convergence, `ApplyConvergence`, counts as
updated when it changed the entry and not otherwise); an `Inserted` entry also contributes a
preview (the memory text and project in the one-line form `ReviewService.ShownField` uses, at most 200 characters; updated
entries add a count only) and the record's `written_by` as a machine name (data, sanitised the same way). The loop's `Tally` takes the tier (the incoming placement, or warm for a `Colder` result), the text, the project and `written_by` from the
parsed record `theirs` it already holds for that id, so `EntryResult` does not change. `ApplyAsync` collects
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
client; counting the client's commands) and, in a rig with nothing waiting (no failed or deferred entry, item or `repush` row),
reads no blob, while one with an entry waiting reads its blob once; a pull cut off after k entries (`BeforeTransaction` or a cancelled token)
resumes: the first pass's transactions plus the second's cover every entry once, the second pass's transactions and inserts are
exactly the remainder in group order (the already applied ids are re-read and decide as no-ops, so the test asserts on
transactions and inserts, never on which ids were visited), and a mixed repository (removed, pins, hot, warm, cold, unreadable) is visited removed, pins, hot, warm,
cold, then the rest; past a lowered pre-read bound (an internal setting the test sets) the remainder is visited ordinal, read in the loop
and applied, and no blob is read twice; a pull that removes a memory and adds a record with the same import origin under a
higher id deletes the old one and inserts the new one, and the same under a lower id converges as before; a removed id with a pin
item is visited in the removed group, and an id whose record is present but rejected is not; progress: `Fetch` advances on fetch lines, `Counted` per pre-read blob and per applied
entry, `Phase` reads `Lock` while a second handle holds the lock file with a long `LockWait` (then `Check` once released), the lines
obey the rate with a fake clock (never more than one per interval, none for a quick stage, none for a pull with nothing new); a holding pacing delegate stops the apply before the next entry's
transaction (a recorded `BeforeTransaction` count stays flat), nothing is applied until it is released and then the pass finishes,
a hold cancelled by the token ends `Cancelled` and records nothing further (no `L`, last-ok or last-error), a delegate that throws
`OperationCanceledException` with the token not cancelled, or any other exception, is logged once and does not fail the pass, a delegate
set on the runner's `Pacing` property **after a timer-started run began** holds that run at its next entry, a cancelled pre-read read
ends the pass as a cancelled blob read does today (`AGitCancelledOnABlobRead_*`), and with
no delegate the apply is unchanged; two pulls accumulate arrivals (counts add, previews stop at 50 with `previewsOmitted` set, a value with large non-ASCII previews stays under the read cap and its counts survive a read), a
pass cancelled after some entries records those entries, a NothingNew pull writes no value, and a failing write is logged and does
not change the result; the runner's pull-only and full modes reach the cycle with the options (through `RunCycleWith`), `TryRunAsync(kind, ct)` still
implements the interface, `Progress` is readable before the first run and ends `Idle` after a cancelled one, and the fetch-progress
callback and the runner's progress object are the ones the cycle uses; an id with a pin item and no accepted record that is not removed (its
record rejected, or handled by the alias pass) is visited in the pin group. **No existing test is edited** (Shared decision 11). The first build step is to run the existing `GitSyncApplier*` and
`GitSyncCycle*` tests against the pre-read and record any that mix ids with and without an accepted record (a deletion sorts into the
removed group, ahead of the records) before the rest is built on D6; the ones the recon found assert order over ids of one tier, which the new
rule leaves ordinal. If one fails for another reason, that is a defect to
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
5. **Removed entries are applied first, ahead of pins** (owner decision, 2026-12-25). The parent says "pins, then hot, warm, cold,
   then the rest", which puts removals after arrivals; that loses a memory removed and re-added under a new id with the same
   import origin. Removals are not arrivals, so the ticket's order for arrivals is unchanged. When two new records share an import
   origin, the one visited first is inserted and the other skipped, so a hot or pinned higher id now wins over a lower one; this is
   a state the alias design already reaches through arrival order, and is accepted.
6. **"A remote whose head equals `L` costs one `ls-remote` and no fetch" already holds** (`GitSyncFetcher.cs:92-121`; the local
   `rev-parse`, identity check and proof run, no network call beyond the `ls-remote`). This part adds a test, no code.
7. **Previews are for inserted entries; progress lines never print at stage start.** The parent says "previews" and "a bounded
   rate"; D7 and D3 fix both.
8. **The pacing delegate's failure mode is specified:** cancellation of the run ends the pass; any other exception is logged and
   the pass continues (D5). The parent leaves it open.
9. **Pacing is a property of the runner that every cycle consults at each entry** (D2), not a parameter of one call. This is the
   parent's "an optional awaitable the runner controls", made to reach a run the timer started; a call-time parameter could not.
10. **`CycleRunOptions` carries `PushAllowed` and `Pacing`** where the parent says "`RunAsync` gains `pushAllowed`"; the default
   behaviour of `RunAsync(ct)` is unchanged.
11. **Arrivals limits and reader.** The value's shape (`v`, machines at most 8 of 64 characters, `previewsOmitted`, previews for
    inserted entries only), its size handling (D7) and `GitSyncArrivals.Read` are this document's; the parent gives the counts, the
    50-preview cap and "accumulating until reported".
12. **Progress lines have no closing line** (D3); the parent says only "a bounded rate".

## Risks and known limits

- The pre-read holds up to 64 MiB of record bytes in memory for the duration of a pass; the bound is the parent's.
- A pin is recognised by the incoming record's sticky flag or an existing pin item. A remote edit of an entry that is pinned only
  locally is ordinary-tier ordered; its `pin-edit` item is written during the apply, as today.
- `git_sync_arrivals` grows to at most about 64 KiB and is never cleared in this part; a machine that pulls for a long time before
  Part 3 lands keeps its first 50 previews and counts everything else. `init` and `join` already clear it.
- **Removals first does not cover a removal that does not happen.** When the removal of a memory is held (delete guard, a pinned
  memory, an unproven pull) or fails, a new record with the same import origin is skipped as its alias and `L` still advances; if
  the removal is later accepted or succeeds, proven pulls do not visit that record again, so this machine has neither. A removal
  deferred because the entry changed leaves an open alias row behind that can later keep a remote removal of the new record from
  applying. Both exist today with the ordinal order and are left to a follow-up.
- Progress lines are best effort text; no test or tool may depend on their wording.

## Size

About 900 lines with tests (the parent's estimate): Core parser, arrivals and gate about 250, cycle, runner and progress about
250, applier about 150, tests the rest.

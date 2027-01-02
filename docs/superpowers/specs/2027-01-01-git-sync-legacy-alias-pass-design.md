# Git sync: the legacy alias pass (milestone 5 of #93)

Parent design: `2026-11-15-git-sync-design.md`, "Legacy alias resolution". Acceptance draft:
`2026-11-15-git-sync-acceptance-criteria.md`, section 5. This file says what milestone 5 builds and where
it departs from those.

## Intent

A host file imported on two machines before git sync is two memories with different ids and the same
origin hash. Sync already keeps the duplicate off the screen (it records an alias group, canonical id =
lowest), but each machine keeps its own id, so an edit on one never reaches the other. This milestone
makes each such pair one memory under the canonical id, without losing a pin, a tag or a text.

New imports derive their id from the hash, so only old imports are affected.

## Approaches

- **A step inside the sync cycle (picked):** after apply, before push. It reuses the lock, the
  connection, the recovery and the convergence code that milestone 1b-iii built.
- A separate background task with `backgroundTasks.syncDedupe` progress (the parent design): keeps a sync
  lighter, but adds a second thing to schedule, lock and stop. It was designed before automatic sync
  existed.
- Not building it: edits to old pairs keep not travelling.

## Behaviour

Terms: on this machine, an `open` row `(C, X)` of `git_sync_alias` is **ready** when X is a memory here,
C has no local state at all (no memory, knowledge entry, sync row or review item, so a C that was deleted
here is never brought back), C's record is in the fetched tree and can be read, and X has no held
deletion.

### The pass

- Runs in every cycle that may push (`sync now`, the timer, `session_end`), after apply and before push.
  A pull-only run (`session_start`) does not run it, so a session never waits for it.
- For each ready row, up to 20 rows a cycle in id order, it converges X onto C with the convergence
  milestone 1b-iii built: one transaction; C's record applied; tags unioned; the warmer tier and the local
  pin kept; a differing local text filed as a conflict, or, when X is pinned here, C's text held as a
  `pin-edit`; X's conflict item and `import_log` rows moved to C.
- The same pass handles an X that was never pushed (no synced base): the merge is the same first-sync
  merge, and there is no record to remove.
- The row becomes `converged` when X still has a record in the repository, else `resolved`.
- A row that fails is left as it was and tried again next cycle; other rows still run.

### Removing the old record

- The push of the same cycle removes X's record for each `converged` row, in an ordinary commit. The row
  becomes `resolved` only once that commit is on the remote (or X's record is already gone).
- So a stop between the two steps resumes: the next cycle pushes the removal. A `converged` X is never
  re-inserted from its record, is not a user deletion, gets no `forgotten` mark, and does not count toward
  this machine's deletion guard.
- The removal goes ahead even if another machine changed X's record meanwhile. History keeps that text,
  and the machine that wrote it files it in its own conflict review when it converges.
- Other machines need no change: they already read the disappearance of X under an open alias as
  convergence.

### Withholding

- A push does not write X's record while a row `(C, X)` is ready. A local edit to X stays local until the
  pass files it for review on C (owner's choice: a differing text is never picked automatically, because
  sync cannot tell which side was edited). So the parent's "an edit to a withheld entry arrives in the
  canonical entry" holds as a review item the person answers.
- A row whose convergence fails stays ready, so X stays withheld, and `sync status` shows the failure as it
  does for any entry that could not be applied.
- Withholding applies to every push, including a run that hands over from session start.
- A withheld X is not reported as an error.

### When the group cannot converge

- **C's record is gone** (its holder deleted it) while the row is `open`: the row becomes `abandoned`, X
  stays and is pushed as an ordinary memory. Nothing is deleted.
- **C has local state here** (both are memories, or C was deleted or waits for an answer): the row is not
  ready. X is not withheld, merged or removed. Merging two live local memories is not done automatically.
- **X has a held deletion:** the person's question stands; the pass skips the row until it is answered.

### What the person sees

- `sync now` adds one line when the pass merged something ("merged N duplicate memories").
- A differing text (an edit on either side included) or a pin shows up as an ordinary conflict or pin review item.
- A merged memory's id changes to C. Records of past retrievals keep the old id.

## Departures from the parent design

- A cycle step, not a background task; no `backgroundTasks.syncDedupe`, no separate connection.
- Withholding only while the pair can converge; the parent withholds while the row is `open`, which would
  block X's edits for ever when both memories exist here.
- Any machine holding X (and not C) acts, whoever first wrote X's record: a machine cannot tell the two
  apart, and the result is the same group either way.
- The cap of 20 rows a cycle replaces "small resumable batches".

## Non-goals

- Memories with the same text but no shared origin.
- A command to run or list the pass by hand, a new setting, or a repository format change.

## Constraints

- NativeAOT; no F# format strings; no new tool, schema or `catalog.json` change.
- The decisions (ready, withheld, row state) are pure functions in `TotalRecall.Core`.
- A record this machine cannot read or prove is never removed: when in doubt, the row stays `open`.

## Testing

The six criteria of the draft list, each with two or three machines on one local bare repository: both id
orders; what is carried; a stop between convergence and removal; an edit to a withheld entry; a deleted
canonical record; a third machine's catch-up in either order. Plus: both memories present locally; a
pull-only run; the 20-row cap.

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

## What already exists (milestone 1b-iii)

When the record of a memory X disappears from the repository while this machine has an `open` alias row
`(C, X)` and C's record is there, the pull **converges** X onto C in one transaction: tags unioned, warmer
tier and local pin kept, a differing text filed as a conflict (or, when X is pinned here, C's text held as
a `pin-edit`), `import_log` rows moved, the row `resolved`. When C's record is gone too, X is kept and
nothing is deleted. Nothing today removes X's record, so that never happens for a pair.

## So milestone 5 is one step: remove the old record

The new step removes X's record from the repository. The existing convergence then does the local merge,
on this machine and on every other machine that holds X. The step changes no local memory.

A machine that receives both records through sync (a new third computer, say) keeps only one and records an
alias for the other, so it converges the same way; no sync path leaves a machine holding both.

## Approaches

- **A step inside the sync cycle (picked):** it reuses the lock, the connection, the push and the recovery.
- A separate background task with `backgroundTasks.syncDedupe` progress (the parent design): adds a second
  thing to schedule, lock and stop, and was designed before automatic sync existed.
- Not building it: edits to old pairs keep not travelling.
- Merging locally first and removing the record afterwards (the parent design's order): a deletion of C
  arriving between the two steps, or two machines merging in opposite directions, can remove every copy.

## Behaviour

An `open` row `(C, X)` is **removable** on a machine when all of these hold after that cycle's apply:

1. C sorts before X (ordinal). A row naming the higher id as canonical is left to the existing behaviour.
2. C is exactly the target the convergence would pick for X: the lowest canonical id among all of X's open
   rows whose record is in the fetched tree and can be read. Another row of X with a higher C never counts.
3. That C has no local state here (no memory, knowledge entry, sync row or review item).
4. X is a memory here with a synced record that is in the fetched tree and equals what was last synced (no
   local change waiting to be pushed), no held deletion, no open pin review item (`new-pin` or a held
   `pin-edit`, which a merge would drop unanswered) and no unresolved apply failure.
5. X is the lowest such id for that C (the one the convergence would pick).

- A cycle that may push removes the records of removable rows after its ordinary push, as a second commit
  of its own, at most 20 per cycle in id order (history keeps them). A pull-only run (`session_start`)
  removes nothing.
- The removal is pushed on the fetched head only. If the push is rejected, the cycle fetches, applies and
  decides again from the new state, so a record is never removed from a head that no longer has C.
- X's sync row is not changed by the removal: no `forgotten` mark, nothing toward any deletion guard.
- After a removal is pushed, the same cycle applies once more, so this machine's merge happens at once; its
  merges, failures and review items count in the cycle's summary like the first apply's. If the cycle stops
  first, the next pull does it. The merged tags, tier and pin reach the repository with this machine's next
  sync.

Consequences, all from existing behaviour:

- **C's deletion is synced before the removal:** the row is not removable; X's record stays.
- **C is deleted after the removal:** the two are already one memory in the repository, so this is the
  deletion of that memory. A machine with the alias row that has not merged yet keeps X. A machine that
  holds X but never saw C's record has no row and applies it as an ordinary deletion of X (a pinned X is
  asked about first; the deletion guard applies).
- **An X kept that way has no record:** it stays on that machine only. Its tag, tier and pin changes do not
  travel and new machines do not get it; a later text edit writes the record back.
- **Two machines holding X** may both try; one push is rejected, and on retry X's record is already gone.
- **C and X both memories here** (no sync path produces this): not removable here; a removal of X's record
  by another machine is an ordinary deletion of X.
- **An edit to X** before the removal is synced in X's record as usual, and the merge then files it for
  review on C (owner's choice: a differing text is never picked automatically, because sync cannot tell
  which side was edited).

## What the person sees

- `sync now` adds one line when it merged memories ("merged N duplicate memories").
- A differing text or a pin shows up as an ordinary conflict or pin review item.
- A merged memory's id changes to C. Records of past retrievals keep the old id.

## Departures from the parent design

- A cycle step, not a background task; no `backgroundTasks.syncDedupe`.
- The record is removed first and the local merge follows, the reverse of the parent's order.
- No withholding: X is pushed like any memory until its record is removed. So no `converged` row state is
  used, and the draft's "an edit to a withheld entry arrives in the canonical entry" holds as a review
  item on C.
- Any machine holding X (and not C) may act, whoever first wrote X's record.

## Non-goals

- Memories with the same text but no shared origin.
- A command to run or list the step, a new setting, or a repository format change.

## Constraints

- NativeAOT; no F# format strings; no new tool, schema or `catalog.json` change.
- "Removable" is a pure function in `TotalRecall.Core`.
- A record this machine cannot read or prove is never removed: when in doubt, it stays.

## Testing

Two or three machines on one local bare repository: both id orders, two cycles each; what is carried; a
stop between the removal and the local merge; an edit to X before removal; C deleted before and after the
removal, including a rejected push with the deletion in between, and on a machine that never saw C; two
open rows for one X where the lower canonical is not free; an X with an open pin item; two holders of X syncing at once; a third
machine's catch-up; a new machine that receives the higher id's record first; a group of three, also with its canonical record
deleted; a pull-only run removes nothing; the 20-row cap.

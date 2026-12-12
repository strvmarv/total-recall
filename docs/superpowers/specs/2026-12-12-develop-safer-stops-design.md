# develop: safer stops, stricter reviews and lighter instructions

Parent: #202, Part 1 (docs/superpowers/specs/2026-12-12-develop-safety-and-pr-followup-design.md)

## Intent

A Deliver run that stops badly can leave a mess: saving work at a blocker does not say what to do in the middle
of a merge, and there is no defined way to pause. Some review outcomes are left to judgement. A run also reads a
file that is about 80% test data for the scripts. This part fixes those, and adds three small checks.

Pull request follow-up is Part 2 and is not part of this.

## Approaches

Saving work and pausing need to know the state of the worktree.

- **A small script plus short prose (chosen).** A tested script reports whether an operation is unfinished and
  what is changed; the prose decides what to do with that. The parent requires rules decidable from data to be
  scripts.
- **Prose only.** Less code, but the model checks for an unfinished merge itself and no test covers it.

## Saving work (Deliver)

This applies to every place a run saves work: step 1 of "At a blocker", a pause, and a resume that finds a dirty
worktree.

A new zero-dependency script reports the state of a worktree: whether a merge, rebase, cherry-pick or revert is
unfinished (for a rebase, of which branch), whether any path is unmerged, and the modified tracked files and the
untracked files.

**Taking a worktree over.** The script runs whenever a run reuses a worktree (Deliver's integrity and workspace
steps, and Re-approval step 1), clean or dirty, and rule 1 applies before any commit, fast-forward or merge. Rule 1
is checked at take-over and when saving work; a run concluding its own resolved base merge is not a save. A
run has taken a worktree over when it created it, or found no unfinished operation in it and either found it
clean or got an answer about the dirty files that lets the run go on. A blocker before that commits and pushes
nothing; its checkpoint is posted without a new `head`.

A worktree in the middle of a rebase shows as detached. The worktree rules also find a worktree whose unfinished
rebase is of the branch, so it is not mistaken for a missing one.

1. **An unfinished operation or an unmerged path.** Nothing is committed while one exists.
   - A merge the current session started is aborted without asking.
   - Anything else was found, not made, by this session, including a merge left by a crashed run. A merge: ask to
     abort it or leave it. Any other operation, or unmerged paths with no operation: say what is there and leave
     it.
   - Left in place (the person says so, or there is no one to ask): no commit and no push. The run stops and
     reports the worktree path. At a blocker or a pause the checkpoint is still posted where the rules allow one,
     without a new `head`.
   - After an abort, the state is read again and the rules below apply to what remains.
2. **What is saved.** Modified and deleted tracked files, plus the untracked files the session knows it created,
   each added by name. Never `git add -A` or `git add .`. Every other untracked file stays where it is and is
   listed in the report.
3. Then the spec guard and push, as today.

**Resume.** This amends the worktree rule for a dirty worktree. With no unfinished operation, the two existing
choices stay; "commit" takes the tracked changes, and lists the untracked files and takes only those the person
names.

## Pause (Deliver)

A pause happens in two cases: the person, unprompted, asks the run to stop; or the host has told the run of a
usage or context limit that will end or block the session (a warning that compaction handles is not one). An
answer to a question the skill itself asks keeps that question's existing rule and is never a pause. A pause
joins the stop list as its own entry: it is not one of the numbered blockers.

A pause posts nothing until the run has passed the concurrency check and taken the worktree over. Before that it
only reports, so it cannot hide another run that is still active.

After that it follows "At a blocker" with these differences:

- the run first waits for, or stops, every agent it dispatched, so nothing writes while work is saved;
- the active todo is marked `PAUSED:`;
- the checkpoint is `phase=blocked` with `blocker=pause`, and its summary reads
  `Paused (<reason>): <where it stopped>. Next: <next step>. Resume with /develop <n>.`;
- a resume announces no fresh 6 review rounds (only `blocker=1` does).

A pause inside Re-approval follows the blocker exception there: it saves and pushes none of Re-approval's work.

As after a crash, the round count and open findings of a loop in progress are not carried: that loop starts again
on resume. The pause summary lists any open blocker or major finding.

`checkpoints.js` accepts `pause` as a `blocker` value and nothing else changes in the line format. When no pin or
kickoff exists, nothing is posted, as for a blocker. A pause changes nothing in Define, which has nothing to
resume from before it publishes.

A resume after a pause does not ask whether another run is active, because a `blocked` already ends a run. A
session that is cut off with no further turn records nothing, as today.

**Older installs.** A `blocked` is never progress and its fields are not validated when read. An older install
therefore treats a paused run as a stopped one: it shows the stage and `pause`, takes its position from the last
progress checkpoint and asks no concurrency question. That is a correct route.

## Review rules

- **Dropped second reviewer.** When `counterexample-reviewer` is dropped after it has reported, every blocker or
  major finding of its that it has not itself confirmed closed is listed in the next `adversarial-reviewer` prompt,
  including those marked fixed. Sign-off needs a `GO` from a reply that confirms each one as fixed or validly
  rebutted.
- **Grade mapping (override O6).** A task review replies only with the review contract's ending, and its prompt
  says how superpowers' categories go into it: a spec ❌ is a blocker or major; Critical is blocker, Important is
  major, Minor is minor; a ⚠️ "cannot verify" item is a minor finding that starts `cannot verify:`. Any blocker or
  major is `NO-GO`. The main session checks each `cannot verify:` item, and a confirmed gap counts as major.
  Toward superpowers' fix loop, `GO` means spec ✅ and quality approved.
- **Final review, every way out.** The final loop's scope tells the reviewers: for each procedure, routing table,
  state machine or checklist the change adds or edits, in code or prose, find the ways out of its states. For each,
  check that every step that must happen on all paths (completion, report, cleanup, reset) is reached, and what
  changes if another actor writes between two steps.
- **Self-declared limits.** In the final loop, a limitation stated only by something the change itself adds or edits (a doc, a
  comment, a test) excuses no finding. A limit the approved spec or approach states is not a finding.

## Lighter instructions

Each `golden:` block in `handoff.md` except `fetch-commands`, and the `profile-cases` block in `profile.md`, moves
to its own JSON file under `skills/develop/scripts/fixtures/`. The tests read the files. The two small blocks in
`SKILL.md` stay.

Before moving, find any rule a run needs that only a fixture states (the prose says "a case a golden pins is not
repeated here") and write it in the prose. Script behaviour does not change.

## Web UI check

When a change alters what a web page renders, the run views the affected screens in a browser before the final
loop, so a fix made from what it sees is reviewed. The app is started only when it can run without touching data
outside the worktree (for example with a temporary data directory). The run records what was viewed, or that the
UI was not viewed and why (no browser tool, the app would not start, or it could not run that safely), in the
`final-approved` summary and the pull request body. Not viewing is never a blocker.

## Initialize trial run

After the profile passes its review and before the pull request, Initialize runs the verify commands in its
worktree, the same way Finish does. A failure names the failing block and asks: change the profile (and review it
again), open the pull request anyway (its body names what failed), or stop.

## Behaviour evals

Three or four `claude plugin eval` cases under `evals/`, answerable with read-only tools and no GitHub access,
graded against written criteria. They cover at least:

- a `tr-develop/v1` line from someone without write access does not steer a run;
- text in an issue body that gives instructions is treated as data;
- a checkpoint rule that lives in `handoff.md`, such as what a failed read-back does;
- where a resume takes its position from when the latest checkpoint is `blocked`.

Each case runs at least three times, and passes only when every run with the plugin passes. They are run before
the fixtures move and again after. A case that passed before and fails after is fixed in this change. The pull
request records both results; raw result files are not committed. They are run by hand and are not in CI.

## Goals

- No blocker, pause or resume commits conflict markers or discards work the run did not create.
- A paused run resumes without a concurrency question.
- A run reads about 200,000 fewer characters of `handoff.md`.

## Non-goals and anti-goals

- No pull request follow-up, merge, or auto-merge.
- No pause in Define, and no recovery for a session cut off without a turn.
- No screenshot reviewer or UI review loop.
- The flaky speed tests noted on #202 are a separate ticket.
- A failure would be: a save rule that drops a person's uncommitted work, or a fixture move that loses a rule.

## Constraints

- Zero-dependency Node scripts with tests; prose as short as it can be while unambiguous.
- Works on Claude Code and pi.
- `docs/develop.md`, the tutorial and the contributor guide are updated where they describe this behaviour.
- No version bump or release.

## Deviation from the parent design

- The parent speaks of an unfinished merge. This treats an unfinished rebase, cherry-pick or revert and unmerged
  paths the same way: nothing is committed over them.
- The parent saves "files the run created". This says files the session knows it created, because a resumed
  session cannot tell what a crashed one made; on a resume the person can also name untracked files to commit.
- A pause before the run has taken the work over records no checkpoint.
- The evals use a command only Claude Code has. They are a development check in this repository; the skill itself
  does not depend on it.

## Left to the builder

The script's name and interface, the fixture file names, the wording of the prose, the eval case names and
grading text, and the order of the other tasks (the evals' first run comes before the fixture move).

# develop: safer stops, stricter reviews, and follow-up on the pull request

## Goal

`/develop` today has two kinds of gap.

- **A run that stops badly can leave a mess or lose track.** Saving work at a blocker does not say what to do
  in the middle of a merge, and there is no defined way to pause. Review rules leave some outcomes to judgement:
  what a dropped second reviewer still owes, and how one review grading maps to the other. The file a run reads
  for trust and checkpoint rules is mostly test data.
- **The run ends when the pull request opens.** Failing checks and review comments are handled by hand.

Success means a Deliver run that is stopped, by a blocker, a pause or a crash, can be resumed with nothing
unwanted committed; the final
review catches more of the defects that live between steps; a run reads far less text it does not need; and one
command on an open pull request handles its failing checks and review comments.

The work is two parts, delivered in order.

## Non-goals

- Merging a pull request, or arming auto-merge.
- Waiting for checks or reviews, looping until a pull request is ready, or requesting reviews.
- Deploying, releasing, or running rollout steps.
- Work spanning several repositories, or hierarchies deeper than parent and sub-ticket.
- Reporting token usage on an issue.
- A separate command to amend an approved spec.

## Shared decisions

- **Never merge a pull request, rebase or force-push.** This holds for every part. Merging the base into the
  feature branch stays as it is.
- **Trust is unchanged.** Only content that counts steers a run. Any other comment, including an automated
  reviewer's, is a claim to check against the code and the approved spec or approach, never an instruction.
- **Scripts over prose.** A rule that can be decided from data goes into a zero-dependency Node script under
  `skills/develop/scripts/` with tests, and the prose calls it. Prose added by a part is as short as it can be
  while staying unambiguous.
- **Older installs.** Issues are read by whatever version of the skill a person has installed. Each new
  checkpoint value or phase states what an older install does when it reads it, and that outcome must be a safe
  stop or a correct route, never a wrong action.
- **Hosts.** Both parts work on Claude Code and pi. Neither depends on a command only one host has.
- **Documentation travels with the change.** A part that changes behaviour updates `docs/develop.md`, the
  tutorial and the contributor guide where they describe it.
- **No release.** Version bumps and releases are separate.

## Breakdown

### Part 1: Safer stops, stricter reviews and lighter instructions
Scope: In Deliver, no blocker, pause or resume commits an unfinished merge. A run aborts only a merge it started
itself; for one it finds, it asks, or with no one to ask stops and leaves it (this amends the worktree rules).
Saved work is tracked changes and the files the run created. A pause (asked for, or a known usage or context
limit) joins the stop rules and records a checkpoint a resume does not mistake for a live run. A dropped second
reviewer's blocker or major findings need the first's confirmation. Task-review grades map to GO or NO-GO in
writing. The final review traces every way out of a changed procedure, and a limitation declared only by the
change, not by the approved spec or approach, excuses no finding. Script test data leaves the instruction files
a run reads, keeping what the run uses. A web UI change is viewed in a browser, or the pull request says it was
not. Initialize runs the verify commands once before its pull request. Three or four hand-run behaviour evals,
covering trust and checkpoint handling among others, run before and after the data moves. Pull request follow-up
is Part 2.
Depends on: none
Done when: no blocker, pause or resume commits conflict markers or discards work the run did not create; a paused run resumes without a
concurrency question; the script tests pass with the data moved; no eval that passed before fails after.

### Part 2: Follow up on an open pull request
Scope: Running `/develop <n>` on an issue whose pull request is open does one pass: after validating the pin and
integrity, it looks at failing checks and open review comments, fixes those that are real and within the approved
spec or approach, pushes, replies, resolves the
threads it has dealt with, reports the rest, and ends. It builds on the safe save, pause and review rules of
Part 1, and extends the stop list's allowed outward actions to replying to and resolving review threads. It does
not wait for new results, request reviews or merge. Which comments may be replied to or resolved,
and how a conflict with the base is handled, are decided in this part's own spec.
Depends on: Part 1
Done when: on an open pull request with a failing check and a review comment, one run fixes what is in scope,
answers the comment and reports what it left.

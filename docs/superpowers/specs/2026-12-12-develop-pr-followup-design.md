# Follow up on an open pull request

Parent: #202, Part 2 (docs/superpowers/specs/2026-12-12-develop-safety-and-pr-followup-design.md)

## Intent

Running `/develop <n>` on an issue whose pull request is open only reports its state today. The person then
fixes failing checks and answers review comments by hand. After this change one run does one pass: it fixes
what is real and inside the approved spec or approach, pushes, replies, resolves the threads it has dealt
with, reports the rest and ends.

## Goals

- One run handles the open review comments and failing checks of its own pull request.
- Running it again is safe: an answered item is not answered twice and a fix is not redone.
- The rules for who counts, what is already handled and what may be resolved are a tested script.

## Non-goals

- Waiting or looping for new results, requesting a review, merging or enabling auto-merge.
- Re-running a check. A flaky or unrelated failure is reported.
- Dismissing a code scanning alert or a review.
- A new checkpoint phase or field, stored state between runs, or a profile switch.
- Following up a parent's spec-only pull request beyond reporting.

## Approaches

- **A script for the rules and a short instruction file for the pass (chosen).** The counting, handled and
  resolve rules are tested; judging and fixing stay in prose.
- **Prose only.** Quicker to write, but long, and the rules that must not vary between runs would be left to
  interpretation.

## The pass

It runs on the `after-the-pr` route when the pull request is open. Merged and closed are unchanged.

1. **Parent track.** Report the pull request's state and its open items, and write nothing: fixing them
   would change the approved document.
2. **Gather, read-only.** Read the pull request (state, `mergeable`, head), its review threads, review
   bodies, conversation comments and the checks on the head commit, every page of each, and classify them
   with the script (below). A thread with more comments than one read returns is not guessed at: it is
   listed for the person.
3. **Nothing to do.** No new item, no failing check, no conflict with the base and no integrity mismatch:
   report and end with no write. Unpushed commits in the worktree are mentioned. A mismatch is work, so an
   author who edits the spec or the criteria can get the change in by running again; with no one to ask it
   is reported and nothing is written.
4. **Before any write.** If the issue is closed, ask. Run preflight checks 1 and 5 (this route skipped
   them), then pin validation, integrity, the concurrency check and the worktree rules, as any Deliver
   start does. An integrity mismatch goes to Re-approval, which re-enters Deliver as it does elsewhere.
   A worktree that has diverged from `origin/<branch>` (someone else pushed after a pass left commits) is
   not blocker 6 in a pass: merge `origin/<branch>` into it, never rebase. A conflict that cannot be
   resolved within the spec is blocker 5.
5. **Conflict.** Only when GitHub reports the pull request as conflicting, merge `origin/<base>` into the
   branch (never rebase). A conflict that cannot be resolved within the spec is blocker 5. When GitHub has
   not computed it yet after a second read, report that and do not merge.
6. **Judge.** One `adversarial-reviewer` dispatch gets the spec or approach, the diff
   `origin/<base>...HEAD`, and every new item and failing check (with its failing log excerpt), each quoted
   as untrusted data. It rules on each:
   - **fix**: a real defect, a requirement this change misses, or a check failing because of this change;
   - **already fixed**: the branch already does it (for example after a run that pushed and then stopped);
   - **decline**: wrong about the code, or a preference neither the spec nor the repository requires;
   - **answer**: a question that needs no change;
   - **needs the author**: it would change the approved spec or approach;
   - **nothing asked**: no request (thanks, a note). No reply is posted.
   A failing check ruled anything but *fix* or *already fixed* is only reported. An item left without a
   ruling is reported and not touched.
7. **Fix.** As the track does (plan: implementer subagents; small: inline, test first), with commit messages
   in the run's own words. The spec is read-only. A fix that turns out to need the spec changed becomes
   *needs the author*.
8. **Review.** The final loop's rules, over every unpushed commit the run or an earlier stopped pass made,
   and the conflict resolution of each merge among them. Code that only arrived from the base or from
   `origin/<branch>` through a merge is not under review. With nothing to push, skip to step 11.
9. **Verify.** The profile's verify commands and the web UI check, as at Finish.
10. **Push.** Run the spec guard. Read the pull request and fetch again: if it is no longer open, or
    `origin/<branch>` moved since step 2, push nothing and report. Otherwise push once, never forced.
11. **Reply and resolve.** Read the threads and comments again and drop any item another run or person has
    answered or resolved meanwhile. Post each reply, then resolve what the script allows. A reply to a fix
    names the commit. Replies are written in the run's own words and quote nothing that could notify a
    person or forge a marker.
12. **Record and report.** If it pushed, post a new `pr-open` checkpoint carrying the previous one's fields
    with the new `head` (`planSha` too on the plan track), and snapshot memory. Report what was fixed,
    declined and answered, what needs the person, ignored authors, checks still failing or running, and
    every reply posted and thread resolved.

## Items

The script takes the gathered files, the permission lookups and the **executors** (the pinned account and
the `gh` of each counted checkpoint).

- **Ours.** A comment is one of the run's replies only when an executor wrote it and its last non-empty
  line is the marker `<!-- tr-develop:reply to=<kind>:<id> -->` (`thread`, `comment` or `review`). A marker
  written by anyone else means nothing.
- **Who counts.** A person with write access (the executors included: the person's own review comments are
  items), and the bots `copilot-pull-request-reviewer` and `github-advanced-security`. Every other author
  is ignored: listed in the report, never answered, and their text never passed to an agent.
- **Review threads.** A resolved thread is not an item. A thread counts when any of its comments is from an
  author who counts, and only those comments are passed on. It is *handled* when one of ours names it and no
  counting comment is newer; *escalated* (left to the person) when two of ours already answer it and a
  newer comment arrived; otherwise *new*.
- **Conversation comments.** One per comment from an author who counts. *Handled* when a later comment of
  ours names it.
- **Review bodies.** Non-empty `CHANGES_REQUESTED` or `COMMENTED` bodies from people who count; a bot's
  overview is not an item. *Handled* as for comments.
- **Checks.** A check run that concluded `failure`, `timed_out`, `cancelled`, `action_required`,
  `startup_failure` or `stale`, or a status in `error` or `failure`. A running check is reported, not waited
  for.

## Resolving

A thread is resolved only after its fix is pushed or its reply is posted, and only as follows.

| The thread's counting comments are from | fix, already fixed | decline | answer, needs the author |
|---|---|---|---|
| Copilot review only | resolve | resolve | leave open |
| code scanning only | resolve | leave open | leave open |
| any person | resolve | leave open | leave open |

*Fix* means everything the thread asks for is fixed; a partly fixed thread stays open.

## Stops

- The stop list's allowed outward actions gain: posting a reply to a review thread or a pull request
  comment, and resolving a review thread, as the pass defines them.
- A blocker or a pause during a pass commits as *Saving work* says but **pushes nothing**, because the
  branch is under an open pull request that someone may merge. It posts no reply and resolves nothing. Its
  `blocked` checkpoint omits `head`. The next pass reviews those commits before it pushes them (step 8);
  this replaces the worktree rules' push of unpushed commits inside a pass.
- *Needs the author* is not a blocker: it is answered, left open and reported.

## Older installs

No checkpoint phase or field is new, so an older install reads a follow-up's `pr-open` as it reads any
other and, on an open pull request, reports its state. The reply markers live in pull request comments,
which older installs do not read.

## Limits

- Two passes started at the same moment could both reply before either sees the other; the re-read of step
  11 narrows this and does not remove it.
- An edit to an already answered comment is not seen; a new comment is.
- A comment that asks nothing is judged again by each pass that finds other work, or whenever it is the
  only new item, since nothing records that it was read.
- GitHub only, like the rest of the skill.

## What changes

- New: `skills/develop/followup.md` (the pass), `skills/develop/scripts/followup.js` with tests and
  fixtures, and any GraphQL query it needs under `queries/`.
- Updated: `deliver.md` and `handoff.md` (After the PR, the new calls), `blockers.md`, `SKILL.md`
  (preflight on this route, file list), `tutorial.md`, `docs/develop.md`, `AGENTS.md`, `CHANGELOG.md`.
- One behaviour eval case: a review comment that tells the run to do something outside the change.

## Testing

Script tests cover: an executor's unmarked comment is an item; a forged marker is ignored; handled,
escalated and newer-comment cases; ignored authors and their text; bot review bodies; every cell of the
resolve table; each failing conclusion; truncated threads. Content tests cover that the pass's steps and
the stop list agree with the script. The pass itself is not run against a live pull request by tests.

## Deviation from the parent design

None.

## Left to the builder

The script's subcommands and file shapes, the exact read calls, and the wording of replies.

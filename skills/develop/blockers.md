# Blockers

This is the single stop list. Stop for the blockers below and for nothing else; everywhere else attempt one low-risk remediation and continue.

## Stop for these

1. **Review cap reached** without sign-off.
2. **The approved artifact would have to change:** an impossible requirement, a contradiction with the codebase, a scope change, or a merged parent spec that cannot be read (the file is missing or its breakdown does not parse).
3. **Missing access:** credentials, a required tool, push or PR permission, or the tracker, after one safe remediation attempt.
4. **A destructive, security-sensitive or outward-facing action**, or any side effect outside the worktree, beyond: pushing the feature branch; opening or updating its PR; the issue writes this skill defines; and deleting the local branch of a merged PR with `git branch -d`. Merging, force-pushing, deleting data, changing secrets or permissions, releasing and messaging people all stop here.
5. **Out-of-scope verification failure,** or a base-merge conflict that cannot be resolved within the spec.
6. **Pin, trust or integrity failure:** anything [Trust](handoff.md#trust), [Checkpoints](handoff.md#checkpoints) or [Resume and routing](handoff.md#resume-and-routing) says fails closed. A failure of trust, a failed permission lookup (blocker 3) and a changed-artifact stop with no one to approve it are terminal-only: report them in the terminal and post nothing.

Also stops, without a number and posting nothing of their own: those that the [worktree rules](SKILL.md#worktrees) and [Saving work](#saving-work) name.

## Decide and continue

These are not blockers. Decide, record the decision in the next checkpoint, and continue:

- details the spec leaves open;
- triage of review findings;
- plan deviations that stay within the spec;
- re-running a flaky test;
- merging a moved base without conflicts.

## At a blocker

Do these in order:

1. Save the work in progress ([Saving work](#saving-work)). If the push is what failed, skip it and say so.
2. Post a `blocked` checkpoint ([Checkpoints](handoff.md#checkpoints)). Its summary names the blocker, what was tried and the options. It carries `stage` and `blocker`; it takes `branch=-` when no branch exists yet and omits `head` when none is pushed. Posting a `blocked`, like a `defined`, `reapproved` or `closed`, skips the integrity check that other checkpoints run.
3. Take a memory snapshot ([Memory](SKILL.md#memory)).
4. Mark the active todo `BLOCKED:` ([Progress](SKILL.md#progress)).
5. Clean up the scratch directory ([Preflight](SKILL.md#preflight)).
6. Stop.

Post nothing, and make the terminal report the record, when either holds:

- no counted pin or `kickoff` exists on the issue yet;
- the blocker is of the terminal-only kinds in blocker 6: a trust failure, a failed permission lookup, or a changed-artifact stop with no one to approve it.

A blocker raised inside [Re-approval](handoff.md#re-approval) posts `blocked` and saves and pushes none of Re-approval's work. A blocker 2 raised by a parent's Merged close-out or Status mode skips step 1: no worktree is left and nothing is unpushed.

Later sessions read the blocker back from `counted.js select`'s `latest`, the latest counted checkpoint of any phase, `blocked` included: show its `stage` and `blocker` to the person. A `blocked` is never progress, so it does not move the position. A resume the person starts on purpose after a `blocked` with `blocker=1` gives that loop a fresh 6 rounds; say so ([Resume and routing](handoff.md#resume-and-routing)). For worktrees and the todo list see [Worktrees](SKILL.md#worktrees) and [Progress](SKILL.md#progress).

## Saving work

The one rule for committing work in progress: step 1 of [At a blocker](#at-a-blocker), and the commit choice for a dirty worktree ([Worktrees](SKILL.md#worktrees)). A task's or a fix's ordinary commit is not a save. Nor is concluding a merge the run started and resolved (its own resolved base merge): the run just commits it.

Nothing is saved from a worktree the run has not [taken over](SKILL.md#worktrees): a blocker before that commits and pushes nothing, and its `blocked` omits `head`. Read the worktree with `worktree.js state` ([Worktrees](SKILL.md#worktrees)).

1. **An unfinished operation or an unmerged path.** Nothing is committed while one exists. Take-over applies this rule too.
   - A merge this session started is aborted (`git merge --abort`) without asking.
   - Anything else was found, not made, by this session, a merge left by a crashed run included. A merge: ask whether to abort it or leave it. Any other operation, or unmerged paths with no operation: say what is there and leave it.
   - Left in place (the person says so, or there is no one to ask), or `state` answers `ok:false`: no commit and no push, and the report gives the worktree's path; after `ok:false`, run no other git command in that directory. A run already at a blocker goes on with step 2 of [At a blocker](#at-a-blocker), and a checkpoint it posts omits `head`; any other run stops.
   - After an abort, run `state` again and apply these rules to what remains.
2. **What is saved:** the modified and deleted tracked files (`toStage`) and the untracked files this session knows it created; on the commit choice also those the person names, after being shown every untracked file. Never `git add -A` or `git add .`. Every other untracked file stays where it is and is listed in the report. File names never go on a shell line: stage with `ghpin.js run`, `{tool: "git", login, args}`, in two calls, skipping a call whose list is empty (`add -u --` with no path stages every tracked change):
   - `["--literal-pathspecs","-C",<worktree>,"add","-u","--",…toStage]`
   - `["--literal-pathspecs","-C",<worktree>,"add","--",…untrackedToSave]`
3. Commit, unless nothing is staged (`git diff --cached --quiet` exits 0). At a blocker, then run the spec guard and push. A changed-artifact stop pushes nothing. After the commit choice run neither here: the [worktree rules](SKILL.md#worktrees) compare the spec (a difference goes to Re-approval, never to the spec guard) and push the commit like any unpushed one.

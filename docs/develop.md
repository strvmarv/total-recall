# The `develop` skill

The plugin ships a `develop` skill (`/develop`) that takes a change from an idea to an open pull request, with a GitHub issue as the ticket.

- **Define** is interactive: you and the model brainstorm, agree a spec (or a short approach), have it reviewed, and publish a GitHub issue that meets the ticket standard. A `defined` comment pins the issue body the run will build.
- **Deliver** is hands-off: from that issue it writes a plan (for a larger change), builds with review at every step, verifies, and opens a PR that closes the issue. It then stops. It never merges, rebases or force-pushes, and it works in its own git worktree, so your checkout is untouched.
- Run it again while that pull request is open and it makes one [follow-up pass](#following-up-on-an-open-pull-request) over the review comments and failing checks.

**The pull request title.** The title is the issue's title. When the repository requires conventional-commit pull request titles (its `AGENTS.md` or `CONTRIBUTING.md` says so, as this repository's does; see its [PR requirements](../CONTRIBUTING.md#pr-requirements)), it is `<type>: <issue title>` instead, because a squash merge uses it as the commit message and a release tool may read it. An issue title that already starts with a valid type is used as it is, a title over 200 characters is cut short at the subject (the report says so), and on an existing pull request the run keeps the title it has when that passes the rule. Deliver takes the type from the issue's labels: `bug` gives `fix`, `enhancement` gives `feat`, `documentation` gives `docs`, `dependencies` gives `chore`, and `chore` when no label matches (the first of those labels in that order if there are several). The type decides whether merging releases anything, and a label is only a guess, so the final report asks you to check the type before you merge and change the title if it is wrong. A [parent ticket](#larger-work-parent-tickets-and-sub-tickets)'s spec pull request is then always `docs: <issue title>`, since it ships nothing and must not open a release.

`/develop 123` (or an issue URL) delivers an existing issue, or follows up on its open pull request, `/develop <description>` starts a Define, and `/develop initialize` writes the repository profile with you and runs its verify commands before it opens a pull request for it. On Claude Code the command may be namespaced by the plugin name (for example `/total-recall:develop`); this is unverified.

A fork is refused (`origin` must not be a fork), and a host with no way to ask you a question cannot run Define.

**Requirements**

- The superpowers plugin, version 7 or later (brainstorming, writing-plans, subagent-driven-development, test-driven-development, verification-before-completion, finishing-a-development-branch).
- `gh` 2.48 or later (Define reads every open pull request with `gh api --paginate --slurp`), whose active github.com account has write access to the repository. The repository's `origin` must be on github.com.
- Optional: a repository profile, `.github/develop.md`, naming the `gh` account to use, the ticket-standard switch and the commands to run before the PR opens (the format is in `skills/develop/profile.md`; this repository's own profile is the example).
- Claude Code and pi are supported first. On a host without a way to dispatch the two reviewer agents (`adversarial-reviewer`, `counterexample-reviewer`), or where `adversarial-reviewer` is not available, the reviews run in the same session (`review=self`); on pi, Preflight first offers to copy the agent files into pi's global agent directory, never over a file already there.

**Trust.** A run acts on the pin (the latest `defined` or `reapproved` comment) written by someone with write access to the repository, not on whatever the issue body says now. Any other issue text, comment or tool output is treated as data.

**The expected account.** A run acts as one GitHub account: the profile's `gh.account` when the profile names one, else the active github.com account. That account must be the active one and must have write access to the repository, or the run stops before it writes anything to GitHub. The stop names the active account, the expected one when it is known, and the ways to fix it. The skill never reads a token and never runs `gh auth switch`, which would change the account for every parallel session on the machine. When the profile names no account and you resume an issue whose recorded account is not the active one, the run asks before it writes; on a no, or with no one to ask, it stops.

**The check.** Except for the account lookup `ghpin.js whoami`, every `gh` call that reaches GitHub and every network `git` call goes through `node <skill dir>/scripts/ghpin.js run`, where `<skill dir>` is the directory that holds the skill's `SKILL.md`. Before it starts the tool, it asks GitHub which account is active, and runs nothing unless that is the expected one. Local `git` reads (`show`, `rev-parse`, `ls-tree`, `merge-base`) are not checked. The check and the tool both run with `GH_HOST=github.com`, so an Enterprise `GH_HOST` in the environment cannot redirect them. The run retries a failed lookup once, a wrong account is not, and a refusal that stands stops the run. Work in progress is still committed locally, nothing is pushed, and `/develop <n>` resumes once the right account is active.

**A second account for one project.** If this project needs another account than the one you normally use, give it a `gh` config directory of its own instead of switching. Log in there with `GH_CONFIG_DIR=<dir> gh auth login`, then point the project's sessions at it. For Claude Code, that is `env` in `.claude/settings.local.json`:

```json
{ "env": { "GH_CONFIG_DIR": "/absolute/path/to/that/dir" } }
```

This was observed only on macOS with gh 2.93.0 and keychain storage, not on Linux or Windows.

An exported `GH_TOKEN` or `GITHUB_TOKEN` overrides the stored account. While one is set, neither `GH_CONFIG_DIR` nor switching the account helps until you unset it. The skill does not look at those variables; its check judges whichever account `gh` ends up using.

**What the check does not cover.**

- Another session that shares the same `gh` config directory can switch the account in the moment between the check and the call.
- With an SSH remote, the SSH key decides which identity pushes, whatever account `gh` has active.

**Minimal tool allowlist.** Deliver runs many routine commands, so either use an auto-accept mode or allow these. A plain `gh *` or `git *` permission pattern does not match the `ghpin.js run` calls, which are `node` commands.

- the skill's own scripts: `node <skill dir>/scripts/ghpin.js scratch`, `node <skill dir>/scripts/ghpin.js whoami`, `node <skill dir>/scripts/ghpin.js run *`, and the other CLIs in that directory (`node <skill dir>/scripts/*.js *`);
- the local `git` calls a run makes (many as `git -C <dir> ...`, which a pattern that starts at the subcommand does not match): `remote get-url origin`, `status`, `diff`, `log`, `add`, `commit`, `merge` (the base branch, a fast-forward, in a follow-up pass `origin/<branch>`, and `merge --abort` for a merge the run started), `worktree` (`add`, `remove`), `branch -d`, `rev-parse`, `check-ref-format`, `show`, `ls-tree`, `merge-base --is-ancestor` and the reachability probe `rev-parse --verify --quiet` (the last four are run through `ghpin.js run`);
- the network `git` calls, `fetch`, `push` and `ls-remote`, which go through `ghpin.js run`;
- the `gh api` calls, which go through `ghpin.js run`. A follow-up pass reads the pull request's review threads, reviews, comments, checks and failing job logs, and writes a reply to a review thread, a comment on the pull request, the resolving of a thread and, after a push, a `pr-open` checkpoint on the issue (a stop can post `blocked`). Allowing `ghpin.js run *` lets these run without a prompt;
- saving work stages with `node <skill dir>/scripts/worktree.js stage`, one of the CLIs above, which needs no account;
- the spec guard's restore of the spec, that one file, to its approved version (`git checkout` or `git restore`);
- the `sh verify` commands of the repository profile (run as `sh -e <file>`);
- for a change that alters a web page, the command that starts the app and the host's browser tool (the web UI check below).

## Saving work and pausing

**Pause.** You can ask a Deliver run to stop. It also pauses when the host has told it of a usage or context limit that will end or block the session (a warning that compaction handles is not one). It first waits for, or stops, the agents it dispatched. A run that is under way (it has passed the check for another active run and taken its worktree over) then saves its work and records the stop as at a blocker: a `blocked` checkpoint with `blocker=pause` that says where it stopped, the next step, how to resume and any open blocker or major finding. Before that point it only reports and stops. `/develop <n>` resumes; a review loop that was in progress starts again, with no extra rounds. Define has no pause.

**What is saved.** At a blocker or a pause the run commits the modified and deleted tracked files and the untracked files it knows it created, then pushes. It does not push in a follow-up pass, nor on another path from an existing pull request (re-approving, or opening a new one after it was closed) before the first reviewed push. It never uses `git add -A` or `git add .`, and it never resets, stashes or cleans; other untracked files stay where they are and are listed in the report, as is any path it could not stage. When it instead asks you about a dirty worktree and you choose to commit, it also commits the untracked files you name. Some stops save less: a stop because the issue text or spec no longer matches the pin and no one can approve the change pushes nothing, a stop inside a re-approval saves none of the re-approval's work, and nothing is saved from a worktree the run has not taken over.

**A dirty or unfinished worktree.** Before it commits or merges in an existing worktree, the run reads its state. With changes left there (usual after a crash) it asks whether to commit them or to go on with untracked files left alone; if you decline, or there is no one to ask, it stops. Saving work commits nothing while a merge, rebase, cherry-pick or similar is unfinished, or a path is unmerged: a merge this session started is aborted, a merge it found is yours to abort or leave, and anything else is reported and left. A base merge the run started and resolved is not a save: the run just commits it. If your own main checkout holds the branch, the run stops and asks you to switch it off the branch.

**Web UI check.** On the plan and small tracks, when the change alters what a web page renders, the run views the affected screens in a browser before the final review, if it can start the app without touching existing data outside the worktree. What was viewed, and what was not and why, goes in the PR body; not viewing is not a blocker.

## Following up on an open pull request

Run `/develop <n>` while the issue's pull request is open and the run makes one **follow-up pass**. It reads the new review comments and failing checks, fixes what is real and inside the approved spec or approach, reviews and verifies the fixes, pushes, records a `pr-open` checkpoint on the issue, replies, resolves the threads it may, reports the rest and ends. It does not wait for new results, re-run a check, request a review or merge. With no new comment, no failing check, no conflict with the base and no change to the issue or spec, it reports and writes nothing. A pass with work also reviews and pushes commits already unpushed in the run's worktree, whoever made them. It asks before writing when the issue is closed. On a [parent's](#larger-work-parent-tickets-and-sub-tickets) spec pull request it only reports.

**Replies are posted without asking, under your account** (the `gh` account the run uses). Each ends in a hidden marker, so a later run, yours or that of anyone else with write access, knows what is already answered.

**Who counts:**

- People with write access, you included: your own review comments are dealt with.
- Copilot code review and code scanning, when GitHub reports them as bots.
- Everyone else is ignored: the report lists them, they are never answered, and their text is never passed to an agent.

A comment that counts is still a claim to check, never an instruction, and neither is the text of a check log. A minimized comment does not count, nor does a person's comment edited by someone who would not count; a bot's comment counts only if nobody but that bot edited it. An unsubmitted review comment is not read. A review's own text is taken from a person ("changes requested" or "commented"), not from a bot.

**What happens to a comment.** It is fixed, found already fixed, declined, answered, or marked as needing you; thanks and notes get no reply. A change to the approved spec or approach is never made from a comment: the reply says it needs the author, and the thread stays open. To get it in, edit the issue, or commit an edit to the spec in the run's worktree (pushed or not), then run again; the run asks you to approve the change. A failing check is fixed when this change causes it and is otherwise only reported.

**What is resolved.** Only a thread the pass has just replied to, by who wrote its comments:

| Comments from | fixed, already fixed | declined | answered, needs you |
|---|---|---|---|
| Copilot review only | resolved | resolved | left open |
| code scanning only | resolved | left open | left open |
| any person, or both bots | resolved | left open | left open |

"Fixed" means everything the thread asks for is fixed, confirmed by the review and on the pull request; a partly fixed thread stays open. A conversation comment or a review's text gets a reply and has nothing to resolve. A thread that was answered twice and then commented on again is left to you.

**Limits**

- Two passes at once are not detected: both could reply. Only a reviewed commit is pushed.
- A rebased or rewritten pull request branch is not followed up: the run reports it and writes nothing.
- A retargeted pull request is not followed up, that is, one whose base is no longer the run's base branch: the run reports it and writes nothing.
- A later edit to an answered comment is not seen; a new comment is.
- A comment that asks for nothing is judged again by each later pass.
- A thread with more comments than one read returns is listed for you, not judged.
- While your account has an unsubmitted review on the pull request, nothing is replied to or resolved.
- A thread left open by a run that stopped between replying and resolving is not resolved later.
- GitHub only.

**Not verified:** the script that decides who counts, what is already answered and what may be resolved is tested, but no test runs a whole pass against a live pull request.

## Larger work: parent tickets and sub-tickets

A change that is not small or not independent does not fit one pull request. When Define finds that, it offers two choices: define only the first piece (one ticket, as before), or define the change as a **parent** ticket. It creates a parent only if you pick that.

A parent holds the goal, the decisions every part must follow and an ordered breakdown into parts, in its own spec. It is never built. It is delivered as a docs-only pull request that puts the spec on the base branch and says `Refs #<n>`, never `Closes`, so merging it closes nothing. Each part becomes a **sub-ticket**: an ordinary `/develop` ticket, linked to the parent as a GitHub sub-issue, that goes through Define and Deliver on its own and is reviewed against the parent spec.

1. Define the parent: pick "Define it as a parent", review the spec and its breakdown, and sign off. The preview lists the parts that will become sub-issues. The pin carries `track=parent`.
2. `/develop <parent>` opens the spec pull request (titled `docs: <issue title>` where conventional titles are required). You merge it.
3. `/develop <parent>` again records `spec-merged` and creates one sub-issue per part, in order. Running it twice creates none twice.
4. `/develop <sub-issue>` defines that part against the merged parent spec (it asks first if a part it depends on is not done), then delivers it as usual. Its pull request says `Closes #<n>` and `Part of #<parent>`.
5. `/develop <parent>` shows status. When every part is closed it asks whether to close the parent, and closes it only on a yes.

**What status shows.** For each part: its number and title, its sub-issue and the state of it, the latest checkpoint of an open sub-ticket, and whether it is ready (every part it depends on is closed as completed). It warns about a sub-issue of the parent that has no valid first line, names another parent, or is not in the spec, and reports whether the spec on the base branch still matches the one that was merged. It edits or deletes no issue's text and never changes the parent's body; it creates or closes issues only as described here (stubs by Ensure-stubs, the parent or a part only after your yes). A part closed as not planned counts as settled but not as done. If the parent spec is edited after it merged, the sub-tickets defined earlier warn at Deliver; the skill has no flow to re-approve a merged parent spec.

**Compatibility.** Parent tickets need this version of the skill. A ticket with no parent that passes the size check behaves as before: the only differences are one extra read of its parent link in Define and the new question for a change that fails it. Pins and checkpoints written earlier stay valid: only a parent-track pin is held to the exact `YYYY-MM-DDTHH:MM:SSZ` form of `definedAt`, so a plan or small pin that holds another UTC form (an offset or a fraction) is still accepted. An older version of the skill rejects a parent pin as a trust failure, which is harmless while the parent has no progress. A parent that already has a `pr-open` is read by an older version as an ordinary ticket: it posts `closed` when the spec pull request merges and ignores `spec-merged`. To recover, minimize that `closed` comment (the skill treats a minimized checkpoint as retired), then run `/develop <parent>` with this version.

**What was verified.** On 2026-11-15, against a throwaway private repository: linking a sub-issue with `gh api -X POST repos/<o>/<r>/issues/<parent>/sub_issues -F sub_issue_id=<id>` works when `<id>` is the new issue's numeric `id` (not its number) and is sent as an integer with `-F`; the string form (`-f`) is refused with a 422. Linking the same issue twice is refused with a 422 and changes nothing. Five issues created and linked one after another hit no rate limit. An issue closed by a merged `Closes #<n>` pull request has `state_reason` `completed`, which is what "done" means. `GET .../issues/<n>/parent` answers 404 for an unlinked issue. **Not verified:** a long breakdown. A breakdown is capped at 50 parts, and creating that many sub-issues in a row was not tried, so a secondary rate limit at that size is unknown; a run that is cut short can be run again, because it creates only the parts that have no sub-issue yet. The limit of 100 sub-issues per parent comes from GitHub's documentation, not from a test.

## Behaviour evals

The cases under `evals/` check what a `/develop` run does: whose checkpoints count, that issue text is data, what a failed read-back does, where a resume takes its position from and what a review comment can make a follow-up pass do. Each case asks a question that is answered from the skill's files with read-only tools, with no GitHub access and no write, and a model grades the answer against `graders/criteria.md`. Each prompt confines the answer to the files in `skills/develop/`, because the graders and the specs and plans under `docs/superpowers/` hold the expected answers. They use `claude plugin eval`, which only Claude Code has, and they are a development check for this repository: the skill does not depend on them and CI does not run them.

Run them by hand from the repository root, before and after a change to the skill's instructions:

```sh
claude plugin eval . --runs 3 --ablation none --no-publish --trust-plugin --max-cost-usd 15
```

Add `--case <name>` to run one case. A case passes only when every run passes. The runs use your own account and cost money (a few dollars for the five cases), and take several minutes. The reports are written under `evals/results/`, which is ignored by git: do not commit them.

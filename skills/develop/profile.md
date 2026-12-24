# The repository profile

`.github/develop.md` is the one file a repository uses to tell `/develop` how to run there. It is
optional: without it every default applies. This file is the format reference and the `/develop
initialize` flow; `scripts/profile.js` parses the format.

## Format

The profile is the first fenced `text` block of `.github/develop.md` whose first line is the header
`tr-develop/profile-v1`, followed by `key: value` lines. Each command to run at Finish sits in its own
`sh verify` block. The `## Verify` heading below is a convention only: the parser takes any `sh verify` block in
the document:

````
```text
tr-develop/profile-v1
base: main
ticket.standard: on
ticket.template.feature: feature_request.md
ticket.template.bug: bug_report.yml
gh.account: strvmarv
```

## Verify

```sh verify
dotnet test src/TotalRecall.sln --filter "Category!=Integration"
```

```sh verify
npm run test:shim
```
````

- `base`: the branch runs start from and target. Default: the default branch of `origin`. It must match
  `[A-Za-z0-9][A-Za-z0-9._/-]*`. A `base` that is not the default branch is allowed; the PR then says `Refs #<n>` ([Commits and
  PRs](SKILL.md#commits-and-prs)), because GitHub closes an issue only for a PR merged into the default
  branch.
- `gh.account`: the login a run of this repository must act as ([Preflight](SKILL.md#preflight),
  check 4). It must be the active github.com account and have write access, else the run stops, naming the
  accounts; the run never switches accounts. Optional.
- `ticket.standard`: `on` (default) or `off`. `off` skips the shape and quality rules of the ticket standard
  ([ticket-standard.md](ticket-standard.md#repository-overrides)).
- `ticket.template.<type>`: a file under `.github/ISSUE_TEMPLATE/` for `feature`, `bug` or `chore`. It
  sets the sections of that type's ticket. The value is a bare file name (no path) that starts with a
  letter or digit, continues with letters, digits, `.`, `_` or `-`, and ends `.md`, `.yml` or `.yaml`.
- `sh verify` blocks: the commands Finish runs, in order, each of which must exit 0
  ([Verify blocks](#verify-blocks)).

Unknown keys are ignored, so a later stage can add its own switches. A repeated known key, a value that
fails its pattern (a `gh.account` that is not a login, a `base` that starts with a dash, a template
name that climbs out of its folder, a `ticket.standard` other than `on` or `off`) and an empty `sh
verify` block make the profile invalid. A header with no keys is a valid profile, and so is a file with
CRLF line endings. The parser's output is the contract.

## Loading

Read the profile from `origin`'s default branch only, never from the feature branch or the worktree,
so a feature branch cannot change the commands its own run trusts. Preflight reads it once and Define
and Deliver reuse that read, so both see the same file and agree on `base`. Every command below goes
through `ghpin.js run` (tool `git`, `login` as in [Preflight](SKILL.md#preflight) check 4), which is how
its output reaches a file in the scratch directory. `ls-tree` and `show` are local reads, so `run` checks no
account for them.

1. **Find it.** Run `["ls-tree","--name-only","origin/<default>","--",".github/develop.md"]` with `out` set to a
   file in the scratch directory. The exit status decides, and no error text is parsed:
   - exit 0 and an empty file: the profile is absent, every default applies and nothing is reported;
   - exit 0 and a non-empty file: the profile is present, go to step 2;
   - any non-zero exit (an unfetched `origin/<default>` ref, any tool trouble): blocker 3
     ([blockers.md](blockers.md#stop-for-these)) in **both** Define and Deliver, after one safe
     remediation attempt (fetch `origin` once, then repeat). What is posted follows
     [At a blocker](blockers.md#at-a-blocker): in Define there is no pin yet, so nothing is posted and the
     report is terminal. A failed read is never read as "absent": `git show` exits 128 both for a missing
     path and for a missing ref, and `ls-tree` exits 128 for a missing ref but 0 with an empty listing for
     a missing path, so only the empty-listing test above says "absent".
2. **Read it.** Run `["show","origin/<default>:.github/develop.md"]` with `out` set to a profile file in the
   scratch directory (a non-zero exit is blocker 3, as above).
3. **Parse it.** Run `node <skill dir>/scripts/profile.js parse <profileFile>`. The output is one JSON
   object: `{ok:true, profile}` with `base`, `ticketStandard`, `templates`, `ghAccount` and `verify`,
   or `{ok:false, error}`:
   - `{ok:false,error:"no-profile"}` (exit 1): the file has no profile block. Every default applies and
     nothing is reported; this is not a failure.
   - `{ok:false,error:"bad-value:<key>"}`: an **invalid profile**. It is a warning in Define (say so once and use the defaults) and blocker 6 in
     Deliver: Deliver never guesses at commands it was told to run.
   - Anything else is tool trouble, not an invalid profile: a profile file that is missing or cannot be
     read (`ENOENT`, `EACCES`), `usage: ...` or `unknown subcommand`. It is blocker 3 in Define and in
     Deliver.
4. `<base>` is the profile's `base`, else the default branch of `origin`. Check it with
   `git check-ref-format --branch <base>` before it is used in `origin/<base>` or `origin/<base>...HEAD`; a name
   that fails is an invalid profile (a warning in Define, which then uses the default branch; blocker 6 in Deliver).

## Verify blocks

Finish runs the `verify` list in order, from the worktree ([Finish and close-out](deliver.md#finish-and-close-out)).

- Each `sh verify` block is one command. `node <skill dir>/scripts/profile.js verify-files <profileFile> <dir>`
  writes each block byte-exact (its text and one trailing newline, LF only) to `<dir>/verify-<i>.sh`, with `i`
  counting from 1, and lists the files in order; each listed file is run as `sh -e <file>` from the worktree,
  so it stops at the first failing line and is never retyped onto a command line, and the file must exit 0. Write a multi-line block when
  later lines depend on earlier ones; write separate blocks for independent checks.
- A command that fails outside this change is blocker 5.
- Write each command so that it works on the Node version the repository's CI runs. Prefer unquoted
  globs, which `sh` expands before Node sees them (`node --test pi/*.test.js`): that works on every
  Node version. A QUOTED glob handed to `node --test` (`node --test "pi/*.test.js"`) needs Node 21 or
  newer, because earlier versions do not expand globs themselves; a directory argument
  (`node --test pi/`) works on Node 20 but is rejected by Node 24.
- A command must not write outside the worktree (the initialize review asks this of every command).

## Initialize

`/develop initialize` writes the profile with the person. No issue is involved, so there is no `defined`
comment and no checkpoint. Like every run it works in a worktree ([Worktrees](SKILL.md#worktrees)), cut
from `origin`'s default branch on `develop-profile/<date>` (`<date>` is the day as `YYYY-MM-DD`), with every
`gh` and network `git` call by [GitHub calls](SKILL.md#github-calls). A branch, local or on origin, or a
worktree left by an earlier Initialize is never reused: suffix the name and tell the person.

1. **Read.** Read the repository's own docs (`README.md`, `AGENTS.md`, `CONTRIBUTING.md` and the
   like), its CI workflows (`.github/workflows/`) and its issue templates (`.github/ISSUE_TEMPLATE/`).
   If `.github/develop.md` already exists on the default branch, read it too: the run proposes changes
   to it, not a replacement.
2. **Propose.** Propose each value, with the file it came from, and ask the person about each one in
   turn: `base` (the default branch unless the repository releases from another), `gh.account` (only if
   the repository needs a particular account), `ticket.standard`, a `ticket.template.<type>` for each
   type that has a template, and one `sh verify` block per command the repository's CI runs on a
   change. Offer nothing the repository's own files do not support, and leave a key out when the person
   has no answer.
3. **Write** `.github/develop.md` in the format above and run `profile.js parse` on it: an invalid
   result is fixed before anything else.
4. **Review.** One reviewer loop over the file ([review-contract.md](review-contract.md)), with these
   questions in the scope: are the commands what the repository's own CI runs, and does any command
   write outside the worktree. Triage and re-run until a `GO`, within the 6-round cap. If the loop reaches the cap without sign-off,
   the run stops with a terminal report: there is no issue to post a `blocked` checkpoint to.
5. **Trial run.** Run the verify commands of the worktree's `.github/develop.md` from that worktree, as
   [Finish](deliver.md#finish-and-close-out) step 2 runs them (`profile.js verify-files`, then `sh -e <file>`
   for each, up to the first failure). This is the one exception to [Loading](#loading): the profile run
   here is the one just reviewed, not the default branch's. If the review changed a verify command, show it
   and get a yes before running (no yes: choose as for a failure). A command that does not finish has failed.
   A failure here is not blocker 5: name the failing block and ask the person to choose one:
   - change the profile: back to step 3, so it is reviewed again (the 6-round cap counts on) and run again;
   - open the pull request anyway: step 6, and its body names the failing block and the blocks not run;
   - stop, also the choice when there is no one to ask: a terminal report with the worktree's path, and
     nothing is committed or pushed.
6. **Commit and PR.** Commit only that file on the worktree's branch with a message that
   follows the repository's own conventions. The commit message, the PR title and the PR body carry no
   AI attribution unless the repository's own `AGENTS.md` or `CONTRIBUTING.md` asks for one. Push it
   (`git -C <worktree> push origin <branch>`, through `ghpin.js run`) and open a PR against the default branch, with the title and body written
   to files and sent from them. The PR title follows the repository's own convention, as the commit
   message does. The PR is never
   merged: `/develop` stops after opening it, says where it is, and leaves the merge to the person.
   Until it is merged the profile does not exist for any run, since it is read from the default
   branch only.

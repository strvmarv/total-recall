# sync init creates the repository, and init and join run the first sync

Parent: #398, Part 1 (docs/superpowers/specs/2026-12-30-git-sync-setup-experience-design.md)

Date: 2026-12-30. Ticket: #400. File references are to `main` at 900a91ed. The parent's Shared decisions apply and are not
repeated in full here ("decision n" below is the parent's).

## Intent

Today a person creates the sync repository by hand, passes its address, and runs `sync now` afterwards. After this part, on a
machine with `git` and a signed-in `gh`, `total-recall sync init` creates a private repository, sets the machine up and syncs;
`total-recall sync join <owner>/<name>` does the same on the next machine.

Non-goals: `sync doctor`, `--json` and distinct exit codes (part 2); the skill and the guide (part 3); organisations or hosts
other than github.com; creating a repository from the panel; any change to the sync cycle, record format or database schema.

## Approaches

The parent already chose that the engine, not the skill, calls `gh`. Within that:

1. **A contained `gh` client in Infrastructure; the CLI runs the first sync after setup through `SyncNowService`** (chosen).
   Setup stays in `SyncSetupService`, the cycle keeps its one composer (decision 6).
2. `SyncSetupService` runs the sync itself. Rejected: decision 6.
3. Let `gh` do git work (`gh repo create --clone` or `--source`). Rejected: git would run outside the isolated configuration.

## `sync init` and `sync join`: forms

```
total-recall sync init [--name <repo>] [--use-existing] [--branch <name>] [--no-sync]
total-recall sync init --url <repository> [--branch <name>] [--no-sync]
total-recall sync join <repository | owner/name> [--branch <name>] [--no-sync]
```

- `--url` with `--name` or `--use-existing` is a usage error (exit 2), and so is a `--name` that is not a repository name
  (ASCII letters, digits, `.`, `_`, `-`; 1 to 100 characters). One trailing `.git` is dropped from a name first; what
  is left may not be empty, `.` or `..`. No usage error repeats the value given.
- `owner/name` means: exactly one `/`, no `:`, an owner of ASCII letters, digits and `-` that does not start with `-`, and a
  name as for `--name`. It always means that github.com repository, even when a folder of that name exists. Anything else is
  treated as an address, as today (a local repository needs an absolute path). Only `join` accepts it. The same trailing `.git`
  rule applies.
- A created or `owner/name` repository's address follows `gh config get git_protocol` for github.com:
  `git@github.com:<owner>/<name>.git` for ssh, else `https://github.com/<owner>/<name>.git`. `join` needs no signed-in `gh`
  for this, and uses https when there is no `gh` or it does not answer. The address is built from the validated owner and
  name, never copied from a `gh` answer.

## `sync init` without `--url`

In this order; nothing remote is created before step 3.

1. **Already set up.** When the storage mode is `git`: refused `already-set-up`, pointing to `sync leave`. Any other mode than
   local is `wrong-mode`, as today.
2. **Local checks** (decision 12): every check made today that does not need the address: settings readable, the branch
   (`--branch`, else the configured one; `bad-branch`), the config can be written with it, mode, git present and new
   enough, host fingerprint, sync lock, database. The lock is held from here to the end of setup.
3. **The account.** No `gh` on `PATH`: refused `no-gh`. `gh` not signed in: refused `needs-auth`. Both texts say to sign in
   (`gh auth login`) or to use `sync init --url`. The output names the account.
4. **Look up `<account>/<name>`** (`<name>` is `total-recall-sync` unless `--name` is given).
   - **Absent:** create it private with `gh`. Nothing is pushed unless `gh` says it is private: an answer that says otherwise is
     `public-repo`, and no usable answer is `unreachable` or `failed`. A
     creation refused because the name exists is `repo-exists`: the one text says to run the command again to see what it
     holds and, if the name still looks absent, to check `gh`'s access or choose another `--name`.
   - **The lookup answers with another owner or name** (GitHub redirects a renamed or moved repository; letter case is
     ignored): refused `repo-exists`, saying so and to choose another name. Nothing is written.
   - **Present, without `--use-existing`:** refused `repo-exists`, with the facts and the command below. Nothing is written.
   - **Present, with `--use-existing`:** public is `public-repo`. It continues only when `gh` says private; no usable
     answer about visibility is `unreachable` or `failed`, and nothing is written. A repository with any ref is `repo-exists` (with the facts)
     when it has the branch, else `not-empty`, as `init` classifies refs today. No refs: continue.
   - `--use-existing` with an absent name creates it, as without the flag (the output says it was created).
5. **Set up** as `init --url` does today, against the built address: the public check, the first commit, the push, the record.

**Facts of a present repository** (step 4), each read through `gh` and shown as `unknown` when it cannot be read: private or
public; empty (no refs) or not; on the chosen branch, whether there is a total-recall `manifest.json`, its format, and the
date of the last commit. Everything read from the repository is data: a fact is printed only as one of the program's own words,
a number or a date it parsed, never as text copied from the repository. The command named:

| What it holds | Command |
|---|---|
| no refs, private | `sync init --use-existing` (with the same `--name`) |
| a readable manifest this version understands, private | `sync join <owner>/<name>` |
| a newer manifest format, private | update total-recall, then `sync join <owner>/<name>` |
| anything else, or public, or unknown | choose another name with `--name` |

Every command suggested here or below is one that reaches the same repository and branch: a `sync init` suggestion repeats
this run's `--name` and `--branch` when they were given; a `sync join` suggestion carries the name inside `<owner>/<name>`
and takes `--branch` when the branch was given or is not `main`.

`init --url` is unchanged apart from the first sync: it still needs an empty repository and does not use `gh`.

## `gh`

As decision 4: found on `PATH` (`gh.exe` on Windows, never a batch file), run without a shell, prompts, colour or update
notices, against github.com only (the host is named on each call, and inherited variables that redirect it, turn on debug
output or force colour or a terminal, such as `GH_HOST`, `GH_REPO`, `GH_DEBUG` and `GH_FORCE_TTY`, are removed), with a time
limit per call and capped output; error text goes through the secret redaction (`SensitiveContentScanner.Redact`) and is
capped before it is shown. total-recall does not read or store a token. A `gh` that fails for the network is `unreachable`; any other failure is
`failed` with the redacted text.

The public check is unchanged and still runs before anything is recorded or pushed. `gh` saying public refuses even when that
check gets no answer; `gh` saying private never overrides it (decision 3).

## After a repository was created

A creation call that times out, is cancelled or gets no answer may still have created the repository: its refusal says so and
names `sync init --use-existing`.

`join owner/name` that git answers with "repository not found" stays `unreachable`, and the text adds both remedies of
decision 5.

When git answers "repository not found" for a repository `gh` has just created or confirmed (git is signed in as another
account), that is `needs-auth`; for `init --url` and `join <address>` it stays `unreachable`.

Any later refusal (`needs-auth`, `unreachable`, a failed push or record) leaves the repository in place and adds a note that
names it and says how to resume: `sync init --use-existing` while it has no refs, `sync join <owner>/<name>` once the first
commit is pushed (when it is not known whether the push arrived, the note gives both). `needs-auth` names both remedies: an ssh
key, or `gh auth setup-git` (decision 5).

## The first sync

After `init` or `join` has recorded the machine, and unless `--no-sync`, the command releases the setup lock and runs one sync
as `sync now` does (the configuration read again, same composer, same report, same Ctrl-C), printing the setup lines first and the sync report after them.

- The exit code is 0 whatever the sync does: the machine is set up, and the background sync and `sync now` retry.
- A sync that does not end with exit 0 adds one note with its reason and `run \`total-recall sync now\``; held deletions
  (exit 3) keep the report's own review advice. No `refused:` line is printed for it.
- With `--no-sync` the output is as today, advice to run `sync now` included; otherwise that advice is left out of the line.

The panel passes `--no-sync` on both `Join` and `Start new` and keeps running `sync now` itself.

## Names

`already-set-up` and `no-gh` join the refusal names in `TotalRecall.Core`; signed out is the existing `needs-auth`. Every
refusal added here exits 1 (part 2 assigns distinct codes). Existing names are unchanged.

## Testing

No network and no real GitHub (decision 9): a stub `gh` and a local bare repository standing for the created one; tests that
start git carry the gating attributes. A test must be able to point the built github.com address at the local repository
without the production commands offering a way to do so. Cases: each row of step 4 and of the facts table; a missing and a
signed-out `gh`; a failed local check (a bad branch included) creating nothing; `gh` public with an unanswered public check;
`--use-existing` when neither source answers; the exact command in each note; a failure after creation;
`join owner/name` receiving the first database's memories; `--no-sync`; an unclean first sync; the panel's arguments.

One real `init` and `join` against a private GitHub repository, run by the owner, is attached to the pull request before it
merges.

## Documentation

The command help, `docs/commands.md`, `docs/configuration.md`, `docs/panel.md`, `PRIVACY.md` (the engine now runs `gh`, which
contacts GitHub as the signed-in account, and `init` and `join` now sync at once), the contributor guides, and the criteria of
this part in `2026-11-15-git-sync-acceptance-criteria.md` under `### 4 part 1. sync init creates the repository (#400)`.

## Left to the builder

The shape of the `gh` seam and the stub, how the local checks are split from the address-specific ones, time limits and caps,
and message wording beyond what is fixed above.

## Deviation from the parent design

None. Settled here where the parent is silent: the `--name` and `owner/name` character rules; `--use-existing` with an absent
name creates it; `--url` with `--name` or `--use-existing` is a usage error; a trailing `.git` is dropped; https when `gh`
does not answer the protocol question; a redirected lookup is `repo-exists`; a signed-out `gh` is `needs-auth` (the parent's
part 2 names it so); exit 3 of the first sync adds no second note.

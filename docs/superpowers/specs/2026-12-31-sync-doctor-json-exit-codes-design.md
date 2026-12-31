# sync doctor, JSON output and distinct exit codes

Parent: #398, Part 2 (docs/superpowers/specs/2026-12-30-git-sync-setup-experience-design.md)

Date: 2026-12-31. Ticket: #401. The parent's Shared decisions apply (7: one table of names; 8: text output only gains
lines; 9: tests use no network). Where this document is more precise it wins. File references are to `main` at 81f22f5d.

## Goal

A program (the `sync-setup` skill of part 3, a script) can run every `sync` command and learn what happened and what to do
next without reading prose, and a person can ask why sync does not work with one command that changes nothing.

## Non-goals

The skill and the guide (part 3). Any change to the panel, `panel sync`, `panel review` or the `sync_review` tool. Live
progress (milestone 3). Any change to the sync cycle, the record format or the database schema. Repairing anything from
`doctor`.

## Approaches

- **Real fields everywhere (chosen, by the owner).** Every command's JSON carries named fields; a consumer never parses a
  printed line. Services return typed results; most of the work.
- **Fields only where a program decides** (doctor, init, join, now, status); the rest status, next and lines. Less code, but
  review and leave would still be prose.
- **Status plus the printed lines.** Smallest, and a script would read prose for every detail.

## 1. Status names and exit codes

One table in `TotalRecall.Core` maps a status name to its exit code, for every subcommand. A status is `ok`,
`deletions-held`, `usage`, or a `refused:` name (`SyncSetup.refusalName`). Existing names do not change.

| status | exit |
|---|---|
| `ok` | 0 |
| any refusal not listed below | 1 |
| `usage` | 2 |
| `deletions-held` | 3 |
| `format-too-new` | 4 |
| `not-joined` | 5 |
| `repo-exists` | 6 |
| `needs-auth` | 7 |
| `public-repo` | 8 |
| `no-git`, `git-too-old` | 9 |

`doctor` and `status` are reports: they exit 0 whenever they could report (2 for usage, 1 with status `failed` or
`cancelled` when they could not) and carry the finding only in `status`. A signed-out `gh` is `needs-auth`; a missing one is
`no-gh` (exit 1). Behaviour change to record in the docs: a command that exited 1 for one of the statuses above now exits
with its own code (for example `sync join` on a public repository: 8).

`sync now` and the first sync report `needs-auth` or `unreachable` when a network git call of the cycle (clone, fetch or push) fails for that reason (today
`failed`). `CycleOutcome.Failed.Kind` already carries it; `SyncNowService` stops collapsing it. A repository that is not
found and a call that timed out are `unreachable`. Other failures stay `failed`. The name in the `refused:` line changes
with it.

The first sync after `init` and `join` never changes their exit code or status (part 1).

## 2. `--json`

Every `sync` subcommand (`init`, `join`, `leave`, `now`, `status`, `unblock`, `review` and each of its forms, `doctor`)
accepts `--json`, anywhere among its arguments. With it:

- standard output holds exactly one JSON object and nothing else, on success, refusal, usage error and an unexpected
  failure alike. `init`, `join` and `now` also write it (status `cancelled`) when a Ctrl-C lets them stop cleanly. A
  command killed outright writes none: a second interrupt (the npm launcher forwards one on top of the terminal's), or a
  command with no cancel step. A consumer reads empty output as cancelled;
- `--json` is taken out of the arguments before options and their values are read, and `--help` still prints text;
- standard error is as today (progress, notices, `refused:`, `note:`);
- the exit code is the one without `--json`.

Common fields, always present: `status` (string), `command` (`init`, `join`, ..., `review list`), `next` (string or null:
the suggested command, starting `total-recall `, or one sentence saying what to do), `message` (the refusal or usage text,
else null). A field a command could not learn is null. Field names are camelCase. Times are UTC ISO 8601. Every address is
the displayed form (`SyncSetup.displayRemote`: no credentials). No memory text appears except in `review`, which shows what
its text output shows today, under the same sanitising and the same caps, with the same `...Cut` flags.

Per command, beside the common fields:

| command | fields |
|---|---|
| `init`, `join` | `account` (the gh account, when asked), `repository` {`address`, `owner`, `name`, `created`, `visibility` (`private`, `public`, `unknown`), `empty`, `manifest` {`present`, `format`}, `lastCommit`}, `branch`, `machineId`, `warnings` (the warnings and follow-ups the text prints among its result lines), `firstSync` (null with `--no-sync` or a refusal; else {`status`, `message`, and the `now` fields}) |
| `now` | `counts` (one field per count of the text report, zero included), `cloned`, `nothingNew`, `push` (`pushed`, `nothing`, `not-run`), `pushedCommit`, `guardTripped`, `historyProven`, `mayBePublished`, `clonedAgain` (the sidelined path or null), `waiting` {`pins`, `conflicts`, `heldDeletions`} |
| `status` | `mode`, `git`, `configuredRemote`, `configuredBranch`, `recordedRemote`, `repositoryId`, `machineId`, `hostCheck`, `joinState`, `clone`, `blocked` {`count`, `items` [{`id`, `reason`}] (as many as the text shows)}, `sync` (the fields of the text's sync block); each fact that reads `unknown (reason)` is {`unknown`: reason} in place of its value |
| `leave` | `changed` (boolean) |
| `unblock` | `id`, `secretsFound` (the categories, or null when they could not be checked), `warnings` |
| `review list` | `items` [every field of the list, `shownHash` and `losers` included] |
| `review show` | `items`: every review item of the id, uncut, empty when there is none. With `--loser <n>`, the conflict item alone, its `losers` holding only that one |
| `review approve\|decline\|keep\|swap\|merge\|accept\|restore` | `id`, `kind`, `outcome` (`applied` or `already-done`), `warnings` |
| `review accept-deletions\|restore-deletions --all` | `items` [{`id`, `status`, `message`}]; `status` is `ok`, or the first failed item's (exit as today unless the table says otherwise). They still need a terminal on stdin and stdout, so with stdout captured they give the `usage` object |
| `doctor` | section 3 |

`repository` on `repo-exists` carries what part 1 puts in its notes (visibility, empty, manifest, last commit), each null
when it could not be read.

`next` per status, where one exists: after `init`/`join` `ok` with a first sync that did not finish cleanly,
`total-recall sync now`, and the same after `--no-sync`; `deletions-held` or waiting items, `total-recall sync review list`; `not-joined`, `repo-exists`,
`already-set-up`, `no-gh`, `needs-auth`, `not-empty`, `nothing-to-join`: the command or remedy the text suggests, with the
same address, `--name` and `--branch`; `format-too-new`, `no-git`, `git-too-old`: one sentence saying to update; otherwise
null. `next` is built from the refusal and the settings, not parsed from the text, and a test holds the two together. It
never names a command that would act on another repository than the one the command was about.

A status of `status`: the first of `no-git`, `git-too-old`, `wrong-mode`, `host-unverified`, `not-joined`, `format-too-new`
(the last sync stopped on a newer format) that holds, else `ok`; it uses no network, as today. A machine in `local` mode is
`not-joined` even when it still has a recorded repository (after `sync leave`); `joinState` still says what it says
today.

## 3. `sync doctor [--name <repo>] [--json]`

Reports, changing nothing in the data directory, `config.toml` or the remote. It takes no lasting lock, writes no database
row (the public check's cache included) and creates no file or folder there. Checks that need scratch files (git's empty
config and hooks folder) use a temporary folder outside the data directory and remove it.

Checks, each `ok`, a value, or `unknown` with a reason:

1. `git`: found, version.
2. `gh`: found, signed in, account, git protocol.
3. `mode`: the storage mode. `join`: joined or not, with the reason `sync status` gives. `host`: the host check.
4. `repository`: which one is checked and why (`source`: `name` when `--name` is given, else `configured` when a remote is
   configured, else `default` = `<gh account>/total-recall-sync`); `exists`, `visibility`, `empty`, `manifest` {`present`,
   `format`}. Existence, emptiness and the manifest come from `gh` for a github.com repository; without `gh`, and for another
   host, from git where it can (`ls-remote`) and the clone's manifest, else `unknown`. `visibility` is `public` when `gh` or
   the unauthenticated check says so.
5. `auth`: whether git can authenticate to that repository (`ls-remote`, no prompt): `ok`, `needs-auth`, `unreachable` or
   `unknown`. Not run when the repository is known to be absent.
6. `lock`: `free`, `held` or `unknown` (the lock file is not created; an existing one is opened and released at once).
7. `clone`: `absent`, `present` or `unknown`.

`status` is the first of these that holds: `no-git`, `git-too-old`, `wrong-mode` (mode neither `local` nor `git`, or the
config cannot be read), `host-unverified`, `no-gh` or `needs-auth` (no configured remote and no `--name` address can be
formed because `gh` is missing or signed out), `needs-auth` (check 5), `unreachable` (check 5 says so, or the machine is in
`git` mode and the repository is known to be absent), `public-repo`, `format-too-new`, `not-joined`; else
`ok`. `failed` is not used for a check that could not run: it is `unknown`.

As in `status`, a machine in `local` mode is `not-joined`.

`next` for `not-joined` in `local` mode always acts on the repository that was checked: `total-recall sync join
<repository>` when it holds a total-recall manifest, or has refs and its manifest is `unknown`; when absent,
`total-recall sync init` (with `--name` when one was given) for the `default` or `name` source, and one sentence saying to
create it or check the address for a `configured` one; when empty, `total-recall sync init --use-existing` (with `--name`)
for a github.com repository under the gh account, else `total-recall sync init --url <repository>`; when it has refs and no
manifest, one sentence saying to use another name; when existence is `unknown`, `total-recall sync join <repository>` for a
`configured` one, else one sentence saying to run `doctor` again when GitHub can be reached. `unreachable`: one sentence
saying to check the address and the network, naming `total-recall sync leave` when the repository is absent. In `git` mode,
`not-joined` gives `total-recall sync join <repository>` or, with no address, `total-recall sync leave`; it never
suggests `sync init` without `--url`. `no-git`, `git-too-old`: install or update git. `no-gh`: install gh, or `total-recall
sync init --url <repository>`. `needs-auth`: `gh auth login`, or add an ssh key / run `gh auth setup-git`. `wrong-mode`,
`public-repo`, `format-too-new`, `host-unverified`: one sentence, the one the matching refusal gives today.

Text output (no `--json`): one `label: value` line per check as `sync status` prints, then `status: <name>` and, when there
is one, `next: <text>`.

## 4. Where the code goes

- `TotalRecall.Core`: the status and exit-code table; doctor's pure part (facts in, status and next out), so every status is
  tested without git or gh. No format strings (NativeAOT).
- `TotalRecall.Infrastructure.GitSync`: the services return the typed facts beside their lines; a `SyncDoctor` gathers the
  checks through the existing git, gh, public-check, lock and read-only database pieces.
- `TotalRecall.Cli`: `--json` parsing and serialisation with a source-generated `JsonSerializerContext` (AOT).

## Testing

A stub `gh`, a local bare repository, gating attributes on tests that start git. One test per status with its exit code and
JSON `status` and `next`; each subcommand prints exactly one object with `--json`, on a usage error and a refusal too; the
data directory, config and remote are byte-identical before and after `doctor` with no gh, no git, not joined, joined and
public; without `--json` existing output is unchanged; the panel's ending texts still match; `scripts/aot-sync-smoke.sh`
runs `doctor --json` and one other `--json` command on the published binary and expects the new codes.

## Documentation

`docs/commands.md` (doctor, `--json`, the exit-code table and the change), command help, the contributor guides, and the
acceptance-criteria file under `### 4 part 2. sync doctor, JSON output and distinct exit codes (#401)`. `PRIVACY.md`
says what `doctor` contacts (`gh`, `ls-remote`, the unauthenticated public check).

## Deviation from the parent design

- `doctor` has one finding the parent's list lacks, `unreachable`, after `needs-auth`.
- `sync now` and the first sync name `needs-auth` and `unreachable` where they said `failed`, so that `refused:` line
  changes rather than only gaining lines (Shared decision 8).
- Ctrl-C does not always give a JSON object (section 2).

Additions: `command` and `message` as common fields, `--name` overriding a configured remote in `doctor`, and a `status`
value for `sync status`.

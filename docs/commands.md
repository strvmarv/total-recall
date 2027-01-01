# Commands

All commands are routed through the `/total-recall:commands` skill:

| Command | Description |
|---|---|
| `/total-recall:commands help` | Show command reference table |
| `/total-recall:commands setup` | Auto-configure permissions for the total-recall MCP tools (Claude Code only) |
| `/total-recall:commands status` | Dashboard overview |
| `/total-recall:commands search <query>` | Semantic search across all tiers |
| `/total-recall:commands store <content>` | Manually store a memory |
| `/total-recall:commands forget <query>` | Find and delete entries |
| `/total-recall:commands inspect <id>` | Deep dive on single entry with compaction history |
| `/total-recall:commands promote <id>` | Move entry to higher tier |
| `/total-recall:commands demote <id>` | Move entry to lower tier |
| `/total-recall:commands pin <id>` | Pin entry — always injected at session start, never decays |
| `/total-recall:commands unpin <id>` | Clear an entry's sticky flag (it stays in hot as an earned resident) |
| `/total-recall:commands history` | Show recent tier movements |
| `/total-recall:commands recent` | List the newest memories by timestamp |
| `/total-recall:commands lineage <id>` | Show compaction ancestry |
| `/total-recall:commands export` | Export to portable JSON format |
| `/total-recall:commands import <file>` | Import from export file |
| `/total-recall:commands ingest <path>` | Add files or directories to knowledge base |
| `/total-recall:commands kb search <query>` | Search knowledge base |
| `/total-recall:commands kb list` | List KB collections |
| `/total-recall:commands kb refresh <id>` | Re-ingest a collection |
| `/total-recall:commands kb remove <id>` | Remove KB entry |
| `/total-recall:commands compact [--fast]` | Compact the hot tier now (default: model-driven; `--fast`: heuristic sweep) |
| `/total-recall:commands eval` | Retrieval quality metrics |
| `/total-recall:commands eval --benchmark` | Run synthetic benchmark |
| `/total-recall:commands eval --compare <name>` | Compare metrics between two config snapshots |
| `/total-recall:commands eval --snapshot <name>` | Manually create a named config snapshot |
| `/total-recall:commands eval grow` | Review benchmark candidates captured from retrieval misses (`list`, `resolve`) |
| `/total-recall:commands config get <key>` | Read config value |
| `/total-recall:commands config set <key> <val>` | Update config |
| `/total-recall:commands import-host` | Re-run import sync from all host tools |
| `/total-recall:commands update` | Update the plugin to the latest version |
| `/total-recall:commands ui` | Open the built-in web UI (`total-recall ui`) |

Benchmark candidates captured from retrieval misses are reviewed (accepted or rejected) with `eval grow`, which calls the `eval_grow` tool; the CLI forms are `total-recall eval grow list` and `total-recall eval grow resolve`.

## The panel (Claude Code)

`/total-recall-panel sidebar | line | off | status` chooses how the [panel](panel.md) shows, or turns it off. The panel reads its values with `total-recall panel status [--json] [--project-dir <dir>]`, which you can also run yourself; it changes nothing.

## Git sync commands

[Git sync](configuration.md) is set up with the `total-recall sync` command line. `init` and `join` set a machine up. The [git sync guide](git-sync.md) walks through setup, review and recovery.

```
total-recall sync init [--name <repo>] [--use-existing] [--branch <name>] [--no-sync]
total-recall sync init --url <repository> [--branch <name>] [--no-sync]
total-recall sync join <repository | owner/name> [--branch <name>] [--no-sync]
```

Every `sync` command also takes [`--json`](#json-output).

**`sync init`** without `--url` needs `git` and [`gh`](https://cli.github.com), signed in with `gh auth login`. After checking this machine, it runs `gh`, which contacts GitHub as the signed-in account, names that account and looks for `<account>/total-recall-sync` (`--name` chooses another name). If there is none, it creates a private repository. If there is one, it stops with `repo-exists`, says whether it is private or public, empty or not, whether it has a total-recall manifest (format, date of the last commit; `unknown` for what could not be read) and which command fits, and writes nothing. `--use-existing` goes on only with a repository that `gh` says is private and that has no branches, tags or other refs; with a name that does not exist it creates it. A repository `gh` says is public is refused. `--url` takes an empty repository that you made yourself and does not use `gh`; it cannot be combined with `--name` or `--use-existing`.

**`sync join`** takes a repository address or `owner/name`. `owner/name` always means that github.com repository, also when a folder of that name exists; a local repository needs an absolute path. It works without `gh`: the address uses ssh or https as `gh config get git_protocol` says, and https when there is no `gh`.

Known limit: an owner that contains `_` (Enterprise Managed User logins) is not accepted. For such an account, `sync init` without `--url` is refused because the account name is not supported, and `sync join` does not read `owner/name` as a GitHub repository. Use `sync init --url` and `sync join` with the full address.

**The first sync.** After `init` or `join` has set the machine up, it runs one sync as `total-recall sync now` does and prints its report; `--no-sync` leaves it out. The setup stands and the exit code is 0 whatever that sync does: if it does not finish cleanly or is cancelled, a `note:` says to run `total-recall sync now`, and held deletions are listed by the report with what to do about them.

**Refusals** print `refused: <name>: <text>` on standard error and exit with the code of their name (see [Exit codes](#exit-codes)). `already-set-up` means `init` without `--url` ran on a machine already in git mode (run `total-recall sync leave` first), `no-gh` that `gh` is not on the PATH, and `needs-auth` that `gh` is not signed in or git has no usable credentials for the repository (set up an ssh key, or run `gh auth setup-git`). A refusal after the repository was created or found keeps it, and the refusal text or its `note:` lines say what to do; a creation that got no answer may still have created it, and the note then names `sync init --use-existing`. total-recall does not read or store the `gh` token.

The other verbs are `sync now`, `status`, `doctor`, `review`, `unblock` and `leave`; see [Configuration](configuration.md).

### `sync doctor`

```
total-recall sync doctor [--name <repo>] [--json]
```

Says why sync does not work, and changes nothing: nothing in the data directory, in `config.toml` or in the repository (scratch files go to a temporary folder that is removed). It checks:

- `git` (found, version) and `gh` (found, signed in, account, git protocol);
- the storage mode, whether this machine has joined, and the host check;
- the repository: the one `--name` names, else the configured `[git_sync] remote`, else `<gh account>/total-recall-sync`; whether it exists, is public or private and is empty, and whether it has a total-recall manifest;
- whether git can authenticate to it (one `git ls-remote`, no prompt);
- whether the sync lock is held, and whether there is a local clone.

A check that could not be made reads `unknown (reason)`, except that a manifest that could not be read reads `manifest: unknown` and a repository address that could not be formed reads `repository: unknown`. The report is one `label: value` line per check, then `status: <name>` and, when there is something to do, `next: <command or sentence>`. The status is the first of these that holds: `no-git`, `git-too-old`, `wrong-mode` (the mode is neither `local` nor `git`, or `config.toml` cannot be read), `host-unverified`, `no-gh` or `needs-auth` (no repository address can be formed because `gh` is missing or signed out), `needs-auth` (git cannot authenticate), `unreachable` (the repository cannot be reached, or this machine is in `git` mode and the repository is absent), `public-repo`, `format-too-new`, `not-joined`; else `ok`. A machine in `local` mode is `not-joined`. In `git` mode, `next` offers `sync leave` only when the checked repository is the configured or default one, never for one given with `--name`. An absent or empty repository is not reported as `format-too-new` because of what the last sync or a leftover clone saw.

### JSON output

Every `sync` command (`init`, `join`, `leave`, `now`, `status`, `unblock`, `review` and each of its forms, `doctor`) accepts `--json` anywhere among its arguments. Standard output then holds exactly one JSON object on one line, on success, refusal, usage error and unexpected failure alike. Standard error and the exit code are the same as without `--json`, except after an unexpected failure, which exits 1 with `--json`, and `--help` still prints text. Empty output means the command was stopped before it could answer (a second Ctrl-C, which the npm launcher can deliver with the first, or Ctrl-C on a command with no cancel step): read it as cancelled.

Every object has `status` (`ok`, `deletions-held`, `usage` or a refusal name), `command`, `next` (a suggested `total-recall ...` command or one sentence, else `null`) and `message` (the refusal or usage text, else `null`). Further fields, camelCase, `null` when not learned; times are UTC ISO 8601; addresses carry no credentials; memory text appears only in `review`, with the same sanitising and caps as its text output:

| command | fields |
|---|---|
| `init`, `join` | `account`, `repository` {`address`, `owner`, `name`, `created`, `visibility`, `empty`, `manifest` {`present`, `format`}, `lastCommit`}, `branch`, `machineId`, `warnings`, `firstSync` (`null` with `--no-sync` or a refusal; else `status`, `message` and the fields of `now`) |
| `now` | `counts`, `cloned`, `nothingNew`, `push` (`pushed`, `nothing`, `not-run`), `pushedCommit`, `guardTripped`, `historyProven`, `mayBePublished`, `clonedAgain`, `waiting` {`pins`, `conflicts`, `heldDeletions`} |
| `status` | `mode`, `git`, `configuredRemote`, `configuredBranch`, `recordedRemote`, `repositoryId`, `machineId`, `hostCheck`, `joinState`, `clone`, `blocked` {`count`, `items`}, `sync`; an unreadable fact is {`unknown`: reason} |
| `leave` | `changed` |
| `unblock` | `id`, `secretsFound`, `warnings` |
| `review list`, `review show` | `items` |
| `review approve`, `decline`, `keep`, `swap`, `merge`, `accept`, `restore` | `id`, `kind`, `outcome` (`applied` or `already-done`), `warnings` |
| `review accept-deletions`, `restore-deletions` `--all` | `items` [{`id`, `status`, `message`}]; they need a terminal on standard input and output, so with standard output captured the answer is a `usage` object |
| `doctor` | `git` {`found`, `version`}, `gh` {`found`, `signedIn`, `account`, `protocol`}, `mode`, `join`, `host`, `repository` {`address`, `source` (`name`, `configured`, `default`), `exists`, `visibility`, `empty`, `manifest` {`present`, `format`}}, `auth` (`ok`, `needs-auth`, `unreachable`, `not run`), `lock` (`free`, `held`), `clone` (`absent`, `present`); an unknown one is {`unknown`: reason}, except `git.version` when git is found but older than 2.28 or reports no version (null), `gh.protocol` when `gh` is signed in but does not say (null), an unknown `manifest` ({`present`: null, `format`: null}), an `address` that could not be formed (null) and `signedIn` when `gh` is missing (null) |

`sync status` has a `status` of its own: the first of `no-git`, `git-too-old`, `wrong-mode`, `host-unverified`, `not-joined`, `format-too-new` that holds, else `ok`, with no network use.

### Exit codes

| status | exit code |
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

`doctor` and `status` are reports: they exit 0 whenever they could report (the finding is in `status`), 2 for a usage error and 1 when they could not report.

Changes for scripts: `sync now` keeps its exit codes 3 (`deletions-held`), 4 (`format-too-new`) and 5 (`not-joined`), and a usage error still exits 2. A command that exited 1 for `format-too-new`, `not-joined`, `repo-exists`, `needs-auth`, `public-repo`, `no-git` or `git-too-old` now exits with that status's code (for example `sync join` on a public repository now exits 8). `sync now` and the first sync say `refused: needs-auth:` or `refused: unreachable:` where a clone, fetch or push used to fail as `failed`; a repository that is not found and a call that timed out are `unreachable`. A cancelled `init` or `join` says `refused: cancelled:` instead of `refused: failed:`.

## Transcript archive commands

The opt-in [transcript archive](transcripts.md) is managed with the `total-recall transcripts` command line (not the `/total-recall:commands` skill). Once enabled it archives your interactive Claude Code and pi sessions in the background (automated sessions, such as subagent runs and `claude -p`, are skipped unless `[transcripts] automated = "keep"`) at each session start, embeds them on your machine and can be searched by the assistant with `transcript_search`, read with `transcript_get` and browsed with `transcript_sessions`; these commands enable it, fill and embed it on demand, inspect, prune, repair and empty it.

| Command | Description |
|---|---|
| `total-recall transcripts enable` | Turn the archive on (asks first; needs a terminal; the confirmation says that automated sessions are not archived by default) |
| `total-recall transcripts backfill [--host claude-code\|pi] [--no-embed] [--progress json]` | Store your existing interactive Claude Code and pi sessions in the archive and report how many automated ones it skipped (automated sessions are stored only under `[transcripts] automated = "keep"`; every host whose session directory exists, one report per host; `--host` limits it to one), with known secret shapes redacted, then embed the chunks that wait (`--no-embed` skips the embedding; `--progress json` prints JSON lines for a program instead of text; no terminal needed; refuses while the archive is off; safe to repeat; Ctrl+C stops) |
| `total-recall transcripts embed [--retry-failed] [--progress json]` | Turn the chunks that have no vector into vectors, in the foreground, until none is left or Ctrl+C (`--retry-failed` first gives chunks that failed three times a fresh start; `--progress json` prints JSON lines for a program instead of text; no terminal needed; refuses while the archive is off). After an embedding model change it rebuilds the archive's vectors once the memories are re-embedded (with `on_model_change = "auto"`), else says why it stays words only |
| `total-recall transcripts embed --rebuild` | Delete the archive's vectors and embed every chunk again with the running embedder, whatever `on_model_change` says (the way for `warn` and `block`; asks first; needs a terminal; refuses a remote provider without `allow_remote_embedding`) |
| `total-recall transcripts prune --older-than <age>` | Delete the sessions whose last activity is older than `<n>d`, `<n>w`, `<n>m` (30 days) or `<n>y` (365 days), with their chunks and vectors; their older records are not archived again while the file exists (asks first; needs a terminal) |
| `total-recall transcripts rescan` | Apply the current redaction to the stored chunk text and session titles in place (changed chunks are embedded again in the background; no terminal needed) |
| `total-recall transcripts reproject` | Recompute the archived sessions' project keys, chunk header lines and forgotten-project keys after a key-rule or repository change (moved chunks are embedded again in the background; no terminal needed) |
| `total-recall transcripts disable` | Turn the archive off (no terminal needed; what it holds is kept) |
| `total-recall transcripts status` | Show whether it is on, where it is, what it holds and how much of it is embedded (and whether search uses meaning and words or words only) |
| `total-recall transcripts forget --session <host>:<id>` | Delete one session and keep it from being archived again (asks first; needs a terminal) |
| `total-recall transcripts forget --project <key>` | Delete one project's sessions and keep the project from being archived again |
| `total-recall transcripts forget --all` | Delete everything and set a cutoff so nothing older is archived later |
| `total-recall transcripts unforget --session <host>:<id>` / `--project <key>` / `--cutoff` | Allow later archiving again (brings nothing back; asks first; needs a terminal) |

Exit codes: 0 done, 1 failure, 2 usage error or no terminal.

Memory capture, retrieval, and compaction run automatically in the background — see the "Automatic Behavior" section of the `/total-recall:commands` skill.

> **Note:** `/total-recall:commands` is implemented as a Claude Code skill (at `skills/commands/SKILL.md`), not as a slash-command file under `commands/`. The skill handles all `<subcommand>` arguments internally.

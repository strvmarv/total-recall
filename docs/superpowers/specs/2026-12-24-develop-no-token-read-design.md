# develop works without reading a GitHub token

## Intent

The `develop` skill stops handling GitHub tokens. Today `skills/develop/scripts/ghpin.js` reads one with
`gh auth token --user <login>` and sets `GH_TOKEN` on each `gh` and `git` call, and the skill prints shell
command lines that do the same. A tool that never reads the token is simpler to trust. A plugin directory
listing is a possible bonus, not a goal.

## Goals

- No script or instruction in `skills/develop/` reads a token or sets `GH_TOKEN`.
- A run acts only as one expected GitHub account, checked in code before every call that reaches GitHub.
- The skill still never runs `gh auth switch`.

## Non-goals and anti-goals

- Not making the whole plugin pass the directory check. No separate skills-only plugin.
- `gh auth git-credential` stays as git's credential helper: git receives the token from `gh`, and the
  skill never sees it.
- Anti-goal: a run that posts as the wrong account without noticing, or an account check that depends on
  the model remembering to do it.
- Tokens outside `develop` (release workflows, `scripts/check-release-token.js`) are unchanged.

## Approaches

- **A. Check in the runner (chosen).** Every call goes through `ghpin.js run`, which verifies the active
  account first. Uses only documented `gh` behaviour and is testable with the runner's injected `spawn`.
  Costs one API call per command and leaves a window of milliseconds in which another session sharing the
  config folder can run `gh auth switch`.
- **B. Check by instruction.** Plain `gh` and `git`, with the skill saying when to verify. Least code, but
  the guarantee depends on the model and the window before a write is wide.
- **C. Per-run `GH_CONFIG_DIR`.** The skill writes its own `hosts.yml` naming the account. No window, but it
  depends on how `gh` stores accounts internally, fails for tokens kept in `hosts.yml`, and is untested on
  Linux and Windows.

The person picked A, accepting the window.

## Design

### The expected account

One login per run, chosen at preflight:

- The profile's `gh.account` when it names one; else the active account.
- The active account must equal it (case-insensitively) and must have write access (`admin`, `maintain` or
  `push`) on the repository. Otherwise the run stops before anything is written to GitHub, naming the active
  account, the expected one when it is known, and the ways to fix it: set `GH_CONFIG_DIR` for the project,
  or switch the account themselves. The message and the docs also say that an exported `GH_TOKEN` or
  `GITHUB_TOKEN` overrides the stored account, in which case neither helps until it is unset. The skill does
  not look at those variables.
- Until the expected account is known (the first fetch, the permission read, the profile), reads use the
  active account.

The run no longer lists the logged-in accounts or tests each one, and no longer chooses among them. It
writes the expected login in its progress notes beside the scratch directory, and never learns it again from
`whoami` mid-run.

**Resume.** When the profile names no `gh.account`, a run on an issue that already has a counted checkpoint
expects the login recorded there: the `gh` of the latest counted **progress** checkpoint (`select`'s
`progress.fields.gh`, never `latest`, which may be a `blocked` that carries no `gh`), else the pin's
`definedBy`. An active
account that differs is asked about before anything is written, naming both, because a second person may be
taking the issue over: continue as the active account only on a yes; with no one to ask, stop with a terminal
report. When the profile names a `gh.account`, the profile alone decides.

### `ghpin.js`

- New subcommand `whoami`: prints `{ok: true, login}` for the active github.com account, from
  `gh api user`. Preflight uses it to learn the login.
- `run <jsonFile>` keeps `{tool, login, args, out?, stdin?}`; `login` is now the expected account. Before
  spawning the tool it asks `gh api user` for the active login, with the same environment the tool will get.
  A different login, or a failed or empty lookup, runs nothing, removes `out` and returns `ok: false`
  (`account-mismatch` naming the active login, or `account-unknown`), with `status: null` and
  `httpStatus: null`: an HTTP status of the lookup must never be passed on, because `counted.js` reads a
  missing file with a 404 as "no write access".
- The check is skipped only for `tool: git` with a local read subcommand: `show`, `rev-parse`, `ls-tree`,
  `merge-base` (after an optional `-C <dir>`). Anything else is checked, including a subcommand the list
  does not know.
- `GH_HOST=github.com` is still set for the check and the tool. `GH_TOKEN` is neither read nor set. A
  `GH_TOKEN` the person already exported is left alone: `gh` uses it, and the check judges the resulting
  identity like any other.
- `git` keeps `GIT_TERMINAL_PROMPT=0` and the two `credential.helper` options.
- The token masking of `stderr` goes, since the script no longer has a token to mask.
- Subcommands `command` and `pick`, `pickAccount`, and the shell quoting code are removed.

### Instructions

- There are no pinned shell forms. Every `gh` call and every network `git` call (`fetch`, `pull`, `push`,
  `ls-remote`, and `worktree` operations that fetch) goes through `ghpin.js run`, in the main session and in
  every subagent prompt. The `pinned-commands` golden in `SKILL.md` is removed.
- `run` discards stdout without `out` and has no working-directory option, so a call whose output is read
  passes `out`, and a `git` call that depends on a worktree passes `-C <dir>`.
- The pinned forms and pinned-account wording are in more than `SKILL.md`: `define.md` (Conventions and
  Rules), `deliver.md` (conventions, implementer prompts, Finish), `followup.md`, `handoff.md` and the
  allowlist advisory of preflight check 8. Every one changes.
- `SKILL.md` preflight check 4 becomes the expected-account rule above. The profile is read after a first
  fetch made as the active account; a profile naming another account then stops the run.
- At any later point, `account-unknown` (a network error, a 5xx, a rate limit) gets one retry of the same
  call; `account-mismatch` gets none. Either one that stands is blocker 3, and `blockers.md` lists both among
  the terminal-only kinds: a `blocked` checkpoint cannot be posted as the wrong account, and nothing is
  pushed. Work in progress is still committed locally by the Saving work rule, which needs no account. The
  skill never runs `gh auth switch`. When the account is right again, `/develop <n>` resumes.
- The SSH note stays: with an SSH remote the key decides the push identity, which this check does not cover.

### Documentation

`docs/develop.md` describes the expected account, the `GH_CONFIG_DIR` setup for a second account (for Claude
Code, `env` in `.claude/settings.local.json`), the remaining window, the SSH limit (with an SSH remote the
key decides the push identity), and a shorter allowlist with no
`GH_TOKEN=$(...)` forms. It says `GH_CONFIG_DIR` was observed only on macOS with gh 2.93.0 and keychain
storage. `AGENTS.md`'s "Pinned `gh`/`git`" bullet, `tutorial.md` and `profile.md` change to match.

## Testing

- A mismatched account runs no tool and removes `out`; a failed or empty lookup does the same; a matching
  login in another case runs. A refusal has `status` and `httpStatus` null.
- A local read subcommand runs with no lookup; an unknown git subcommand is checked.
- No call reads a token (`gh auth token` is never spawned) and `GH_TOKEN` is not added to the environment.
- A guard test scans every file under `skills/develop/` except tests for `gh auth token` and for setting
  `GH_TOKEN`.

## Left to the builder

The exact error text, how the guard test is written, and whether `ghpin.js` keeps its name (it should,
unless renaming costs little).

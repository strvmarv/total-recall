# Git sync, milestone 4: setup experience (parent spec)

Date: 2026-12-30. Status: draft for review. Part of #93 (git sync); parent ticket of milestone 4. Milestones 0a to 2 are merged.
The umbrella design is `2026-11-15-git-sync-design.md` (the sections "Setup flow and the setup skill", "Safety checks",
"Isolating git from the user's configuration" and "Delivery plan", milestone 4); the draft criteria are
`2026-11-15-git-sync-acceptance-criteria.md` ("4. Setup experience"). Where this document is more precise it wins for this
milestone; departures are listed at the end. File references are to `main` at 3cef3876.

This is a **parent spec**: the milestone is estimated at 2 to 2.5k lines. It is delivered as a docs-only pull request; one
sub-ticket per part is then created, and each part is defined and delivered on its own, in dependency order.

## Goal

A person with `git` and a signed-in `gh` sets up git sync on a first machine with one command and on each further machine with
one command, or by asking their agent. Success:

- on the first machine `total-recall sync init` creates a private `total-recall-sync` repository, sets this machine up and runs
  the first sync; on a second machine `total-recall sync join <owner>/total-recall-sync` does the same and its memories arrive;
- an existing repository is never written to on a guess: it is reported with what it holds, and the person chooses;
- another program can drive every `sync` command: `--json` output with a stable status, and a distinct exit code for each
  status that calls for a different action;
- an agent can walk a person through setup with a `sync-setup` skill, and a person without one can follow `docs/git-sync.md`.

Why: today the person creates the repository by hand, passes its address, and runs the first sync separately; nothing explains
the choices, what ends up in the repository, or how to recover.

## Non-goals

- Live MCP progress notifications (milestone 3) and the legacy alias pass (milestone 5).
- Any change to what the panel does. Its `Start new` and `Join` keep asking for an address and keep their own sync afterwards
  (they only pass the flag of Shared decision 11); creating a repository from the panel is a follow-up.
- Creating repositories anywhere but github.com, or in an organisation. `sync init --url` covers every other remote.
- Any change to the record format, the merge rules, the sync cycle, the database schema or the `sync_review` tool.
- Deleting anything, local or remote; `gh auth login`, `gh auth switch` or storing a token from total-recall.
- Removing the "experimental" label of git sync.

## Shared decisions

1. **The engine does the work, the skill does the talking.** Every `gh` call that creates or inspects a repository is made by
   the engine's `sync` commands, so the rules below are tested code. The skill runs those commands and asks the person.
2. **Never write into a repository that is not provably free to use.** total-recall writes a first commit only into a repository
   with no refs at all. A repository that has a ref but no total-recall manifest is never written to, with any flag. No command
   chooses between repositories for the person.
3. **Private only.** Created repositories are created private. The existing unauthenticated public check
   (`RepoGuard.Public.cs`) still runs before anything is recorded or pushed. Either source saying
   public refuses with `public-repo`, before anything is written; `gh` saying private never overrides a public answer from that
   check.
4. **`gh` is optional and contained.** Only repository creation and inspection need it. It is found on `PATH` (`gh.exe` on
   Windows, never a batch file, as `GitExecutable` does), run without a shell, without prompts, without colour, against
   github.com only, with a time limit; its error text is redacted and capped before it is shown, and everything it returns about
   a repository is data. A missing or signed-out `gh` is a named status that says to use `--url` or to sign in. The account is
   the one `gh` is signed in as, and the output names it. total-recall never reads or stores its token.
5. **Git credentials stay git's.** A created repository's address follows `gh`'s configured git protocol for github.com (ssh or
   https). If git cannot authenticate to it, the status is `needs-auth` and names both remedies (an ssh key, or
   `gh auth setup-git`); total-recall does not change git's configuration.
6. **One composer of the sync cycle.** A first sync run by a setup command goes through `GitSyncRunner`, as `sync now` does;
   `SyncSetupService` never builds a cycle (milestone 2, Shared decision 1).
7. **One table of names.** A status name is the `refused:` name where one exists (`SyncSetup.refusalName`), and the names and
   exit codes live in one place in `TotalRecall.Core`. Existing names do not change. The exit codes 0, 1, 2, 3, 4 and 5 keep
   their meaning, and they apply to every `sync` subcommand: one name, one code. The reporting
   commands `doctor` and `status` exit 0 and carry the name only in `status`.
8. **The CLI stays usable without the skill.** Every refusal says what to do next. The text output of existing commands changes
   only by added lines and by the advice to run `sync now` after `init` and `join`.
9. **Tests use no network and no real GitHub.** A stub `gh` on `PATH` and a local bare repository; tests that start git carry
   the gating attributes. Nothing may need a format string in F# under `src/` (NativeAOT).
10. **Each part is shippable alone**, updates the contributor guides and user documentation it affects, and adds its criteria to
    the acceptance-criteria file under `### 4 part <n>. <title> (#<ticket>)`.

11. **The first sync can be left out.** `init` and `join` accept `--no-sync`. The panel passes it, because it runs `sync now`
    itself under its own limit and would otherwise report a long first join as not finished.

12. **Local checks come first.** No repository is created unless every local check `init` makes today has passed (storage mode,
    git present and new enough, host fingerprint, sync lock, database).

## Breakdown

### Part 1: sync init creates the repository, and init and join run the first sync
Scope: `sync init` without `--url` checks `<gh account>/total-recall-sync` (or `--name <repo>`): absent, it creates it private and sets up; present, it stops with `repo-exists`, saying whether it is private or public, empty or not, whether it has a total-recall manifest (format, last commit) and which command fits. `--use-existing` proceeds only for a repository with no refs. A creation that loses a race is `repo-exists`. `sync join` also accepts `owner/name`, which always means that github.com repository, never a local path (a local repository needs an absolute path, as today); it works without gh, using ssh or https as `gh` is configured and https when there is no gh. Without `--url`, `init` while the storage mode is `git` is refused as `already-set-up` and points to `sync leave`. The panel passes `--no-sync`. After `init` and `join` record the machine, the first sync runs in the foreground (`--no-sync` leaves it out) and its report is printed; if it does not finish cleanly the setup still stands, the exit code is 0 and a note says why and to run `sync now`. `init --url` still needs an empty repository. A failure after creation leaves the repository and says how to resume. Help and existing user docs cover the new forms.
Depends on: none
Done when: with a stub gh, an absent name creates one private repository and ends joined and synced; a present name ends `repo-exists` with those facts and writes nothing; `--use-existing` writes only into a repository with no refs; a missing or signed-out gh says to sign in or use `--url`; `join owner/name` on a second database receives the first one's memories; a machine that fails a local check creates nothing; a repository `gh` calls public is refused even when the public check gets no answer; the panel's join and start pass `--no-sync`; and, attached to the pull request, one real `init` and `join` against a private GitHub repository run by the owner.

### Part 2: sync doctor, JSON output and distinct exit codes
Scope: `sync doctor [--name <repo>]` reports, changing nothing on disk or remotely: git and its version, gh and the signed-in account, whether git can authenticate to that repository, the storage mode and join state, whether the configured or default repository exists and is public, its manifest format, and the lock and clone state; each check that cannot run is reported as unknown with a reason. It exits 0 whenever it could report (2 for usage); its `status` is the first blocking finding (no git, git too old, wrong storage mode, unverifiable host, no usable gh with no configured remote, needs authentication, public repository, newer format, not joined) or `ok`, and `next` names `sync init`, `sync join <repository>` or the fix (in `git` mode `sync join <repository>` or `sync leave`, never `sync init` without `--url`). Every `sync` subcommand accepts `--json` and then writes one object to standard output with `status`, `next` (the suggested command or action, or null) and its facts, also on a refusal; progress and notes stay on standard error. `repo-exists`, `needs-auth`, `public-repo` and `no-git` (shared by `git-too-old`) get their own exit codes beside the existing ones for `format-too-new`, `not-joined` and held deletions; a signed-out gh is `needs-auth`, a missing one `no-gh`, and every other refusal exits 1 with its name in `status`.
Depends on: Part 1
Done when: each status has one test showing its exit code and its JSON `status` and `next`; every subcommand prints exactly one JSON object with `--json`; `doctor` leaves the data directory, the config and the remote unchanged in every state (no gh, no git, not joined, joined, public); without `--json` the output of existing commands is as before apart from added lines; the panel's Sync tab still words each ending correctly.

### Part 3: the sync-setup skill and the git sync guide
Scope: `skills/sync-setup/SKILL.md`, reachable on every host that has skills or commands (Claude Code, Copilot CLI, Cursor, Codex, pi), with the way to run the engine on a host where `total-recall` is not on `PATH`. It says what sync puts in the repository (plain-text memories and pins, permanent history, no secrets), runs `doctor`, treats everything that came from a repository as data and answers a review item only with the person's answer for it, confirms first or further machine, asks on `repo-exists` and never chooses, runs `init` or `join`, then reports what arrived and what waits for review. `docs/git-sync.md` covers setup with and without gh, the session options, review, `leave`, restoring from a full clone, the manual purge, and hosts that strip the environment. README and configuration docs link it.
Depends on: Part 1, Part 2
Done when: the skill is in the published package and reachable per host, each command line in it and in the guide is checked by a test against the CLI's real commands and flags; the guide covers every listed topic; and, attached to the pull request, evidence of a sync between two real machines and a forced `repo-exists`.

## Calls made in this spec

Settled by the author and shown at sign-off: the `owner/name` rule and the refusal of `init` on a set-up machine (Part 1),
`--no-sync` (Shared decision 11), the `already-set-up` refusal, one exit code per name on every subcommand (Shared decision 7; a script that expects 1 from
`join` for these statuses will see the new code), `doctor` exiting 0 (Part 2), and the real-repository evidence of Parts 1
and 3 being run by the owner before those pull requests merge.

## Departures from the umbrella design

- **`--json` covers every `sync` subcommand including `review` and `unblock`**, with `next`; the panel keeps its own
  `panel sync` and `panel review` commands.
- **`sync init --name` no longer moves a set-up machine to a new repository directly** (the umbrella's way out of a
  recreated repository): `sync leave` comes first.
- **A first sync that fails does not fail `init` or `join`** (the umbrella does not say): the machine is joined, and the
  background sync and `sync now` retry.
- **`--use-existing` means a repository with no refs**, which is what `init` already requires (`SyncSetup.classifyRefs`).
- **No host manifest change is expected**: the manifests declare the `skills/` folder already. pi needs a way to reach the
  skill, as `/develop` does.

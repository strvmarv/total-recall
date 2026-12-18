# Automate releases with release-please

Date: 2026-12-18. Status: design, for review.

## Intent

A release today is seven manual steps (bump seven files, write the changelog, commit, write an annotated tag message by hand, push the branch, wait for CI, push the tag), and the person doing it must also write the summary paragraph that users see in the startup notice. The maintainer wants those steps gone: merging a change to `main` that deserves a release should end, with no one touching anything, in a published release, the same one `release.yml` produces today.

The pieces that make a release trustworthy stay as they are: the annotated-tag gate and the notes check in `release.yml`'s `check-version` job, the four-platform AOT build, the sigstore attestations, npm publishing through OIDC trusted publishing (bound to the file `release.yml`), and the draft-then-publish handling of prereleases under immutable releases. This change only automates what happens before the tag, and the tag itself.

## Goals

- No human step between a releasable merge and a published release.
- The next version comes from conventional commits, with no one choosing it.
- The changelog, the tag message and the startup-notice summary are generated, and the generated tag still passes `release-notes.js --check` unchanged.
- `release.yml` and `release-notes.js` are not restructured. `sync-version.js` gains one file to guard (the release tool's manifest) and keeps checking every version file in CI.
- One consistent CHANGELOG file: every release heading has the same shape after this change, including the old entries (with a comparison link wherever both tags exist).
- A manual release stays possible for the day the automation is broken, and it leaves the automation consistent (see Documentation).
- The admin token is readable only by workflows that run from `main`.

## Non-goals

- Changing what `release.yml` builds, attests or publishes.
- Letting release-please create the GitHub Release or the tag (see Approaches).
- Batching or scheduling releases. A releasable merge becomes its own release, as it effectively is today.
- Signing Windows binaries, a bot GitHub App, or changing the what's-new notice.

## Anti-goals (a failure even if it technically works)

- A tag that is lightweight, or a published GitHub Release that exists before its assets (immutable releases would lock it empty).
- A tag or PR created with the default `GITHUB_TOKEN`: it triggers no workflow, so the release would silently never start.
- A release PR that merges before the two required checks pass, or an admin-bypass merge used to get around them.
- A release that skips the notes gate to get out faster.

## Constraints found in the repository

| Fact | Consequence |
|---|---|
| Ruleset `release-tags` blocks creating, updating and deleting `refs/tags/v*`; the Admin role is the only bypass, with bypass mode `always` (read from the ruleset on 2026-12-18) | The tag push needs an admin identity; a pushed tag can never be moved or deleted without that bypass |
| Ruleset `default` on `main`: pull request required (merge or squash), CodeQL, code quality, Copilot review on push, thread resolution, required checks `build-and-test` and `Shim tests (Node)`; Admin bypass | The release PR must run CI like any other PR, so it needs a token other than `GITHUB_TOKEN` |
| Squash title setting is `COMMIT_OR_PR_TITLE`, message `COMMIT_MESSAGES` | A single-commit PR merges under its commit title, so a PR-title check alone does not protect the history |
| `RELEASE_PLEASE_TOKEN` exists (created 2026-12-16), a PAT of the maintainer's admin account (their statement) | Bypass applies; scopes are checked at run time (see Token) |
| `dotnet-ci.yml` runs on push and pull_request to `main`; its workflow is named `.NET CI` | The tag workflow can wait on it with `workflow_run` |
| The auto-merge repository setting is on; the `copilot` and `npm-publish` environments exist | Auto-merge needs no setting change; a `release` environment is new |
| CHANGELOG.md has 125 release headings: 0.1.1 to 0.5.9 already in release-please's shape (`## [x](compare-url) (date)`, sections Features and Bug Fixes), 0.6.1 to 4.13.0 as `## x - date` with sections Added, Changed, Fixed (plus a few Known limitations, Docs, Credits, Security, Chores) | A one-time rewrite is needed (see CHANGELOG) |

What release-please documents (read 2026-12-18, not run here): only `feat`, `fix` and `deps` commits make a release (`chore`, `build`, `docs` do not; `perf` and `refactor` are not releasable either, but can be listed in the changelog); `!` after the type means a major bump; it reads the last release from the manifest at the merged release PR and falls back to a tag named `v<version>` (so `include-component-in-tag` must be `false`); a merged release PR left labelled `autorelease: pending` stops it from opening the next one; `skip-github-release` skips tagging and the release and leaves that label; `Release-As: x.y.z` or the action's `release-as` input forces a version; the changelog heading format is not configurable, but `changelog-sections` and `changelog-path` are; `extra-files` takes `json`/`yaml` entries with a `jsonpath`. What it does not document is covered by the dry run and the first-release checklist under Rollout.

## Approaches considered

**A. release-please in release-PR mode plus our own tag job (chosen).** release-please opens and updates one release PR that bumps the versions and the changelog; our tag job creates the annotated tag from that changelog section and pushes it with the PAT. It keeps `release.yml` untouched and keeps every existing gate. It costs one workflow and two small scripts of our own.

**B. release-please does everything, including the tag and the GitHub Release.** Least code. Rejected: it creates a lightweight tag (the `check-version` gate requires an annotated one) and publishes the GitHub Release itself, which immutable releases would lock before `release.yml` attaches the archives.

**C. A bot of our own, no release-please.** Full control. Rejected: it means writing the version inference, the changelog generation, the PR upkeep and the label bookkeeping that release-please already does, for no gain over A.

**D. A local `release` script.** Rejected by the maintainer's choice of a fully automatic flow.

The maintainer told me how it should work; A follows that and the findings above.

## Design

### The pipeline

```
PR merged to main (squash, title = conventional commit)
  -> release-please workflow (push to main): opens or updates "chore: release X.Y.Z"
       (versions in every version file, CHANGELOG.md), then turns on auto-merge
  -> CI on the release PR (build-and-test, Shim tests, PR title, CodeQL ...) -> auto-merge
  -> CI on the merge commit on main (.NET CI)
  -> tag job (workflow_run, CI succeeded for the release commit): builds the annotated tag
       message from the CHANGELOG section, checks it, pushes vX.Y.Z with the PAT
  -> release.yml (unchanged): check-version gate, build matrix, attest, npm publish, GitHub Release
  -> finish job (workflow_run of Release, succeeded): moves the release PR's label from
       `autorelease: pending` to `autorelease: tagged` and starts release-please again, so the
       next release PR opens only after this release was published
```

Every `->` that creates a PR, a merge or a tag runs under `RELEASE_PLEASE_TOKEN`, so that the next workflow starts.

### Commit convention and enforcement

Types: `feat`, `fix`, `perf`, `refactor`, `docs`, `test`, `build`, `ci`, `chore`, `revert`, `style`; optional scope in parentheses; `!` for a breaking change; then `: ` and a non-empty subject. The PR title is the commit message on `main`.

- A new zero-dependency script `scripts/check-pr-title.js` (title read from the environment, never from the command line) with unit tests, run by a new workflow `pr-title.yml` on `pull_request` (`opened`, `edited`, `synchronize`, `reopened`). Its job is named `PR title` and is added to the `default` ruleset's required checks.
- Repository settings change: squash commit title `PR_TITLE`, squash message `BLANK`, squash as the only allowed merge method in the `default` ruleset. With `BLANK` there is no body for release-please to misread, so a breaking change is written with `!` only (a `BREAKING CHANGE:` footer is not supported, and the docs say so).
- Which of `feat`, `fix`, `perf`, `refactor` to use is the author's judgement: `feat` for something a user sees as new, `fix` for a bug, `refactor` or `perf` for a user-visible change that is neither (it appears under Changed and does not trigger a release by itself), `docs`/`test`/`ci`/`build`/`chore` for everything that ships no behaviour.

### release-please configuration

`release-please-config.json`, `.release-please-manifest.json` (`{".": "4.13.0"}`) at the repository root.

- One package at `.`, `release-type: node`: it updates `package.json` and `package-lock.json`.
- `extra-files`: `json` entries with `$.version` for the four plugin manifests (`.claude-plugin`, `.github/plugin`, `.cursor-plugin`, `.codex-plugin`), and a `yaml` entry with `$.version` for `hermes-plugin/plugin.yaml`. `sync-version.js --check`, already run by CI through `codex/manifest.test.js`, fails the release PR if any of the files that carry the version disagree, so a mistake in this list cannot merge.
- `skip-github-release: true`, `include-component-in-tag: false`, `include-v-in-tag: true`, `bootstrap-sha` set to `f7a6e6acc169c668836dcdbb137f8de3b6064ce3` (the v4.13.0 commit; the docs say it is ignored once a release PR has merged), `pull-request-title-pattern` `chore: release ${version}`.
- `changelog-sections`: `feat` as Added, `fix` as Fixed, `perf` and `refactor` as Changed, `revert` as Changed; `docs`, `test`, `build`, `ci`, `chore`, `style` hidden. The section titles equal the ones the 0.6.1 to 4.13.0 entries already use, so those entries need no section change.

### The release-please workflow

New `release-please.yml`: `on: push` to `main`, and `workflow_dispatch` with an optional `release-as` input; one concurrency group, no cancelling; read-only `GITHUB_TOKEN` permissions (the PAT does the writing). The job runs under the environment `release-pr`, which holds the token as an environment secret and allows deployments from `main` only, so a workflow on any other branch (a contributor's push, or a manual run against a branch) cannot read it. The environment has no reviewer.

1. A token check: `gh api user` prints the login, and the repository `permissions` must show `admin`, else the job fails with the instruction to fix the secret. The token's value is never printed. The tag workflow runs the same check as its first step, so neither can change anything under a token that has lost its role.
2. A forced version carried forward: when an open release PR carries the label `release-as`, the version in its title is written into a temporary copy of the config as the per-package `release-as` and that copy is the `config-file` of the next step, so a later push re-creates the PR at the same version instead of the computed one. The version read from the title is checked with `isValidVersion` before it is written, and the label is added again to the PR after every update, since the documentation does not say whether release-please keeps labels it did not set. A dispatch with a `release-as` input does the same with the input, and adds the label to the PR it opened. (A dispatch that was cancelled while waiting in the concurrency group shows as cancelled in the Actions list and is simply run again.)
3. The `googleapis/release-please-action` step (major version v4, pinned the way the other actions in these workflows are) with the PAT.
4. When it created or updated a release PR, `gh pr merge --auto --squash` on that PR under the PAT. Never `--admin`: the PR waits for its required checks.

A merge of the release PR itself runs this workflow again; release-please finds the merged PR still `autorelease: pending` and opens nothing, which is the intended pause until the tag job has run.

### The tag workflow

New `release-tag.yml`, with three triggers: `workflow_run` of `.NET CI` (completed), `workflow_run` of `Release` (completed) and `workflow_dispatch` (no input), one concurrency group, `GITHUB_TOKEN` read-only. A first job, `pending`, has no environment and no secret: it only asks the API whether a merged release PR is waiting (so an ordinary push does not wake the environment). The two jobs that follow it, `tag` and `finish` (below), run under the environment `release` (the token as its own environment secret, deployments from `main` only, no reviewer at first; a required reviewer added later puts a manual approval back, one for the tag and one for the finish of each release).

**Who can start it.** For a `workflow_run` of `.NET CI` the `tag` job proceeds only when the run's conclusion is `success`, its `event` is `push`, its `head_repository.full_name` is this repository and its `head_branch` is `main`. A pull request from a fork whose branch happens to be called `main` has `event` `pull_request` and is refused. The job also requires the commit it works on to be an ancestor of `origin/main`. Every script it runs comes from that checkout of a commit already on `main`, never from a pull request's head. For `workflow_dispatch` the environment's branch rule keeps the run on `main`.

**What it works on.** Not the commit the trigger names but the release to finish: the one merged pull request that has the label `autorelease: pending` and release-please's head branch (none: stop quietly; more than one: fail). Call its merge commit `M` and read the version `V` from `package.json` at `M`; `V` must equal the version in the pull request's title. The job then looks up, through the API, a successful `.NET CI` run of event `push` for `M`, and stops quietly if there is none yet. Any trigger can therefore finish the release: the CI run for `M` itself, a later run once an earlier one was cancelled or superseded by the concurrency group, a re-run of a failed CI job, or a dispatch.

Steps of the `tag` job, on a checkout of `M` with full history and tags:

0. The token check (above).
1. Run `sync-version.js --check` at `M`. If tag `v<V>` already exists, it must point at `M` (else fail loudly), the job skips steps 2 to 4 and, when a successful `Release` run exists for that tag, runs steps 5 and 6 as well, so that whichever run of the workflow survives the concurrency group finishes the release. A merge of anything other than a release PR is never tagged (a hand bump is released by hand, as before).
2. `scripts/release-tag-message.js` (new, zero-dependency, unit-tested) turns that version's section of `CHANGELOG.md` into the tag message: title line `total-recall v<V>`, one summary paragraph, then `Added`, `Changed`, `Fixed` as plain words (never `#` headings) with `- ` bullets. Bullet text is the changelog line as written. The summary is built from the breaking items first (prefixed `Breaking: `), then the Added bullets, then Fixed, then Changed: each reduced to its subject (scope, PR number and links dropped), joined with `; `, whole items only, ending with ` (+N more)` when some do not fit, at most 200 characters, ending with a full stop. A release-please section other than Added, Changed and Fixed (its `BREAKING CHANGES` section) is not copied into the tag message, because `release-notes.js` ignores bullets under any other heading; a breaking commit is also listed in its own type section, so its bullet reaches the message there, and the summary carries the warning. Whether a `!` commit with no footer produces such a section at all is not documented and is read from the dry run.
3. `git tag -a v<V> --cleanup=whitespace -F <file> M`, then `node scripts/release-notes.js v<V> --check`; a failure stops before the push.
4. Push the tag with the PAT (the checkout uses it), so `release.yml` starts.

**The `finish` job.** It runs on a `workflow_run` of `Release` that completed with conclusion `success`, event `push`, from this repository, with a `head_branch` that is a `v*` tag. It finds the merged release PR labelled `autorelease: pending` whose merge commit is that run's `head_sha`, and then, each step safe to repeat:

5. Remove `autorelease: pending` and the `release-as` label (if present) from it and add `autorelease: tagged` (creating the label if it does not exist yet).
6. Start `release-please.yml` with `workflow_dispatch`, under the PAT. release-please runs on pushes to `main`, and releasable merges that landed during the pause produced no release PR; without this step they would wait for the next unrelated push, which breaks "no human step".

The pause therefore lasts until the release has been published. This is on purpose: `release.yml` has no concurrency control, so a second release started while the first is still publishing could reach npm's `latest` out of order. If `release.yml` fails, the label stays `pending` and no further release PR opens until `Release` is re-run to success or a maintainer relabels by hand. A `workflow_dispatch` of the tag workflow does whatever is still undone for the pending release: it tags when there is no tag, and finishes when `Release` already succeeded for the tag.

A rerun after a partial failure (the push succeeded and the relabel did not) finishes the job. Text from the changelog, the PR title and the commit subject reaches the shell only through files or `env`, never through an interpolated expression.

### Betas and forced versions

`workflow_dispatch` on `release-please.yml` with `release-as` set (for example `4.14.0-beta.1`) opens the release PR for that exact version, after the input passes `isValidVersion` from `sync-version.js`; the rest of the flow is identical and `release.yml` picks the npm dist-tag and the prerelease flag from the version as it does now. The dispatch step writes a temporary copy of `release-please-config.json` with the per-package `release-as` key and passes it as `config-file`, which is the documented route, and labels the PR `release-as` so that every later run keeps the version (see the release-please workflow, step 2). The action's own `release-as` input is used instead only if the builder verifies in the pinned version's `action.yml` that it exists and works in manifest mode.

A stable release after a beta is always requested by version (`release-as` with the plain version): what release-please proposes without it after a prerelease is not documented, and it may be the next minor. Its changelog lists only the commits since the beta and its compare link starts from the beta, because release-please takes the last release of any kind, while the hand-written entries covered everything since the last stable. This is accepted: the tag message and the GitHub Release body are built from that same CHANGELOG section, so they agree with it; only the what's-new notice's link (`release-notes.js` takes the last stable as `previous`) can point at a wider range. Betas are rare now (the last was 4.9.0-beta.1). A stable release that should cover the whole range has its changelog edited in the release PR before it merges.

### CHANGELOG

Every release heading becomes `## [<version>](https://github.com/strvmarv/total-recall/compare/v<previous>...v<version>) (<date>)`, where `previous` is the next older heading in the file, and the link is left out when either tag does not exist (`## <version> (<date>)`, which is how release-please writes a first release). Section titles `Features` and `Bug Fixes` in the 0.1.1 to 0.5.9 entries become `Added` and `Fixed`; other titles (`Known limitations`, `Docs`, `Credits`, `Security`, `Chores`) and every body line stay as they are, and the summary paragraphs of the manual entries stay (my call: they were published as release notes). The rewrite is a throwaway script, not committed; the checked result is the diff, with a verification that only heading lines and those two section titles changed. release-please then prepends new entries below the file's introduction.

### What stays unchanged

`release.yml` (all jobs and steps), `release-notes.js`, `dotnet-ci.yml`, the `npm-publish` environment, the PRIVACY and update-check behaviour.

### What changes in `sync-version.js`

Its list gains `.release-please-manifest.json` (field `.` of the object), so the files that carry the version are eight and a hand release writes the manifest too. `--check` then fails when the manifest and `package.json` disagree, in CI and in `release.yml`'s `check-version` job. This is what lets release-please see a hand release: it reads the current version from the manifest at the last tagged commit. Its tests and the places that say "seven files" (AGENTS.md, CONTRIBUTING.md, `codex/manifest.test.js`'s guard) change with it. AGENTS.md's rule against bumping by hand stands, now because release-please does it.

### Documentation

AGENTS.md: the Release flow section (the automated pipeline and the manual fallback), Version sync (who writes the eight files now), the standing rules (conventional PR titles; the old `release:` commit convention removed), the WHERE TO LOOK rows for the new workflows and scripts. CONTRIBUTING.md: PR requirements (conventional title) and the version-sync item. The `develop` skill and `docs/develop.md`: Deliver's PR title follows the convention. Any other mention of the `release:` commit style, found by search.

The manual fallback, as written there: `node scripts/sync-version.js <version>` (now also the manifest), the CHANGELOG entry by hand in the new heading shape, the annotated tag and push as before; and, so that the automation stays consistent, close any open release PR first, and relabel a merged release PR that is still `autorelease: pending` as `autorelease: tagged` (otherwise release-please stays paused and the tag workflow finds a release to finish). The tag workflow's `workflow_dispatch` finishes what is left of a pending release: it tags when there is no tag, and relabels and restarts release-please only when `Release` already succeeded for the tag (never after a failed `Release`, which would defeat the pause).

### Tests

Unit tests for `check-pr-title.js` and `release-tag-message.js` (cases from real PR titles and from real CHANGELOG sections, including a section with only Fixed, a long summary that needs the cut, and a hostile title or bullet with markdown and angle brackets), a text-level workflow test like `release-workflow.test.js` for the two new workflows (the token is used only where needed and only under the two environments, `--admin` is absent, nothing is interpolated into a `run:` block, the tag workflow's trigger guards are present: conclusion, `event` push, same repository, branch `main`, `head_sha` an ancestor of `main`, and the `finish` job's: conclusion `success`, `event` push, same repository, `head_branch` a `v*` tag, no environment on the `pending` job; `release.yml` is unchanged), `sync-version.js` tests for the manifest as an eighth file, all added to `SHIM_TEST_TARGETS`; and `sync-version.js --check` against the files a release-please dry run would write (see Rollout).

### Repository settings (admin operations, not code)

Squash title `PR_TITLE` and message `BLANK`; squash only in the `default` ruleset; `PR title` added to its required checks; the environments `release-pr` and `release`, each holding `RELEASE_PLEASE_TOKEN` as an environment secret, with deployments limited to the `main` branch, and then the repository-level secret of that name removed (a secret's value cannot be read back, so the maintainer enters the token again; the token stays valid for both); confirm the PAT's owner role and, if it is a classic token, its scopes (`repo`; `workflow` is not needed because the release PR changes no workflow file). These are done by the maintainer or with their confirmation during delivery, and each is recorded in the PR.

## Rollout (no rehearsal repository)

The maintainer chose to skip a rehearsal in a throwaway repository, so the first real release is the first full run. Three things keep that safe:

- **Everything before the tag can be undone.** The release PR, the merge, the label and the dispatch change no published artefact. The tag is the only step that publishes, and it is guarded by the same gates as today: `sync-version.js --check --expect`, the notes check, the annotated-tag check, and a CI run that succeeded on the exact commit. A release PR that merged without its checks would still need that CI run before a tag exists.
- **A read-only dry run before the merge.** Against the delivery branch (pushed with the config files), the release-please CLI in dry-run mode, run with a read-only token, shows the release PR it would open: the title, the version, the changelog sections and the files it would change. It covers the file updates (every version field without reformatting, checked with `sync-version.js --check` on those contents), the sections, the PR title pattern, and whether a `!` commit gets a `BREAKING CHANGES` section. The builder confirms the exact flags in release-please's `docs/cli.md`.
- **A first-release checklist**, recorded on the issue by the maintainer after the first release the pipeline makes, for the behaviours no dry run can show: (1) the release PR merges only after its required checks pass; (2) the tag workflow starts from the PAT's merge and the PAT's push creates the tag despite `release-tags`; (3) `release.yml` starts from the tag and publishes; (4) after it succeeds the merged release PR is relabelled and the next releasable merge opens the next release PR without a further push; and, for the first beta, (5) a push to `main` while the beta's release PR is open leaves that PR at the beta version. A failure there is fixed under a new issue, and the manual flow covers the gap.

Order of the repository settings: the two environments with their secret exist before the merge (without them the workflows stop at the token check, which is harmless); the squash settings can change at any time before the merge; the `PR title` required check is added only after `pr-title.yml` is on `main` (adding it earlier would block the delivery PR itself); the delivery PR is not merged until both environments exist with the secret and the `main`-only rule. This change is itself a `ci:` change and releases nothing; the first release is the `feat` or `fix` merge that follows.

Commits that land on `main` between v4.13.0 and the first run with a non-conventional title are invisible to release-please and will be missing from the first changelog; the builder lists them when the delivery PR opens, and the maintainer decides whether to name them in the first release PR by hand.

## Failure and recovery

| Failure | What happens | Recovery |
|---|---|---|
| The token expired or lost its role | The token check fails; nothing releases | Replace the secret |
| A check fails on the release PR | The PR stays open, auto-merge waits | Fix and push, or close the PR and let it reopen |
| CI fails on the merge commit | No tag is made; the label stays `pending`, so no new release PR opens | Re-run the failed CI jobs (the tag workflow starts again on success, or run it by hand); if a fix is needed, release by hand and relabel (see Documentation) |
| A rerun after a partial failure (tag pushed, relabel or dispatch failed) | The `tag` job ends at step 1; the `finish` job repeats 5 and 6 | Rerun the failed workflow |
| `release.yml` fails after the tag is pushed | The label stays `pending`, so no new release PR opens and releases cannot overlap | Rerun `Release` (its success runs `finish`), or relabel by hand |
| A pull request from a fork whose branch is called `main` | The tag workflow is refused at its trigger guard and the token is not available | None needed |
| The notes check fails | The tag workflow fails before pushing | Fix the CHANGELOG by hand and rerun, or release by hand |
| The tag push is rejected by the `release-tags` ruleset (the token lost its admin role) | The tag workflow fails after the local checks, before anything is published; the label stays `pending` | Fix the token, rerun the tag workflow |
| Copilot review leaves an open thread on the release PR | The PR cannot merge (thread resolution is required) | Resolve the thread |

## Risks

- **Merge to `main` now means publish to npm.** The tag step used to be a human decision. The `release` environment is where a reviewer can be put back.
- **An admin PAT is a powerful credential in a workflow.** It is held only as an environment secret limited to `main`, used in two workflows, never printed, and the token check fails closed; fork pull requests cannot reach it (trigger guard and environment rule). Replacing it with a GitHub App that is on the ruleset bypass list is the better long-term shape and is out of scope.
- **release-please behaviours that are undocumented** (the label pause with `skip-github-release`, the last release found from an annotated tag, the `release-as` input, the `!`-only breaking section) are covered by the dry run where it can show them and by the first-release checklist otherwise, not by a rehearsal, which the maintainer chose to skip.
- **A forced-version dispatch can be dropped.** A `release-as` dispatch waiting in the release-please concurrency group (which keeps one pending run) can be replaced by a newer push-triggered run without the input; that run would open the release PR at the computed version. It shows as a cancelled run in the Actions list. Deferred from review: a durable store for the forced version (a repository variable set by a run that cannot be dropped) would close it. After any dispatch, check the title of the release PR.
- **The conventional-commit gap.** Only commits after `bootstrap-sha` are read, and they follow the new convention from this PR on; nothing older is re-read. A commit between v4.13.0 and the first run that has a plain-sentence title is skipped (see Rollout).
- **The squash settings change applies to every PR**, Dependabot's included (`chore(deps-dev): ...` already conforms).

## Decisions

Theirs (from the conversation): fully automatic; the version from conventional commits; the summary generated from PR titles; the existing `RELEASE_PLEASE_TOKEN`, an admin PAT; CHANGELOG in release-please's format with the existing entries rewritten to match; open to changing the workflow and the documents; no rehearsal repository.

Mine, for them to check: approach A; `workflow_run` and a state-based tag job instead of a trigger on the PR merge; the squash settings `PR_TITLE` and `BLANK`; section titles Added, Changed, Fixed kept through `changelog-sections`; `perf`, `refactor` and `revert` listed as Changed; old summary paragraphs kept; a throwaway migration script; `release-as` dispatch for betas, with a generated-config fallback; the tag workflow dispatching release-please as its last step; breaking items leading the summary and kept out of the tag message's own sections; a stable-after-beta changelog that lists only post-beta commits; a read-only dry run and a first-release checklist in place of a rehearsal; both environments created, with the secret and the `main`-only rule, before the merge; the `finish` job and the `release-as` label.

Left to the builder: workflow and script file names beyond those given, exact YAML, action versions and pins, the script command lines, how Deliver chooses a PR-title type from an issue (it must always produce a valid title; `fix` for a bug issue and `feat` otherwise is a starting point, with a way to override), the exact label-creation call, and the exact dry-run command.

# Automate releases with release-please Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `feat:`/`fix:` merge to `main` ends in a published release with no human step, by release-please (release-PR mode) plus our own tag and finish jobs, with `release.yml` untouched.

**Architecture:** Five small zero-dependency Node scripts hold every decision that can be tested (PR-title rule, tag message from the CHANGELOG, token check, forced version, pending-release selection); three workflows only call them and talk to GitHub. `sync-version.js` gains the release-please manifest as an eighth version file so a hand release stays consistent.

**Tech Stack:** Node 20 ESM with `node:test`, GitHub Actions, `gh` CLI, release-please-action v4 (its `release-as` input exists in `action.yml`; the action reads its config through the GitHub API, so a generated local config would never be seen: use the input, not a generated config).

**Spec:** `docs/superpowers/specs/2026-12-18-automate-release-with-release-please-design.md` (read-only; never edit it). Issue #249.

## Global Constraints

- Touch only `scripts/`, `.github/workflows/`, root JSON config, `CHANGELOG.md`, markdown docs, `skills/develop/`. Never `src/` or `tests/`.
- Zero dependencies; ESM; scripts export pure functions plus `main(argv, env)` returning `{code, out, err}`, and run as a CLI only when executed (copy the `isMainModule` guard of `scripts/release-notes.js`). Diagnostics are `::error::` annotations on stdout, as in `release-notes.js`.
- Untrusted text (PR titles, changelog bullets, commit subjects) reaches a shell only through files or `env`, never an interpolated `${{ }}` in a `run:` block. No `--admin` anywhere. No `pull_request` workflow checks out or runs PR code for the title check.
- `RELEASE_PLEASE_TOKEN` appears only under the environments `release-pr` (release-please.yml) and `release` (release-tag.yml), only as step-level `GH_TOKEN`/checkout `token`, never echoed.
- `release.yml`, `release-notes.js`, `dotnet-ci.yml` are unchanged (byte for byte).
- Tag message shape: first line `total-recall v<version>`, one summary paragraph of at most 200 characters, then plain-word headings `Added`, `Changed`, `Fixed` (never `#` headings) with `- ` bullets; no line starts with `#`.
- Version-file list after Task 3: `package.json`, `package-lock.json` (two fields), the four `plugin.json`, `hermes-plugin/plugin.yaml`, `.release-please-manifest.json` (field `.`): eight files, nine fields.
- Commits: named files only (`git add <paths>`), conventional-style subject, **no `Co-Authored-By` or any AI attribution**.
- Each new `*.test.js` is added to `SHIM_TEST_TARGETS` in `scripts/run-shim-tests.js` in the task that creates it.

## Review Focus

- A GitHub-generated title `Revert "feat: x"`, or a Dependabot title `Bump x from 1 to 2`, is rejected with a message that names the accepted forms (Task 1).
- A CHANGELOG with no section for the version, or an empty one, makes the tag message fail with exit 1 rather than producing an empty tag (Task 2).
- A bullet or subject holding `<https://x>`, markdown links, control characters, or a leading `#` cannot put a `#`-line, a link or a control character in the summary (Task 2).
- One very long subject, or a hundred subjects, still gives a summary of at most 200 characters ending in a full stop (Task 2).
- Two merged release PRs both labelled `autorelease: pending`, or a title whose version is not a valid version, make the pending selection fail rather than guess (Task 7); an invalid forced version is never passed to the action (Task 6).

## File map

Create: `scripts/check-pr-title.js`, `scripts/release-tag-message.js`, `scripts/check-release-token.js`, `scripts/release-forced-version.js`, `scripts/release-pending.js` (each with a `.test.js`), `scripts/release-please-config.test.js`, `scripts/release-automation.test.js`, `.github/workflows/pr-title.yml`, `.github/workflows/release-please.yml`, `.github/workflows/release-tag.yml`, `release-please-config.json`, `.release-please-manifest.json`.
Modify: `scripts/sync-version.js`, `scripts/sync-version.test.js`, `scripts/run-shim-tests.js`, `CHANGELOG.md`, `AGENTS.md`, `CONTRIBUTING.md`, `docs/develop.md`, `skills/develop/deliver.md`.

### Task 1: PR title rule (`scripts/check-pr-title.js`)

**Files:** Create `scripts/check-pr-title.js`, `scripts/check-pr-title.test.js`; modify `scripts/run-shim-tests.js`.

**Interfaces:**
- Produces: `export const TYPES = ['feat','fix','perf','refactor','docs','test','build','ci','chore','revert','style']`; `export function checkPrTitle(title: unknown): {ok: true, type, scope: string|null, breaking: boolean, subject} | {ok: false, problem: string}`; `export function main(argv: string[], env: object): {code, out, err}` (reads `env.PR_TITLE`; 0 ok, 1 invalid, 2 when unset).

- [ ] **Step 1: Write the failing tests** (`check-pr-title.test.js`). Valid: `feat: add x`, `fix(panel): x`, `feat!: x`, `fix(api)!: x`, `chore(deps-dev): bump vite`, `ci: automate releases`, `chore: release 4.14.0`. Invalid (each `ok === false` and `problem` names the accepted form `type(scope)!: subject`): `A merge that deserves a release`, `Revert "feat: x"`, `Bump x from 1 to 2`, `feat:no space`, `Feat: x`, `feat(): x`, `feat: `, `wip: x`, ` feat: x`, `feat: x\nmore`, a 201-character title, a non-string. `main`: `{PR_TITLE:'feat: x'}` gives code 0; invalid gives code 1 and `out` starts `::error`, and the output never contains the title text; missing `PR_TITLE` gives code 2.
- [ ] **Step 2: Run** `node --test scripts/check-pr-title.test.js`; expect FAIL (module missing).
- [ ] **Step 3: Implement** `checkPrTitle` with one anchored regex `^(types)(\(([a-z0-9][a-z0-9._/-]*)\))?(!)?: (\S.*)$`, plus the single-line, no surrounding whitespace, at most 200 characters checks, and `main`. Add the test file to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** `node --test scripts/check-pr-title.test.js` and `node --test scripts/run-shim-tests.test.js`; expect PASS.
- [ ] **Step 5: Commit** `git add scripts/check-pr-title.js scripts/check-pr-title.test.js scripts/run-shim-tests.js` / `ci: check pull request titles against the commit convention`.

### Task 2: Tag message from the CHANGELOG (`scripts/release-tag-message.js`)

**Files:** Create `scripts/release-tag-message.js`, `scripts/release-tag-message.test.js`; modify `scripts/run-shim-tests.js`.

**Interfaces:**
- Consumes: `sanitizeSummary`, `buildReleaseNotes`, `parseTagMessage` from `./release-notes.js`.
- Produces: `parseChangelogSection(text: string, version: string): null | {breaking: string[], added: string[], changed: string[], fixed: string[]}`; `subjectOf(bullet: string): string`; `buildSummary(sections): string`; `buildTagMessage({version, changelog}): string` (throws `Error` when the section is missing or has no bullets under Added/Changed/Fixed); `main(argv, env)` with `<version> [--changelog <file>] --out <file>` (default `CHANGELOG.md`; 0 ok, 1 on a thrown error with a `::error::` line, 2 usage).

- [ ] **Step 1: Write the failing tests.** Fixture changelog text (release-please shape): heading `## [4.14.0](https://github.com/strvmarv/total-recall/compare/v4.13.0...v4.14.0) (2026-12-19)`; sections `### Added` (`* **panel:** show tokens ([#246](https://github.com/strvmarv/total-recall/issues/246)) ([abc1234](https://github.com/strvmarv/total-recall/commit/abc1234abc1234abc1234abc1234abc1234abc12))`, one bullet with a continuation line), `### Fixed`, `### ⚠ BREAKING CHANGES`; also `## 4.13.0 (2026-12-18)` (no link) and a following `## [4.12.0]...`. Tests: `parseChangelogSection` finds both heading shapes and stops at the next `## `; returns `null` for an absent version; `subjectOf` gives `show tokens` for the bullet above and drops `(#12)` and plain links to their text. `buildSummary`: order breaking (prefixed `Breaking: `), added, fixed, changed; duplicates (a breaking item also listed under its type) once; first letter capital; items joined `; `; whole items only with ` (+N more)` when some are dropped; ends in `.`; length at most 200 for one 400-character subject and for 100 short subjects; a subject starting `#91` or holding `<https://x>` and control characters comes out without a leading `#`, link brackets or control characters. `buildTagMessage`: for the fixture, `buildReleaseNotes({tag:'v4.14.0', message, tags:['v4.13.0','v4.14.0']})` does not throw, `notes.summary` equals the message's summary, section counts match, no line starts with `#`, the BREAKING section is not copied, empty sections are left out; a missing version throws; a section with only `### Documentation` bullets throws. `main` writes the file and exits 0, exits 1 on a missing version.
- [ ] **Step 2: Run** `node --test scripts/release-tag-message.test.js`; expect FAIL.
- [ ] **Step 3: Implement** the four functions and `main` in `scripts/release-tag-message.js`. Summary budget: choose the largest `k` such that `items[0..k].join('; ') + (k < n ? ' (+' + (n-k) + ' more)' : '') + '.'` is at most 200 characters, at least one item (cut one oversized item at a word with `sanitizeSummary`); run `sanitizeSummary` on each subject first and strip leading `#` characters. Add the test file to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** the new test and `node --test scripts/release-notes.test.js`; expect PASS.
- [ ] **Step 5: Commit** `git add scripts/release-tag-message.js scripts/release-tag-message.test.js scripts/run-shim-tests.js` / `ci: build the annotated tag message from the changelog section`.

### Task 3: The manifest as the eighth version file (`scripts/sync-version.js`)

**Files:** Modify `scripts/sync-version.js`, `scripts/sync-version.test.js`; create `.release-please-manifest.json` (content `{\n  ".": "4.13.0"\n}\n`, the current `package.json` version).

**Interfaces:**
- Produces: `VERSION_FILES` gains `{ file: '.release-please-manifest.json', fields: [manifestField] }` after `hermes-plugin/plugin.yaml`, where `manifestField` has `name: '.'`, `read(text)` returning `JSON.parse(text)['.']` when a string else `null`, `write` replacing the value of the `"."` key by position (regex `^(\s*"\."\s*:\s*")([^"\r\n]*)(")` with the `m` flag), like the other fields.

- [ ] **Step 1: Write the failing tests** in `sync-version.test.js`: `writeTree` also writes the manifest `{\n  ".": "<version>"\n}\n`; update the comment and any assertion that counts files or fields (`eight fields` becomes nine fields, seven files becomes eight). New tests: `checkVersions: a manifest that disagrees is a problem naming .release-please-manifest.json`; `checkVersions: a missing manifest is a problem`; `syncVersions: sets the manifest too`; `main --check: on the real repository root passes` (spawn `node scripts/sync-version.js --check` against the repo root, `--no-git` not used).
- [ ] **Step 2: Run** `node --test scripts/sync-version.test.js`; expect FAIL.
- [ ] **Step 3: Implement** the field and the list entry; create the manifest file.
- [ ] **Step 4: Run** `node --test scripts/sync-version.test.js codex/manifest.test.js`; expect PASS. Run `node scripts/sync-version.js --check`; expect `version files agree: 4.13.0`.
- [ ] **Step 5: Commit** `git add scripts/sync-version.js scripts/sync-version.test.js .release-please-manifest.json` / `ci: guard the release-please manifest with the other version files`.

### Task 4: release-please configuration (`release-please-config.json`)

**Files:** Create `release-please-config.json`, `scripts/release-please-config.test.js`; modify `scripts/run-shim-tests.js`.

**Interfaces:**
- Consumes: `VERSION_FILES` from `./sync-version.js`.
- Produces: the config of spec section "release-please configuration": root keys `bootstrap-sha` (`f7a6e6acc169c668836dcdbb137f8de3b6064ce3`), `include-component-in-tag: false`, `include-v-in-tag: true`, `skip-github-release: true`, `pull-request-title-pattern` `chore: release ${version}`, `changelog-sections` in this order (feat Added, refactor/perf/revert Changed, fix Fixed, then docs/test/build/ci/chore/style hidden with any section name), and `packages["."]` with `release-type` `node`, `changelog-path` `CHANGELOG.md`, `extra-files` `json` entries (`jsonpath` `$.version`) for the four plugin manifests and a `yaml` entry for `hermes-plugin/plugin.yaml`.

- [ ] **Step 1: Write the failing test** `release-please-config.test.js`: parse the config; `bootstrap-sha` matches 40 hex; `skip-github-release` is `true`; `include-component-in-tag` is `false`; the title pattern is exactly `chore: release ${version}`; every `VERSION_FILES` entry other than `package.json`, `package-lock.json` and `.release-please-manifest.json` has exactly one `extra-files` entry with the right `type` (`yaml` for `.yaml`) and `jsonpath` `$.version`, and no extra-files entry names a file outside `VERSION_FILES`; visible `changelog-sections` titles are only Added, Changed, Fixed; feat and fix are visible, the six others hidden; the manifest's `.` equals `package.json`'s version.
- [ ] **Step 2: Run** it; expect FAIL (no config).
- [ ] **Step 3: Create** the config; add the test file to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** `node --test scripts/release-please-config.test.js`; expect PASS.
- [ ] **Step 5: Commit** `git add release-please-config.json scripts/release-please-config.test.js scripts/run-shim-tests.js` / `ci: configure release-please in release-PR mode`.

### Task 5: The PR title workflow (`pr-title.yml`)

**Files:** Create `.github/workflows/pr-title.yml`, `scripts/release-automation.test.js`; modify `scripts/run-shim-tests.js`.

**Interfaces:**
- Produces: workflow `PR title`, one job named `PR title`; and the test file's helpers `read(name)` (workflow text), `jobBlock(text, name)` and `stepsOf(text, job)` (copy the style of `scripts/release-workflow.test.js`), reused by Tasks 6 and 7.

- [ ] **Step 1: Write the failing tests** (`release-automation.test.js`, one `test(...)` per rule, each as a `check…(text)` function returning problems so a mutation test can flip it): trigger is `pull_request_target` with types `opened, edited, synchronize, reopened`; permissions only `contents: read`; the job is named `PR title`; the only checkout is the default one (no `ref:` and no mention of `pull_request.head`); the title reaches the step through `env: PR_TITLE: ${{ github.event.pull_request.title }}` and the `run:` line is `node scripts/check-pr-title.js` with no `${{` in any `run:`; mutation tests: adding `ref: ${{ github.event.pull_request.head.sha }}` is caught, interpolating the title into `run:` is caught.
- [ ] **Step 2: Run** `node --test scripts/release-automation.test.js`; expect FAIL.
- [ ] **Step 3: Create** the workflow (checkout `actions/checkout@v5`, `actions/setup-node@v5` Node 20, one step running the script); add the test file to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** the test; expect PASS.
- [ ] **Step 5: Commit** `git add .github/workflows/pr-title.yml scripts/release-automation.test.js scripts/run-shim-tests.js` / `ci: require a conventional pull request title`.

### Task 6: The release-please workflow (token check, forced version, `release-please.yml`)

**Files:** Create `scripts/check-release-token.js` and `.test.js`, `scripts/release-forced-version.js` and `.test.js`, `.github/workflows/release-please.yml`; modify `scripts/release-automation.test.js`, `scripts/run-shim-tests.js`.

**Interfaces:**
- Produces: `checkToken({run}): {ok: boolean, login: string|null, message: string}` where `run(args: string[]): {status, stdout}` is the injected `gh` runner; it calls `gh api user --jq .login` and `gh api repos/$GITHUB_REPOSITORY --jq .permissions.admin` (repository from `env.GITHUB_REPOSITORY`), ok only for admin `true`; `main(argv, env)` prints the login (never the token) and exits 0, or 1 with `::error::` saying the token is not an admin of the repository.
- Produces: `forcedVersion({prs, input}): string|null`: `input` (a non-empty trimmed string) wins; else the version in the title (`chore: release <version>`) of the single open PR in `prs` (the `gh pr list --label release-as --json number,title` array); every candidate must pass `isValidVersion` from `./sync-version.js`, else it throws `Error`; `main(argv, env)` takes `--prs <file>` and `INPUT_RELEASE_AS`, prints `version=<v>` (empty value when none) for `$GITHUB_OUTPUT`, exit 1 on a throw.

- [ ] **Step 1: Write the failing tests.** Token: admin gives ok and the login; non-admin, a `gh` failure, and an empty login give `ok: false`; the token string never appears in `out` or `err` (the runner is given a fake token in env). Forced version: input `4.14.0-beta.1` wins over a labelled PR; labelled PR `chore: release 4.14.0-beta.1` gives that version; no input and no PR gives `null`; input `latest`, `4.14` or `x` throws; two labelled PRs throw; a title that is not `chore: release <v>` throws. Workflow (add to `release-automation.test.js`): triggers `push` to `main` and `workflow_dispatch` with a `release-as` string input; `concurrency` group `release-please` with `cancel-in-progress: false`; top-level permissions `contents: read` only; the job has `environment: release-pr`; steps in order: token check, labelled-PR lookup (`gh pr list --label release-as`), forced version, `googleapis/release-please-action@v4` with `skip-github-release` not set in the workflow (the config holds it), `release-as: ${{ steps.forced.outputs.version }}`, `config-file` and `manifest-file`, label step, auto-merge step; `gh pr merge` has `--auto --squash` and no `--admin`; the token is referenced only as `GH_TOKEN` or the action's `token:`; no `${{ github.event.inputs` inside a `run:` (the input goes through `env`); a mutation test for `--admin` and one for a dropped `environment`.
- [ ] **Step 2: Run** the three test files; expect FAIL.
- [ ] **Step 3: Implement** both scripts (CLI guard as in `release-notes.js`) and the workflow: checkout, setup-node, token check (`node scripts/check-release-token.js` with `GH_TOKEN` from the secret), lookup of the labelled open release PR into a file, `node scripts/release-forced-version.js --prs <file>` writing to `$GITHUB_OUTPUT`, the action, then when a forced version is in effect and the action returned `pr`, `gh label create release-as --force` and `gh pr edit <n> --add-label release-as`, then when `prs_created`, `gh pr merge <n> --auto --squash` (PR number parsed from the action's `pr` output with `jq`). Add the two test files to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** the tests; expect PASS.
- [ ] **Step 5: Commit** the new and changed files by name / `ci: open and merge the release pull request with release-please`.

### Task 7: The tag and finish workflow (pending selection, `release-tag.yml`)

**Files:** Create `scripts/release-pending.js` and `.test.js`, `.github/workflows/release-tag.yml`; modify `scripts/release-automation.test.js`, `scripts/run-shim-tests.js`.

**Interfaces:**
- Consumes: `isValidVersion` from `./sync-version.js`.
- Produces: `selectPending(prs): {found: false} | {found: true, number, version, sha}` where `prs` is the `gh pr list --state merged --label "autorelease: pending" --json number,title,headRefName,mergeCommit` array; it keeps PRs whose `headRefName` starts `release-please--branches--main` and whose title is `chore: release <version>` with a valid version; none gives `{found:false}`; more than one, or a missing `mergeCommit.oid`, throws; `main(argv, env)` takes `--prs <file>`, prints `found=`, `number=`, `version=`, `sha=` lines for `$GITHUB_OUTPUT`, exit 1 on a throw.

- [ ] **Step 1: Write the failing tests.** `selectPending`: one matching PR gives its fields; zero, or a PR on another branch or with a plain-sentence title, gives `found:false`; two matching PRs throw; a title with version `4.14` throws or is skipped as the invalid-title rule says (pick throw, and test it). Workflow tests: triggers `workflow_run` of `.NET CI` and of `Release` (types `completed`) plus `workflow_dispatch`; one `concurrency` group `release-tag`, not cancelling; the `pending` job has no `environment`, no secret and only `GITHUB_TOKEN`; its `if` holds all of: conclusion `success`, `workflow_run.event == 'push'`, `head_repository.full_name == github.repository`, `.NET CI` with `head_branch == 'main'`, or `Release` with `startsWith(head_branch, 'v')`, and also allows `workflow_dispatch`; `tag` and `finish` declare `environment: release` and `needs: pending`, and `finish` also `needs: tag` with `if: always()` plus the found check; no `${{` inside any `run:` block (secrets and event fields only in `env:`, `token:` and `if:`); no `--admin`; `tag` steps contain, in this order: token check, a `.NET CI` success lookup for the merge sha, `node scripts/sync-version.js --check`, an existing-tag test that ends the job quietly, `node scripts/release-tag-message.js`, `git tag -a` with `--cleanup=whitespace`, `node scripts/release-notes.js` with `--check` **before** `git push`, then the push; `finish` steps: token check, a `Release` run success lookup for the tag (head sha equal to the merge sha, else end quietly), remove `autorelease: pending` and add `autorelease: tagged` (`gh label create` first) and remove the `release-as` label, then `gh workflow run release-please.yml --ref main` as the last step; mutation tests: removing the `workflow_run.event == 'push'` guard is caught, moving the push before the notes check is caught, when `git rev-parse origin/main` succeeds, `git diff --quiet origin/main -- .github/workflows/release.yml` exits 0 (otherwise that one test is skipped, as in a shallow CI checkout).
- [ ] **Step 2: Run** `node --test scripts/release-pending.test.js scripts/release-automation.test.js`; expect FAIL.
- [ ] **Step 3: Implement** the script and the workflow with the jobs `pending` (checkout of the default ref, `gh pr list ... > file`, the script into job outputs), `tag` (checkout of the merge sha with `fetch-depth: 0` and `token`, `git fetch --force --tags`, the ordered steps; git identity through `-c user.name='total-recall release' -c user.email='release@users.noreply.github.com'`; the tag's commit is the merge sha) and `finish`. Add the two test files to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** the tests plus `node --test scripts/release-workflow.test.js`; expect PASS.
- [ ] **Step 5: Commit** by name / `ci: tag the release commit and finish the release once it is published`.

### Task 8: Rewrite the CHANGELOG headings

**Files:** Modify `CHANGELOG.md`. A throwaway script outside the repo (in the scratch directory), not committed.

**Interfaces:**
- Consumes: `git tag` (local tags exist for every release that has one).
- Produces: every `## ` release heading in the form `## [<version>](https://github.com/strvmarv/total-recall/compare/v<previous>...v<version>) (<date>)`, `previous` being the next older heading in the file; a heading whose own tag `v<version>` or whose previous tag does not exist exactly (`git rev-parse -q --verify refs/tags/v<x>`) becomes `## <version> (<date>)`; headings already in release-please shape (0.1.1 to 0.5.9) are left as they are; in those entries the section titles `### Features` and `### Bug Fixes` become `### Added` and `### Fixed`. Nothing else changes.

- [ ] **Step 1: Write the verification script first** (scratch directory): it reads `git show HEAD:CHANGELOG.md` and the working file, and asserts (a) the line counts are equal, (b) every differing line is a `## ` release heading or one of the two section titles in the 0.1.1 to 0.5.9 block, (c) every release heading matches `^## (\[[^\]]+\]\(https://github\.com/strvmarv/total-recall/compare/v[^)]+\.\.\.v[^)]+\) |[0-9][^ ]* )\(\d{4}-\d{2}-\d{2}\)$`, (d) the number of headings is unchanged (125), (e) every changed heading keeps its version and date.
- [ ] **Step 2: Run it before rewriting**; expect FAIL (headings not converted).
- [ ] **Step 3: Write and run the rewrite script**, then the verification script; expect PASS and keep its output for the PR body. Review `git diff --stat CHANGELOG.md` and spot-check `4.13.0`, `0.6.8`, `0.6.8-beta.6` and `0.5.2`.
- [ ] **Step 4: Run** `node scripts/sync-version.js --check` and `node --test scripts/release-tag-message.test.js scripts/release-please-config.test.js`; expect PASS (no test reads the real CHANGELOG, and release-please prepends its entries below the file's introduction, so the old entries need no other change).
- [ ] **Step 5: Commit** `git add CHANGELOG.md` / `docs: give every changelog heading the release-please shape`.

### Task 9: Documentation and the PR-title rule in the develop skill

**Files:** Modify `AGENTS.md`, `CONTRIBUTING.md`, `docs/develop.md`, `skills/develop/deliver.md`, and any other file a search for `release:` commit style, `seven files` and `Seven-file` finds outside `CHANGELOG.md` history and `docs/superpowers/`.

**Interfaces:** none (prose).

- [ ] **Step 1: Write a failing check** in `scripts/release-automation.test.js`: `AGENTS.md` and `CONTRIBUTING.md` no longer contain `Seven-file`, `seven files` or the commit style `` `release: v0.x.y; …` ``; `AGENTS.md` names `scripts/check-pr-title.js`, `scripts/release-tag-message.js`, `release-please.yml`, `release-tag.yml` and `pr-title.yml`; `skills/develop/deliver.md` no longer says the PR title is "the issue's title as pinned by `bodyHash`" without a type. Run it; expect FAIL.
- [ ] **Step 2: Update AGENTS.md**: the Release flow section (the automated pipeline, the manual fallback exactly as the spec's Documentation section says: `sync-version.js` now also writes the manifest, close any open release PR, relabel a merged `autorelease: pending` release PR as `autorelease: tagged`), Version sync (eight files, who writes them), standing rule 3 and a new rule on conventional PR titles, the WHERE TO LOOK rows for the new scripts and workflows, the "Release notes" paragraph (the tag message is now generated), and the layer text that says the tag is pushed by hand.
- [ ] **Step 3: Update CONTRIBUTING.md** (PR requirements: the conventional title and the type to choose; the version-sync item: eight files) and `docs/develop.md` / `skills/develop/deliver.md` (Finish step 4 and Parent track step 2: the PR title is `<type>: <issue title>` with the type from the issue's labels, `bug` giving `fix`, `enhancement` giving `feat`, `documentation` giving `docs`, `dependencies` giving `chore`, and `chore` when none matches; the report tells the person to check the type before merging).
- [ ] **Step 4: Run** `node --test scripts/release-automation.test.js skills/develop/ scripts/host-docs.test.js`; expect PASS.
- [ ] **Step 5: Commit** the changed files by name / `docs: describe the automated release flow and the pull request title rule`.

### Task 10: Dry run and the settings list

**Files:** none in the repository unless the dry run shows a defect (then fix the config and re-run Task 4's test). Output goes to the scratch directory and the PR body.

**Interfaces:** none.

- [ ] **Step 1: Create the dry-run branch.** From the feature branch push a throwaway branch `dryrun/release-please-249` that adds one empty commit `feat: dry run of the release preparation`, with the pinned `git push` (never force, never the feature branch).
- [ ] **Step 2: Run the dry run.** `npx --yes release-please release-pr --dry-run --repo-url=strvmarv/total-recall --target-branch=dryrun/release-please-249 --config-file=release-please-config.json --manifest-file=.release-please-manifest.json --token=<the strvmarv gh token>` (confirm the flags in release-please's `docs/cli.md`; `--dry-run` writes nothing). Expect a release PR for `4.14.0` titled `chore: release 4.14.0` that changes `package.json`, `package-lock.json`, the four `plugin.json`, `hermes-plugin/plugin.yaml`, `.release-please-manifest.json` and `CHANGELOG.md`. Check: each file's new version is `4.14.0` and `sync-version.js --check --expect 4.14.0` passes on those contents; the changelog entry has one `### Added` heading and no duplicate `### Changed` heading (if it does, keep only `refactor` visible under Changed, and say so in the PR); the heading shape matches Task 8; whether a `feat!:` commit adds a BREAKING CHANGES section (repeat with `feat!:` on a second throwaway commit and record it).
- [ ] **Step 3: Record** the output in the scratch directory for the PR body. List the throwaway branch in the PR body for the maintainer to delete (do not delete it).
- [ ] **Step 4: Write the settings list** for the PR body, in apply order: (1) environments `release-pr` and `release`, each with the `RELEASE_PLEASE_TOKEN` environment secret and deployments limited to `main`, then remove the repository-level secret; (2) squash commit title `PR_TITLE`, message `BLANK`; (3) after this PR merges: squash only in the `default` ruleset and add the check `PR title`.
- [ ] **Step 5: Commit** only if a config fix was needed, by name / `ci: fix the release-please configuration found by the dry run`.

## Coverage of the ticket

PR-title rule and squash message: Tasks 1, 5, 10. Version, changelog, tag, notes: Tasks 2, 3, 4, 8. Release starts from the tag, `release.yml` unchanged: Task 7. Failing check or CI means no tag, repeat runs, parallel releases, forced version: Tasks 6 and 7. Admin token and fork safety: Tasks 5, 6, 7. Manual fallback and the manifest: Tasks 3 and 9. CHANGELOG shape: Task 8. Dry run and the settings list: Task 10. Tests and docs: every task and Task 9.

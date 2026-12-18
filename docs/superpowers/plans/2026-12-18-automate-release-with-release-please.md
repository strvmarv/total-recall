# Automate releases with release-please Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `feat:`/`fix:` merge to `main` ends in a published release with no human step, by release-please (release-PR mode) plus our own tag and finish jobs, with `release.yml` untouched.

**Architecture:** Five small zero-dependency Node scripts hold every decision that can be tested (PR-title rule, tag message from the CHANGELOG, token check, forced version, pending-release selection); three workflows only call them and talk to GitHub. `sync-version.js` gains the release-please manifest as an eighth version file so a hand release stays consistent.

**Tech Stack:** Node 20 ESM with `node:test`, GitHub Actions, `gh` CLI, release-please-action v4. Forced versions use a `Release-As:` commit footer (see Deviations): the action ignores its `release-as` input in manifest mode and reads its config from `main` through the GitHub API, which was checked in the action's `src/index.ts` (`loadOrBuildManifest`).

**Spec:** `docs/superpowers/specs/2026-12-18-automate-release-with-release-please-design.md` (read-only; never edit it). Issue #249.

## Global Constraints

- Touch only `scripts/`, `.github/workflows/`, root JSON config, `CHANGELOG.md`, markdown docs, `skills/develop/`. Never `src/` or `tests/`.
- Zero dependencies; ESM; scripts export pure functions plus `main(argv, env)` returning `{code, out, err}`, and run as a CLI only when executed (copy the `isMainModule` guard of `scripts/release-notes.js`). Diagnostics are `::error::` annotations on stdout, as in `release-notes.js`.
- Untrusted text (PR titles, changelog bullets, commit subjects) reaches a shell only through files or `env`, never an interpolated `${{ }}` in a `run:` block. No `--admin` anywhere. No `pull_request` workflow checks out or runs PR code for the title check.
- `RELEASE_PLEASE_TOKEN` appears only under the environments `release-pr` (release-please.yml) and `release` (release-tag.yml), only as step-level `GH_TOKEN`, the checkout `token:` or the release-please action's `token:` input, never echoed.
- `release.yml`, `release-notes.js`, `dotnet-ci.yml` are unchanged (byte for byte).
- Tag message shape: first line `total-recall v<version>`, one summary paragraph of at most 200 characters, then plain-word headings `Added`, `Changed`, `Fixed` (never `#` headings) with `- ` bullets; no line starts with `#`.
- Version-file list after Task 3: `package.json`, `package-lock.json` (two fields), the four `plugin.json`, `hermes-plugin/plugin.yaml`, `.release-please-manifest.json` (field `.`): eight files, nine fields.
- Commits: named files only (`git add <paths>`), conventional-style subject, **no `Co-Authored-By` or any AI attribution**.
- Each new `*.test.js` is added to `SHIM_TEST_TARGETS` in `scripts/run-shim-tests.js` in the task that creates it.

## Deviations from the spec (the spec stays untouched; these go in the PR notes)

- **Forced versions use a `Release-As:` footer, not a generated config or the action's input.** The action's `release-as` input is read only when its `release-type` input is set (no manifest, no extra-files), and in manifest mode the config file is fetched from `main` through the API, so a runner-local config is never seen. A `workflow_dispatch` with a version therefore pushes one empty commit `chore: release <v>` with the footer `Release-As: <v>` to `main` (the admin token bypasses the `default` ruleset, as the release PR's merge does) and the push event opens the release PR at that version. The commit stays in history until the release, so every later run keeps the version, no `release-as` label or carry-forward script is needed, and a dropped dispatch cannot lose the version. The spec's deferred "dropped dispatch" risk disappears; the spec's label handling in `finish` is not built.
- **`pr-title.yml` uses `pull_request_target`** (the spec says `pull_request`) so the check script always comes from `main` and a pull request cannot weaken it; it checks out no pull request code.

## Review Focus

- A GitHub-generated title `Revert "feat: x"`, or a Dependabot title `Bump x from 1 to 2`, is rejected with a message that names the accepted forms (Task 1).
- A CHANGELOG with no section for the version, or an empty one, makes the tag message fail with exit 1 rather than producing an empty tag (Task 2).
- A bullet or subject holding `<https://x>`, markdown links, control characters, or a leading `#` cannot put a `#`-line, a link or a control character in the summary (Task 2).
- One very long subject, or a hundred subjects, still gives a summary of at most 200 characters ending in a full stop (Task 2).
- Two merged release PRs both labelled `autorelease: pending`, or a title whose version is not a valid version, make the pending selection fail rather than guess (Task 7); an invalid forced version never becomes a commit on `main` (Task 6).

## File map

Create: `scripts/check-pr-title.js`, `scripts/release-tag-message.js`, `scripts/check-release-token.js`, `scripts/release-as-message.js`, `scripts/release-pending.js` (each with a `.test.js`), `scripts/release-please-config.test.js`, `scripts/release-automation.test.js`, `.github/workflows/pr-title.yml`, `.github/workflows/release-please.yml`, `.github/workflows/release-tag.yml`, `release-please-config.json`, `.release-please-manifest.json`.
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
- [ ] **Step 3: Implement** the four functions and `main` in `scripts/release-tag-message.js`. Summary budget: choose the largest `k` such that `items[0..k].join('; ') + (k < n ? ' (+' + (n-k) + ' more)' : '') + '.'` is at most 200 characters, at least one item (cut one oversized item at a word with `sanitizeSummary`); run `sanitizeSummary` on each subject first and strip leading `#` characters and leading bullet markers (`-`, `*`, `+`) so no summary line can be read as a heading or a bullet by `parseTagMessage`. A bullet's continuation lines (indented lines under it) are joined to its first line with one space before `subjectOf` and before it is written as a tag-message bullet, so every tag-message bullet is one line. Add the test file to `SHIM_TEST_TARGETS`.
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

### Task 6: The release-please workflow (token check, Release-As message, `release-please.yml`)

**Files:** Create `scripts/check-release-token.js` and `.test.js`, `scripts/release-as-message.js` and `.test.js`, `.github/workflows/release-please.yml`; modify `scripts/release-automation.test.js`, `scripts/run-shim-tests.js`.

**Interfaces:**
- Produces: `checkToken({run}): {ok: boolean, login: string|null, message: string}` where `run(args: string[]): {status, stdout}` is the injected `gh` runner; it calls `gh api user --jq .login` and `gh api repos/<GITHUB_REPOSITORY> --jq .permissions.admin`, ok only for admin `true`; `main(argv, env)` prints the login (never the token) and exits 0, or 1 with an `::error::` saying the credential is not an admin of the repository.
- Produces: `releaseAsMessage(version: unknown): string` returning `chore: release <version>\n\nRelease-As: <version>\n` after `isValidVersion` from `./sync-version.js` accepts it (and it is a string without whitespace), else throws `Error('not a valid version')` without echoing the input; `main(argv, env)` reads `env.INPUT_RELEASE_AS`, takes `--out <file>`, writes the message there, exit 1 with `::error::` on a throw, 2 on a missing `--out`.

- [ ] **Step 1: Verify the premise** (no code): read `https://raw.githubusercontent.com/googleapis/release-please-action/v4/src/index.ts` and release-please's documentation of `Release-As`; record in the scratch directory that the input is ignored in manifest mode, that the config is read from `main`, and that a `Release-As:` footer on any commit forces the version. Task 10's dry run proves the footer on the real config; if it does not, stop and report under blocker rules rather than guess.
- [ ] **Step 2: Write the failing tests.** Token: admin gives ok and the login; non-admin, a `gh` failure and an empty login give `ok: false`; with a fake token in env the token string never appears in `out` or `err`. Message: `4.14.0` and `4.14.0-beta.1` give the exact two-line-plus-footer text; `latest`, `4.14`, `x`, `4.14.0 `, `4.14.0\nRelease-As: 9.9.9`, `''` and a number throw, and the thrown message and `main`'s output never contain the input; `main` writes the file for a valid input and exits 1 without writing for an invalid one. Workflow (in `release-automation.test.js`): triggers `push` to `main` and `workflow_dispatch` with a `release-as` string input (not required); `concurrency` group `release-please` with `cancel-in-progress: false`; top-level permissions `contents: read` only; two jobs, both with `environment: release-pr`: `force` runs only for a dispatch with a non-empty input, `prepare` runs for a push or for a dispatch with an empty input; `force` steps in order: token check, `node scripts/release-as-message.js`, checkout of `main` with the token, `git commit --allow-empty -F`, `git push origin HEAD:main` with no `--force`; `prepare` steps in order: token check, `googleapis/release-please-action@v4` with `config-file`, `manifest-file` and `token:`, then, only when the action output `prs_created` is `'true'`, `gh pr merge <number> --auto --squash`; no `--admin` anywhere; the token only as `GH_TOKEN`, `token:` inputs; no `${{` inside any `run:` block (the input goes through `env`); mutation tests: adding `--admin`, dropping an `environment`, and putting `${{ inputs.release-as }}` in a `run:` are each caught.
- [ ] **Step 3: Run** the three test files; expect FAIL.
- [ ] **Step 4: Implement** both scripts (CLI guard as in `release-notes.js`) and the workflow (checkout `actions/checkout@v5`, `actions/setup-node@v5` Node 20 in each job that runs a script; the PR number for auto-merge parsed from the action's `pr` output with `jq -r .number` in a step whose input arrives through `env`). Add the two test files to `SHIM_TEST_TARGETS`.
- [ ] **Step 5: Run** the tests; expect PASS.
- [ ] **Step 6: Commit** the new and changed files by name / `ci: open and merge the release pull request with release-please`.

### Task 7: The tag and finish workflow (pending selection, `release-tag.yml`)

**Files:** Create `scripts/release-pending.js` and `.test.js`, `.github/workflows/release-tag.yml`; modify `scripts/release-automation.test.js`, `scripts/run-shim-tests.js`.

**Interfaces:**
- Consumes: `isValidVersion` from `./sync-version.js`.
- Produces: `selectPending(prs): {found: false} | {found: true, number, version, sha}` where `prs` is the `gh pr list --state merged --label "autorelease: pending" --base main --json number,title,headRefName,baseRefName,mergeCommit` array; it keeps PRs with `baseRefName === 'main'`, a `headRefName` starting `release-please--branches--main` and a title `chore: release <version>` whose version passes `isValidVersion`; none gives `{found:false}`; more than one, a kept-by-branch PR whose title is not that form, or a missing `mergeCommit.oid` throws an `Error` naming the PR number and never the title; `main(argv, env)` takes `--prs <file>`, prints `found=`, `number=`, `version=`, `sha=` lines for `$GITHUB_OUTPUT`, exit 1 on a throw.

- [ ] **Step 1: Write the failing tests.** `selectPending`: one matching PR gives its fields; zero, a PR on another base, another head branch, or a plain-sentence title on a non-release branch give `found:false`; two matching PRs throw; a release-branch PR titled `chore: release 4.14` throws, and the message holds the number and not the title; `main` prints the four lines. Workflow tests: triggers `workflow_run` of `.NET CI` and of `Release` (types `completed`) plus `workflow_dispatch`; one `concurrency` group `release-tag`, not cancelling; the `pending` job has no `environment`, no secret, `GITHUB_TOKEN` read-only, and an `if` holding all of: conclusion `success`, `workflow_run.event == 'push'`, `head_repository.full_name == github.repository`, and either `.NET CI` with `head_branch == 'main'` or `Release` with `startsWith(head_branch, 'v')`, or `workflow_dispatch`; `tag` and `finish` declare `environment: release` and `needs: pending` with `needs.pending.outputs.found == 'true'` in their `if`; `finish` also has `needs: tag` and `if: always() && needs.pending.outputs.found == 'true'`, so it runs when `tag` skipped its work (criterion 12); no `${{` inside any `run:` block (event fields and secrets only in `env:`, `token:`, `if:`); no `--admin`; `tag` steps in order: token check, `.NET CI` success lookup for the merge sha (none: end the job quietly and successfully), `git merge-base --is-ancestor <sha> origin/main` (failure fails the job), `node scripts/sync-version.js --check --expect "$VERSION"` on the checked-out merge commit, the existing-tag step (tag exists and `git rev-parse "v$VERSION^{commit}"` equals the sha: set `skip=true` and later steps carry `if: steps.exists.outputs.skip != 'true'`; tag exists at any other commit: fail with an `::error::`), `node scripts/release-tag-message.js`, `git tag -a` with `--cleanup=whitespace -F`, `node scripts/release-notes.js` with `--check` **before** `git push`, then the push of that one tag; `finish` steps in order: token check, a `Release` run success lookup for the tag's commit (none: end quietly), remove `autorelease: pending` and add `autorelease: tagged` (`gh label create ... || true` first), then `gh workflow run release-please.yml --ref main` as the last step; mutation tests: removing the `workflow_run.event == 'push'` guard, moving the push before the notes check, dropping `always()` from `finish`, and dropping the ancestor step are each caught.
- [ ] **Step 2: Run** `node --test scripts/release-pending.test.js scripts/release-automation.test.js`; expect FAIL.
- [ ] **Step 3: Implement** the script and the workflow with the jobs `pending` (default-ref checkout, `gh pr list ... > file`, the script into job outputs), `tag` (checkout of the merge sha with `fetch-depth: 0` and `token`, `git fetch --force --tags origin main`, the ordered steps; git identity through `-c user.name='total-recall release' -c user.email='release@users.noreply.github.com'`) and `finish`. Add the two test files to `SHIM_TEST_TARGETS`.
- [ ] **Step 4: Run** the tests plus `node --test scripts/release-workflow.test.js`; expect PASS. `release.yml` is not touched: the PR body shows `git diff --exit-code origin/main -- .github/workflows/release.yml` exiting 0 (Task 10).
- [ ] **Step 5: Commit** by name / `ci: tag the release commit and finish the release once it is published`.

### Task 8: Rewrite the CHANGELOG headings

**Files:** Modify `CHANGELOG.md`. A throwaway script outside the repo (in the scratch directory), not committed.

**Interfaces:**
- Consumes: `git tag` (local tags exist for every release that has one).
- Produces: every `## ` release heading in the form `## [<version>](https://github.com/strvmarv/total-recall/compare/v<previous>...v<version>) (<date>)`, `previous` being the next older heading in the file; a heading whose own tag `v<version>` or whose previous tag does not exist exactly (`git rev-parse -q --verify refs/tags/v<x>`) becomes `## <version> (<date>)`; headings already in release-please shape (0.1.1 to 0.5.9) are left as they are; in those entries the section titles `### Features` and `### Bug Fixes` become `### Added` and `### Fixed`. Nothing else changes.

- [ ] **Step 1: Write the verification script first** (scratch directory): it reads `git show HEAD:CHANGELOG.md` and the working file, and asserts (a) the line counts are equal, (b) every differing line is a `## ` release heading or one of the two section titles in the 0.1.1 to 0.5.9 block, (c) every release heading matches `^## (\[[^\]]+\]\(https://github\.com/strvmarv/total-recall/compare/[^)]+\.\.\.[^)]+\) |[0-9][^ ]* )\(\d{4}-\d{2}-\d{2}\)$` (a base or head that is a bare tag such as `0.5.1` or a sha is accepted, because the headings of 0.5.1, 0.5.2 and 0.1.1 are left as they are), (d) the number of headings is unchanged (125), (e) every changed heading keeps its version and date.
- [ ] **Step 2: Run it before rewriting**; expect FAIL (headings not converted).
- [ ] **Step 3: Write and run the rewrite script**, then the verification script; expect PASS and keep its output for the PR body. Review `git diff --stat CHANGELOG.md` and spot-check `4.13.0`, `0.6.8`, `0.6.8-beta.6` and `0.5.2`.
- [ ] **Step 4: Run** `node --test scripts/release-notes.test.js` (it reads the real `CHANGELOG.md` for `#91`, `#99` and the host-id list), `node scripts/sync-version.js --check` and `node --test scripts/release-tag-message.test.js scripts/release-please-config.test.js`; expect PASS.
- [ ] **Step 5: Commit** `git add CHANGELOG.md` / `docs: give every changelog heading the release-please shape`.

### Task 9: Documentation and the PR-title rule in the develop skill

**Files:** Modify `AGENTS.md`, `CONTRIBUTING.md`, `docs/develop.md`, `skills/develop/deliver.md`, and any other file a search for `release:` commit style, `seven files` and `Seven-file` finds outside `CHANGELOG.md` history and `docs/superpowers/`.

**Interfaces:** none (prose).

- [ ] **Step 1: Write a failing check** in `scripts/release-automation.test.js`: `AGENTS.md` and `CONTRIBUTING.md` no longer contain `Seven-file`, `seven files` or the commit style `` `release: v0.x.y; …` ``; `AGENTS.md` names `scripts/check-pr-title.js`, `scripts/release-tag-message.js`, `release-please.yml`, `release-tag.yml` and `pr-title.yml`; `skills/develop/deliver.md` no longer says the PR title is "the issue's title as pinned by `bodyHash`" without a type, and says the Parent track spec PR is always `docs: <title>`. Run it; expect FAIL.
- [ ] **Step 2: Update AGENTS.md**: the Release flow section, which keeps the terms `release-notes.json`, `release-notes.js`, `--check`, `summary paragraph`, `annotated`, `-F` and `--cleanup=whitespace` that `scripts/release-notes.test.js` requires there (the manual fallback keeps them) (the automated pipeline, the manual fallback exactly as the spec's Documentation section says: `sync-version.js` now also writes the manifest, close any open release PR, relabel a merged `autorelease: pending` release PR as `autorelease: tagged`), Version sync (eight files, who writes them), standing rule 3 and a new rule on conventional PR titles, the WHERE TO LOOK rows for the new scripts and workflows, the "Release notes" paragraph (the tag message is now generated), and the layer text that says the tag is pushed by hand.
- [ ] **Step 3: Update CONTRIBUTING.md** (PR requirements: the conventional title and the type to choose; the version-sync item: eight files) and `docs/develop.md` / `skills/develop/deliver.md` (Finish step 4 and Parent track step 2: the PR title is `<type>: <issue title>` with the type from the issue's labels, `bug` giving `fix`, `enhancement` giving `feat`, `documentation` giving `docs`, `dependencies` giving `chore`, and `chore` when none matches; the report tells the person to check the type before merging). The Parent track's spec PR is always `docs: <issue title>`, since it ships nothing and must not open a release.
- [ ] **Step 4: Run** `node --test scripts/release-automation.test.js scripts/release-notes.test.js scripts/host-docs.test.js` and `npm run test:shim`; expect PASS.
- [ ] **Step 5: Commit** the changed files by name / `docs: describe the automated release flow and the pull request title rule`.

### Task 10: Dry run and the settings list

**Files:** none in the repository unless the dry run shows a defect (then fix the config and re-run Task 4's test). Output goes to the scratch directory and the PR body.

**Interfaces:** none.

- [ ] **Step 1: Create the dry-run branch.** From the feature branch push a throwaway branch `dryrun/release-please-249` that adds one empty commit `feat: dry run of the release preparation`, with the pinned `git push` (never force, never the feature branch).
- [ ] **Step 2: Run the dry run.** `npx --yes release-please release-pr --dry-run --repo-url=strvmarv/total-recall --target-branch=dryrun/release-please-249 --config-file=release-please-config.json --manifest-file=.release-please-manifest.json --token` (confirm the flags and any environment-variable form of the token in release-please's `docs/cli.md`; `--dry-run` writes nothing; the token comes from the pinned `gh auth token --user strvmarv` into a shell variable inside one command, is never echoed, and is not the automation's secret). Expect a release PR for `4.14.0` titled `chore: release 4.14.0` that changes `package.json`, `package-lock.json`, the four `plugin.json`, `hermes-plugin/plugin.yaml`, `.release-please-manifest.json` and `CHANGELOG.md`. Check: each file's new version is `4.14.0` and `sync-version.js --check --expect 4.14.0` passes on those contents; the changelog entry has one `### Added` heading and no duplicate `### Changed` heading (if it does, keep only `refactor` visible under Changed, and say so in the PR); the heading shape matches Task 8; whether a `feat!:` commit adds a BREAKING CHANGES section and gives a major version, that a `fix:` alone gives a patch, that a branch with only `docs:`, `test:`, `ci:`, `build:` and `chore:` commits opens no release PR (criteria 2 and 3), and that a throwaway commit `chore: release 4.15.0-beta.1` with the footer `Release-As: 4.15.0-beta.1` makes the PR propose exactly that version (the premise of Task 6). Use further throwaway branches `dryrun/release-please-249-<case>`; record each output.
- [ ] **Step 3: Record** the output in the scratch directory for the PR body, together with: the commits since v4.13.0 on `origin/main` whose titles fail `checkPrTitle` (`git log --format='%h %s' v4.13.0..origin/main`; `84c24db` and `e368d13` are known) and the statement that they are not counted; the PAT check (`gh api user --jq .login` and the repository `permissions` for the token's account, through the pinned form; the secret's value and scopes are unreadable, so say that they can only be confirmed by the first run of the token check step); and the result of `git diff --exit-code origin/main -- .github/workflows/release.yml`. List the throwaway branch in the PR body for the maintainer to delete (do not delete it).
- [ ] **Step 4: Write the settings list** for the PR body, in apply order: (1) environments `release-pr` and `release`, each with the `RELEASE_PLEASE_TOKEN` environment secret and deployments limited to `main`, then remove the repository-level secret; (2) squash commit title `PR_TITLE`, message `BLANK`; (3) after this PR merges: squash only in the `default` ruleset and add the check `PR title`. Each line of the list ends with "applied by: <name>, <date>" left for the maintainer to fill in, and the list says the forced-version dispatch pushes one empty commit to `main` through the `default` ruleset's admin bypass. The first-release checklist of the spec's Rollout section is copied into the PR body.
- [ ] **Step 5: Commit** only if a config fix was needed, by name / `ci: fix the release-please configuration found by the dry run`.

## Coverage of the ticket

PR-title rule and squash message: Tasks 1, 5, 10. Version, changelog, tag, notes: Tasks 2, 3, 4, 8. Release starts from the tag, `release.yml` unchanged: Task 7. Failing check or CI means no tag, repeat runs, parallel releases, forced version: Tasks 6 and 7. Admin token and fork safety: Tasks 5, 6, 7. Manual fallback and the manifest: Tasks 3 and 9. CHANGELOG shape: Task 8. Dry run and the settings list: Task 10. Tests and docs: every task and Task 9.

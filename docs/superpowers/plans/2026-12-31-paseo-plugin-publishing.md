# Publishing the Paseo plugin Implementation Plan

> **Superseded in part (2027-01-01):** Tasks 2 to 4 built a separate npm package, which was then dropped for bundling
> the plugin in the main package. See the spec.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make `@strvmarv/paseo-total-recall` publishable and have the release workflow publish it with total-recall.

**Architecture:** `paseo/` becomes a public npm package with its own listing page. Its version joins the version files,
and `release.yml` publishes it right after the main package. No change to the plugin's code.

**Tech Stack:** npm trusted publishing, GitHub Actions, release-please, `node --test`.

**Spec:** `docs/superpowers/specs/2026-12-31-paseo-plugin-publishing-design.md`

## Global Constraints

- Package `@strvmarv/paseo-total-recall`, plugin ID `total-recall`, same version as total-recall.
- `requirements.paseo` stays `>=0.22.4`. No runtime `dependencies`, no `build` command.
- `OVERVIEW.md` must not contain `paseo plugin add`, `npm install` or `npm i`.
- Nothing is pushed, published, opened or submitted without the owner's word.
- No co-author or other trailers in commit messages. New test files go in `SHIM_TEST_TARGETS`.
- Screenshots show throwaway sample data only: no real memory text, path or repository.

## Review Focus

- A release job re-run after a partial publish: it finishes, and does not stop at "already published".
- A prerelease version: the plugin goes out under the same dist-tag as the main package, never `latest`.
- A local file that should not ship (a test, a fixture, `node_modules`, the lockfile): it is not in the tarball.
- A new file the entries import from outside `files`: a test fails, not a user's install.
- A release-please version bump: all three fields in `paseo/` move with the rest, so `sync-version.js --check` passes.

---

### Task 1: Bring `main` into the branch

**Files:**
- Modify (conflicts): `PRIVACY.md`, `docs/panel.md`

- [ ] **Step 1:** `git fetch origin main && git merge origin/main`. Keep both sides' meaning in the two conflicts: main's
  text about `sync init` and `join`, the branch's text about the Paseo plugin.
- [ ] **Step 2:** `node scripts/sync-paseo-logic.js --check`. If it reports a difference, run it without `--check`.
- [ ] **Step 3:** Run `npm run test:shim`, then in `paseo/` `npm run typecheck`, then
  `dotnet test src/TotalRecall.sln --filter "Category!=Integration"` with `TR_GITSYNC_TESTS=1`.
  Expected: all pass.
- [ ] **Step 4:** Commit the merge (`git commit --no-edit`).

### Task 2: A publishable package

**Files:**
- Modify: `paseo/package.json`, `paseo/package-lock.json`, `scripts/run-shim-tests.js`
- Create: `paseo/LICENSE` (copy of `LICENSE`), `paseo/OVERVIEW.md`, `scripts/paseo-package.test.js`

**Interfaces:**
- Produces: `scripts/paseo-package.test.js`, which Task 6 extends with the `media` check.

- [ ] **Step 1: Write the failing tests** in `scripts/paseo-package.test.js`, reading `paseo/` with `fs`, plus
  `npm pack --dry-run --ignore-scripts --json` run in `paseo/` (skip that one test when `npm` is not found):

```js
test('the package is public and names its source', () => {
  assert.equal(pkg.private, undefined);
  assert.equal(pkg.publishConfig.access, 'public');
  assert.equal(pkg.license, root.license);
  assert.equal(pkg.repository.url, root.repository.url);
  assert.equal(pkg.repository.directory, 'paseo');
  assert.ok(pkg.description);
  assert.equal(pkg.dependencies, undefined);
});
test('LICENSE is the repository licence', () => assert.equal(read('paseo/LICENSE'), read('LICENSE')));
test('the overview holds no install command', () =>
  assert.doesNotMatch(read('paseo/OVERVIEW.md'), /paseo plugin add|npm install|npm i\b/));
test('the packed files are the plugin and nothing else', () => {
  for (const f of ['paseo-plugin.json', 'index.client.tsx', 'index.server.ts', 'OVERVIEW.md', 'README.md', 'LICENSE']) assert.ok(files.includes(f), f);
  assert.deepEqual(files.filter((f) => /\.test\.js$|fixtures\/|node_modules|package-lock|tsconfig/.test(f)), []);
});
test('every relative import of a packed module is packed', ...);  // follow `from './…'` in packed .ts, .tsx and .js files
```

  Register the file in `SHIM_TEST_TARGETS`, with a test that says so, as the other script tests do.
- [ ] **Step 2:** `node --test scripts/paseo-package.test.js`. Expected: FAIL (private, no OVERVIEW, tests packed).
- [ ] **Step 3:** Make `paseo/package.json` pass: add `description` (the manifest's), `license`, `repository`,
  `publishConfig`; drop `private`; in `files` add `OVERVIEW.md`, `assets/`, `!**/*.test.js`, `!server/fixtures/`.
  `npm install --package-lock-only` in `paseo/`.
- [ ] **Step 4:** Write `paseo/OVERVIEW.md` in the order Paseo asks: what it does; how it works (the daemon side runs the
  installed total-recall, no server, no download); setup (total-recall on the daemon machine, Paseo 0.22.4 or newer,
  `git` and `gh` for `Work`, the two folder settings, checked with Claude agents on Linux only); then data: what it
  reads, what `Edit`, `Pin`, `Forget`, `Sync now` and the answers write, the repository name sent to github.com by
  `Work`, a remote embedder, and memory text travelling over Paseo's connection to the owner's devices. Link the README
  for commands. Take the facts from `paseo/README.md` and `PRIVACY.md`; claim nothing they do not.
- [ ] **Step 5:** Run the test again. Expected: PASS. Commit `build: make the Paseo plugin package publishable`.

### Task 3: One version

**Files:**
- Modify: `scripts/sync-version.js`, `release-please-config.json`, `paseo/package.json`, `paseo/package-lock.json`
- Test: `scripts/sync-version.test.js`, `scripts/release-please-config.test.js`

- [ ] **Step 1: Failing tests:** `VERSION_FILES` holds `paseo/package.json` (`version`) and `paseo/package-lock.json`
  (`version` and `packages[""].version`); `release-please-config.json` has `extra-files` entries
  `{type:"json", path:"paseo/package.json", jsonpath:"$.version"}` and two for the lockfile (`$.version`,
  `$.packages[''].version`). Extend the existing fixtures to the new files.
- [ ] **Step 2:** Run both test files. Expected: FAIL.
- [ ] **Step 3:** Add the entries (the existing `jsonField` readers fit), then `node scripts/sync-version.js 4.33.0`
  (the version `main` has after Task 1; use whatever it is).
- [ ] **Step 4:** Both test files and `node scripts/sync-version.js --check`. Expected: PASS. Commit
  `build: version the Paseo plugin with total-recall`.

### Task 4: Publish from the release workflow

**Files:**
- Modify: `.github/workflows/release.yml`
- Test: `scripts/release-workflow.test.js`

- [ ] **Step 1: Failing tests** in the file's style (a check function of the text, run on the real file and on a copy
  with one defect):
  - a step `npm publish the Paseo plugin` with `working-directory: paseo`, after `npm publish` and before
    `Attest release assets`, running `npm publish --provenance`, with the `--tag "$PRERELEASE_TAG"` branch;
  - no `if:` and no `continue-on-error:` on it;
  - both publish steps run `npm view "<name>@$VERSION" version` and skip publishing when it answers.
- [ ] **Step 2:** `node --test scripts/release-workflow.test.js`. Expected: FAIL.
- [ ] **Step 3:** Add the step and the skip. The skip:

```sh
if [ "$(npm view "@strvmarv/total-recall@$VERSION" version 2>/dev/null)" = "$VERSION" ]; then
  echo "@strvmarv/total-recall@$VERSION is already on npm"
  exit 0
fi
```

  The plugin step reads `VERSION` from its own `package.json`, which Task 3 keeps equal.
- [ ] **Step 4:** Run the test and `npm run test:shim`. Expected: PASS. Commit
  `ci: publish the Paseo plugin with each release`.

### Task 5: Docs

**Files:**
- Modify: `paseo/README.md`, `README.md`, `docs/panel.md`, `PRIVACY.md`, `AGENTS.md`

- [ ] **Step 1:** `paseo/README.md`: drop "It is not published yet"; `Install` becomes
  `paseo plugin install npm:@strvmarv/paseo-total-recall` (and `paseo plugin update total-recall`), with the folder
  install under a `From a checkout` note. The registry command is added only once the listing exists. Links to files
  outside `paseo/` become `https://github.com/strvmarv/total-recall/blob/main/…` URLs, since npm ships `paseo/` alone.
- [ ] **Step 2:** `README.md` and `docs/panel.md`: one line each pointing to the plugin's page.
- [ ] **Step 3:** `PRIVACY.md`: the plugin sends nothing itself apart from what item 7 says, and memory text shown in
  the panel travels over Paseo's connection to each device the owner uses, where it is not already said.
- [ ] **Step 4:** `AGENTS.md`: the layer diagram and Paseo rows drop "not published"; the version-sync section lists the
  new files and their count; the release flow names the second publish step and the skip.
- [ ] **Step 5:** `npm run test:shim` (the docs checks). Expected: PASS. Commit
  `docs: the Paseo plugin is published on npm`.

### Task 6: Screenshots (needs the owner)

**Files:**
- Create: `paseo/assets/agent.png`, `paseo/assets/memory.png`
- Modify: `paseo/paseo-plugin.json`, `scripts/paseo-package.test.js`

- [ ] **Step 1: Failing test:** `media` is a non-empty list, each entry a `.png` that exists, is under `assets/` and is
  among the packed files. Expected: FAIL.
- [ ] **Step 2:** Ask the owner for two screenshots, in English, with the plugin's data folder set to the throwaway one.
  Look at each before adding it: no real memory text, path or repository. The `Agent` view names the data folder, so
  crop or retake if it shows a home path.
- [ ] **Step 3:** Add them and `"media": ["assets/agent.png", "assets/memory.png"]`; `paseo plugin reload total-recall`
  must still say `running`. Run the test: PASS. Commit `docs: screenshots for the Paseo plugin listing`.

## After the build (the owner's steps, not tasks)

1. Publish the `0.0.0` placeholder from an empty folder and add the trusted publisher.
2. Say when to push and open the one `feat:` pull request; say when to merge it.
3. After the release: install from npm, then approve the registry submission text.

# Panel Version Footer Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Show the installed plugin's version at the bottom of the panel sidebar.

**Architecture:** The mod reads `.claude-plugin/plugin.json` once at `session.start`, keeps the version in a module variable, and passes it to `drawSidebar`, which draws it as the last row. A second task moves that row to the bottom of the pane, which only a live check can prove.

**Tech Stack:** Claude Code mod API (`hooks/panel/*.tsx`), plain ESM logic (`logic.js`), `node --test`, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-25-panel-version-footer-design.md`

## Global Constraints

- Text is exactly `v<version>`, dim, right-aligned.
- Drawn on the sidebar's `Overview` (or the only view). Not in the line bar, the first-time card, the `widget` seat, or `Memory`, `Search`, `Stats`, `Sync`.
- No manifest, or no short well-formed version, draws no footer. A prerelease is shown as written.
- It needs no engine. The `↑ <version> is available` row is unchanged.
- Layout props newer than the oldest mod build are gated as `canScroll` gates the others.
- Commits carry no `Co-Authored-By` trailer.

## Review Focus

- Manifest missing, unreadable or not JSON: the sidebar draws as today, with no footer and no error shown (Task 1).
- `version` not a string, too long, or carrying control characters: no footer (Task 1).
- Engine not installed yet: the footer is there (Task 1).
- Short content in a tall pane, after Task 2: no scroll indicator appears that was not there before (Task 2, live).
- A very short pane or content that wraps the header: nothing is cut or overlapped; the footer is reached by scrolling (Task 2, live).

---

### Task 1: The footer, under the content

**Files:**
- Modify: `hooks/panel/logic.js` (beside `versionOf`), `hooks/panel/register.tsx` (`session.start`, the `drawSidebar` call), `hooks/panel/draw.tsx` (`drawSidebar`)
- Modify: `docs/panel.md` (the sidebar table), `AGENTS.md` (the panel mod row)
- Test: `hooks/panel/logic.test.js`, `hooks/panel/register.test.ts`

**Interfaces:**
- Produces: `versionFrom(text: string): string | null` in `logic.js`; `drawSidebar(table, model, press, isScrolling, views, version: string | null = null)`.

- [ ] **Step 1: Write the failing logic test** (add `versionFrom` to the import list)

```js
test('versionFrom takes a short well-formed version from the manifest', () => {
  assert.equal(versionFrom('{"name":"total-recall","version":"4.27.0"}'), '4.27.0');
  assert.equal(versionFrom('{"version":"4.28.0-beta.1"}'), '4.28.0-beta.1');
  for (const text of ['', 'not json', '[]', '{}', '{"version":4}', '{"version":"4.27"}',
    '{"version":"4.27.0\\n"}', `{"version":"1.0.0-${'a'.repeat(80)}"}`]) {
    assert.equal(versionFrom(text), null);
  }
});
```

- [ ] **Step 2: Run it** — `node --test hooks/panel/logic.test.js`. Expected: FAIL, `versionFrom` is not exported.
- [ ] **Step 3: Implement** `export function versionFrom(text)` with the existing `jsonObject` and `versionOf`. Run again. Expected: PASS.
- [ ] **Step 4: Write the failing mod tests.** Give `world` an option `manifest = '{"version":"4.27.0"}'` (`string | null`) answered by an `fs.read` hook for a path ending `/.claude-plugin/plugin.json` (`null` denies; check the event's shape in the mod API types). Tests, mounting `PANE`:
  - `the sidebar ends with the plugin version`: a `Text` `v4.27.0` is drawn.
  - `the version shows while the engine is missing`: same, with the engine not found.
  - `an unreadable manifest draws no version`: `manifest: null`, no `Text` matching `/^v\d/`, and `THIS SESSION` is drawn.
  - `the other views draw no version`: after pressing `view-now`, no `Text` matching `/^v\d/`.
- [ ] **Step 5: Run them** — `node scripts/panel-mod-copy.js "$SCRATCH/mod" && claude plugin test "$SCRATCH/mod"` (`$SCRATCH` is any empty directory outside the repo). Expected: the first two FAIL.
- [ ] **Step 6: Implement.** In `register.tsx`, a module variable `pluginVersion: string | null`, set in `session.start` in its own `try` with `versionFrom(await $.fs.read(`${$.plugin.root}/.claude-plugin/plugin.json`))`, errors to `logError`. Pass it to `drawSidebar`. In `draw.tsx`, draw it as the last child of the sections box, inside `inset`, only when not null: a row Box with `justifyContent="flex-end"` holding `<Text dimColor>{`v${version}`}</Text>`, with `marginTop={1}`.
- [ ] **Step 7: Run both suites** — `npm run test:shim` and the Step 5 commands on a fresh directory. Expected: PASS.
- [ ] **Step 8: Docs.** `docs/panel.md`: a `Version` row at the end of the sidebar table. `AGENTS.md`: one sentence on the footer in the panel mod row.
- [ ] **Step 9: Commit** — `git add hooks/panel docs/panel.md AGENTS.md && git commit -m "feat: show the plugin version in the panel sidebar"`

### Task 2: Sit at the bottom of the pane

**Files:**
- Modify: `hooks/panel/draw.tsx`, `hooks/panel/register.tsx` (pass `e.props.scroll.bodyRows`)
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: Task 1's footer. Replaces `version: string | null` with `footer: { version: string | null; rows: number }`.

The layout cannot be proven by the test kit. Note from the types: `overflowY: 'scroll'` is terminal only, and every Box around it ignores `height` and `minHeight`, so the terminal and the desktop may need different placements of the same row.

- [ ] **Step 1: Try the candidate.** A column holding the sections and the footer, with `minHeight={rows - headerRows}` and a `flexGrow={1}` spacer above the footer; inside the scroll box where there is one. `headerRows` is what the tabs and margin above it take. Gate on `isScrolling`.
- [ ] **Step 2: Check it live** in the terminal (fullscreen, 144+ columns) and the desktop app, with `claude --plugin-dir` on a copy with an engine published into its `binaries/`: short content (footer on the last row or within two of it, no scroll indicator), long content (footer follows the last command), a resized short pane.
- [ ] **Step 3: Where it fails, fall back** to Task 1's placement for that surface or build, and record which and why in the spec.
- [ ] **Step 4: Pin what was kept** in `register.test.ts`: `the version footer asks for the pane's rows` asserts the `minHeight` Box for `bodyRows: 30`, and its absence on version `2.1.326`. Skip if both surfaces fell back.
- [ ] **Step 5: Run both suites** as in Task 1. Expected: PASS.
- [ ] **Step 6: Commit** — `git commit -am "feat: keep the panel version at the bottom of the sidebar"`

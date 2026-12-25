# Panel Views and Usage Bars in the Terminal Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The terminal sidebar gets the `Now` and `Stats` views and the usage bars the desktop sidebar has.

**Architecture:** `hooks/panel/register.tsx` already draws both surfaces with one `drawSidebar`; the views and bars are built only when `isDesktop`. Widen that to the terminal and keep the thin-line style desktop-only. No new drawing code.

**Tech Stack:** Claude Code mod (TSX), `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-24-panel-terminal-views-design.md`

## Global Constraints

- The bars keep the version gate: Claude Code 2.1.355.
- The terminal keeps character rules and framed buttons. No thin lines there.
- `RUNNING`, the line bar and the `widget` seat do not change. A terminal alone reads no agents.
- One tab selection per session, shared by both apps.
- No layout assumes a width.
- No `Co-Authored-By` trailers in commits (AGENTS.md).
- Test command: `d=$(mktemp -d)/p && node scripts/panel-mod-copy.js "$d" && claude plugin test "$d"`
- Branch: `feat/panel-terminal-views`; the spec and this plan are its first commit.

## Review Focus

- Claude Code below 2.1.355 in a terminal: tabs, no bars, no empty pane (Task 1 and 2 tests).
- Resizing with a row open: tab and row are kept, rules follow the new width (Task 2).
- Both apps attached: a tab pressed in either switches both (Task 2).
- A `widget` seat while `Now` is selected: the bar's line, no buttons (Task 2).
- A terminal alone on `Now` reads the pinned list; on `Overview` it does not (Task 2).

---

### Task 1: Usage bars in the terminal

**Files:**
- Modify: `hooks/panel/register.tsx` (the `ui.render` Pane hook, about lines 1139-1270)
- Modify: `hooks/panel/draw.tsx` (`SidebarViews`)
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Produces: `views` in the Pane hook is built for `isTerminal || isDesktop`; `SidebarViews.isLined` is `isDesktop && isDrawingBars`; `views.bars` is filled when `isDrawingBars`. Task 2 relies on this.

Because `bars` lives in `SidebarViews`, this task builds `views` for the terminal, so the tabs appear with it. Task 2 proves and finishes them.

- [ ] **Step 1: Write the failing tests.** Replace `the terminal, the Now view and an older build have no bars` with:

```ts
test('the terminal Overview draws the bars with character rules; the Now view has none', async ($, on) => {
  const { the } = await withUsage($, on, usageReading(), BARS_BUILD, ['terminal', 'desktop'])
  const terminal = await $.ui.mount(PANE)
  expect(await barsOf(terminal)).toEqual(BARS)
  expect(await underLines(terminal)).toHaveLength(0)
  await presser(the, terminal)('view-now')

  expect(await barsOf(terminal)).toEqual([])
})

test('a terminal before 2.1.355 has the tabs and no bars', async ($, on) => {
  await withUsage($, on, usageReading(), '2.1.354', ['terminal'])
  const terminal = await $.ui.mount(PANE)

  expect(await barsOf(terminal)).toEqual([])
  expect(await buttonsOf(terminal)).toEqual(expect.arrayContaining(VIEWS))
})
```

`withUsage` draws `deskBand`; with `['terminal']` use `docked($, on, { version: '2.1.354', usage: usageReading() })` for the second test instead.

- [ ] **Step 2: Run the tests.** Expected: the two new tests FAIL (no bars, no tab buttons).
- [ ] **Step 3: Implement.** In the Pane hook change `if (isDesktop)` around `views` to `if (isTerminal || isDesktop)`; set `isLined: isDesktop && isDrawingBars` in both `views` and `style`; leave `running` and the `readIfUnread` call desktop-only. Update the comment above `views`, and rename `DESKTOP_COMMANDS` in `draw.tsx` to `VIEW_COMMANDS`.
- [ ] **Step 4: Run all tests.** Expected: the new tests PASS. The only failures are the older "terminal tree" tests that Task 2 rewrites.
- [ ] **Step 5: Commit** with Task 2, so no commit leaves failing tests.

### Task 2: Now and Stats in the terminal

**Files:**
- Modify: `hooks/panel/register.tsx`, `hooks/panel/now.ts` (comments; gates only if a test shows one)
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: Task 1's `views`.

- [ ] **Step 1: Rewrite the tests that pin the old terminal.**
  - `the desktop sidebar has the two views…`: the terminal's buttons equal `[...VIEWS, 'Show as bar', 'Hide panel']`, and its texts equal the desktop's apart from the rule lines.
  - Replace `the terminal tree is the same whatever the session recalled…` with `the terminal Now lists what was recalled and a row opens`: mount `PANE`, press `view-now`, press `ROW_A`, `expect(await textsOf(terminal)).toContain(FIRST)`.
  - Replace `the terminal tree is the same whatever Stats read…` with `the terminal Stats draws the figures and scans on a press`: same steps as the desktop Stats tests, on `PANE`.
  - Any other failure from Task 1's run that asserts the terminal's buttons `['Bar', 'Hide']`: update to the new list. A failure of another kind is a bug to fix, not a test to change.
- [ ] **Step 2: Add tests.**
  - `a tab pressed in the terminal switches the desktop too`: press `view-now` on `PANE`; `DESK_PANE` then has no `Show as bar` button.
  - `a resized terminal sidebar keeps its tab and open row`: open `ROW_A` on `PANE`, mount with `bodyColumns: 80`; `textsOf` contains `FIRST`, and any rule line is 80 columns or fewer and longer than at 32.
  - `a terminal alone reads the pinned list on Now, not on Overview`: no `memory_list` call before the press on `view-now`, one after.
  - `a minimized terminal pane on Now is the bar line`: `placement: 'widget'` has no buttons.
  - `a terminal can pin, unpin and forget from Now`: the desktop's act tests' steps on `PANE`, asserting the same server calls.
- [ ] **Step 3: Run; implement what fails.** Expected causes: a desktop-only assumption in the press or read path. `RUNNING` tests must pass unchanged.
- [ ] **Step 4: Run all tests** plus `npm run test:shim` and `claude plugin validate "$d"`. Expected: all PASS.
- [ ] **Step 5: Commit** `feat(panel): Now, Stats and usage bars in the terminal sidebar`.

### Task 3: Documentation and live check

**Files:**
- Modify: `docs/panel.md`, `AGENTS.md` (the "Panel mod for Claude Code" row), `hooks/panel/register.tsx` header comment if it says desktop only

- [ ] **Step 1:** Remove "terminal does not have it" statements for the views and bars (`docs/panel.md` around lines 60, 142, 175); keep them for `RUNNING`. Say the command buttons end `Overview` in the terminal too.
- [ ] **Step 2:** `npm run test:shim`. Expected: PASS.
- [ ] **Step 3: Commit** `docs(panel): the views and bars in the terminal`.
- [ ] **Step 4: Live check** in a fullscreen terminal with `claude --plugin-dir "$d"` (engine published into `binaries/`): at 110 and 144+ columns, switch tabs; open a memory, pin, unpin, forget a throwaway one; bars draw; drag the sidebar narrower and wider with a row open. Fix small layout problems, each with a test. This step needs a person at a terminal if it cannot be driven from here; report it as not done otherwise.

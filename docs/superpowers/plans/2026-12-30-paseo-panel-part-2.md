# Paseo panel Part 2: new look, Agent tab, composer pill

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The Paseo panel shows the focused agent's context, tasks and memory use as cards, and a pill above the composer opens it.

**Architecture:** The daemon side already folds an agent's timeline into one `session` object pushed over `session.watch`; this adds `tasks` and `context` to it. Pure models in `shared/view.js` decide what is drawn; `client/` only draws. No engine change.

**Tech Stack:** Paseo plugin API 0.22.4, React Native, zod; logic in plain `.js` tested with `node:test`.

**Spec:** `docs/superpowers/specs/2026-12-30-paseo-panel-redesign-design.md` (with `2026-12-28-paseo-plugin-design.md`)

## Global Constraints

- Work in this worktree; all paths are from the repository root.
- Modules under test are plain `.js` with type comments (CI's Node 20 cannot import TypeScript).
- `paseo/shared/panel/*` is generated: never edit it. Imports stay within `client/`, `server/`, `shared/`.
- Nothing the client imports may reach a `\p{...}` regular expression (see the header of `shared/view.js`).
- What is not known is left out, never shown as 0. No memory text in logs.
- Colours come from `theme.colors`, font sizes from `theme.fontSize`; icons are `<Icon name="…">` from `@getpaseo/plugin/client/ui`.
- Commits: conventional messages, no co-author trailers. Do not push.
- Checks after every task: `node --test paseo/**/*.test.js` (all pass) and `cd paseo && npm run typecheck` (no output errors).

## Review Focus

1. Usage without a maximum, with a maximum of 0, or with more used than the maximum: no context card for the first two, 100% for the third. (Task 3)
2. A failed, cancelled or unreadable task call: the list read before stays. (Task 1)
3. A task subject with line breaks or control characters: drawn as one plain line. (Task 3)
4. The agent cannot be refreshed, or answers after the panel closed: the session is still sent, context is absent, nothing is pushed after the end. (Task 2)
5. A tab whose saved view is the old `Overview`: opens on `Agent`. (Task 4, by hand)

## Known before starting

Claude agents on the development host have produced **no** `todo` timeline items: their tasks are
`mcp__plugin_total-recall_total-recall__task_create` / `task_update` calls. The tool-call path is the main one. Claude
Code's own `TaskCreate`, `TaskUpdate` and `TodoWrite` have not been seen in a Paseo timeline; treat their shape as
unverified.

---

### Task 1: Tasks in the fold

**Files:**
- Modify: `paseo/server/session-fold.js`, `paseo/shared/contracts.ts`
- Test: `paseo/server/session-fold.test.js`

**Interfaces:**
- Consumes: `tasksAfter(tasks, { tool, input, ran, isSubagent })`, `isTaskTool(tool)` from `../shared/panel/logic.js`
- Produces: `Session.tasks: { id: string; subject: string; status: "pending" | "in_progress" | "completed" }[]`; `Fold.tasks` (from tool calls) and `Fold.todo` (from `todo` items, or null)

- [ ] **Step 1: Write the failing tests** (use the file's `call`, `view` helpers)

```js
const listed = (...tasks) => ({ tasks: tasks.map(([id, subject, status]) => ({ id, subject, status })) });

test('tasks come from total-recall task calls, the latest answer winning', () => {
  const one = call('task_create', {}, listed(['1', 'a', 'pending']));
  const two = call('task_update', {}, listed(['1', 'a', 'completed'], ['2', 'b', 'in_progress']));
  assert.deepEqual(view(one, two).tasks, [
    { id: '1', subject: 'a', status: 'completed' }, { id: '2', subject: 'b', status: 'in_progress' },
  ]);
});

test('a failed or unreadable task call keeps the list', () => {
  const one = call('task_create', {}, listed(['1', 'a', 'pending']));
  const bad = call('task_list', {}, 'not json');
  const failed = call('task_update', {}, listed(), { status: 'failed' });
  assert.equal(view(one, bad, failed).tasks.length, 1);
});

test('todo items win over task calls, and the latest one counts', () => {
  const todo = (...items) => ({ type: 'todo', items });
  const result = view(
    call('task_create', {}, listed(['1', 'from a call', 'pending'])),
    todo({ text: 'old', completed: false }),
    todo({ text: 'x', completed: true }, { text: 'y', completed: false, status: 'in_progress', id: 'k' }),
  );
  assert.deepEqual(result.tasks, [
    { id: 'todo-1', subject: 'x', status: 'completed' }, { id: 'k', subject: 'y', status: 'in_progress' },
  ]);
});

test('Claude Code TodoWrite calls are read', () => {
  const write = {
    type: 'tool_call', callId: 'tw', name: 'TodoWrite', status: 'completed',
    detail: { type: 'unknown', input: { todos: [{ content: 'z', status: 'pending' }] }, output: null },
  };
  assert.deepEqual(view(write).tasks, [{ id: 'todo-1', subject: 'z', status: 'pending' }]);
});
```

- [ ] **Step 2: Run** `node --test paseo/server/session-fold.test.js` — expected: the four new tests fail (`tasks` is undefined).
- [ ] **Step 3: Implement** in `foldItem`: take `todo` items before the tool-call checks (return a new fold with `todo`); for tool calls, the name is `toolNameOf(item)`, or `item.name` when `isTaskTool(item.name)` and there is no `item.mcp`. A native task call changes only `tasks` and `calls`. Pass `isSubagent: false`, and as `ran.result` the object in `detail.output.output ?? detail.output`. `viewOf` returns `tasks: todo ?? tasks`. Add the `tasks` array to the `session` zod object.
- [ ] **Step 4: Run the checks** — all pass. An existing test that compares a whole view may need `tasks: []`.
- [ ] **Step 5: Commit** — `feat: read an agent's tasks into the Paseo panel`

### Task 2: Context use

**Files:**
- Modify: `paseo/server/session-watch.js`, `paseo/index.server.ts`, `paseo/shared/contracts.ts`
- Test: `paseo/server/session-watch.test.js`

**Interfaces:**
- Produces: `Session.context: { used: number; max: number } | null`; `watchSession({ …, readContext?: () => Promise<{used:number,max:number}|null>, contextMs = 5000 })`

- [ ] **Step 1: Write the failing tests**, on the file's fake timeline:
  - `the context is sent with the session once read`: `readContext` resolves `{used: 10, max: 100}`; the last push has `session.context` deep-equal to it.
  - `a context that cannot be read leaves the session`: `readContext` rejects; pushes are `type: 'session'` with `context: null`.
  - `a turn's end reads the context again`: two different answers; after `turn_completed` the last push has the second.
  - `nothing is pushed after the end`: `readContext` resolves after `stop()`; the push count does not rise.
- [ ] **Step 2: Run** `node --test paseo/server/session-watch.test.js` — expected: the new tests fail.
- [ ] **Step 3: Implement.** Keep the last context beside `turnEnds`; `send` includes it. Read it after the history, on every turn end, and after a tool call at most once per `contextMs`, never two at once; push again only when `used` or `max` changed. In `index.server.ts`:

```ts
const agent = paseo.agents.ref(agentId);
// readContext
await agent.refresh();
const { contextWindowUsedTokens: used, contextWindowMaxTokens: max } = agent.lastUsage ?? {};
return typeof used === "number" && typeof max === "number" ? { used, max } : null;
```

Add `context` to the contract.
- [ ] **Step 4: Run the checks** — all pass.
- [ ] **Step 5: Commit** — `feat: read an agent's context use for the Paseo panel`

### Task 3: Models for the cards

**Files:**
- Modify: `paseo/shared/view.js`
- Test: `paseo/shared/view.test.js`

**Interfaces:**
- Consumes: `Session.tasks`, `Session.context`; `formatCount` from `./panel/logic.js`, `plain` from `./panel/now-logic.js`
- Produces, added to `overviewModel`'s result (`statusLine` stays until Task 4):
  - `chips: { text: string; tone: "success" | "warning" | null }[]`
  - `context: { percent: number; of: string; tone: "accent" | "warning" | "danger" } | null`
  - `tasks: { done: number; total: number; percent: number; rows: { id, subject, status }[] } | null`
  - `export function pillLabel(tasks): string`

- [ ] **Step 1: Write the failing tests**

```js
const of = (more) => model(store(), session(more));

test('context: rounded down, coloured as it fills, absent without a maximum', () => {
  assert.deepEqual(of({ context: { used: 457_000, max: 1_000_000 } }).context, { percent: 45, of: '457k of 1.0M', tone: 'accent' });
  assert.equal(of({ context: { used: 75, max: 100 } }).context.tone, 'warning');
  assert.equal(of({ context: { used: 95, max: 100 } }).context.tone, 'danger');
  assert.equal(of({ context: { used: 200, max: 100 } }).context.percent, 100);
  assert.equal(of({ context: { used: 5, max: 0 } }).context, null);
  assert.equal(of({ context: null }).context, null);
});

test('tasks: done of total, subjects as one plain line', () => {
  const tasks = [{ id: '1', subject: 'a\u0007\nb', status: 'completed' }, { id: '2', subject: 'c', status: 'pending' }];
  const result = of({ tasks }).tasks;
  assert.equal(result.done, 1);
  assert.equal(result.total, 2);
  assert.equal(result.percent, 50);
  assert.equal(result.rows[0].subject, 'a b');
  assert.equal(of({ tasks: [] }).tasks, null);
});

test('the pill', () => {
  assert.equal(pillLabel([]), 'tr');
  assert.equal(pillLabel(undefined), 'tr');
  assert.equal(pillLabel([{ status: 'completed' }, { status: 'pending' }]), 'tr · 1/2 tasks');
});

test('chips say what the status line said, and what waits for review', () => {
  assert.deepEqual(model(store()).chips, [
    { text: 'ready', tone: 'success' }, { text: 'git', tone: null }, { text: 'synced 12m', tone: null },
  ]);
  assert.deepEqual(model(store({ sync: { ...SYNC, lastError: true, review: 2 } })).chips.slice(2), [
    { text: 'last try failed', tone: 'warning' }, { text: '2 to review', tone: 'warning' },
  ]);
  assert.deepEqual(model({ engine: 'missing' }).chips, [{ text: 'total-recall was not found on this host', tone: 'warning' }]);
});
```

(`457000 / 1000000` rounds down to 45.) The `a healthy store` test gains `chips`, `context: null`, `tasks: null`.

- [ ] **Step 2: Run** `node --test paseo/shared/view.test.js` — expected: fail.
- [ ] **Step 3: Implement.** The `ready` chip's tone is `warning` when the status line's dot would be (a fallback store), else `success`; while the store is first read the one chip is `checking`, tone null.
- [ ] **Step 4: Run the checks** — all pass.
- [ ] **Step 5: Commit** — `feat: card models for the Paseo panel`

### Task 4: Cards

**Files:**
- Modify: `paseo/client/parts.tsx`, `paseo/client/panel.tsx`, `paseo/client/memory.tsx`, `paseo/shared/view.js`, `paseo/shared/view.test.js`
- Create: `paseo/client/agent.tsx`
- Delete: `paseo/client/overview.tsx` (move `Unread`, `sinceText`, `SessionState` to `agent.tsx`)

**Interfaces:**
- Consumes: Task 3's model
- Produces, in `parts.tsx`: `Card({ styles, icon, title, note?, tone?, onPress?, children })`, `Chip({ styles, theme, text, tone })`, `Bar({ theme, percent, color })`, `Stat({ styles, value, label })`, `Segments({ styles, items, value, onChange })`; `Agent(props)` in `agent.tsx` with the props `Overview` has now

- [ ] **Step 1: Build the parts.** Values the person approved in the mockup: card `surface1`, 1px `border`, radius 10, padding 12, gap 8, `surface2` on hover (only when pressable; `state.hovered` from `Pressable`); chip radius 999, 8×2 padding, a 6px dot in the tone colour, small type; bar 6px high, radius 3, track `surface2`; stat tile `surface2`, radius 8, value 18px bold; segmented control on `surface1`, radius 9, padding 3, the selected segment `surface2`; panel padding 12, gap 10. Keep the taller touch targets when `layout.compact`.
- [ ] **Step 2: Draw `Agent`** in this order, each card absent when its model is null: chips; engine buttons as today; warnings (`NEEDS ATTENTION`, warning tone); `Context` (percentage 28px bold, `of`, bar in the tone colour); `Tasks` (note `done of total`, bar in `statusSuccess`, every row with `CircleCheck` / `CircleDot` / `Circle`; completed muted, in progress bold); `Memory this agent` (three stats, or `Unread` / `reading…`); `Store` (tiers, pins, tokens); foot lines.
- [ ] **Step 3: Tabs.** `Segments` with `Agent` and `Memory`. The saved-view schema is `z.enum(["Agent", "Memory"]).catch("Agent")`.
- [ ] **Step 4: Memory rows become cards**, same behaviour and notices; section headings get icons (`Search`, `Plus`, `Pin`).
- [ ] **Step 5: Remove `statusLine` and the dot** from `overviewModel` and turn the status-line tests into assertions on `chips` text (the storage cases and each engine state keep their strings).
- [ ] **Step 6: Run the checks**, then `paseo plugin reload total-recall` and `paseo plugin ls` — `running`, no error.
- [ ] **Step 7: Commit** — `feat: draw the Paseo panel as cards`

### Task 5: Composer pill and README

**Files:**
- Create: `paseo/client/pill.tsx`
- Modify: `paseo/index.client.tsx`, `paseo/README.md`

**Interfaces:**
- Consumes: `pillLabel`, `sessionWatch`
- Produces: `createPill(open: (workspaceId: string) => void)` returning a `ComponentType<PluginComposerPillItemProps>`

- [ ] **Step 1: Write the pill**: `useSubscription(sessionWatch, { agentId })` kept in state, `ComposerPill` with `icon="Brain"`, `label={pillLabel(session?.tasks)}`, `title="Open total-recall"`. No context figure (Paseo shows it).
- [ ] **Step 2: Register** it in `index.client.tsx` with `addComposerPillItem({ id: "total-recall", title: "total-recall", Component })`; `open` does:

```ts
const layout = client.workspaceLayout(workspaceId);
layout.open({ panelId: "total-recall" }, { placement: { type: "explorer" } });
layout.explorer.show();
```

- [ ] **Step 3: Update the README**: the `Agent` tab and its cards, the pill, and under Limits: context and tasks are the focused agent's own; a subagent's tasks are not shown.
- [ ] **Step 4: Run the checks and reload** the plugin.
- [ ] **Step 5: Hand check, recorded for the pull request** (ask the person): pill opens the panel; context matches Paseo's own figure; a `task_create` in the chat appears without a refresh and the pill counts it; a tab left on `Overview` opens on `Agent`; Memory rows open; dark and light theme; a phone if at hand.
- [ ] **Step 6: Commit** — `feat: total-recall pill above the Paseo composer`

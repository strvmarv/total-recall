# Panel Issue and PR Status Marks Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Each row of the panel's `ISSUES` and `PRS` sections starts with an emoji giving its status.

**Architecture:** `logic.js` (pure) builds the `gh api graphql` argument vector, picks marks and parses the answer into the existing `{issues, more}` shape. `register.tsx` tries that first and falls back to today's read. Drawing and state types do not change.

**Tech Stack:** Plain ES module (`logic.js`), Claude Code mod API (`register.tsx`), `node --test`, `claude plugin test`.

**Spec:** `docs/superpowers/specs/2026-12-24-panel-issue-pr-status-marks-design.md`

## Global Constraints

- `logic.js` has no imports, no I/O, no mod API.
- `gh` runs by argument vector, `--hostname github.com`, `cwd: $.plugin.root`, `GH_TIMEOUT_MS`.
- Rows stay within `ISSUE_WIDTH` (32 columns); at most 5 rows per list; links are built by the mod, never taken from an answer.
- An unknown status is never shown.
- No new setting, no faster refresh. The existing gates and traffic switches cover the new read.
- Commits: no `Co-Authored-By` trailer. The PR title is `feat: ...`.

## Review Focus

- `gh` answers `errors` with partial `data` (SSO org, narrow token): fall back, never draw half an answer. (Task 1, Task 2)
- A PR node with no commits, no check rollup or null fields: shows 👀 or its other mark, never throws. (Task 1)
- A null or empty node in `nodes`: dropped. (Task 1)
- A good answer with nothing open: no section and no anonymous request. (Task 2)
- A long or wide title behind a mark: the row stays within 32 columns. (Task 1)

---

### Task 1: Marks, query and parser (`logic.js`)

**Files:**
- Modify: `hooks/panel/logic.js` (the open-issues block, `issuesPath` to `issuesMoreOf`)
- Test: `hooks/panel/logic.test.js`

**Interfaces:**
- Produces:
  - `pullMark(node: object): string`
  - `issueMark(node: object): string`
  - `statusArgv(repo: string, kind = 'issue'): string[] | null`
  - `statusListOf(text: string, repo: string, kind = 'issue'): {issues: PanelIssue[] | null, more: PanelMore | null} | null`. `null` means unreadable (fall back); `{issues: null, more: null}` means read, nothing open.
- Changes: `issuesOf` labels a draft PR `📝 #<n> <title>` instead of `#<n> draft: <title>`.

- [ ] **Step 1: Write the failing tests** (add `pullMark, issueMark, statusArgv, statusListOf` to the import; reuse the file's `repo`)

```js
const prNode = (more = {}) => ({ number: 7, title: 'T', isDraft: false, reviewDecision: null, mergeable: 'MERGEABLE',
  latestOpinionatedReviews: { nodes: [] }, commits: { nodes: [{ commit: { statusCheckRollup: { state: 'SUCCESS' } } }] }, ...more });
const checks = (state) => ({ commits: { nodes: [{ commit: { statusCheckRollup: { state } } }] } });
const reviews = (...states) => ({ latestOpinionatedReviews: { nodes: states.map((state) => ({ state })) } });

test('pullMark shows the first status that applies, blockers first', () => {
  const all = { isDraft: true, ...checks('FAILURE'), mergeable: 'CONFLICTING', ...reviews('CHANGES_REQUESTED') };
  assert.equal(pullMark(prNode(all)), '📝');
  assert.equal(pullMark(prNode({ ...all, isDraft: false })), '❌');
  assert.equal(pullMark(prNode(checks('ERROR'))), '❌');
  assert.equal(pullMark(prNode({ mergeable: 'CONFLICTING', ...reviews('CHANGES_REQUESTED') })), '💥');
  assert.equal(pullMark(prNode({ ...checks('PENDING'), ...reviews('APPROVED', 'CHANGES_REQUESTED') })), '🔁');
  assert.equal(pullMark(prNode({ reviewDecision: 'CHANGES_REQUESTED' })), '🔁');
  assert.equal(pullMark(prNode({ ...checks('PENDING'), reviewDecision: 'APPROVED' })), '🟠');
  assert.equal(pullMark(prNode(checks('EXPECTED'))), '🟠');
  assert.equal(pullMark(prNode({ reviewDecision: 'APPROVED' })), '✅');
  assert.equal(pullMark(prNode(reviews('APPROVED'))), '✅');
  assert.equal(pullMark(prNode({ reviewDecision: 'REVIEW_REQUIRED', ...reviews('APPROVED') })), '👀');
  assert.equal(pullMark(prNode()), '👀');
});

test('pullMark says nothing it does not know', () => {
  assert.equal(pullMark(prNode({ mergeable: 'UNKNOWN' })), '👀');
  for (const more of [{ commits: { nodes: [] } }, { commits: null }, checks(undefined), { latestOpinionatedReviews: null }]) {
    assert.equal(pullMark(prNode(more)), '👀');
  }
});

test('issueMark: a linked PR, else an assignee, else neither', () => {
  const issue = (linked, assigned) => ({ closedByPullRequestsReferences: { totalCount: linked }, assignees: { totalCount: assigned } });
  assert.equal(issueMark(issue(1, 1)), '🔗');
  assert.equal(issueMark(issue(0, 1)), '👤');
  assert.equal(issueMark(issue(0, 0)), '⚪');
});

test('statusArgv passes the search as a variable, pinned to github.com', () => {
  const argv = statusArgv(repo, 'pull');
  assert.deepEqual(argv.slice(0, 5), ['gh', 'api', 'graphql', '--hostname', 'github.com']);
  assert.ok(argv.includes(`q=repo:${repo} is:pr is:open sort:updated-desc`));
  assert.ok(argv.some((one) => one.startsWith('query=query($q:String!)')));
  assert.ok(statusArgv(repo).includes(`q=repo:${repo} is:issue is:open sort:updated-desc`));
  assert.equal(statusArgv('not a repo'), null);
  assert.equal(statusArgv(repo, 'other'), null);
});

const graph = (nodes, issueCount = nodes.length, extra = {}) => JSON.stringify({ data: { search: { issueCount, nodes } }, ...extra });

test('statusListOf marks each row, builds its link and counts the rest', () => {
  assert.deepEqual(statusListOf(graph([null, {}, prNode()], 9), repo, 'pull'), {
    issues: [{ number: 7, label: '👀 #7 T', href: `https://github.com/${repo}/pull/7` }],
    more: { count: 8, href: `https://github.com/${repo}/pulls` },
  });
});

test('statusListOf tells nothing open from an answer it cannot use', () => {
  assert.deepEqual(statusListOf(graph([]), repo), { issues: null, more: null });
  for (const text of ['oops', '{}', '{"data":{"search":null}}', graph([prNode()], 1, { errors: [{}] }), 'x'.repeat(1100000)]) {
    assert.equal(statusListOf(text, repo, 'pull'), null);
  }
});

test('a marked row stays within the issue width', () => {
  for (const title of ['x'.repeat(80), '日'.repeat(40), '🚀'.repeat(40)]) {
    const { label } = statusListOf(graph([prNode({ title })]), repo, 'pull').issues[0];
    assert.equal(cutToWidth(label, ISSUE_WIDTH), label);
  }
});
```

Also change the existing draft assertions in this file from `#<n> draft: <title>` to `📝 #<n> <title>`.

- [ ] **Step 2: Run the tests, expect failure**

Run: `node --test hooks/panel/logic.test.js`
Expected: FAIL, the new names are not exported.

- [ ] **Step 3: Implement**

`pullMark` is left to the person (learning mode): write its signature with a `TODO(user)` comment stating the order 📝 ❌ 💥 🔁 🟠 ✅ 👀, then stop and ask them to fill it in. Write the rest yourself.

Query fields, inside `query($q:String!){search(query:$q,type:ISSUE,first:5){issueCount nodes{...}}}`:
- pull: `...on PullRequest{number title isDraft reviewDecision mergeable latestOpinionatedReviews(first:10,writersOnly:true){nodes{state}} commits(last:1){nodes{commit{statusCheckRollup{state}}}}}`
- issue: `...on Issue{number title assignees{totalCount} closedByPullRequestsReferences(first:1){totalCount}}`

`statusArgv` appends `'-f', q=…, '-f', query=…`. Move the row building of `issuesOf` (title, cut, link) into one helper that `statusListOf` shares.

- [ ] **Step 4: Run the tests, expect pass**

Run: `node --test hooks/panel/logic.test.js`

- [ ] **Step 5: Commit**

```bash
git add hooks/panel/logic.js hooks/panel/logic.test.js
git commit -m "feat: pick a status mark for each panel issue and pull request row"
```

### Task 2: Read with `gh` first (`register.tsx`)

**Files:**
- Modify: `hooks/panel/register.tsx` (`readList`)
- Test: `hooks/panel/register.test.ts`

**Interfaces:**
- Consumes: `statusArgv`, `statusListOf` from Task 1.
- Produces: `readList` keeps its signature `(\$, dir, kind): Promise<IssuesRead>`.

- [ ] **Step 1: Write the failing tests** (near the existing `gh` tests)

```ts
const GRAPH = JSON.stringify({ data: { search: { issueCount: 1, nodes: [
  { number: 3, title: 'T', assignees: { totalCount: 1 }, closedByPullRequestsReferences: { totalCount: 0 } },
] } } })
const isGraph = (argv: readonly string[]) => argv[0] === 'gh' && argv[2] === 'graphql'

test('gh is asked first, and its answer is drawn with no anonymous request', async ($, on) => {
  const the = await reading($, on, () => reply(200, ANSWER), {
    run: (argv: readonly string[]) => (isGraph(argv) ? ran(GRAPH) : originAt()(argv)),
  })
  const pane = await $.ui.mount(PANE)
  expect(await linksOf(pane)).toContain('https://github.com/strvmarv/total-recall/issues/3')
  expect(issueFetches(the)).toEqual([])
  expect(the.runs.find(one => isGraph(one.argv))!.init.cwd).toBe(PLUGIN_ROOT(the))
})

test('gh answering that nothing is open asks no one else', async ($, on) => {
  const the = await reading($, on, () => reply(200, ANSWER), {
    run: (argv: readonly string[]) =>
      (isGraph(argv) ? ran('{"data":{"search":{"issueCount":0,"nodes":[]}}}') : originAt()(argv)),
  })
  expect(issueFetches(the)).toEqual([])
  expect(await textsOf(await $.ui.mount(PANE))).not.toContain('ISSUES')
})

for (const [how, answer] of [
  ['exits non-zero', () => ran('', 1)],
  ['cannot be run', () => { throw new Error('no gh') }],
  ['answers errors with partial data', () => ran(`{"errors":[{}],${GRAPH.slice(1)}`)],
  ['answers no JSON', () => ran('oops')],
] as const) {
  test(`a gh that ${how} falls back to the anonymous search`, async ($, on) => {
    const the = await reading($, on, () => reply(200, ANSWER), {
      run: (argv: readonly string[]) => (isGraph(argv) ? answer() : originAt()(argv)),
    })
    expect(issueFetches(the)).toHaveLength(1)
    expect(await linksOf(await $.ui.mount(PANE))).toEqual(HREFS)
  })
}
```

Existing tests that list or count `gh` runs must now leave out graphql runs (`&& !isGraph(one.argv)`). The traffic-switch tests must still find no `gh` run at all.

- [ ] **Step 2: Run, expect failure**

```bash
node scripts/panel-mod-copy.js "$(mktemp -d)/copy"
```
then `claude plugin test <that directory>`. Expected: the new tests FAIL.

- [ ] **Step 3: Implement** in `readList`, after `repo` is known: run `statusArgv(repo, kind)`; when the exit code is 0 and `statusListOf` is not null, return it. Catch a rejected run (`logError`) and continue to the existing path.

- [ ] **Step 4: Run, expect pass** (repeat the copy and test commands, then `claude plugin validate <dir>`)

- [ ] **Step 5: Commit**

```bash
git add hooks/panel/register.tsx hooks/panel/register.test.ts
git commit -m "feat: read panel issue and pull request statuses through gh"
```

### Task 3: Documentation

**Files:**
- Modify: `PRIVACY.md` (summary paragraph and item 6), `docs/panel.md` (`## Issues`, `## Pull requests`), `AGENTS.md` (the "Panel issues list and pull requests list" row)

- [ ] **Step 1: Write** the mark tables; that `gh`, when signed in, is asked first and GitHub can attribute the request to that account, public repositories included; that without it rows are read as before with only 📝; that marks can be about 10 minutes old. Remove "CI results, review decisions or reviewers: the search answer does not carry them" (reviewer names are still not listed) and the `draft:` wording.
- [ ] **Step 2: Verify**

Run: `npm run test:shim`
Expected: PASS (includes `scripts/host-docs.test.js`).

- [ ] **Step 3: Check live** in the desktop panel: PR and issue rows show marks. The local plugin install clones the branch checked out in `~/source/total-recall`, which other sessions share, so ask before switching it. Say so if this was not done.
- [ ] **Step 4: Commit**

```bash
git add PRIVACY.md docs/panel.md AGENTS.md
git commit -m "docs: describe the panel's status marks"
```

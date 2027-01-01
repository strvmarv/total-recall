# Paseo Panel Part 3: the Work tab Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `Work` tab listing the workspace's open pull requests and issues, where pressing one opens Paseo's New workspace screen with the prompt filled.

**Architecture:** The daemon reads GitHub through `gh` (one GraphQL request) for the origin of the workspace's directory. Pure rules (rows, templates, the hand-over to New workspace) live in `paseo/shared/*.js` with Node tests; `.tsx` files only draw and call them. Starting work goes: panel → hidden relay sidebar view (`openProject`) → composer item that writes the prompt.

**Tech Stack:** `@getpaseo/plugin` 0.22.4, React Native, `@tanstack/react-query`, zod, `node:test`, `gh`.

**Spec:** `docs/superpowers/specs/2026-12-30-paseo-panel-redesign-design.md` (sections Work, Starting work, Anti-goals)

## Global Constraints

- Tabs, in order: `Agent`, `Work`, `Memory`. Section headings: `PULL REQUESTS`, `ISSUES`.
- Up to 50 of each, most recently updated first, github.com only.
- Default templates, exact: `Work on issue #{number}: {url}` and `Review pull request #{number}: {url}`. Placeholders: `{number}`, `{url}`, `{title}`.
- Never send a prompt or start an agent: the plugin only fills the box.
- Other people's text reaches a prompt only through `{title}`, as one line without control characters.
- Read only while the tab is on show, at most once every 5 minutes, and on a refresh button.
- No new RPC names a permission (owner only). `gh` and `git` run by argument vector with `cwd` = the home folder.
- `paseo/shared/panel/*` is generated: do not edit it.
- Engine unchanged. No commit trailers. Do not push.
- Test command: `node --test 'paseo/**/*.test.js'`; typecheck: `cd paseo && npm run typecheck`.

## Review Focus

1. A title holding `{url}`, line breaks, control or bidi characters: put in once, as one plain line. (Task 1)
2. `gh` missing, signed out, or an origin that is not github.com: the tab says which, never "nothing open". (Task 2)
3. A second card pressed before New workspace appears: only the last prompt is written. (Task 4)
4. New workspace opened by hand long after a press that failed: nothing is written. (Task 4)
5. A read that fails after a good one, or a switch to a workspace of another repository: the list stays in the first case, and never shows the other repository's rows in the second. (Task 3, by hand)

## Builder's choices

- The repository comes from the workspace's `directory`.
- `Mine` is two searches (`author:@me`, `assignee:@me`) merged, because one search cannot say "or".
- A card's age is since its last update.
- A choice expires after 60 s. The prompt is written 500 ms after the composer item appears, at most 3 times.
- "Could not open" shows when the relay has not opened the project within 3 s.

---

### Task 1: Work rules

**Files:**
- Create: `paseo/shared/work.js`
- Test: `paseo/shared/work.test.js`

**Interfaces:**
- Consumes: `repoOf`, `pullMark`, `issueMark`, `agoText` from `./panel/logic.js`; `plain` from `./panel/now-logic.js`.
- Produces:
  - `DEFAULT_TEMPLATES: { issue: string, pull: string }`
  - `Row = { kind: 'issue'|'pull', number: number, title: string, url: string, person: string|null, updatedAt: number|null, state: string|null, branch: string|null }`
  - `rowsOf(nodes: unknown[], repo: string, kind): Row[]` (node fields as in Task 2's query)
  - `fillTemplate(template: string, row: {number, url, title}): string`
  - `filterRows(rows: Row[], text: string): Row[]`

- [ ] **Step 1: Write the failing tests**

```js
const node = { number: 7, title: 'Fix the thing', updatedAt: '2026-12-01T00:00:00Z', author: { login: 'ann' }, assignees: { nodes: [] } };

test('a pull request row', () => {
  const [row] = rowsOf([{ ...node, isDraft: false, reviewDecision: 'APPROVED', mergeable: 'MERGEABLE', headRefName: 'fix', isCrossRepository: false }], 'o/r', 'pull');
  assert.deepEqual(row, { kind: 'pull', number: 7, title: 'Fix the thing', url: 'https://github.com/o/r/pull/7', person: 'ann', updatedAt: Date.parse('2026-12-01T00:00:00Z'), state: 'approved', branch: 'fix' });
});
test('a fork has no branch to preset', () => // isCrossRepository: true or missing -> branch null
test('state words', () => // pulls: 'draft', 'checks failed', 'merge conflict', 'changes requested', 'checks running', 'approved', 'in review'
                          // issues: closedByPullRequestsReferences.totalCount 1 -> 'has a pull request'; assignee -> 'assigned'; else null
test('the assignee is shown before the author', () => // assignees.nodes [{login:'bo'}] -> person 'bo'
test('an entry without a number and a title is dropped', () => // [null, {}, {number:0,title:'x'}] -> []

test('the default templates', () => {
  assert.equal(fillTemplate(DEFAULT_TEMPLATES.issue, row), 'Work on issue #7: https://github.com/o/r/issues/7');
  assert.equal(fillTemplate(DEFAULT_TEMPLATES.pull, pull), 'Review pull request #7: https://github.com/o/r/pull/7');
});
test('a title is put in once, as one plain line', () => {
  assert.equal(fillTemplate('{title} | {number}', { number: 7, url: 'u', title: 'a {url}\nb\u0007\u202Ec' }), 'a {url} bc | 7');
});
test('an unknown placeholder stays', () => // '{nope}' -> '{nope}'

test('the filter matches title, number and person, ignoring case', () => // 'FIX', '#7', '7', 'ann' keep it; 'zzz' drops; '  ' keeps all
```

The one-line rule: `plain(title)`, then runs of whitespace to one space, trimmed. Adjust the expected string of the control character test to what `plain` removes, keeping: no line break, no control character, no bidi mark, `{url}` left as written.

- [ ] **Step 2: Run, expect FAIL** (`Cannot find module './work.js'`): `node --test paseo/shared/work.test.js`
- [ ] **Step 3: Implement.** `fillTemplate` is one `replace` with a `{(number|url|title)}` pattern, so nothing put in is read again. State words map from the marks of `pullMark`/`issueMark`.
- [ ] **Step 4: Run, expect PASS**
- [ ] **Step 5: Commit** `feat: rules for the Paseo Work tab`

---

### Task 2: Daemon reads GitHub

**Files:**
- Create: `paseo/server/work.js`
- Test: `paseo/server/work.test.js`
- Modify: `paseo/shared/contracts.ts`, `paseo/shared/settings.ts`, `paseo/index.server.ts`

**Interfaces:**
- Consumes: `rowsOf`, `repoOf`.
- Produces:
  - `createWork({ run, home }): { lists({ projectDir, mine, issues, pulls }): Promise<Answer> }`
  - `run(file: 'git'|'gh', args: string[]): Promise<{ code: number|'ENOENT'|null, stdout: string }>` never rejects; `runCommand({ home, env })` in the same file makes the real one (`execFile`, 20 s timeout, 8 MiB, `windowsHide`, `GH_PROMPT_DISABLED=1`).
  - `Answer = { state: 'ready', repo: string, pulls: List|null, issues: List|null } | { state: 'noRepo'|'noGh'|'signedOut'|'failed'|'off' }`, `List = { rows: Row[], more: { count: number|null, href: string }|null }`; a list that is switched off is `null`.
  - RPC `work.lists`, input `{ projectDir: string, mine: boolean }`, output `Answer`.
  - `storeSettings` gains `issues` and `pullRequests` (boolean, default true), `issueTemplate` and `pullTemplate` (string, default `''`, meaning the default template). Version stays 1: every field has a default.

The query, checked against github.com on 2026-12-30, one search per list and per `Mine` qualifier, each aliased, `type: ISSUE, first: 50`, with `issueCount` and:

```graphql
...on PullRequest{number title updatedAt isDraft reviewDecision mergeable headRefName isCrossRepository author{login} assignees(first:1){totalCount nodes{login}} latestOpinionatedReviews(first:10,writersOnly:true){nodes{state}} commits(last:1){nodes{commit{statusCheckRollup{state}}}}}
...on Issue{number title updatedAt author{login} assignees(first:1){totalCount nodes{login}} closedByPullRequestsReferences(first:1){totalCount}}
```

Search text: `repo:<owner/name> is:pr|is:issue is:open sort:updated-desc [author:@me|assignee:@me]`, passed with `-f` as a variable. `gh api graphql --hostname github.com`.

- [ ] **Step 1: Write the failing tests**, with a fake `run` that records calls.

```js
test('not a github.com origin', ...)        // git stdout 'git@gitlab.com:o/r.git' -> {state:'noRepo'}, gh never run
test('git fails', ...)                      // code 128 -> noRepo
test('gh is not installed', ...)            // gh code 'ENOENT' -> noGh
test('gh is signed out', ...)               // gh code 4 -> signedOut
test('a failed or unreadable answer', ...)  // code 1; stdout 'x'; {"errors":[...],"data":{...}} -> failed
test('both lists off', ...)                 // {state:'off'}, nothing run
test('one list off is not asked for', ...)  // no is:issue in the gh args; issues: null
test('ready', ...)                          // rows of both; more {count: 3, href:'https://github.com/o/r/pulls'} when issueCount is rows+3, else null
test('mine merges both searches', ...)      // same number in both -> once; newest updatedAt first; at most 50;
                                            // either search left some out -> more {count: null, href} (the two counts overlap)
test('the directory is an argument, not a shell text', ...) // git args are ['-C', projectDir, 'remote', 'get-url', 'origin']
```

- [ ] **Step 2: Run, expect FAIL**: `node --test paseo/server/work.test.js`
- [ ] **Step 3: Implement**, then the contract, the settings fields and `server.handle(workLists, ...)`, which reads `issues`/`pullRequests` from the settings (both true when they cannot be read). `store.js`'s settings readers keep working: they take only the two folders.
- [ ] **Step 4: Run all tests and typecheck, expect PASS**
- [ ] **Step 5: Commit** `feat: read issues and pull requests for the Paseo panel`

---

### Task 3: The Work tab

**Files:**
- Create: `paseo/client/work.tsx`
- Modify: `paseo/shared/view.js`, `paseo/shared/view.test.js`, `paseo/client/panel.tsx`, `paseo/client/parts.tsx`, `paseo/client/settings-screen.tsx`, `paseo/README.md`, `PRIVACY.md`

**Interfaces:**
- Consumes: `workLists`, `filterRows`, `agoText`.
- Produces: `workNotice(answer: { state: string } | undefined): string | null`; `Work({ styles, theme, workspaceId, now, onStart })` with `onStart(row: Row): void` (a no-op until Task 4).

- [ ] **Step 1: Failing test** in `view.test.js`: `workNotice` gives `no github.com remote here` (noRepo), `the gh command was not found on this host` (noGh), `gh is not signed in: run gh auth login` (signedOut), `GitHub could not be read` (failed), `both lists are turned off in the settings` (off), `null` (ready, undefined).
- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
  - `workspaceDir` from `useWorkspace(workspaceId, (w) => w.directory)`; query key `["work.lists", directory, mine]`, `staleTime` and `refetchInterval` 5 min, `gcTime` 30 min, `retry: false`. `failed` is thrown, as `Pinned` does, so the list read before stays.
  - A filter `TextInput` from `@getpaseo/plugin/client/ui`, a `Mine` toggle chip, a refresh button.
  - A card per row: title (2 lines), then `#n · 3d · person · state`. The card's press area and the open-on-GitHub icon (`openExternalUrl`) are siblings, not nested.
  - `+N more on GitHub` (`more on GitHub` when the count is null) as an `ExternalLink` when `more`; `nothing open` for an empty list; `nothing matches` when the filter leaves none.
  - `panel.tsx`: `VIEWS = ["Agent", "Work", "Memory"]`; `Work` is mounted only while shown. It does not need an agent.
  - Settings screen: two `SettingsSwitch`es, two `SettingsInput`s (hint shows the default template), a section `Work`, saved with the folders by the one save.
  - `PRIVACY.md`: a new numbered item: the Paseo panel's `Work` tab sends the repository's owner and name to github.com through your `gh`, under your account, only while the tab is shown; `Mine` adds your own login as `@me`; the two settings turn it off. `paseo/README.md`: the tab, its settings, what it sends.
- [ ] **Step 4: Tests, typecheck, `paseo plugin reload total-recall`, logs say `Plugin ready`**
- [ ] **Step 5: Commit** `feat: Work tab in the Paseo panel`

---

### Task 4: Starting work

**Files:**
- Create: `paseo/shared/starter.js`, `paseo/shared/starter.test.js`, `paseo/client/start-work.tsx`
- Modify: `paseo/index.client.tsx`, `paseo/client/panel.tsx`, `paseo/client/work.tsx`, `paseo/README.md`

**Interfaces:**
- Consumes: `fillTemplate`, `DEFAULT_TEMPLATES`, `Row`.
- Produces:
  - `createStarter({ now, ttlMs = 60000 })`: `choose({ prompt, project: { id } | null, branch: string | null })`, `claimOpen(): project | null`, `opened()`, `failed()`, `status(): 'opening'|'failed'|null`, `claimPrompt(): string | null`, `releasePrompt(prompt)`, `claimBase(projectId): string | null`, `subscribe(listener): () => void`. One choice at a time; every claim succeeds once; an expired choice claims nothing.
  - `fillPrompt({ read, write, sleep, isGone, prompt, delayMs = 500, attempts = 3 }): Promise<boolean>`

- [ ] **Step 1: Write the failing tests**

```js
test('each part is claimed once', ...)            // claimOpen/claimPrompt/claimBase: value, then null
test('a second choice replaces the first', ...)   // choose A, choose B -> claimPrompt() === 'B', then null
test('an expired choice claims nothing', ...)     // now += 60001
test('a released prompt can be claimed again, unless replaced or expired', ...)
test('the base is for the chosen project only', ...) // claimBase('other') -> null and still claimable by the right id
test('no project: status failed, the prompt still waits', ...)
test('status goes opening -> null on opened, failed on failed, and listeners hear it', ...)

test('writes after the delay, keeping what is there', ...) // box 'mine' -> 'mine\nours'; first call is sleep(500)
test('writes again when the text was lost', ...)           // first write ignored -> 2 writes, true
test('gives up after 3 writes', ...)                       // every write ignored -> false
test('does not write what is already there', ...)          // box 'ours' -> 0 writes, true
test('stops when the screen is gone', ...)                 // isGone() true after the first sleep -> 0 writes, false
```

- [ ] **Step 2: Run, expect FAIL**: `node --test paseo/shared/starter.test.js`
- [ ] **Step 3: Implement `starter.js`, then `start-work.tsx`** (follow the spike, which worked on 0.22.4):
  - `Relay` (sidebar view `start-work`, title `total-recall: start work`): on mount and on every starter change, `claimOpen()`, then `navigation.openProject(project)`, `starter.opened()` (or `failed()` on a throw), then `client.sidebarView.selectDefault()`. Its body is a button back to the default view.
  - `Fill` (`addComposerItem`): only for `composer.context === "new-workspace"`; claims, runs `fillPrompt` reading the latest composer through a ref; releases the claim if unmounted before the first write. Returns null.
  - `Base` (`addNewWorkspaceItem`): when `newWorkspace.project` is set, `claimBase(project.id)` then `setBaseRef({ type: "branch", name })`, errors ignored. Returns null.
  - Press on a card: `choose({ prompt: fillTemplate(setting || default, row), project, branch: row.branch })`, then `client.sidebarView.select("start-work")`; a rejected select calls `failed()`; after 3 s still `opening` calls `failed()`. `project` comes from `useWorkspace(workspaceId, (w) => w.project)`.
  - While `failed`, the Work tab shows `Press New workspace: the prompt will be filled in there`.
  - `index.client.tsx` makes one starter and passes `start(row, ...)` through `createPanel`.
- [ ] **Step 4: Tests, typecheck, reload, logs say `Plugin ready`; update README** (pressing a card, the sidebar switches back to Paseo's default view)
- [ ] **Step 5: Hand check (the user), recorded for the PR:**
  - An issue card opens New workspace with the prompt, on the first press after an app restart and on a later one; nothing is sent.
  - A pull request from this repository presets its branch as the base.
  - Text already in the box stays.
  - `Mine` and the filter show what they should; the icon opens GitHub.
  - Switching to another repository's workspace never shows the first one's rows.
- [ ] **Step 6: Commit** `feat: start work from a Paseo card`

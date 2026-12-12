import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { readFixture } from './golden.js';
import { collectItems, planActions } from './followup.js';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SCRIPT = path.join(HERE, 'followup.js');

const cases = readFixture('followup-cases');
const byName = (name) => cases.find((c) => c.name === name);

/** The four fetched texts of a case, as `gh api graphql --paginate` writes them. */
function rawOf(c) {
  return Object.fromEntries(['threads', 'reviews', 'comments', 'checks'].map((k) => [k, JSON.stringify(c[k])]));
}

for (const c of cases) {
  test(c.name, () => {
    const got = collectItems(rawOf(c), c.permissions);
    assert.equal(got.ok, true);
    const { absent, ...expect } = c.expect;
    for (const [key, value] of Object.entries(expect)) assert.deepStrictEqual(got[key], value, key);
    for (const text of absent ?? []) assert.ok(!JSON.stringify(got).includes(text), `${text} is not in the result`);
  });
}

// ---- the CLI ----

/** Writes a case's files to a fresh directory and runs `followup.js items` on them. */
function items(raw, permissions, { stale } = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-followup-'));
  const file = (name) => path.join(dir, name);
  const input = { permissionsFile: file('permissions.json'), outFile: file('items.json') };
  for (const [kind, text] of Object.entries(raw)) {
    input[`${kind}File`] = file(`${kind}.json`);
    fs.writeFileSync(input[`${kind}File`], text);
  }
  if (permissions !== undefined) fs.writeFileSync(input.permissionsFile, JSON.stringify(permissions));
  if (stale !== undefined) fs.writeFileSync(input.outFile, stale);
  fs.writeFileSync(file('input.json'), JSON.stringify(input));
  const r = spawnSync(process.execPath, [SCRIPT, 'items', file('input.json')], { encoding: 'utf8' });
  const written = fs.existsSync(input.outFile) ? JSON.parse(fs.readFileSync(input.outFile, 'utf8')) : null;
  fs.rmSync(dir, { recursive: true, force: true });
  return { status: r.status, out: JSON.parse(r.stdout), written, outFile: input.outFile };
}

/** Whether the run failed, wrote nothing and said nothing of what it read. */
function refused(raw) {
  assert.throws(() => collectItems(raw, {}));
  const r = items(raw, {});
  assert.equal(r.status, 1);
  assert.equal(r.out.ok, false);
  assert.equal(r.written, null);
  assert.ok(!JSON.stringify(r.out).includes('Please also cover'), 'the error quotes nothing fetched');
}

test('an incomplete page set is ok:false', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  for (const kind of ['threads', 'reviews', 'comments']) {
    const raw = rawOf(base);
    raw[kind] = raw[kind].replace('"hasNextPage":false', '"hasNextPage":true');
    refused(raw);
  }
  const checks = rawOf(byName('queued-check-running'));
  checks.checks = checks.checks.replace('"hasNextPage":false', '"hasNextPage":true');
  refused(checks);
  refused({ ...rawOf(base), comments: rawOf(base).comments.slice(0, -5) });
  refused({ ...rawOf(base), checks: '' });
});

test('a page with errors is ok:false', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  for (const kind of ['threads', 'reviews', 'comments', 'checks']) {
    const raw = rawOf(base);
    raw[kind] = JSON.stringify({ ...base[kind], errors: [{ message: 'rate limited' }] });
    refused(raw);
  }
});

test('only a commit without a status rollup may have no connection', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  for (const [kind, name] of [['threads', 'reviewThreads'], ['reviews', 'reviews'], ['comments', 'comments']]) {
    const page = structuredClone(base[kind]);
    page.data.repository.pullRequest[name] = null;
    refused({ ...rawOf(base), [kind]: JSON.stringify(page) });
  }
  const none = structuredClone(base.checks);
  none.data.repository.pullRequest.commits.nodes[0].commit.statusCheckRollup = { contexts: null };
  refused({ ...rawOf(base), checks: JSON.stringify(none) });
  // A later page without a rollup, after one that promised more checks.
  const first = structuredClone(byName('queued-check-running').checks);
  first.data.repository.pullRequest.commits.nodes[0].commit.statusCheckRollup.contexts.pageInfo = { hasNextPage: true, endCursor: 'x' };
  refused({ ...rawOf(base), checks: `${JSON.stringify(first)}${JSON.stringify(base.checks)}` });
});

test('every page of a connection is read', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  const first = structuredClone(base.comments);
  first.data.repository.pullRequest.comments.pageInfo = { hasNextPage: true, endCursor: 'x' };
  const second = structuredClone(base.comments);
  second.data.repository.pullRequest.comments.nodes[0].databaseId = 102;
  const raw = { ...rawOf(base), comments: `${JSON.stringify(first)}${JSON.stringify(second)}` };
  assert.deepEqual(collectItems(raw, base.permissions).items.map((i) => i.id), ['comment:101', 'comment:102']);
});

test('items writes the items file and prints only the summary', () => {
  const c = byName('writer-own-unmarked-comment-is-item');
  const r = items(rawOf(c), c.permissions);
  assert.equal(r.status, 0);
  assert.deepEqual(r.out, { ok: true, complete: true, needPermissions: [], work: true, outFile: r.outFile });
  assert.deepEqual(r.written, collectItems(rawOf(c), c.permissions));
});

test('work is a new item or a failing check', () => {
  const work = (name) => {
    const c = byName(name);
    return items(rawOf(c), c.permissions).out.work;
  };
  assert.equal(work('answered-thread-second-run-not-new'), false);
  assert.equal(work('two-replies-then-newer-escalates'), false);
  assert.equal(work('queued-check-running'), false);
  assert.equal(work('each-failing-conclusion'), true);
});

test('items writes nothing while a permission is missing, and a missing permissions file is empty', () => {
  const c = byName('writer-own-unmarked-comment-is-item');
  const r = items(rawOf(c), undefined);
  assert.equal(r.status, 0);
  assert.deepEqual(r.out, { ok: true, complete: false, needPermissions: ['alice'], work: false, outFile: null });
  assert.equal(r.written, null);
});

test('a failed or incomplete run leaves no items file of an earlier run', () => {
  const c = byName('writer-own-unmarked-comment-is-item');
  const stale = JSON.stringify({ ok: true, items: [] });
  const failed = items({ ...rawOf(c), checks: '' }, c.permissions, { stale });
  assert.equal(failed.out.ok, false);
  assert.equal(failed.written, null);
  const incomplete = items(rawOf(c), {}, { stale });
  assert.equal(incomplete.out.complete, false);
  assert.equal(incomplete.written, null);
});

test('checks of two heads are ok:false', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  const page = (oid, hasNextPage, name) => {
    const p = structuredClone(byName('queued-check-running').checks);
    const { commit } = p.data.repository.pullRequest.commits.nodes[0];
    commit.oid = oid.repeat(40);
    commit.statusCheckRollup.contexts = {
      pageInfo: { hasNextPage, endCursor: null },
      nodes: [{ __typename: 'StatusContext', context: name, state: 'FAILURE', targetUrl: null }],
    };
    return JSON.stringify(p);
  };
  const one = { ...rawOf(base), checks: page('a', true, 'x') + page('a', false, 'y') };
  assert.deepEqual(collectItems(one, base.permissions).checks.map((k) => k.name), ['x', 'y']);
  const two = { ...rawOf(base), checks: page('a', true, 'x') + page('b', false, 'y') };
  assert.throws(() => collectItems(two, base.permissions), /head moved/);
});

test('the threads query asks when a comment was published', () => {
  const query = fs.readFileSync(path.join(HERE, '..', 'queries', 'pr-threads.graphql'), 'utf8');
  assert.match(query, /\bpublishedAt\b/);
});

// ---- plan ----

const threadItem = (over) => ({
  id: 'thread:11',
  kind: 'thread',
  state: 'new',
  seen: 11,
  group: 'person',
  threadId: 'T_11',
  replyTo: 11,
  comments: [{ author: 'bob', body: 'Fix this.' }],
  ...over,
});
const single = (kind, over) => ({
  id: `${kind}:31`,
  kind,
  state: 'new',
  seen: 31,
  group: 'person',
  comments: [{ author: 'bob', body: 'Fix this.' }],
  ...over,
});
const resultOf = (list, over) => ({ ok: true, complete: true, items: list, checks: [], pendingReview: false, ...over });

/** The one action for `item`; `now` is the item as fetched again (null: no longer there). */
function planOne(item, ruling, { now = item, unconfirmed = [], pendingReview = false } = {}) {
  const rulings = ruling === undefined ? [] : [{ id: item.id, ruling }];
  const current = resultOf(now ? [now] : [], { pendingReview });
  const { ok, actions } = planActions(resultOf([item]), current, rulings, unconfirmed);
  assert.equal(ok, true);
  assert.equal(actions.length, 1);
  return actions[0];
}

// The resolve table of the spec, cell by cell.
const COLUMNS = [['fix', 'already-fixed'], ['decline'], ['answer', 'needs-author']];
const TABLE = [
  ['copilot', [true, true, false]],
  ['code-scanning', [true, false, false]],
  ['person', [true, false, false]],
];
for (const [group, row] of TABLE) {
  row.forEach((resolve, column) => {
    test(`${group} thread ruled ${COLUMNS[column].join(' or ')}: ${resolve ? 'resolved' : 'left open'}`, () => {
      for (const ruling of COLUMNS[column]) {
        const action = planOne(threadItem({ group }), ruling);
        assert.equal(action.reply, true, ruling);
        assert.equal(action.resolve, resolve, ruling);
      }
    });
  });
}

test('an action names what to reply to and what to resolve', () => {
  const action = planOne(threadItem(), 'fix');
  const { why, ...rest } = action;
  assert.equal(typeof why, 'string');
  assert.deepEqual(rest, {
    id: 'thread:11', kind: 'thread', replyTo: 11, threadId: 'T_11', seen: 11, reply: true, resolve: true,
  });
});

/** Neither a reply nor a resolution, whatever else holds. */
function held(action) {
  assert.equal(action.reply, false);
  assert.equal(action.resolve, false);
  assert.ok(action.why.length > 0);
}

test('no-reply-for-nothing-or-missing', () => {
  held(planOne(threadItem({ group: 'copilot' }), 'nothing'));
  held(planOne(threadItem({ group: 'copilot' }), undefined));
});

test('no-reply-when-unconfirmed', () => {
  held(planOne(threadItem(), 'fix', { unconfirmed: ['thread:11'] }));
});

test('no-reply-when-answered-meanwhile', () => {
  for (const state of ['handled', 'escalated']) held(planOne(threadItem(), 'fix', { now: threadItem({ state }) }));
});

test('no-reply-when-resolved-meanwhile', () => {
  held(planOne(threadItem(), 'fix', { now: null }));
});

test('no-reply-when-new-comment-since-judged', () => {
  held(planOne(threadItem(), 'fix', { now: threadItem({ seen: 12 }) }));
});

test('no reply when a comment the pass did not judge counts now, or a judged one changed', () => {
  const more = [{ author: 'carol', body: 'Also that.' }, ...threadItem().comments];
  held(planOne(threadItem({ group: 'copilot' }), 'decline', { now: threadItem({ comments: more }) }));
  held(planOne(threadItem(), 'fix', { now: threadItem({ comments: [{ author: 'bob', body: 'Fix that.' }] }) }));
});

test('no-actions-reply-with-pending-review', () => {
  const two = [threadItem(), single('comment')];
  const rulings = two.map((i) => ({ id: i.id, ruling: 'fix' }));
  const { actions } = planActions(resultOf(two), resultOf(two, { pendingReview: true }), rulings, []);
  assert.equal(actions.length, 2);
  actions.forEach(held);
});

test('conversation-never-resolves', () => {
  for (const kind of ['comment', 'review']) {
    const action = planOne(single(kind, { group: 'copilot' }), 'fix');
    assert.equal(action.reply, true);
    assert.equal(action.resolve, false);
    assert.equal(action.replyTo, null);
    assert.equal(action.threadId, null);
  }
});

test('only an item that was new gets an action, and a check ruling is ignored', () => {
  const list = [threadItem(), single('comment', { state: 'handled' }), single('review', { state: 'escalated' })];
  const rulings = [
    { id: 'check:1', ruling: 'fix' },
    { id: 'check:2', ruling: 'not a ruling' },
    { id: 'thread:11', ruling: 'answer' },
  ];
  const { actions } = planActions(resultOf(list), resultOf(list), rulings, []);
  assert.deepEqual(actions.map((a) => a.id), ['thread:11']);
});

/** Writes the plan's files to a fresh directory and runs `followup.js plan` on them. */
function runPlan(files, unconfirmed = []) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-followup-'));
  const input = { unconfirmed, outFile: path.join(dir, 'actions.json') };
  for (const [name, text] of Object.entries(files)) {
    input[name] = path.join(dir, name);
    fs.writeFileSync(input[name], text);
  }
  fs.writeFileSync(input.outFile, 'the actions of an earlier run');
  fs.writeFileSync(path.join(dir, 'input.json'), JSON.stringify(input));
  const r = spawnSync(process.execPath, [SCRIPT, 'plan', path.join(dir, 'input.json')], { encoding: 'utf8' });
  const written = fs.existsSync(input.outFile) ? fs.readFileSync(input.outFile, 'utf8') : null;
  fs.rmSync(dir, { recursive: true, force: true });
  return { status: r.status, out: JSON.parse(r.stdout), written };
}

const planFiles = (rulings, over) => ({
  itemsFile: JSON.stringify(resultOf([threadItem()])),
  currentFile: JSON.stringify(resultOf([threadItem()])),
  rulingsFile: JSON.stringify(rulings),
  ...over,
});

test('plan writes and prints the actions', () => {
  const r = runPlan(planFiles([{ id: 'thread:11', ruling: 'fix' }]));
  assert.equal(r.status, 0);
  assert.equal(r.out.ok, true);
  assert.equal(r.out.actions[0].resolve, true);
  assert.deepEqual(JSON.parse(r.written), r.out);
});

/** Whether `plan` failed, left no actions file and quoted nothing it read. */
function planRefused(files, unconfirmed) {
  const r = runPlan(files, unconfirmed);
  assert.equal(r.status, 1);
  assert.equal(r.out.ok, false);
  assert.equal(r.written, null);
  assert.ok(!JSON.stringify(r.out).includes('Fix th'), 'the error quotes nothing read');
}

test('bad-ruling-is-error', () => {
  const bad = [
    [{ id: 'thread:11', ruling: 'Fix this.' }],
    [{ id: 'thread:11' }],
    [{ ruling: 'fix' }],
    [{ id: 'thread:11', ruling: 'answer' }, { id: 'thread:11', ruling: 'fix' }],
    { 'thread:11': 'fix' },
  ];
  for (const rulings of bad) {
    assert.throws(() => planActions(resultOf([threadItem()]), resultOf([threadItem()]), rulings, []));
    planRefused(planFiles(rulings));
  }
});

test('plan needs two complete items results and a list of unconfirmed ids', () => {
  const rulings = [{ id: 'thread:11', ruling: 'fix' }];
  const incomplete = JSON.stringify({ ok: true, complete: false, needPermissions: ['bob'] });
  planRefused(planFiles(rulings, { currentFile: incomplete }));
  planRefused(planFiles(rulings, { itemsFile: incomplete }));
  planRefused(planFiles(rulings, { currentFile: 'Fix this.' }));
  planRefused(planFiles(rulings), 'thread:11');
  const { currentFile, ...without } = planFiles(rulings);
  planRefused(without);
});

test('an unconfirmed entry that is no item or check id is ok:false', () => {
  const rulings = [{ id: 'thread:11', ruling: 'fix' }];
  for (const entry of [{ id: 'thread:11' }, '11', 'thread:011', ' thread:11', 11, null]) {
    assert.throws(() => planOne(threadItem(), 'fix', { unconfirmed: [entry] }), /unconfirmed/);
    planRefused(planFiles(rulings), [entry]);
  }
  assert.equal(planOne(threadItem(), 'fix', { unconfirmed: ['comment:5', 'review:6', 'check:1'] }).reply, true);
});

// ---- reply ----

/** Runs `followup.js reply` for `text`; `over` replaces fields of the input. */
function reply(text, over = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-followup-'));
  const input = { textFile: path.join(dir, 'text.md'), id: 'thread:11', seen: 11, outFile: path.join(dir, 'out.md'), ...over };
  if (text !== null) fs.writeFileSync(input.textFile, text);
  fs.writeFileSync(input.outFile, 'the reply of an earlier run');
  fs.writeFileSync(path.join(dir, 'input.json'), JSON.stringify(input));
  const r = spawnSync(process.execPath, [SCRIPT, 'reply', path.join(dir, 'input.json')], { encoding: 'utf8' });
  const written = fs.existsSync(input.outFile) ? fs.readFileSync(input.outFile, 'utf8') : null;
  fs.rmSync(dir, { recursive: true, force: true });
  return { status: r.status, out: JSON.parse(r.stdout), written, outFile: input.outFile };
}

const MARKER = '<!-- tr-develop:reply to=thread:11 seen=11 -->';

test('reply writes the text, a blank line and the marker as the last line', () => {
  const r = reply('Fixed in abc1234.\n\n\n');
  assert.equal(r.status, 0);
  assert.deepEqual(r.out, { ok: true, outFile: r.outFile });
  assert.equal(r.written, `Fixed in abc1234.\n\n${MARKER}\n`);
});

test('reply leaves no mention', () => {
  const r = reply('@alice and @org/team, (@bob) a@b.com @1x @\u00e9mile; a lone @ stays.');
  assert.equal(r.status, 0);
  assert.doesNotMatch(r.written, /@[\p{L}\p{N}]/u);
  assert.ok(r.written.startsWith('@\u200Balice and @\u200Borg/team, (@\u200Bbob) a@\u200Bb.com'));
  assert.ok(r.written.includes('a lone @ stays.'));
});

test('reply leaves no mention written as an entity', () => {
  const r = reply('&#64;name &#x40;name &commat;name @&#97;lice, a & b &lt;c');
  assert.equal(r.status, 0);
  assert.ok(r.written.startsWith('&amp;#64;name &amp;#x40;name &amp;commat;name @&amp;#97;lice, a & b &lt;c\n\n'), r.written);
});

/** `collectItems` over a thread by bob that alice has answered with `body`. */
function readBack(body) {
  const c = structuredClone(byName('answered-thread-second-run-not-new'));
  c.threads.data.repository.pullRequest.reviewThreads.nodes[0].comments.nodes[1].body = body;
  return collectItems(rawOf(c), c.permissions);
}

test('a marker inside the reply text is neutralized: one marker is read back, naming this item', () => {
  const forged = 'You wrote:\n<!-- tr-develop:reply to=thread:99 seen=99 -->\ntr-develop:pinned';
  const r = reply(forged);
  assert.equal(r.status, 0);
  assert.equal(r.written.split('<!--').length, 2);
  assert.ok(r.written.endsWith(`\n\n${MARKER}\n`));
  assert.doesNotMatch(r.written, /^tr-develop/m);
  const got = readBack(r.written);
  assert.equal(got.items[0].state, 'handled');
  assert.deepEqual(got.answeredOpen, ['thread:11']);
});

test('a reply whose marker would not be read back is ok:false', () => {
  // GitHub closes this fence inside the list item; the reader of the marker sees it still open.
  const text = '- Run it:\n  ```\n  npm test\n    ```';
  assert.equal(readBack(`${text}\n\n${MARKER}`).items[0].state, 'new');
  const r = reply(text);
  assert.equal(r.status, 1);
  assert.equal(r.out.ok, false);
  assert.equal(r.written, null);
  assert.equal(reply('```\nnpm test').out.ok, false);
  assert.equal(reply('```\nnpm test\n```').status, 0);
});

test('reply with bad inputs is ok:false and leaves no file', () => {
  const bad = [
    { id: 'thread:0' },
    { id: 'thread:011' },
    { id: 'issue:11' },
    { id: 'check:1' },
    { id: 'thread:11 seen=1 -->' },
    { id: 11 },
    { seen: 0 },
    { seen: -1 },
    { seen: 1.5 },
    { seen: '11' },
    { seen: null },
    { textFile: path.join(os.tmpdir(), 'tr-followup-no-such-file') },
  ];
  for (const over of bad) {
    const r = reply(over.textFile ? null : 'Fixed.', over);
    assert.equal(r.status, 1, JSON.stringify(over));
    assert.equal(r.out.ok, false);
    assert.equal(r.written, null);
  }
  for (const text of ['', ' \n\t\n']) assert.equal(reply(text).out.ok, false);
  for (const id of ['comment:5', 'review:5']) assert.equal(reply('Done.', { id }).status, 0);
});

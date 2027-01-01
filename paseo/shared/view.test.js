import test from 'node:test';
import assert from 'node:assert/strict';
import { agentToShow, entryNotice, isDenied, overviewModel, knownProject, pillLabel, pillOf, pinsNotice, workNotice } from './view.js';

const NOW = 1_800_000_000_000;
const MINUTE = 60_000;
const SYNC = { joined: true, lastSuccess: NOW - 12 * MINUTE, lastError: false, intervalSeconds: 300, review: 0, blocked: 0 };
const status = (more = {}) => ({
  storage: 'git', pins: { count: 5, tokens: 200 }, memory: { hot: 0, warm: 761, cold: 3 }, reembed: false, update: null,
  tokens: { today: { in: 101_000, out: 302 }, week: { in: null, out: null }, month: { in: 1_200_000, out: 9000 }, countedAt: NOW },
  sync: SYNC, ...more,
});
const store = (more = {}, fields = {}) =>
  ({ engine: 'ready', version: '4.33.0', path: '~/.total-recall', at: NOW - 2 * MINUTE, status: status(more), ...fields });
const session = (more = {}) => ({
  counts: { searches: 3, used: 1, stored: 0 }, recalled: { rows: [], older: 0 }, stored: { rows: [], older: 0 },
  server: null, since: null, turnEnds: 0, pinsRevision: 0, ...more,
});
const model = (one, of = session()) => overviewModel({ store: one, session: of, now: NOW });
const lineOf = (result) => result.chips.map((chip) => chip.text).join(' · ');

test('a healthy store', () => {
  assert.deepEqual(model(store()), {
    chips: [{ text: 'ready', tone: 'success' }, { text: 'git', tone: null }, { text: 'synced 12m', tone: null, view: 'Sync' }],
    context: null,
    tasks: null,
    checked: 'checked 2m ago',
    attention: [],
    session: { searches: 3, used: 1, stored: 0, since: null },
    memory: {
      tiers: '0 hot · 761 warm · 3 cold',
      pins: '5 pins',
      tokens: [
        { label: 'today', text: '101k in · 302 out' },
        { label: '7 days', text: '— in · — out' },
        { label: '30 days', text: '1.2M in · 9.0k out' },
      ],
    },
    foot: ['~/.total-recall', 'engine 4.33.0'],
  });
});

test('the status line: the storage the agent runs on, and the words for sync', () => {
  const server = { storage: 'sqlite', isFallback: false, isRetrievalDropped: false, isSelfTestFailed: false };
  assert.equal(lineOf(model(store(), session({ server }))), 'ready · sqlite · synced 12m');
  assert.equal(lineOf(model(store(), session({ server: { ...server, storage: null } }))), 'ready · git · synced 12m');
  assert.equal(lineOf(model(store(), session({ server: { ...server, storage: 'a\u0007\nb' } }))), 'ready · a b · synced 12m');
  for (const [sync, line] of [
    [null, 'ready · git'],
    [{ joined: false }, 'ready · git'],
    [{ ...SYNC, lastError: true }, 'ready · git · last try failed'],
    [{ ...SYNC, lastSuccess: null }, 'ready · git · not synced yet'],
  ]) assert.equal(lineOf(model(store({ sync }))), line);
  assert.equal(lineOf(model(store({ storage: null, sync: null }))), 'ready');
});

test('without an engine to ask, the line says why and no figure is made up', () => {
  for (const [engine, line] of [
    ['missing', 'total-recall was not found on this host'],
    ['noFolder', 'the data folder is not known on this host'],
    ['failed', 'status unavailable'],
    ['tooOld', 'total-recall 4.33.0 is too old for this panel; update it'],
  ]) {
    const result = model(store({}, { engine, status: null }));
    assert.equal(lineOf(result), line);
    assert.equal(result.memory, null);
    assert.equal(result.checked, null);
    assert.deepEqual(result.attention, []);
    assert.equal(result.session.searches, 3);
  }
  const loading = overviewModel({ store: null, session: null, now: NOW });
  assert.deepEqual(loading, {
    chips: [{ text: 'checking', tone: null }], context: null, tasks: null,
    checked: null, attention: [], session: null, memory: null, foot: [],
  });
});

test('what could not be read is left out', () => {
  assert.deepEqual(model(store({ memory: null, tokens: null })).memory, { tiers: null, pins: '5 pins', tokens: [] });
  assert.equal(model(store({ memory: null, tokens: null, pins: null })).memory, null);
  assert.equal(model(store({ pins: { count: 1, tokens: 3 } })).memory.pins, '1 pin');
  assert.deepEqual(model(store({}, { path: null, version: null })).foot, []);
});

test('needs attention', () => {
  const server = { storage: 'sqlite (git failed)', isFallback: true, isRetrievalDropped: true, isSelfTestFailed: true };
  const shown = model(store({ reembed: true, update: '4.34.0', sync: { ...SYNC, review: 2 } }), session({ server }));
  assert.deepEqual(shown.attention, [
    { text: 'storage fell back to sqlite', detail: null },
    { text: 'embeddings out of date', detail: null },
    { text: 'retrieval quality dropped', detail: null },
    { text: 'startup self-test failed', detail: null },
    { text: '2 sync items to review', detail: null },
    { text: '4.34.0 is available', detail: 'update total-recall' },
  ]);
  assert.deepEqual(model(store({ sync: { joined: false } })).attention, [
    { text: 'sync stopped on this machine', detail: 'run sync join to resume' },
  ]);
  assert.equal(model(store({}, { engine: 'failed', status: null }), session({ server })).attention.length, 3);
});

test('a cut history says since when', () => {
  assert.equal(model(store(), session({ since: 5 })).session.since, 5);
});

test('why there is no pinned list', () => {
  const ready = { state: 'ready', rows: [{}], total: 1 };
  assert.equal(pinsNotice(null, 'git'), null);
  assert.equal(pinsNotice(ready, 'git'), null);
  assert.equal(pinsNotice({ state: 'ready', rows: [], total: 0 }, 'git'), 'nothing pinned');
  assert.equal(pinsNotice(ready, 'sqlite (cortex failed)'), 'the pinned list is not available on a fallback store');
  assert.equal(pinsNotice({ state: 'unavailable' }, 'postgres'), 'not available for this storage');
  assert.equal(pinsNotice({ state: 'unavailable' }, 'git'), 'could not read the memories');
  assert.equal(pinsNotice({ state: 'failed' }, 'git'), 'could not read the memories');
  assert.equal(pinsNotice({ state: 'noFolder' }, null), 'the data folder is not known on this host');
  assert.equal(pinsNotice({ state: 'missing' }, null), 'total-recall was not found on this host');
  assert.equal(pinsNotice({ state: 'tooOld', version: '4.29.1' }, 'git'),
    'total-recall 4.29.1 is too old to list memories; update it');
});

test('why an entry has no text', () => {
  assert.equal(entryNotice({ state: 'shown', text: 'x' }), null);
  assert.equal(entryNotice({ state: 'gone' }), 'no longer in the store');
  assert.equal(entryNotice({ state: 'unreadable' }), 'could not read the memories');
  assert.equal(entryNotice({ state: 'noFolder' }), 'the data folder is not known on this host');
  assert.equal(entryNotice({ state: 'missing' }), 'total-recall was not found on this host');
  assert.equal(entryNotice({ state: 'tooOld', version: null }), 'total-recall is too old to list memories; update it');
});

test('which agent is shown', () => {
  const agentIds = ['newest', 'old'];
  assert.equal(agentToShow({ focusedAgentId: 'x', lastAgentId: 'old', agentIds }), 'x');
  assert.equal(agentToShow({ focusedAgentId: null, lastAgentId: 'old', agentIds }), 'old');
  assert.equal(agentToShow({ focusedAgentId: null, lastAgentId: 'closed', agentIds }), 'newest');
  assert.equal(agentToShow({ focusedAgentId: null, lastAgentId: null, agentIds }), 'newest');
  assert.equal(agentToShow({ focusedAgentId: null, lastAgentId: null, agentIds: [] }), null);
});

test('a refusal is told from a failure', () => {
  assert.equal(isDenied(Object.assign(new Error('no'), { code: 'access_denied' })), true);
  assert.equal(isDenied(new Error('Session is not authorized for plugins.rpc.request')), true);
  assert.equal(isDenied(new Error('Request failed: timeout')), false);
  assert.equal(isDenied(null), false);
});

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
  assert.deepEqual(model(store({ sync: { ...SYNC, lastError: true, review: 2 } })).chips.slice(2), [
    { text: 'last try failed', tone: 'warning', view: 'Sync' }, { text: '2 to review', tone: 'warning', view: 'Sync' },
  ]);
  assert.deepEqual(model({ engine: 'missing' }).chips, [{ text: 'total-recall was not found on this host', tone: 'warning' }]);
  assert.deepEqual(model(null).chips, [{ text: 'checking', tone: null }]);
  assert.equal(model(store({ storage: 'sqlite (cortex failed)', sync: null })).chips[0].tone, 'warning');
});

test('what stands in place of the Work lists', () => {
  assert.equal(workNotice({ state: 'noRepo' }), 'no github.com remote here');
  assert.equal(workNotice({ state: 'noGh' }), 'the gh command was not found on this host');
  assert.equal(workNotice({ state: 'signedOut' }), 'gh is not signed in: run gh auth login');
  assert.equal(workNotice({ state: 'failed' }), 'GitHub could not be read');
  assert.equal(workNotice({ state: 'noAccess' }), 'gh cannot see this repository: check which account is signed in');
  assert.equal(workNotice({ state: 'off' }), 'both lists are turned off in the settings');
  assert.equal(workNotice({ state: 'ready' }), null);
  assert.equal(workNotice(undefined), null);
});

test('the pill drops an old count when its subscription ends, and is absent for a stranger', () => {
  const session = { tasks: [{ status: 'completed' }] };
  assert.equal(pillOf({ status: 'live', session }), 'tr · 1/1 tasks');
  assert.equal(pillOf({ status: 'error', error: new Error('boom'), session }), 'tr');
  assert.equal(pillOf({ status: 'closed', session }), 'tr');
  const denied = Object.assign(new Error('no'), { code: 'permission_denied' });
  assert.equal(pillOf({ status: 'error', error: denied, session: null }), null);
});

test('a project Paseo does not list is not opened', () => {
  const project = { id: 'p', hostId: 'h' };
  assert.equal(knownProject(project, [{ id: 'p', hostId: 'h' }]), project);
  assert.equal(knownProject(project, [{ id: 'p', hostId: 'other' }]), null);
  // none listed means the list is not known, not that the project is gone
  assert.equal(knownProject(project, []), project);
  assert.equal(knownProject(null, []), null);
});

test('git missing is its own answer', () => {
  assert.equal(workNotice({ state: 'noGit' }), 'the git command was not found on this host');
});

import test from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { createStore } from './store.js';

const HOME = path.resolve('/home/x');
const READY = { state: 'ready', root: '/i', binary: '/i/engine', version: '4.33.0' };
const STATUS = { storage: 'git', pins: { count: 1, tokens: 2 }, memory: { hot: 1, warm: 2, cold: 3 } };

// `answers` gives a run's result by its second argument.
function setup({ answers = {}, engine = READY, settings = { installDir: '', dataDir: '' }, env = { HOME }, home = HOME } = {}) {
  const seen = { finds: [], runs: [], logs: [], engine, settings, now: 1000, answers: { status: { state: 'ok', value: STATUS }, ...answers } };
  const store = createStore({
    find: (options) => { seen.finds.push(options); return seen.engine; },
    run: async (options) => { seen.runs.push(options); return seen.answers[options.args[1]]; },
    settings: async () => seen.settings,
    now: () => seen.now,
    home,
    env,
    log: (line) => seen.logs.push(line),
  });
  return { store, seen, args: () => seen.runs.map((one) => one.args) };
}

test('status: the command, and what comes of it', async () => {
  const { store, seen, args } = setup();
  const answer = await store.status('/work/a');
  assert.deepEqual(args(), [['panel', 'status', '--json', '--project-dir', '/work/a']]);
  assert.equal(seen.runs[0].binary, '/i/engine');
  assert.equal(answer.engine, 'ready');
  assert.equal(answer.version, '4.33.0');
  assert.equal(answer.path, path.join('~', '.total-recall'));
  assert.equal(answer.at, 1000);
  assert.equal(answer.status.memory.warm, 2);
  assert.equal(answer.status.tokens, null);

  await store.status(null);
  assert.deepEqual(args()[1], ['panel', 'status', '--json', '--project-dir', HOME]);
});

test('without a data folder nothing is run, and every answer says so', async () => {
  const { store, seen } = setup({ env: {}, home: null });
  assert.deepEqual(await store.status('/a'), { engine: 'noFolder', version: '4.33.0', path: null, at: 1000, status: null });
  assert.deepEqual(await store.pins(), { state: 'noFolder' });
  assert.deepEqual(await store.entry('x'), { state: 'noFolder' });
  assert.equal(seen.runs.length, 0);
});

test('a daemon without HOME reads the store of the known home', async () => {
  const { store, seen } = setup({ env: {} });
  assert.equal((await store.status('/a')).path, path.join('~', '.total-recall'));
  assert.equal(seen.runs[0].env.HOME, HOME);
});

test('a failure logs the command and the reason, never the id', async () => {
  const failed = { state: 'failed', reason: 'exit 1' };
  const { store, seen } = setup({ answers: { status: failed, pins: { state: 'tooOld' }, show: failed } });
  await store.status('/work/a');
  await store.pins();
  await store.entry('secret-id');
  assert.deepEqual(seen.logs, ['panel status failed: exit 1', 'panel show failed: exit 1']);
});

test('status is kept a minute per directory, and calls together share one run', async () => {
  const { store, seen } = setup();
  await Promise.all([store.status('/a'), store.status('/a')]);
  assert.equal(seen.runs.length, 1);
  seen.now += 59_000;
  assert.equal((await store.status('/a')).at, 1000);
  assert.equal(seen.runs.length, 1);
  await store.status('/b');
  assert.equal(seen.runs.length, 2);
  seen.now += 2_000;
  assert.equal((await store.status('/a')).at, 62_000);
  assert.equal(seen.runs.length, 3);
});

test('after a failure or a missing engine it looks again, 10 s later', async () => {
  const { store, seen } = setup({ engine: { state: 'missing' } });
  assert.deepEqual(await store.status('/a'), { engine: 'missing', version: null, path: path.join('~', '.total-recall'), at: 1000, status: null });
  assert.equal(seen.runs.length, 0);
  seen.engine = READY;
  assert.equal((await store.status('/a')).engine, 'missing');
  seen.now += 11_000;
  assert.equal((await store.status('/a')).engine, 'ready');
  assert.equal(seen.finds.length, 2);

  for (const [state, engine] of [['tooOld', 'tooOld'], ['failed', 'failed']]) {
    const other = setup({ answers: { status: { state } } });
    const answer = await other.store.status('/a');
    assert.equal(answer.engine, engine);
    assert.equal(answer.status, null);
    assert.equal(answer.version, '4.33.0');
    other.seen.now += 11_000;
    await other.store.status('/a');
    assert.equal(other.seen.finds.length, 2);
  }
});

test('the settings are followed at once, and only absolute folders count', async () => {
  const { store, seen } = setup();
  await store.status('/a');
  seen.settings = { installDir: ' ~/engine ', dataDir: '~/data' };
  const answer = await store.status('/a');
  assert.deepEqual(seen.finds[1], { installDir: path.join(HOME, 'engine') });
  assert.equal(seen.runs[1].env.TOTAL_RECALL_HOME, path.join(HOME, 'data'));
  assert.equal(answer.path, path.join('~', 'data'));

  seen.settings = { installDir: 'engine', dataDir: 'data' };
  seen.now += 61_000;
  await store.status('/a');
  assert.deepEqual(seen.finds[2], { installDir: '' });
  assert.equal(seen.runs[2].env.TOTAL_RECALL_HOME, undefined);
});

test('a folder that only begins like the home folder is shown whole', async () => {
  const { store } = setup({ env: { TOTAL_RECALL_HOME: `${HOME}y/data` } });
  assert.equal((await store.status('/a')).path, `${HOME}y/data`);
});

test('pins: rows, how many there are, and no row for what is not one', async () => {
  const row = { id: 'a', content_type: 'memory', content: 'one\ntwo', project: null };
  const { store, args } = setup({ answers: { pins: { state: 'ok', value: { pins: [row, { ...row, id: 7 }], total: 2 } } } });
  assert.deepEqual(await store.pins(), {
    state: 'ready', rows: [{ id: 'a', type: 'memory', project: null, preview: 'one two', isRemote: false }], total: 2,
  });
  assert.deepEqual(args(), [['panel', 'pins', '--json']]);
});

test('pins: every way there are none', async () => {
  const pinsOf = (answer, more) => setup({ answers: { pins: answer }, ...more }).store.pins();
  assert.deepEqual(await pinsOf({ state: 'ok', value: { pins: null, total: null } }), { state: 'unavailable' });
  assert.deepEqual(await pinsOf({ state: 'tooOld' }), { state: 'tooOld', version: '4.33.0' });
  assert.deepEqual(await pinsOf({ state: 'failed' }), { state: 'failed' });
  assert.deepEqual(await pinsOf(null, { engine: { state: 'missing' } }), { state: 'missing' });
});

test('one entry: the id as it is, the text without control characters', async () => {
  const { store, args } = setup({
    answers: { show: { state: 'ok', value: { state: 'shown', content_type: 'knowledge', project: 'a\u0007b', text: 'x\u0007\ty\n' } } },
  });
  assert.deepEqual(await store.entry('-x1'), { state: 'shown', type: 'knowledge', project: 'ab', text: 'x\ty\n' });
  assert.deepEqual(args(), [['panel', 'show', '-x1', '--json']]);
});

test('one entry: every way it is not shown', async () => {
  const entryOf = (answer, more) => setup({ answers: { show: answer }, ...more }).store.entry('a');
  assert.deepEqual(await entryOf({ state: 'ok', value: { state: 'gone' } }), { state: 'gone' });
  assert.deepEqual(await entryOf({ state: 'ok', value: { state: 'unreadable' } }), { state: 'unreadable' });
  assert.deepEqual(await entryOf({ state: 'ok', value: { state: 'shown' } }), { state: 'unreadable' });
  assert.deepEqual(await entryOf({ state: 'failed' }), { state: 'unreadable' });
  assert.deepEqual(await entryOf({ state: 'tooOld' }), { state: 'tooOld', version: '4.33.0' });
  assert.deepEqual(await entryOf(null, { engine: { state: 'missing' } }), { state: 'missing' });
});

test('status is read anew after forget, and a read begun before it is not kept', async () => {
  const { store, seen } = setup();
  const early = store.status('/a');
  store.forget();
  await early;
  await store.status('/a');
  assert.equal(seen.runs.length, 2);
  await store.status('/a');
  assert.equal(seen.runs.length, 2);
  store.forget();
  await store.status('/a');
  assert.equal(seen.runs.length, 3);
});

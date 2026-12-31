import test from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { createActions } from './actions.js';

const HOME = path.resolve('/home/x');
const READY = { state: 'ready', root: '/i', binary: '/i/engine', version: '4.33.0' };

const done = (value, isError = false) => ({
  state: 'ok',
  value: { state: 'done', result: { content: [{ type: 'text', text: typeof value === 'string' ? value : JSON.stringify(value) }], isError } },
});

// `answer` is what a run gives, or a function of the request.
function setup({ answer = done({}), engine = READY } = {}) {
  const seen = { runs: [], logs: [], requests: [] };
  const actions = createActions({
    find: () => engine,
    run: async (options) => {
      seen.runs.push(options);
      const request = JSON.parse(options.input);
      seen.requests.push(request);
      return typeof answer === 'function' ? answer(request) : answer;
    },
    settings: async () => ({ installDir: '', dataDir: '' }),
    home: HOME,
    env: { HOME },
    now: () => 5,
    log: (line) => seen.logs.push(line),
  });
  return { actions, seen };
}

test('the request is on standard input, not in an argument, with a limit of 60 s', async () => {
  const { actions, seen } = setup({ answer: done({ id: 'a' }) });
  await actions.change({ do: 'add', text: 'secret text', projectDir: null, pin: false });
  assert.deepEqual(seen.runs[0].args, ['panel', 'act']);
  assert.equal(seen.runs[0].timeoutMs, 60000);
  assert.deepEqual(seen.requests[0], { tool: 'memory_store', arguments: { content: 'secret text', pinned: false } });
});

test('add: the project folder is sent for this project', async () => {
  const { actions, seen } = setup({ answer: done({ id: 'a' }) });
  assert.deepEqual(await actions.change({ do: 'add', text: 't', projectDir: '/work/a', pin: true }), { state: 'done' });
  assert.equal(seen.requests[0].projectDir, '/work/a');
  assert.equal(seen.requests[0].arguments.pinned, true);
});

test('each change is one tool', async () => {
  const answers = { memory_update: { updated: true }, memory_delete: { deleted: true }, memory_pin: { success: true }, memory_unpin: { success: true } };
  const { actions, seen } = setup({ answer: (request) => done(answers[request.tool]) });
  for (const action of [{ do: 'edit', id: 'a', text: 'new' }, { do: 'forget', id: 'a' }, { do: 'pin', id: 'a' }, { do: 'unpin', id: 'a' }]) {
    assert.deepEqual(await actions.change(action), { state: 'done' }, action.do);
  }
  assert.deepEqual(seen.requests[0].arguments, { id: 'a', content: 'new' });
  assert.deepEqual(seen.requests.map((one) => one.tool), ['memory_update', 'memory_delete', 'memory_pin', 'memory_unpin']);
});

test('a change the tool did not make says so', async () => {
  const notDone = async (action, answer) => (await setup({ answer }).actions.change(action)).message;
  const tooLong = done('Invalid arguments: hot entries are limited to 1200 chars', true);
  assert.equal(await notDone({ do: 'pin', id: 'a' }, tooLong), 'too long to pin');
  assert.equal(await notDone({ do: 'add', text: 't', projectDir: null, pin: true }, tooLong), 'too long to pin');
  assert.equal(await notDone({ do: 'add', text: 't', projectDir: null, pin: false }, done('Internal error', true)), 'could not add');
  assert.equal(await notDone({ do: 'edit', id: 'a', text: 't' }, done({ updated: false })), 'could not save');
  assert.equal(await notDone({ do: 'forget', id: 'a' }, done({ deleted: false })), 'could not forget');
  assert.equal(await notDone({ do: 'unpin', id: 'a' }, done('Invalid arguments: not pinned', true)), 'could not unpin');
  assert.equal(await notDone({ do: 'add', text: 't', projectDir: '/n', pin: false }, { state: 'ok', value: { state: 'refused', reason: 'noProject' } }),
    'this folder names no project: choose Everywhere');
});

test('a change that may or may not have happened says that', async () => {
  const { actions } = setup({ answer: { state: 'failed', reason: 'SIGKILL' } });
  assert.deepEqual(await actions.change({ do: 'forget', id: 'a' }), { state: 'notDone', message: 'it may not have happened' });
});

test('changes run one at a time, and one that fails does not stop the next', async () => {
  const order = [];
  const { actions } = setup({
    answer: async (request) => {
      order.push(`start ${request.arguments.id}`);
      await new Promise((resolve) => setTimeout(resolve, 20));
      order.push(`end ${request.arguments.id}`);
      if (request.arguments.id === 'a') throw new Error('boom');
      return done({ deleted: true });
    },
  });
  const [first, second] = await Promise.allSettled([actions.change({ do: 'forget', id: 'a' }), actions.change({ do: 'forget', id: 'b' })]);
  assert.equal(first.status, 'rejected');
  assert.deepEqual(second.value, { state: 'done' });
  assert.deepEqual(order, ['start a', 'end a', 'start b', 'end b']);
});

test('check: ready with the pin limit', async () => {
  const { actions, seen } = setup({ answer: { state: 'ok', value: { state: 'ready', pinMaxChars: 1200 } } });
  assert.deepEqual(await actions.check(), { state: 'ready', pinMaxChars: 1200 });
  assert.deepEqual(seen.requests[0], {});
});

test('off, and why', async () => {
  const reason = async (options) => (await setup(options).actions.check()).reason;
  assert.equal(await reason({ answer: { state: 'tooOld' } }), 'tooOld');
  assert.equal(await reason({ answer: { state: 'ok', value: { state: 'refused', reason: 'embedder' } } }), 'embedder');
  assert.equal(await reason({ answer: { state: 'failed', reason: 'exit 1' } }), 'failed');
  assert.equal(await reason({ engine: { state: 'missing' } }), 'missing');
  assert.deepEqual(await setup({ answer: { state: 'tooOld' } }).actions.change({ do: 'pin', id: 'a' }), { state: 'off', reason: 'tooOld' });
});

test('no text of a request is logged', async () => {
  const { actions, seen } = setup({ answer: { state: 'failed', reason: 'exit 1' } });
  await actions.change({ do: 'add', text: 'secret', projectDir: null, pin: false });
  await actions.search({ kind: 'memory', query: 'secret' });
  assert.equal(seen.logs.length, 2);
  assert.ok(seen.logs.every((line) => !line.includes('secret')), seen.logs.join());
});

test('search: rows with their note, and the text of a remote one', async () => {
  const results = [
    { id: 'a', content_type: 'memory', tier: 'warm', preview: 'tabs', project: 'o/r' },
    { id: 'k', content_type: 'knowledge', tier: 'cold', preview: 'doc', remote: true, content: 'whole' },
  ];
  const { actions, seen } = setup({ answer: done({ results }) });
  const answer = await actions.search({ kind: 'memory', query: 'q'.repeat(1999) + '😀' });
  assert.equal(answer.state, 'ready');
  assert.deepEqual(answer.rows.map((one) => [one.id, one.note, one.text]), [['a', 'o/r', null], ['k', 'no source', 'whole']]);
  assert.equal(seen.requests[0].arguments.query, 'q'.repeat(1999));
});

test('duplicates: the groups of two or more', async () => {
  const member = (id) => ({ id, preview: id });
  const { actions, seen } = setup({
    answer: done({ scannedMemories: 2, scannableMemories: 3, nearDuplicates: [{ members: [member('a'), member('b')] }, { members: [member('c')] }] }),
  });
  const answer = await actions.duplicates();
  assert.equal(seen.requests[0].tool, 'insights');
  assert.deepEqual([answer.state, answer.scanned, answer.scannable], ['ready', 2, 3]);
  assert.deepEqual(answer.groups.map((group) => group.map((one) => one.id)), [['a', 'b']]);
});

test('a change that waited too long behind another is not run', async () => {
  let clock = 0;
  const seen = [];
  const actions = createActions({
    find: () => READY,
    run: async (options) => {
      seen.push(JSON.parse(options.input).tool);
      clock += 45_000; // the scan takes this long
      return done({ scannedMemories: 0, scannableMemories: 0, nearDuplicates: [] });
    },
    settings: async () => ({ installDir: '', dataDir: '' }),
    home: HOME,
    env: { HOME },
    now: () => clock,
    log: () => {},
  });
  const [, second] = await Promise.all([actions.duplicates(), actions.change({ do: 'forget', id: 'a' })]);
  assert.deepEqual(second, { state: 'notDone', message: 'busy with another request: nothing was changed, try again' });
  assert.deepEqual(seen, ['insights']);
});

test('a run that was cut off for its time says so', async () => {
  const { actions } = setup({ answer: { state: 'failed', reason: 'SIGKILL' } });
  assert.deepEqual(await actions.duplicates(), { state: 'off', reason: 'slow' });
  assert.deepEqual(await actions.search({ kind: 'memory', query: 'q' }), { state: 'off', reason: 'slow' });
});

test('why a text was not saved: too long, or a store that could not be written', async () => {
  const notDone = async (action, text) => (await setup({ answer: done(text, true) }).actions.change(action)).message;
  const long = 'Invalid arguments: Content exceeds maximum length of 100000 characters';
  const busy = 'Internal error: SqliteException. Check server logs for details.';
  for (const action of [{ do: 'edit', id: 'a', text: 't' }, { do: 'add', text: 't', projectDir: null, pin: false }]) {
    assert.equal(await notDone(action, long), 'too long to save', action.do);
    assert.equal(await notDone(action, busy), 'the memory store is busy or could not be written: try again', action.do);
  }
  assert.equal(await notDone({ do: 'forget', id: 'a' }, busy), 'the memory store is busy or could not be written: try again');
});

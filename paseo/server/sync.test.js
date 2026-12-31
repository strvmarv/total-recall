import test from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { createSync } from './sync.js';

const HOME = path.resolve('/home/x');
const READY = { state: 'ready', root: '/i', binary: '/i/engine', version: '4.33.0' };
const NOW = 10_000_000;

const ok = (value) => ({ state: 'ok', value });
const JOINED = ok({
  git: {
    state: 'joined', remote: 'owner/repo', branch: 'main',
    lastSuccess: NOW - 4 * 60_000, lastError: false, waiting: 2, blocked: 0,
  },
});

// `answers` gives a read's result by its arguments, without `panel` and `--json`.
function setup({ answers = {}, engine = READY, env = { HOME }, home = HOME, check, exec } = {}) {
  let changes = 0;
  const seen = { runs: [], execs: [], logs: [], engine, answers: { sync: JOINED, ...answers } };
  const sync = createSync({
    find: () => seen.engine,
    run: async (options) => {
      seen.runs.push(options.args);
      return seen.answers[options.args.slice(1, -1).join(' ')];
    },
    exec: async (options) => {
      seen.execs.push(options);
      return exec ? exec(options) : { exitCode: 0, stderr: '' };
    },
    check: check ?? (async () => ({ state: 'ready', pinMaxChars: 1200 })),
    settings: async () => ({ installDir: '', dataDir: '' }),
    now: () => NOW,
    home,
    env,
    log: (line) => seen.logs.push(line),
    onChanged: () => { changes += 1; },
  });
  return { sync, seen, changes: () => changes };
}

test('view: a joined machine', async () => {
  const { sync, seen } = setup();
  const view = await sync.view();
  assert.deepEqual(seen.runs, [['panel', 'sync', '--json']]);
  assert.equal(view.state, 'ready');
  assert.equal(view.isJoined, true);
  assert.equal(view.note, 'synced 4m');
  assert.ok(view.lines.includes('owner/repo · main'), view.lines.join());
  assert.ok(view.lines.includes('2 waiting for you'), view.lines.join());
  assert.equal(view.canSync, true);
  assert.deepEqual([view.waiting, view.blocked, view.isRunning, view.ending], [2, 0, false, null]);
});

test('view: not set up gives the command, for a terminal', async () => {
  const { sync } = setup({ answers: { sync: ok({ git: { state: 'notSetUp' } }) } });
  const view = await sync.view();
  assert.equal(view.canSync, false);
  assert.equal(view.isJoined, false);
  assert.ok(view.lines.includes('total-recall sync join <address>'), view.lines.join());
  assert.ok(view.lines.includes('run it in a terminal'), view.lines.join());
  assert.ok(view.lines.every((line) => !line.includes('Claude')), view.lines.join());
});

test('view: a git section that cannot be read is a failed read, so that what was shown stays', async () => {
  const { sync } = setup({ answers: { sync: ok({ git: null }) } });
  assert.deepEqual(await sync.view(), { state: 'failed' });
});

test('item: a command to type names total-recall, so that it is not the system\'s `sync`', async () => {
  const review = { kind: 'new-pin', tooLong: true, texts: [] };
  const { sync } = setup({ answers: { 'review show a': ok({ reviews: [review] }) } });
  const item = await sync.item({ kind: 'new-pin', id: 'a' });
  assert.deepEqual(item.lines, ['total-recall sync review show a', 'run it in a terminal']);
});

test('no engine, no folder, an old engine', async () => {
  assert.deepEqual(await setup({ answers: { sync: { state: 'tooOld' } } }).sync.view(), { state: 'tooOld' });
  for (const options of [{ engine: { state: 'missing' } }, { env: {}, home: null }]) {
    const { sync, seen } = setup(options);
    const state = options.engine ? 'missing' : 'noFolder';
    assert.deepEqual(await sync.view(), { state });
    assert.deepEqual(await sync.list({ waiting: 0, held: 0 }), { state });
    assert.deepEqual(await sync.item({ kind: 'conflict', id: 'a' }), { state });
    assert.equal(seen.runs.length, 0);
  }
});

test('list: what waits and what is held back', async () => {
  const items = [
    { kind: 'new-pin', id: 'a', preview: 'use tabs' },
    { kind: 'held-back', id: 'b', preview: 'token', reason: 'secret-detected' },
  ];
  const { sync } = setup({ answers: { review: ok({ items }) } });
  const answer = await sync.list({ waiting: 0, held: 0 });
  assert.deepEqual(answer.sections.map((one) => one.title), ['WAITING FOR YOU (1)', 'HELD BACK (1)']);
  assert.deepEqual(answer.sections.flatMap((one) => one.rows), [
    { key: 'new-pin:a', kind: 'new-pin', id: 'a', label: 'New pin', preview: 'use tabs' },
    { key: 'held-back:b', kind: 'held-back', id: 'b', label: 'Looks like a secret', preview: 'token' },
  ]);
});

test('list: fifty to a page', async () => {
  const items = Array.from({ length: 51 }, (_, i) => ({ kind: 'new-pin', id: `n${i}`, preview: 'p' }));
  const [section] = (await setup({ answers: { review: ok({ items }) } }).sync.list({ waiting: 0, held: 0 })).sections;
  assert.equal(section.rows.length, 50);
  assert.equal(section.hasMore, true);
  assert.equal(section.range, '1-50 of 51');
});

test('item: a conflict, with what asks a second time', async () => {
  const review = {
    kind: 'conflict', hash: 'h1',
    texts: [{ source: 'local entry', text: 'mine' }, { source: 'loser', loser: 1, text: 'theirs' }],
  };
  const { sync, seen } = setup({ answers: { 'review show a': ok({ reviews: [review] }) } });
  const item = await sync.item({ kind: 'conflict', id: 'a' });
  assert.deepEqual(seen.runs, [['panel', 'review', 'show', 'a', '--json']]);
  assert.equal(item.hash, 'h1');
  assert.ok(item.lines.includes('mine') && item.lines.includes('theirs'), item.lines.join());
  assert.deepEqual(item.buttons[0], { key: 'keep', label: 'Keep current', confirm: null });
  assert.equal(item.buttons[1].key, 'swap:1');
  assert.equal(item.buttons[1].confirm.label, 'Confirm use loser 1');
  assert.match(item.buttons[1].confirm.warning, /replaces that change/);
});

test('item: a held-back secret', async () => {
  const heldBack = { state: 'shown', reason: 'secret-detected', text: 'token=abc', hash: 'h2' };
  const { sync } = setup({ answers: { 'review show b': ok({ reviews: [], heldBack }) } });
  const item = await sync.item({ kind: 'held-back', id: 'b' });
  assert.equal(item.hash, 'h2');
  assert.deepEqual(item.buttons, [
    { key: 'unblock', label: 'Unblock', confirm: { label: 'Confirm unblock', warning: 'the memory will be published' } },
  ]);
});

test('a failed read logs the command and the reason, never the id', async () => {
  const failed = { state: 'failed', reason: 'exit 1' };
  const { sync, seen } = setup({ answers: { sync: failed, 'review show secret-id': failed } });
  assert.deepEqual(await sync.view(), { state: 'failed' });
  assert.deepEqual(await sync.item({ kind: 'conflict', id: 'secret-id' }), { state: 'failed' });
  assert.deepEqual(seen.logs, ['panel sync failed: exit 1', 'panel review failed: exit 1']);
});

const settle = () => new Promise((resolve) => setImmediate(resolve));

test('a write runs only when the check answers ready', async () => {
  const { sync, seen } = setup({ check: async () => ({ state: 'off', reason: 'version' }) });
  assert.deepEqual(await sync.syncNow(), { state: 'off', reason: 'version' });
  assert.deepEqual(await sync.answer({ kind: 'new-pin', id: 'a', action: 'approve', hash: 'h' }), { state: 'off', reason: 'version' });
  assert.equal(seen.execs.length, 0);
});

test('sync now: one at a time, started at once, and how it ended', async () => {
  let end;
  const { sync, seen } = setup({ exec: () => new Promise((resolve) => { end = resolve; }) });
  const both = await Promise.all([sync.syncNow(), sync.syncNow()]);
  assert.deepEqual(both, [{ state: 'started' }, { state: 'running' }]);
  assert.equal(seen.execs.length, 1);
  assert.deepEqual(seen.execs[0].args, ['sync', 'now']);
  assert.equal(seen.execs[0].timeoutMs, 600_000);
  assert.deepEqual([(await sync.view()).isRunning, (await sync.view()).canSync], [true, false]);
  end({ exitCode: 0, stderr: '' });
  await settle();
  const view = await sync.view();
  assert.deepEqual([view.isRunning, view.ending], [false, 'total-recall: sync finished']);
});

test('sync now: a run cut off, a lock held, and no engine', async () => {
  for (const [result, ending] of [
    [{ exitCode: null, stderr: '' }, 'total-recall: sync failed; ask for sync status to see why'],
    [{ exitCode: 1, stderr: 'refused: busy: x\n' }, 'total-recall: a sync is already running'],
  ]) {
    const { sync } = setup({ exec: async () => result });
    await sync.syncNow();
    await settle();
    assert.equal((await sync.view()).ending, ending);
  }
  const { sync, seen } = setup({ engine: { state: 'missing' } });
  assert.deepEqual(await sync.syncNow(), { state: 'off', reason: 'missing' });
  assert.deepEqual(await sync.syncNow(), { state: 'off', reason: 'missing' });
  assert.equal(seen.execs.length, 0);
});

test('an answer is one command, with the hash the person saw', async () => {
  const { sync, seen } = setup();
  const answers = [
    [{ kind: 'new-pin', id: 'a', action: 'approve', hash: 'h' }, ['sync', 'review', 'approve', 'a', '--shown', 'h']],
    [{ kind: 'conflict', id: 'a', action: 'swap:2', hash: 'h' }, ['sync', 'review', 'swap', 'a', '--shown', 'h', '--loser', '2']],
    [{ kind: 'held-back', id: 'a', action: 'unblock', hash: 'h' }, ['sync', 'unblock', 'a', '--shown', 'h']],
    [{ kind: 'held-delete', id: 'a', action: 'accept', hash: null }, ['sync', 'review', 'accept', 'a']],
  ];
  for (const [asked, args] of answers) {
    assert.deepEqual(await sync.answer(asked), { state: 'done' });
    assert.deepEqual(seen.execs.at(-1).args, args);
    assert.equal(seen.execs.at(-1).timeoutMs, 60_000);
  }
});

test('an answer that is refused, or that did not end', async () => {
  const asked = { kind: 'new-pin', id: 'a', action: 'approve', hash: 'h' };
  const refused = setup({ exec: async () => ({ exitCode: 1, stderr: 'note: x\nrefused: stale-item: it changed since it was shown\n' }) });
  assert.deepEqual(await refused.sync.answer(asked), { state: 'refused', message: 'it changed since it was shown' });
  const cut = setup({ exec: async () => ({ exitCode: null, stderr: '' }) });
  assert.deepEqual(await cut.sync.answer(asked), { state: 'refused', message: 'the answer may not have happened' });
  assert.ok([...refused.seen.logs, ...cut.seen.logs].every((line) => !line.includes('changed')));
});

test('one answer at a time, and none that cannot be given', async () => {
  let end;
  const { sync, seen } = setup({ exec: () => new Promise((resolve) => { end = resolve; }) });
  const asked = { kind: 'new-pin', id: 'a', action: 'approve', hash: 'h' };
  const first = sync.answer(asked);
  assert.deepEqual(await sync.answer(asked), { state: 'refused', message: 'another answer is running' });
  await settle();
  end({ exitCode: 0, stderr: '' });
  assert.deepEqual(await first, { state: 'done' });
  assert.deepEqual(await sync.answer({ ...asked, id: '-x' }), { state: 'refused', message: 'cannot be answered: its id starts with -' });
  assert.deepEqual(await sync.answer({ ...asked, action: 'accept' }), { state: 'refused', message: 'that answer does not fit this item' });
  assert.equal(seen.execs.length, 1);
});

test('a run or an answer that ends says that the store has changed', async () => {
  const { sync, changes } = setup();
  await sync.answer({ kind: 'new-pin', id: 'a', action: 'approve', hash: 'h' });
  assert.equal(changes(), 1);
  await sync.syncNow();
  await settle();
  assert.equal(changes(), 2);
});

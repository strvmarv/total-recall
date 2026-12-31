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
  });
  return { sync, seen };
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

test('view: a section that cannot be read is unknown', async () => {
  const { sync } = setup({ answers: { sync: ok({}) } });
  assert.deepEqual((await sync.view()).lines, ['unknown']);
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

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  recordAgents, recordTurnEnd, hideEnded, isPersonPrompt, backgroundOf, isBusy, isIdle, runningOf,
} from './agents-logic.js';

const info = (id, status, more = {}) => ({ id, status, type: 'Explore', description: `agent ${id}`, ...more });
const agent = (id, status, more = {}) => ({
  id, parentId: null, description: `agent ${id}`, type: 'Explore', status, isHidden: false, endedAs: null, isInferred: false, ...more,
});
const statuses = (record) => record.map((one) => one.status);
const task = (description, more = {}) => ({ type: 'shell', status: 'running', description, ...more });
const FOOTNOTE = "* as of the last turn's end";

test('recordAgents adds a new agent, and follows the list after that', () => {
  const first = recordAgents([], [info('a', 'running')]);
  assert.deepEqual(first, [agent('a', 'running')]);
  assert.deepEqual(recordAgents(first, [info('a', 'waiting'), info('b', 'pending', { parentId: 'a' })]),
    [agent('a', 'waiting'), agent('b', 'pending', { parentId: 'a' })]);
});

test('recordAgents words the three final statuses', () => {
  const listed = [info('a', 'completed'), info('b', 'failed'), info('c', 'killed')];
  assert.deepEqual(statuses(recordAgents([], listed)), ['done', 'failed', 'stopped']);
});

test('a live agent gone from the list is ended, and a done one stays done', () => {
  for (const status of ['pending', 'running', 'waiting', 'idle']) {
    assert.deepEqual(statuses(recordAgents(recordAgents([], [info('a', status)]), [])), ['ended'], status);
  }
  for (const [listed, shown] of [['completed', 'done'], ['failed', 'failed'], ['killed', 'stopped']]) {
    const gone = recordAgents(recordAgents([], [info('a', listed)]), []);
    assert.deepEqual(statuses(recordAgents(gone, [])), [shown]);
  }
});

test('a turn end says how a gone agent finished, whether it comes before or after the read that misses it', () => {
  const cases = [['answer', 'done'], ['aborted', 'stopped'], ['refusal', 'failed'], ['error', 'failed']];
  const running = recordAgents([], [info('a', 'running')]);
  for (const [reason, shown] of cases) {
    assert.deepEqual(statuses(recordAgents(recordTurnEnd(running, 'a', reason), [])), [shown], `before ${reason}`);
    assert.deepEqual(statuses(recordTurnEnd(recordAgents(running, []), 'a', reason)), [shown], `after ${reason}`);
  }
});

test('recordTurnEnd leaves alone what it does not know', () => {
  const running = recordAgents([], [info('a', 'running')]);
  assert.deepEqual(recordTurnEnd(running, 'zz', 'answer'), running);
  assert.deepEqual(recordTurnEnd(running, 'a', 'something'), running);
});

test('a listed agent shows the list\'s status over its turn end', () => {
  const answered = recordTurnEnd(recordAgents([], [info('a', 'running')]), 'a', 'answer');
  const idle = recordAgents(answered, [info('a', 'idle')]);
  assert.deepEqual(statuses(idle), ['idle']);
  assert.deepEqual(statuses(recordAgents(idle, [])), ['done']);
  assert.deepEqual(statuses(recordAgents(recordAgents(idle, [info('a', 'killed')]), [])), ['stopped']);
});

test('an agent busy again forgets its last turn end', () => {
  const answered = recordTurnEnd(recordAgents([], [info('a', 'running')]), 'a', 'answer');
  const woken = recordAgents(recordAgents(answered, [info('a', 'idle')]), [info('a', 'running')]);
  assert.deepEqual(statuses(recordAgents(woken, [])), ['ended']);
});

test('hideEnded hides the ended agents; a hidden one is unhidden when live, and dropped when gone', () => {
  const record = recordAgents([], [info('a', 'completed'), info('b', 'running'), info('c', 'idle')]);
  const hidden = hideEnded(record);
  assert.deepEqual(hidden.map((one) => one.isHidden), [true, false, false]);
  assert.equal(recordAgents(hidden, [info('a', 'completed')])[0].isHidden, true);
  assert.equal(recordAgents(hidden, [info('a', 'running')])[0].isHidden, false);
  assert.equal(recordAgents(hidden, [info('a', 'idle')])[0].isHidden, false);
  assert.deepEqual(recordAgents(hidden, []).map((one) => one.id), ['b', 'c']);
  assert.deepEqual(hideEnded(recordAgents(record, [])).map((one) => one.isHidden), [true, true, true]);
});

test('isPersonPrompt is true only for a prompt the person sent', () => {
  for (const kind of ['composer', 'sdk', 'bridge']) assert.equal(isPersonPrompt(kind), true, kind);
  for (const kind of ['task-notification', 'scheduled-trigger', 'peer', undefined]) {
    assert.equal(isPersonPrompt(kind), false, String(kind));
  }
});

test('backgroundOf drops the agents\' own entries, and answers null without a list', () => {
  const tasks = [
    { id: '1', type: 'shell', status: 'running', description: 'npm test' },
    { id: '2', type: 'subagent', status: 'running', description: 'x' },
    { id: '3', type: 'teammate', status: 'running', description: 'y' },
  ];
  assert.deepEqual(backgroundOf(tasks), [task('npm test')]);
  assert.deepEqual(backgroundOf([]), []);
  for (const none of [undefined, null, 'x', {}]) assert.equal(backgroundOf(none), null);
});

test('isBusy and isIdle say whether any recorded agent is', () => {
  for (const status of ['pending', 'running', 'waiting']) {
    assert.equal(isBusy([agent('a', 'done'), agent('b', status)]), true, status);
  }
  assert.equal(isBusy([agent('a', 'idle'), agent('b', 'done')]), false);
  assert.equal(isIdle([agent('a', 'idle')]), true);
  assert.equal(isIdle([agent('a', 'running')]), false);
});

test('runningOf draws agents as a tree, then background tasks, with the footnote and the note', () => {
  const record = [
    agent('a', 'running', { description: 'Survey panel code' }),
    agent('b', 'idle'),
    agent('c', 'done', { parentId: 'a' }),
    agent('d', 'waiting', { parentId: 'c' }),
  ];
  assert.deepEqual(runningOf(record, [task('npm run test:shim')]), {
    rows: [
      'running Explore Survey panel code',
      '  done Explore agent c',
      '    waiting Explore agent d',
      'idle Explore agent b',
      'running* shell npm run test:shim',
      FOOTNOTE,
    ],
    note: '3 running*',
  });
  assert.deepEqual(runningOf(record, []).note, '2 running');
  assert.equal(runningOf(record, []).rows.includes(FOOTNOTE), false);
});

test('runningOf draws a child of a missing, hidden or cyclic parent at the top level', () => {
  const record = [
    agent('a', 'running', { parentId: 'gone' }),
    agent('h', 'done', { isHidden: true }),
    agent('b', 'running', { parentId: 'h' }),
    agent('c', 'running', { parentId: 'd' }),
    agent('d', 'running', { parentId: 'c' }),
    agent('e', 'running', { parentId: 'e' }),
  ];
  assert.deepEqual(runningOf(record, []).rows,
    ['a', 'b', 'c', 'd', 'e'].map((id) => `running Explore agent ${id}`));
});

test('runningOf has no note without a busy agent or background task, and is null with nothing', () => {
  assert.deepEqual(runningOf([agent('a', 'idle'), agent('b', 'done')], []).note, null);
  assert.equal(runningOf([], []), null);
  assert.equal(runningOf([agent('a', 'done', { isHidden: true })], []), null);
});

test('runningOf makes a description one plain line, and leaves the words before it intact', () => {
  const description = `first\nsecond\u0007\u200b ${'x'.repeat(1000)}`;
  const [row] = runningOf([agent('a', 'running', { description })], []).rows;
  assert.match(row, /^running Explore first second x+…$/);
  assert.ok(row.length < 250);
  const [background] = runningOf([], [task(description)]).rows;
  assert.match(background, /^running\* shell first second x+…$/);
});

test('runningOf keeps 8 rows: live agents first, then background tasks, then ended agents', () => {
  const record = [
    agent('e1', 'done'), agent('e2', 'ended'), agent('e3', 'failed'),
    agent('l1', 'running'), agent('l2', 'idle'), agent('l3', 'pending'), agent('l4', 'waiting'), agent('l5', 'running'),
  ];
  const { rows, note } = runningOf(record, [task('one'), task('two')]);
  assert.deepEqual(rows, [
    'failed Explore agent e3',
    'running Explore agent l1', 'idle Explore agent l2', 'pending Explore agent l3', 'waiting Explore agent l4',
    'running Explore agent l5',
    'running* shell one', 'running* shell two',
    '+2 more', FOOTNOTE,
  ]);
  assert.equal(note, '6 running*');
});

test('runningOf shows the footnote for a note that counts background tasks cut by the cap', () => {
  const record = Array.from({ length: 8 }, (_, i) => agent(`l${i}`, 'running'));
  const { rows, note } = runningOf(record, [task('one')]);
  assert.equal(note, '9 running*');
  assert.deepEqual(rows.slice(8), ['+1 more', FOOTNOTE]);
});

test('runningOf puts a live child at the top level when the cap leaves its ended parent out', () => {
  const record = [agent('p', 'done'), ...Array.from({ length: 8 }, (_, i) => agent(`l${i}`, 'running', { parentId: i === 0 ? 'p' : null }))];
  const { rows } = runningOf(record, []);
  assert.equal(rows[0], 'running Explore agent l0');
  assert.deepEqual(rows.slice(8), ['+1 more']);
});

test('runningOf keeps the newest ended agents that fit, and none with no row free', () => {
  const live = (count) => Array.from({ length: count }, (_, i) => agent(`l${i}`, 'running'));
  const record = [agent('e1', 'done'), agent('e2', 'done'), agent('e3', 'done'), ...live(6)];
  assert.deepEqual(runningOf(record, []).rows.slice(0, 2), ['done Explore agent e2', 'done Explore agent e3']);
  const full = runningOf([agent('e1', 'done'), ...live(8)], []);
  assert.deepEqual(full.rows.slice(8), ['+1 more']);
  assert.equal(full.rows.includes('done Explore agent e1'), false);
});

test('a later turn end rewrites a status an earlier one gave, but not one the list gave', () => {
  const running = recordAgents([], [info('a', 'running')]);
  const answered = recordAgents(recordTurnEnd(running, 'a', 'answer'), []);
  assert.deepEqual(statuses(recordTurnEnd(answered, 'a', 'error')), ['failed']);
  assert.deepEqual(statuses(recordAgents(recordTurnEnd(answered, 'a', 'error'), [])), ['failed']);
  const late = recordTurnEnd(recordAgents(running, []), 'a', 'answer');
  assert.deepEqual(statuses(recordTurnEnd(late, 'a', 'aborted')), ['stopped']);
  const listed = recordAgents([], [info('a', 'completed')]);
  for (const record of [listed, recordAgents(listed, [])]) {
    assert.deepEqual(statuses(recordTurnEnd(record, 'a', 'error')), ['done']);
  }
});

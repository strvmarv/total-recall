import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  recordAgents, recordTurnEnd, hideEnded, isPersonPrompt, backgroundOf, isBusy, isIdle, runningOf,
} from './agents-logic.js';

const info = (id, status, more = {}) => ({ id, status, type: 'Explore', description: `agent ${id}`, ...more });
const agent = (id, status, more = {}) => ({
  id, parentId: null, description: `agent ${id}`, type: 'Explore', status, startedAt: 0, isHidden: false, endedAs: null, isInferred: false, ...more,
});
const statuses = (record) => record.map((one) => one.status);
const task = (description, more = {}) => ({ id: description, type: 'shell', status: 'running', description, startedAt: 0, ...more });
const FOOTNOTE = "* as of the last turn's end";
// The rows as their words; the colours have a test of their own.
const drawn = (record, background) => {
  const model = runningOf(record, background);
  const words = (row) => (typeof row === 'string' ? row : `${row.indent}${row.status}${row.rest}`);

  return model && { ...model, rows: model.rows.map(words) };
};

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
  assert.deepEqual(backgroundOf(tasks), [task('npm test', { id: '1' })]);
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
  assert.deepEqual(drawn(record, [task('npm run test:shim', { startedAt: 1 })]), {
    rows: [
      'running* shell npm run test:shim',
      'running Explore Survey panel code',
      '  done Explore agent c',
      '    waiting Explore agent d',
      'idle Explore agent b',
      FOOTNOTE,
    ],
    note: '3 running*',
  });
  assert.deepEqual(drawn(record, []).note, '2 running');
  assert.equal(drawn(record, []).rows.includes(FOOTNOTE), false);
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
  // Of equal age, the one seen later is the newer.
  assert.deepEqual(drawn(record, []).rows,
    ['e', 'd', 'c', 'b', 'a'].map((id) => `running Explore agent ${id}`));
});

test('runningOf has no note without a busy agent or background task, and is null with nothing', () => {
  assert.deepEqual(drawn([agent('a', 'idle'), agent('b', 'done')], []).note, null);
  assert.equal(drawn([], []), null);
  assert.equal(drawn([agent('a', 'done', { isHidden: true })], []), null);
});

test('runningOf makes a description one plain line, and leaves the words before it intact', () => {
  const description = `first\nsecond\u0007\u200b ${'x'.repeat(1000)}`;
  const [row] = drawn([agent('a', 'running', { description })], []).rows;
  assert.match(row, /^running Explore first second x+…$/);
  assert.ok(row.length < 250);
  const [background] = drawn([], [task(description)]).rows;
  assert.match(background, /^running\* shell first second x+…$/);
});

test('recordAgents takes the start time from the list, and keeps it when a read lacks it', () => {
  const first = recordAgents([], [info('a', 'running', { startTime: 50 })]);
  assert.equal(first[0].startedAt, 50);
  assert.equal(recordAgents(first, [info('a', 'completed')])[0].startedAt, 50);
});

test('backgroundOf stamps a task when first seen, and keeps the stamp by its id', () => {
  const listed = (...ids) => ids.map((id) => ({ id, type: 'shell', status: 'running', description: id }));
  const first = backgroundOf(listed('one'), [], 10);
  const second = backgroundOf(listed('one', 'two'), first, 20);
  assert.deepEqual(second.map((one) => one.startedAt), [10, 20]);
});

test('runningOf lists busy rows first, then the rest, each newest first, agents and tasks mixed', () => {
  const record = [
    agent('old', 'running', { startedAt: 1 }),
    agent('fin', 'done', { startedAt: 2 }),
    agent('new', 'waiting', { startedAt: 4 }),
    agent('last', 'failed', { startedAt: 5 }),
  ];
  assert.deepEqual(drawn(record, [task('mid', { startedAt: 3 })]).rows, [
    'waiting Explore agent new',
    'running* shell mid',
    'running Explore agent old',
    'failed Explore agent last',
    'done Explore agent fin',
    FOOTNOTE,
  ]);
});

test('runningOf sorts each parent\'s children, and raises a parent with a busy descendant', () => {
  const record = [
    agent('p', 'done', { startedAt: 1 }),
    agent('c1', 'done', { parentId: 'p', startedAt: 3 }),
    agent('c2', 'running', { parentId: 'p', startedAt: 2 }),
    agent('q', 'done', { startedAt: 9 }),
  ];
  assert.deepEqual(drawn(record, []).rows, [
    'done Explore agent p',
    '  running Explore agent c2',
    '  done Explore agent c1',
    'done Explore agent q',
  ]);
});

test('runningOf keeps 8 rows, busy ones before newer ended ones', () => {
  const record = [
    agent('p', 'running', { startedAt: 10 }),
    ...Array.from({ length: 8 }, (_, i) => agent(`c${i}`, 'done', { parentId: 'p', startedAt: 20 + i })),
    agent('q', 'running', { startedAt: 1 }),
  ];
  const { rows } = drawn(record, []);
  assert.deepEqual(rows, [
    'running Explore agent p',
    ...[7, 6, 5, 4, 3, 2].map((i) => `  done Explore agent c${i}`),
    'running Explore agent q',
    '+2 more',
  ]);
});

test('runningOf shows the footnote for a note that counts background tasks cut by the cap', () => {
  const record = Array.from({ length: 8 }, (_, i) => agent(`l${i}`, 'running', { startedAt: 2 }));
  const { rows, note } = drawn(record, [task('one', { startedAt: 1 })]);
  assert.equal(note, '9 running*');
  assert.deepEqual(rows.slice(8), ['+1 more', FOOTNOTE]);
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

test('runningOf colours the status alone: busy orange, done green, failed red, the rest dim', () => {
  const words = ['pending', 'running', 'waiting', 'done', 'failed', 'idle', 'stopped', 'ended'];
  const record = words.map((status, i) => agent(status, status, { startedAt: words.length - i }));
  const rows = runningOf(record, [task('shell', { startedAt: 0, status: 'running' })]).rows.slice(0, 8);
  assert.deepEqual(rows.map((row) => [row.status, row.color]), [
    ['pending', 'claude'], ['running', 'claude'], ['waiting', 'claude'], ['running*', 'claude'],
    ['done', 'success'], ['failed', 'error'], ['idle', null], ['stopped', null],
  ]);
  assert.deepEqual(rows[0], { indent: '', status: 'pending', color: 'claude', rest: ' Explore agent pending' });
});

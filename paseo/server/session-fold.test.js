import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { answerTextOf, emptyFold, foldItem, toolNameOf, viewOf } from './session-fold.js';

const TIMELINE = JSON.parse(fs.readFileSync(new URL('./fixtures/claude-timeline.json', import.meta.url), 'utf8'));
const SERVER = 'plugin_total-recall_total-recall';

let ids = 0;
const call = (tool, input, answer, more = {}) => ({
  type: 'tool_call', callId: `call-${ids += 1}`, name: tool, mcp: { server: SERVER, tool }, status: 'completed',
  detail: { type: 'unknown', input, output: { output: answer } }, ...more,
});
const found = (...entries) => ({
  results: entries.map(([id, content]) => ({ content_type: 'memory', entry: { id, content, project: null, created_at: 1 } })),
});
const fold = (...items) => items.reduce(foldItem, emptyFold());
const view = (...items) => viewOf(fold(...items), { since: null, turnEnds: 0 });
const idsOf = (list) => list.rows.map((row) => row.id);

test('folds a Claude timeline', () => {
  const result = viewOf(fold(...TIMELINE), { since: 5, turnEnds: 2 });
  assert.deepEqual(result.counts, { searches: 1, used: 1, stored: 1 });
  assert.deepEqual(result.recalled, {
    rows: [
      { id: 'm1', type: 'memory', project: 'acme/widgets', preview: 'The login page lives in app/login', isRemote: false },
      { id: 'm2', type: 'memory', project: null, preview: 'Redirects are absolute', isRemote: false },
    ],
    older: 0,
  });
  assert.deepEqual(idsOf(result.stored), ['m3']);
  assert.equal(result.server.storage, 'git');
  assert.equal(result.server.isFallback, false);
  assert.equal(result.since, 5);
  assert.equal(result.turnEnds, 2);
  assert.equal(result.pinsRevision, 1); // session_start may have moved memories
});

test('the newest search is on top, and rows past the page are a number', () => {
  const many = Array.from({ length: 25 }, (_, i) => [`x${i}`, 'text']);
  const result = view(call('memory_search', {}, found(...many)), call('memory_search', {}, found(['new', 'text'])));
  assert.equal(result.counts.searches, 2);
  assert.equal(result.recalled.rows[0].id, 'new');
  assert.equal(result.recalled.rows.length, 20);
  assert.equal(result.recalled.older, 6);
});

test('feedback that a memory was not used counts nowhere', () => {
  assert.equal(view(call('memory_feedback', { used: false }, { updated: true })).counts.used, 0);
});

test('a call counts once, when it has ended', () => {
  const done = call('memory_search', {}, found(['a', 'text']));
  const running = { ...done, status: 'running', detail: { type: 'unknown', input: {}, output: null } };
  assert.equal(view(running).counts.searches, 0);
  assert.equal(view(running, done, done, { ...done }).counts.searches, 1);
});

test('a failed or canceled call counts nothing', () => {
  for (const status of ['failed', 'canceled']) {
    const result = view(call('memory_search', {}, found(['a', 'text']), { status }));
    assert.equal(result.counts.searches, 0);
    assert.deepEqual(result.recalled.rows, []);
  }
});

test('a deleted memory leaves the lists, and a change of the pins is told', () => {
  const store = call('memory_store', { content: 'text' }, { id: 'a' });
  const before = view(store);
  assert.deepEqual(idsOf(before.stored), ['a']);
  const after = view(store, call('memory_delete', { id: 'a' }, { deleted: true }));
  assert.deepEqual(idsOf(after.stored), []);
  assert.equal(after.pinsRevision, before.pinsRevision + 1);
});

test('session_start tells of the server, and an unreadable later one does not take it back', () => {
  const start = call('session_start', {}, { storage: 'sqlite (cortex failed)', smokeTest: { passed: false } });
  const { server } = view(start, call('session_start', {}, 'cut {'));
  assert.equal(server.storage, 'sqlite (cortex failed)');
  assert.equal(server.isFallback, true);
  assert.equal(server.isSelfTestFailed, true);
  assert.equal(view().server, null);
});

test('which calls are total-recall\'s', () => {
  const of = (server) => toolNameOf({ type: 'tool_call', name: 'x', mcp: { server, tool: 'memory_search' } });
  for (const server of [SERVER, 'total-recall', 'total_recall']) assert.equal(of(server), 'mcp__total-recall__memory_search');
  for (const server of ['my-total-recall-notes', 'github', 'nototal-recall']) assert.equal(of(server), null);

  const named = (name) => toolNameOf({ type: 'tool_call', name });
  assert.equal(named('mcp__plugin_total-recall_total-recall__kb_search'), 'mcp__total-recall__kb_search');
  assert.equal(named('mcp__total-recall__kb_search'), 'mcp__total-recall__kb_search');
  assert.equal(named('kb_search'), null);
  assert.equal(toolNameOf({ type: 'user_message', text: 'mcp__total-recall__kb_search' }), null);
});

test('reads an answer in each shape it comes in', () => {
  const answer = found(['a', 'text']);
  const text = JSON.stringify(answer);
  const readable = [
    { output: answer }, { output: text }, text, answer,
    { content: [{ type: 'text', text }] }, { output: { content: [{ type: 'text', text }] } }, [{ type: 'text', text }],
  ];
  const unreadable = [{ output: text.slice(0, -5) }, 'plain words', [1, 2], [], null, undefined, 7, { output: null }];
  for (const [shapes, rows] of [[readable, ['a']], [unreadable, []]]) {
    for (const output of shapes) {
      const result = view({ ...call('memory_search', {}, null), detail: { type: 'unknown', input: {}, output } });
      assert.equal(result.counts.searches, 1, JSON.stringify(output));
      assert.deepEqual(idsOf(result.recalled), rows, JSON.stringify(output));
    }
  }
  assert.equal(answerTextOf(undefined), undefined);
  assert.equal(view({ ...call('memory_store', {}, null), detail: undefined }).counts.stored, 1);
});

test('an item that changes nothing gives the same fold', () => {
  const before = fold(...TIMELINE);
  for (const item of TIMELINE) assert.equal(foldItem(before, item), before);
});

const listed = (...tasks) => ({ tasks: tasks.map(([id, subject, status]) => ({ id, subject, status })) });

test('tasks come from total-recall task calls, the latest answer winning', () => {
  const one = call('task_create', {}, listed(['1', 'a', 'pending']));
  const two = call('task_update', {}, listed(['1', 'a', 'completed'], ['2', 'b', 'in_progress']));
  assert.deepEqual(view(one, two).tasks, [
    { id: '1', subject: 'a', status: 'completed' }, { id: '2', subject: 'b', status: 'in_progress' },
  ]);
});

test('a failed or unreadable task call keeps the list', () => {
  const one = call('task_create', {}, listed(['1', 'a', 'pending']));
  const bad = call('task_list', {}, 'not json');
  const failed = call('task_update', {}, listed(), { status: 'failed' });
  assert.equal(view(one, bad, failed).tasks.length, 1);
});

test('todo items win over task calls, and the latest one counts', () => {
  const todo = (...items) => ({ type: 'todo', items });
  const result = view(
    call('task_create', {}, listed(['1', 'from a call', 'pending'])),
    todo({ text: 'old', completed: false }),
    todo({ text: 'x', completed: true }, { text: 'y', completed: false, status: 'in_progress', id: 'k' }),
  );
  assert.deepEqual(result.tasks, [
    { id: 'todo-1', subject: 'x', status: 'completed' }, { id: 'k', subject: 'y', status: 'in_progress' },
  ]);
});

test('Claude Code TodoWrite calls are read', () => {
  const write = {
    type: 'tool_call', callId: 'tw', name: 'TodoWrite', status: 'completed',
    detail: { type: 'unknown', input: { todos: [{ content: 'z', status: 'pending' }] }, output: null },
  };
  assert.deepEqual(view(write).tasks, [{ id: 'todo-1', subject: 'z', status: 'pending' }]);
});

test('an emptied todo list is no list, and later task calls show', () => {
  const todo = (...items) => ({ type: 'todo', items });
  const before = [call('task_create', {}, listed(['1', 'old call', 'pending'])), todo({ text: 'x' }), todo()];
  assert.deepEqual(view(...before).tasks, []);
  const after = view(...before, call('task_create', {}, listed(['2', 'new', 'pending'])));
  assert.deepEqual(after.tasks.map((one) => one.subject), ['new']);
});

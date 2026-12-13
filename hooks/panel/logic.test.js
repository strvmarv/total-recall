import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  parseStatus, storageOf, sessionStorage, movesMemories, choiceOnClose, isDue, counterOf, countAfter, tasksAfter, tasksText, parseChoice,
  canDock, paneWanted, isBarShown, hasSidebarButton, barText, agoText, sidebarModel, cardText,
} from './logic.js';

const PLUGIN = 'mcp__plugin_total-recall_total-recall__';
const STANDALONE = 'mcp__total-recall__';

test('parseStatus reads one JSON object and nothing else', () => {
  const none = { storage: null, pins: null, memory: null, knowledge: null };
  const full = {
    storage: 'sqlite',
    pins: { count: 3, tokens: 157 },
    memory: { hot: 1, warm: 103, cold: 0 },
    knowledge: { collections: 5, chunks: 10876 },
  };
  assert.deepEqual(parseStatus(`${JSON.stringify(full)}\n`), full);
  assert.deepEqual(parseStatus('{"storage":null,"pins":null,"memory":null,"knowledge":null}'), none);
  // An engine before the two counts answers without them.
  assert.deepEqual(parseStatus('{"storage":"sqlite","pins":{"count":0,"tokens":0}}'),
    { ...none, storage: 'sqlite', pins: { count: 0, tokens: 0 } });

  for (const stdout of ['', 'oops', '[1]', 'null', '3', '"sqlite"', '{}\n{}']) {
    assert.equal(parseStatus(stdout), null, JSON.stringify(stdout));
  }

  // Names it does not know are ignored, at the top and inside a value.
  assert.deepEqual(parseStatus('{"storage":"git","later":1,"pins":{"count":1,"tokens":40,"more":true},'
    + '"memory":{"hot":0,"warm":0,"cold":0,"more":1},"knowledge":{"collections":0,"chunks":0,"more":1}}'),
  {
    storage: 'git',
    pins: { count: 1, tokens: 40 },
    memory: { hot: 0, warm: 0, cold: 0 },
    knowledge: { collections: 0, chunks: 0 },
  });

  // A half-formed value is unknown, never 0, and drops no other.
  const halves = {
    pins: ['{"count":3}', '{"tokens":3}', '{"count":-1,"tokens":0}', '{"count":0,"tokens":-1}',
      '{"count":1.5,"tokens":0}', '{"count":"3","tokens":157}', '{}', '[]', '3'],
    memory: ['{"hot":1,"warm":2}', '{"warm":2,"cold":3}', '{"hot":1,"cold":3}', '{"hot":-1,"warm":0,"cold":0}',
      '{"hot":0,"warm":1.5,"cold":0}', '{"hot":0,"warm":0,"cold":"3"}', '{}', '[]', '3'],
    knowledge: ['{"collections":1}', '{"chunks":1}', '{"collections":-1,"chunks":0}',
      '{"collections":0,"chunks":0.5}', '{"collections":"1","chunks":1}', '{}', '[]', '3'],
  };
  for (const [name, values] of Object.entries(halves)) {
    for (const value of values) {
      assert.deepEqual(parseStatus(JSON.stringify({ ...full, [name]: JSON.parse(value) })),
        { ...full, [name]: null }, `${name} ${value}`);
    }
  }
  assert.deepEqual(parseStatus('{"storage":7}'), none);
});

test('storageOf reads the storage of a session_start result text', () => {
  assert.equal(storageOf('{"sessionId":"s","storage":"sqlite","context":""}'), 'sqlite');
  assert.equal(storageOf('{"storage":"sqlite (git failed)"}'), 'sqlite (git failed)');
  for (const text of ['', 'oops', 'null', '[]', '3', '{}', '{"storage":7}', '{"storage":null}', '{"storage":""}',
    '{"context":{"storage":"sqlite"}}', undefined]) {
    assert.equal(storageOf(text), null, JSON.stringify(text));
  }
});

test('sessionStorage reads only the main loop\'s successful session_start', () => {
  const ran = { result: 'r', text: '{"storage":"cortex"}' };
  for (const tool of ['mcp__plugin_total-recall_total-recall__session_start', 'mcp__total-recall__session_start']) {
    assert.equal(sessionStorage(tool, ran, false), 'cortex');
    assert.equal(sessionStorage(tool, ran, true), null);
    assert.equal(sessionStorage(tool, { ...ran, isError: true }, false), null);
    assert.equal(sessionStorage(tool, { deny: 'no' }, false), null);
    assert.equal(sessionStorage(tool, { result: 'r', text: 'oops' }, false), null);
  }
  for (const tool of ['session_start', 'mcp__other__session_start', 'mcp__total-recall__session_end']) {
    assert.equal(sessionStorage(tool, ran, false), null, tool);
  }
});

test('movesMemories names the successful calls that move, pin or remove memories', () => {
  const moving = [
    'memory_demote', 'memory_promote', 'memory_delete', 'memory_pin', 'memory_unpin', 'compact_now',
    'session_start', 'session_refresh', 'session_end',
  ];
  for (const prefix of ['mcp__plugin_total-recall_total-recall__', 'mcp__total-recall__']) {
    for (const name of moving) {
      assert.equal(movesMemories(`${prefix}${name}`, { result: 'r' }), true, name);
      assert.equal(movesMemories(`${prefix}${name}`, { result: 'r', isError: true }), false, name);
      assert.equal(movesMemories(`${prefix}${name}`, { deny: 'no' }), false, name);
    }
    for (const name of ['memory_search', 'memory_store', 'memory_update', 'kb_remove']) {
      assert.equal(movesMemories(`${prefix}${name}`, { result: 'r' }), false, name);
    }
  }
  for (const tool of ['memory_demote', 'mcp__other__memory_demote', 'Bash']) {
    assert.equal(movesMemories(tool, { result: 'r' }), false, tool);
  }
});

test('isDue waits a minute after a success and ten seconds after a failure', () => {
  assert.equal(isDue(null, 0), true);
  assert.equal(isDue(undefined, 0), true);
  const at = 1_000_000;
  assert.equal(isDue({ at, isOk: false }, at + 9999), false);
  assert.equal(isDue({ at, isOk: false }, at + 10000), true);
  assert.equal(isDue({ at, isOk: true }, at + 10000), false);
  assert.equal(isDue({ at, isOk: true }, at + 59999), false);
  assert.equal(isDue({ at, isOk: true }, at + 60000), true);
});

test('counterOf names the counter of a tool under either total-recall prefix', () => {
  for (const prefix of [PLUGIN, STANDALONE]) {
    assert.equal(counterOf(`${prefix}memory_search`, {}), 'searches');
    assert.equal(counterOf(`${prefix}kb_search`, {}), 'searches');
    assert.equal(counterOf(`${prefix}memory_store`, {}), 'stored');
    assert.equal(counterOf(`${prefix}memory_get`, {}), null);
    assert.equal(counterOf(`${prefix}constructor`, {}), null);
    // Feedback counts as used unless it says the memory was not.
    for (const input of [{}, { used: true }, { used: null }, { used: 'false' }, undefined]) {
      assert.equal(counterOf(`${prefix}memory_feedback`, input), 'used', JSON.stringify(input));
    }
    assert.equal(counterOf(`${prefix}memory_feedback`, { used: false }), null);
    // `used` is the feedback's argument alone.
    assert.equal(counterOf(`${prefix}memory_search`, { used: false }), 'searches');
  }
  assert.equal(counterOf('mcp__other__memory_search', {}), null);
  assert.equal(counterOf('memory_search', {}), null);
  assert.equal(counterOf('Bash', {}), null);
});

test('countAfter counts only a call that succeeded', () => {
  const counts = { searches: 2, used: 1, stored: 5 };
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_search`, {}, {}), { searches: 3, used: 1, stored: 5 });
  assert.deepEqual(countAfter(counts, `${STANDALONE}memory_store`, {}, { isError: false }),
    { searches: 2, used: 1, stored: 6 });
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_feedback`, {}, {}), { searches: 2, used: 2, stored: 5 });
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_feedback`, { used: false }, {}), counts);
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_search`, {}, { deny: 'not allowed' }), counts);
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_search`, {}, { deny: '' }), counts);
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_store`, {}, { isError: true }), counts);
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_feedback`, {}, { isError: true }), counts);
  assert.deepEqual(countAfter(counts, 'Bash', {}, {}), counts);
  assert.deepEqual(counts, { searches: 2, used: 1, stored: 5 }, 'the input is not changed');

  // The counts are the mod's own, so a missing object or key is a true 0. Counts kept by the mod as it
  // was before have no `used`.
  assert.deepEqual(countAfter({ searches: 2, stored: 1 }, 'Bash', {}, {}), { searches: 2, used: 0, stored: 1 });
  assert.deepEqual(countAfter({ searches: 2, stored: 1 }, `${PLUGIN}memory_feedback`, {}, {}),
    { searches: 2, used: 1, stored: 1 });
  assert.deepEqual(countAfter(undefined, `${PLUGIN}memory_search`, {}, {}), { searches: 1, used: 0, stored: 0 });
  assert.deepEqual(countAfter({ searches: 2 }, `${PLUGIN}memory_store`, {}, {}), { searches: 2, used: 0, stored: 1 });
  assert.deepEqual(countAfter(undefined, 'Bash', {}, {}), { searches: 0, used: 0, stored: 0 });
  assert.deepEqual(countAfter({}, `${PLUGIN}memory_store`, {}, { isError: true }), { searches: 0, used: 0, stored: 0 });
});

const task = (id, subject, status = 'pending') => ({ id, subject, status });
const made = (id) => ({ result: { task: { id, subject: 'as saved' } }, text: 'created' });
const updated = { result: { success: true, taskId: '1', updatedFields: ['status'] } };
const after = (tasks, tool, input, ran, isSubagent = false) => tasksAfter(tasks, { tool, input, ran, isSubagent });

test('tasksAfter folds the task calls that succeeded', () => {
  const one = after([], 'TaskCreate', { subject: 'brainstorm', description: 'd' }, made('1'));
  assert.deepEqual(one, [task('1', 'brainstorm')]);
  assert.deepEqual(after(undefined, 'TaskCreate', { subject: 'brainstorm' }, made('1')), one);
  const two = after(one, 'TaskCreate', { subject: 'spec review' }, made('2'));
  assert.deepEqual(two, [task('1', 'brainstorm'), task('2', 'spec review')]);
  assert.deepEqual(one, [task('1', 'brainstorm')], 'the input is not changed');
  // An id that comes again replaces its task.
  assert.deepEqual(after(two, 'TaskCreate', { subject: 'again' }, made('1')),
    [task('1', 'again'), task('2', 'spec review')]);

  assert.deepEqual(after(two, 'TaskUpdate', { taskId: '2', status: 'in_progress' }, updated),
    [task('1', 'brainstorm'), task('2', 'spec review', 'in_progress')]);
  assert.deepEqual(after(two, 'TaskUpdate', { taskId: '1', status: 'completed', subject: 'sketch' }, updated),
    [task('1', 'sketch', 'completed'), task('2', 'spec review')]);
  assert.deepEqual(after(two, 'TaskUpdate', { taskId: '1', subject: 'sketch' }, updated),
    [task('1', 'sketch'), task('2', 'spec review')]);
  // An update of something else keeps both.
  assert.deepEqual(after(two, 'TaskUpdate', { taskId: '1', owner: 'me', status: 'blocked', subject: 7 }, updated), two);
  assert.deepEqual(after(two, 'TaskUpdate', { taskId: '1', status: 'deleted' }, updated), [task('2', 'spec review')]);
  assert.deepEqual(two, [task('1', 'brainstorm'), task('2', 'spec review')], 'the input is not changed');

  // TodoWrite replaces the list.
  const todos = [
    { content: 'first', status: 'completed', activeForm: 'a' },
    { content: 'second', status: 'in_progress', activeForm: 'b' },
    { content: 'third', status: 'pending', activeForm: 'c' },
  ];
  assert.deepEqual(after(two, 'TodoWrite', { todos }, { result: {} }), [
    task('todo-1', 'first', 'completed'), task('todo-2', 'second', 'in_progress'), task('todo-3', 'third'),
  ]);
  assert.deepEqual(after(two, 'TodoWrite', { todos: [] }, {}), []);
});

test('tasksAfter changes nothing for a call that failed or has an unexpected shape', () => {
  const tasks = [task('1', 'brainstorm')];
  const todos = [{ content: 'first', status: 'pending', activeForm: 'a' }];
  const calls = [
    ['TaskUpdate', { taskId: '9', status: 'completed' }, updated],
    ['TaskUpdate', { taskId: '9', status: 'deleted' }, updated],
    ['TaskUpdate', { status: 'completed' }, updated],
    ['TaskUpdate', { taskId: '1', status: 'completed' }, { result: { success: false, taskId: '1' } }],
    ['TaskUpdate', { taskId: '1', status: 'completed' }, { deny: 'no' }],
    ['TaskUpdate', { taskId: '1', status: 'completed' }, { ...updated, isError: true }],
    ['TaskUpdate', undefined, updated],
    // Only a result that says `success: true` is an update.
    ['TaskUpdate', { taskId: '1', status: 'completed' }, {}],
    ['TaskUpdate', { taskId: '1', status: 'completed' }, { result: {} }],
    ['TaskUpdate', { taskId: '1', status: 'completed' }, { result: 'updated' }],
    ['TaskUpdate', { taskId: '1', status: 'completed' }, { result: { success: 'true' } }],
    ['TaskCreate', { subject: 'x' }, { deny: '' }],
    ['TaskCreate', { subject: 'x' }, { ...made('2'), isError: true }],
    ['TaskCreate', { subject: 'x' }, {}],
    ['TaskCreate', { subject: 'x' }, { result: 'created' }],
    ['TaskCreate', { subject: 'x' }, { result: { task: null } }],
    ['TaskCreate', { subject: 'x' }, { result: { task: { subject: 'x' } } }],
    ['TaskCreate', { subject: 'x' }, { result: { task: { id: 2 } } }],
    ['TaskCreate', {}, made('2')],
    ['TaskCreate', undefined, made('2')],
    ['TodoWrite', { todos }, { deny: 'no' }],
    ['TodoWrite', { todos }, { isError: true }],
    ['TodoWrite', { todos: 'none' }, {}],
    ['TodoWrite', {}, {}],
    ['Bash', { command: 'ls' }, made('2')],
  ];
  for (const [tool, input, ran] of calls) {
    assert.deepEqual(after(tasks, tool, input, ran), tasks, `${tool} ${JSON.stringify([input, ran])}`);
  }
  // A todo without its text is left out, and an unknown status reads as pending.
  assert.deepEqual(after(tasks, 'TodoWrite', { todos: [null, { status: 'completed' }, { content: 'x' }] }, {}),
    [task('todo-3', 'x')]);
});

test('tasksAfter takes only a listed task\'s update from a subagent', () => {
  const tasks = [task('1', 'brainstorm')];
  const todos = [{ content: 'first', status: 'pending', activeForm: 'a' }];

  assert.deepEqual(after(tasks, 'TaskCreate', { subject: 'x' }, made('2'), true), tasks);
  assert.deepEqual(after(tasks, 'TodoWrite', { todos }, {}, true), tasks);
  assert.deepEqual(after(tasks, 'TaskUpdate', { taskId: '9', status: 'completed' }, updated, true), tasks);
  assert.deepEqual(after(tasks, 'TaskUpdate', { taskId: '1', status: 'completed' }, updated, true),
    [task('1', 'brainstorm', 'completed')]);
});

test('tasksText counts the finished tasks, and says nothing without any', () => {
  assert.equal(tasksText([]), null);
  assert.equal(tasksText(undefined), null);
  assert.equal(tasksText([task('1', 'a')]), 'tasks 0/1');
  assert.equal(tasksText([task('1', 'a', 'completed'), task('2', 'b', 'completed'), task('3', 'c', 'in_progress'),
    task('4', 'd'), task('5', 'e')]), 'tasks 2/5');
});

test('parseChoice reads one word, trimmed and in any case', () => {
  for (const word of ['sidebar', 'line', 'off', 'status']) assert.equal(parseChoice(word), word);
  assert.equal(parseChoice(' Line '), 'line');
  assert.equal(parseChoice('OFF\n'), 'off');
  for (const args of ['', '   ', 'sidebar now', 'on', 'lines']) assert.equal(parseChoice(args), null, JSON.stringify(args));
});

const wide = { isFullscreen: true, columns: 110 };
const narrow = { isFullscreen: true, columns: 109 };
const mainScreen = { isFullscreen: false, columns: 200 };

test('choiceOnClose saves line for the close mark, and nothing for any other close', () => {
  assert.equal(choiceOnClose('person'), 'line');
  for (const kind of ['plugin', 'unload', undefined]) assert.equal(choiceOnClose(kind), null);
});

test('canDock needs the fullscreen layout and 110 columns', () => {
  assert.equal(canDock(wide), true);
  assert.equal(canDock({ isFullscreen: true, columns: 200 }), true);
  for (const seen of [narrow, mainScreen, { isFullscreen: true }, { columns: 200 }, {}, null, undefined]) {
    assert.equal(canDock(seen), false, JSON.stringify(seen));
  }
});

test('paneWanted is true for the sidebar where it can dock', () => {
  assert.equal(paneWanted('sidebar', wide), true);
  assert.equal(paneWanted('line', wide), false);
  assert.equal(paneWanted('off', wide), false);
  for (const seen of [narrow, mainScreen, null]) assert.equal(paneWanted('sidebar', seen), false);
});

test('isBarShown is true for line, and for sidebar while no pane shows', () => {
  assert.equal(isBarShown('line', false), true);
  assert.equal(isBarShown('line', true), true);
  assert.equal(isBarShown('sidebar', false), true);
  assert.equal(isBarShown('sidebar', true), false);
  assert.equal(isBarShown('off', false), false);
  assert.equal(isBarShown('off', true), false);
});

test('hasSidebarButton is true for line, and for sidebar where asking would dock it', () => {
  for (const seen of [wide, narrow, mainScreen, null]) {
    assert.equal(hasSidebarButton('line', seen), true);
    assert.equal(hasSidebarButton('off', seen), false);
  }
  assert.equal(hasSidebarButton('sidebar', wide), true);
  for (const seen of [narrow, mainScreen, null]) assert.equal(hasSidebarButton('sidebar', seen), false);
});

test('barText draws each state', () => {
  const at = (searches, stored) => ({ searches, stored });
  const ready = (pins) => ({ storage: 'sqlite', pins });

  assert.equal(barText({ engine: 'ready', status: ready({ count: 3, tokens: 157 }), counts: at(14, 3) }),
    '● total-recall · 3 pins ~157 tok · searches 14 · stored 3');
  assert.equal(barText({ engine: 'ready', status: ready({ count: 1, tokens: 40 }), counts: at(0, 0) }),
    '● total-recall · 1 pin ~40 tok · searches 0 · stored 0');
  assert.equal(barText({ engine: 'ready', status: ready({ count: 0, tokens: 0 }), counts: at(0, 0) }),
    '● total-recall · 0 pins · searches 0 · stored 0');
  assert.equal(barText({ engine: 'ready', status: ready(null), counts: at(14, 3) }),
    '● total-recall · searches 14 · stored 3');
  assert.equal(barText({ engine: 'missing', status: null, counts: at(0, 0) }),
    '● total-recall · engine not installed yet · searches 0 · stored 0');
  assert.equal(barText({ engine: 'failed', status: null, counts: at(2, 0) }),
    '● total-recall · status unavailable · searches 2 · stored 0');
  assert.equal(barText({ engine: 'pending', status: null, counts: at(0, 0) }),
    '● total-recall · searches 0 · stored 0');

  // A half-formed pins value is left out, as parseStatus leaves it out.
  for (const pins of [{}, { count: 3 }, { tokens: 3 }, { count: -1, tokens: 0 }, { count: '3', tokens: 157 }]) {
    assert.equal(barText({ engine: 'ready', status: ready(pins), counts: at(1, 2) }),
      '● total-recall · searches 1 · stored 2', JSON.stringify(pins));
  }
  // Missing counts read as 0.
  assert.equal(barText({ engine: 'pending', status: null }), '● total-recall · searches 0 · stored 0');
  assert.equal(barText({ engine: 'pending', status: null, counts: {} }), '● total-recall · searches 0 · stored 0');
  assert.equal(barText({ engine: 'pending', status: null, counts: { searches: 4 } }),
    '● total-recall · searches 4 · stored 0');
});

test('barText counts the tasks after stored', () => {
  const counts = { searches: 14, used: 9, stored: 3 };
  const status = { storage: 'sqlite', pins: { count: 3, tokens: 69 } };
  const tasks = [task('1', 'a', 'completed'), task('2', 'b', 'completed'), task('3', 'c'), task('4', 'd'), task('5', 'e')];

  assert.equal(barText({ engine: 'ready', status, counts, tasks }),
    '● total-recall · 3 pins ~69 tok · searches 14 · stored 3 · tasks 2/5');
  assert.equal(barText({ engine: 'failed', status: null, counts, tasks }),
    '● total-recall · status unavailable · searches 14 · stored 3 · tasks 2/5');
  assert.equal(barText({ engine: 'ready', status, counts, tasks: [] }),
    '● total-recall · 3 pins ~69 tok · searches 14 · stored 3');
});

test('agoText says the whole minutes since the answer', () => {
  const at = 1_000_000;
  assert.equal(agoText(at, at), 'checked 0m ago');
  assert.equal(agoText(at, at + 59_999), 'checked 0m ago');
  assert.equal(agoText(at, at + 60_000), 'checked 1m ago');
  assert.equal(agoText(at, at + 125_000), 'checked 2m ago');
  assert.equal(agoText(at, at + 3_600_000), 'checked 60m ago');
  // A clock set back says nothing negative.
  assert.equal(agoText(at, at - 120_000), 'checked 0m ago');
});

const STATUS = {
  storage: 'sqlite',
  pins: { count: 3, tokens: 69 },
  memory: { hot: 0, warm: 103, cold: 0 },
  knowledge: { collections: 5, chunks: 10876 },
};
const MODEL = {
  engine: 'ready',
  status: STATUS,
  storage: null,
  at: 1_000_000,
  now: 1_060_000,
  counts: { searches: 14, used: 9, stored: 3 },
  tasks: [],
};
const section = (model, key) => sidebarModel(model).sections.find((one) => one.key === key);
const keys = (model) => sidebarModel(model).sections.map((one) => one.key);

test('sidebarModel builds the status line and the sections', () => {
  const tasks = [task('1', 'brainstorm', 'completed'), task('2', 'spec review', 'in_progress'), task('3', 'sign-off')];

  assert.deepEqual(sidebarModel({ ...MODEL, tasks }), {
    statusLine: { text: '● ready · sqlite', checked: 'checked 1m ago' },
    sections: [
      {
        key: 'session', title: 'THIS SESSION', note: null,
        rows: ['searches 14   used 9', 'stored 3'], button: null,
      },
      { key: 'memory', title: 'MEMORY', note: null, rows: ['0 hot · 103 warm · 0 cold'], button: null },
      { key: 'pins', title: 'PINS', note: '3', rows: ['~69 tokens each injection'], button: null },
      { key: 'knowledge', title: 'KNOWLEDGE', note: null, rows: ['5 collections · 10,876 chunks'], button: null },
      {
        key: 'tasks', title: 'TASKS', note: '1 of 3',
        rows: ['✓ brainstorm', '● spec review', '○ sign-off'], button: 'clear',
      },
    ],
  });
});

test('sidebarModel says what the engine is doing, and when it answered only if it did', () => {
  const line = (more) => sidebarModel({ ...MODEL, ...more }).statusLine;

  assert.deepEqual(line({ storage: 'sqlite (git failed)' }),
    { text: '● ready · sqlite (git failed)', checked: 'checked 1m ago' });
  assert.equal(line({ status: { ...STATUS, storage: null } }).text, '● ready');
  assert.equal(line({ status: { ...STATUS, storage: null }, storage: 'git' }).text, '● ready · git');
  assert.deepEqual(line({ engine: 'missing', status: null, storage: 'git' }),
    { text: 'engine not installed yet', checked: null });
  assert.deepEqual(line({ engine: 'failed', status: null }), { text: 'status unavailable', checked: null });
  assert.deepEqual(line({ engine: 'pending', status: null, at: null }), { text: 'checking', checked: null });

  // Without a status the session and its tasks still show.
  const tasks = [task('1', 'a')];
  for (const engine of ['missing', 'failed', 'pending']) {
    assert.deepEqual(keys({ ...MODEL, engine, status: null }), ['session'], engine);
    assert.deepEqual(keys({ ...MODEL, engine, status: null, tasks }), ['session', 'tasks'], engine);
  }
});

test('sidebarModel leaves out what it cannot read', () => {
  // A status kept by the mod as it was before has no memory or knowledge, its counts no `used`.
  const old = {
    ...MODEL,
    status: { storage: 'sqlite', pins: { count: 3, tokens: 69 } },
    counts: { searches: 2, stored: 1 },
    tasks: undefined,
  };
  assert.deepEqual(keys(old), ['session', 'pins']);
  assert.deepEqual(section(old, 'session').rows, ['searches 2   used 0', 'stored 1']);
  assert.doesNotMatch(JSON.stringify(sidebarModel(old)), /undefined|NaN/);

  assert.deepEqual(keys({ ...MODEL, status: { ...STATUS, pins: null } }), ['session', 'memory', 'knowledge']);
  assert.deepEqual(keys({ ...MODEL, status: { ...STATUS, memory: null, knowledge: { chunks: 3 } } }),
    ['session', 'pins']);
  assert.deepEqual(section({ ...MODEL, counts: undefined }, 'session').rows, ['searches 0   used 0', 'stored 0']);
});

test('sidebarModel offers Compact with hot memories, and words each count', () => {
  const memory = (hot) => section({ ...MODEL, status: { ...STATUS, memory: { hot, warm: 2, cold: 3 } } }, 'memory');
  assert.deepEqual(memory(4).rows, ['4 hot · 2 warm · 3 cold']);
  assert.equal(memory(4).button, 'compact');
  assert.equal(memory(0).button, null);

  const none = section({ ...MODEL, status: { ...STATUS, pins: { count: 0, tokens: 0 } } }, 'pins');
  assert.deepEqual([none.note, none.rows], ['0', []]);

  const knowledge = (collections, chunks) => section(
    { ...MODEL, status: { ...STATUS, knowledge: { collections, chunks } } }, 'knowledge').rows;
  assert.deepEqual(knowledge(1, 1), ['1 collection · 1 chunk']);
  assert.deepEqual(knowledge(0, 0), ['0 collections · 0 chunks']);
  assert.deepEqual(knowledge(999, 1000), ['999 collections · 1,000 chunks']);
  assert.deepEqual(knowledge(1234, 1234567), ['1,234 collections · 1,234,567 chunks']);
});

// A control character makes Claude Code refuse the whole drawing.
test('sidebarModel keeps a task and the storage on one line without control characters', () => {
  const tasks = [{ id: '1', subject: 'one\r\ntwo\tthree\u001b[31m\u0007\u009bfour', status: 'pending' }];
  const model = sidebarModel({ engine: 'ready', status: null, storage: 'sql\u001bite', at: 0, now: 0, tasks });
  assert.deepEqual(model.sections.at(-1).rows, ['○ one two three [31m four']);
  assert.equal(model.statusLine.text, '● ready · sql ite');
});

test('cardText names this machine only for sqlite', () => {
  const card = (where) => [
    'total-recall is on',
    `It remembers corrections you make and recalls them later${where}.`,
    'This panel shows it working.',
  ];
  assert.deepEqual(cardText('sqlite'), card(', on this machine'));
  for (const storage of ['git', 'cortex', 'postgres', 'sqlite (git failed)', null, undefined]) {
    assert.deepEqual(cardText(storage), card(''), String(storage));
  }
});

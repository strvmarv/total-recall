import { test } from 'node:test';
import assert from 'node:assert/strict';
import { recordResult, withoutResult, withResultText,
  EMPTY_NOW, PAGE, PINS_MAX, TEXT_MAX, serverNameOf, recordCall, withoutId, changesPins, changesEntry, textOfAnswer,
  readEntry, readPinsPage, pinsOf, isDone, readDeleted, pinNotice, isFallbackStore, confirmLabel, confirmParts, nowModel,
  withoutDup, withDupText, recordDup, rowOf, labelWidthOf, readStorage,
} from './now-logic.js';

const PLUGIN = 'mcp__plugin_total-recall_total-recall__';
const STANDALONE = 'mcp__total-recall__';

const answered = (text) => ({ result: text, text });
const reply = (text, isError = false) => ({ content: [{ type: 'text', text }], isError });
const entry = (id, extra = {}) => ({ id, content: `text of ${id}`, project: null, created_at: 5, ...extra });
const search = (ids, type = 'memory', extra = {}) => JSON.stringify({
  retrievalId: 'r', results: ids.map((id) => ({ entry: entry(id, extra), score: 1, content_type: type })),
});
const got = (id, extra = {}, type = 'memory') => JSON.stringify({ tier: 'warm', content_type: type, entry: entry(id, extra) });
const listed = (ids) => JSON.stringify({
  entries: ids.map((id) => ({ ...entry(id), tier: 'hot', content_type: 'memory' })), count: ids.length, total: ids.length,
});
const range = (n, head = 'm') => Array.from({ length: n }, (_, i) => `${head}${i}`);
const recalled = (ids) => recordCall(EMPTY_NOW, `${PLUGIN}memory_search`, {}, answered(search(ids)));
const idsOf = (list) => list.rows.map((one) => one.id);

test('the constants and the empty view', () => {
  assert.deepEqual([PAGE, PINS_MAX, TEXT_MAX], [20, 200, 90000]);
  assert.deepEqual(EMPTY_NOW, {
    view: 'overview', recalled: { rows: [], older: [] }, stored: { rows: [], older: [] }, pins: null, recall: null, health: null,
  });
});

test('the server is told by the tool-name prefix', () => {
  assert.equal(serverNameOf(`${PLUGIN}status`), 'plugin:total-recall:total-recall');
  assert.equal(serverNameOf(`${STANDALONE}status`), 'total-recall');
  assert.equal(serverNameOf('mcp__other__status'), null);
  assert.equal(serverNameOf('Bash'), null);
});

test('a row has an id, a type, a project and a one-line preview', () => {
  const content = 'first\nsecond\u001b[1m';
  const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, { id: 'a' }, answered(got('a', { content, project: 'o/r' })));
  assert.deepEqual(now.recalled.rows, [{ id: 'a', type: 'memory', project: 'o/r', preview: 'first second [1m', isRemote: false }]);
  const long = recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, {}, answered(got('a', { content: 'x'.repeat(5000) })));
  assert.equal(long.recalled.rows[0].preview, `${'x'.repeat(199)}…`);
});

test('an entry without a usable id, type or text is no row', () => {
  for (const bad of [{ id: '' }, { id: 'x'.repeat(129) }, { id: 'a\nb' }, { id: 7 }, { content: null }, { content: 3 }]) {
    const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, {}, answered(got('a', bad)));
    assert.equal(now, EMPTY_NOW, JSON.stringify(bad));
  }
  assert.equal(recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, {}, answered(got('a', {}, 'skill'))), EMPTY_NOW);
  assert.equal(recalled(['x'.repeat(128)]).recalled.rows.length, 1);
});

test('a project name is cleaned wherever it is kept', () => {
  const project = `ev\nil\u001b${'p'.repeat(100)}`;
  const clean = `ev il ${'p'.repeat(53)}…`;
  const stored = recordCall(EMPTY_NOW, `${PLUGIN}memory_store`, { content: 'c', project }, answered('{"id":"a"}'));
  assert.equal(stored.stored.rows[0].project, clean);
  assert.equal(recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, {}, answered(got('a', { project }))).recalled.rows[0].project, clean);
  assert.equal(readEntry(reply(got('a', { project })), 'a').project, clean);
  assert.equal(readPinsPage(reply(JSON.stringify({ entries: [{ ...entry('a', { project }), content_type: 'memory' }] })))[0].project, clean);
  for (const empty of ['', '\u200b\n', 7, undefined]) {
    assert.equal(readEntry(reply(got('a', { project: empty })), 'a').project, null);
  }
});

test('only a kb_search result without a time is remote', () => {
  const at = (tool, extra) => recordCall(EMPTY_NOW, `${PLUGIN}${tool}`, {}, answered(search(['a'], 'knowledge', extra)))
    .recalled.rows[0];
  assert.equal(at('kb_search', { created_at: 0 }).isRemote, true);
  assert.equal(at('kb_search', { created_at: 5 }).isRemote, false);
  assert.equal(at('memory_search', { created_at: 0 }).isRemote, false);
  assert.equal(at('kb_search', {}).type, 'knowledge');
});

test('results go on top in their order, an id already listed moves, and 20 are kept', () => {
  let now = recordCall(EMPTY_NOW, `${PLUGIN}memory_search`, { query: 'q' }, answered(search(['a', 'b'])));
  now = recordCall(now, `${STANDALONE}memory_search`, { query: 'q' }, answered(search(['c', 'b'])));
  assert.deepEqual(idsOf(now.recalled), ['c', 'b', 'a']);
  const ids = range(25);
  now = recalled(ids);
  assert.equal(now.recalled.rows.length, 20);
  assert.deepEqual(now.recalled.older, ids.slice(20));
  now = recordCall(now, `${PLUGIN}memory_search`, {}, answered(search(['m22', 'm22'])));
  assert.deepEqual(idsOf(now.recalled), ['m22', ...ids.slice(0, 19)]);
  assert.deepEqual(now.recalled.older, ['m19', 'm20', 'm21', 'm23', 'm24']);
});

test('rows and older together hold at most 200 ids', () => {
  const now = recalled(range(250));
  assert.equal(now.recalled.older.length, 180);
});

test('the same answer again changes nothing', () => {
  const now = recalled(['a', 'b']);
  assert.equal(recordCall(now, `${PLUGIN}memory_search`, {}, answered(search(['a', 'b']))), now);
});

test('memory_store takes the id from the answer and the text from the call', () => {
  const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_store`, { content: 'kept', project: 'o/r' }, answered('{"id":"a"}'));
  assert.deepEqual(now.stored.rows, [{ id: 'a', type: 'memory', project: 'o/r', preview: 'kept', isRemote: false }]);
  assert.deepEqual(now.recalled.rows, []);
  const known = recordCall(EMPTY_NOW, `${PLUGIN}memory_store`, { content: 'k', contentType: 'knowledge' }, answered('{"id":"a"}'));
  assert.equal(known.stored.rows[0].type, 'knowledge');
});

test('memory_extract reads its entries as memories', () => {
  const text = JSON.stringify({
    stored: 2, entries: [{ id: 'a', type: 'fact', content: 'one' }, { id: 'b', type: 'decision', content: 'two' }],
  });
  const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_extract`, {}, answered(text));
  assert.deepEqual(idsOf(now.stored), ['a', 'b']);
  assert.equal(now.stored.rows[0].type, 'memory');
});

test('a denied or errored call, another tool and another server add nothing', () => {
  const text = search(['a']);
  for (const ran of [{ deny: 'no' }, { isError: true, text }, {}]) {
    assert.equal(recordCall(EMPTY_NOW, `${PLUGIN}memory_search`, {}, ran), EMPTY_NOW);
  }
  assert.equal(recordCall(EMPTY_NOW, `${PLUGIN}memory_list`, {}, answered(text)), EMPTY_NOW);
  assert.equal(recordCall(EMPTY_NOW, 'mcp__other__memory_search', {}, answered(text)), EMPTY_NOW);
});

test('an answer that is not one adds nothing', () => {
  for (const text of ['{"status":"not_ready","phase":"provisioning"}', 'Cortex is unreachable.', 'null', '[]',
    'Error: result exceeds the limit. Output saved to /tmp/x.txt']) {
    for (const tool of ['memory_search', 'kb_search', 'memory_get', 'memory_store', 'memory_extract', 'memory_delete']) {
      assert.equal(recordCall(EMPTY_NOW, `${PLUGIN}${tool}`, { content: 'c', id: 'a' }, answered(text)), EMPTY_NOW, `${tool} ${text}`);
    }
  }
});

test('a memory of invisible characters still has a label', () => {
  const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_store`, { content: '\u200b \n\u001b' }, answered('{"id":"a"}'));
  assert.equal(now.stored.rows[0].preview, '(no text)');
});

test('a delete takes the id out of both lists, the older ids and the pins', () => {
  let now = recalled(range(25));
  now = recordCall(now, `${PLUGIN}memory_store`, { content: 'c' }, answered('{"id":"m0"}'));
  now = { ...now, pins: pinsOf([readPinsPage(reply(listed(['m0', 'm22', 'z'])))]) };
  for (const id of ['m0', 'm22']) {
    const after = recordCall(now, `${PLUGIN}memory_delete`, { id }, answered('{"deleted":true}'));
    assert.deepEqual(after, withoutId(now, id));
    assert.ok(![...idsOf(after.recalled), ...after.recalled.older, ...idsOf(after.stored), ...after.pins.ids,
      ...idsOf(after.pins)].includes(id));
  }
  assert.equal(recordCall(now, `${PLUGIN}memory_delete`, { id: 'm0' }, answered('{"deleted":false}')).stored.rows.length, 0);
  assert.equal(withoutId(now, 'nobody'), now);
  assert.equal(withoutId(EMPTY_NOW, 'a'), EMPTY_NOW);
});

test('what makes the pinned list be read again', () => {
  const ok = answered('{}');
  const is = (tool, input, ran = ok) => changesPins(`${PLUGIN}${tool}`, input, ran);
  assert.equal(is('memory_pin', {}), true);
  assert.equal(is('memory_delete', {}), true);
  assert.equal(is('memory_update', {}), true);
  assert.equal(is('memory_store', { pinned: true }), true);
  assert.equal(is('memory_import', {}), true);
  assert.equal(is('memory_import', {}, { isError: true }), false);
  assert.equal(is('memory_import', {}, { deny: 'no' }), false);
  assert.equal(is('memory_store', {}), false);
  assert.equal(is('memory_search', {}), false);
  assert.equal(is('memory_update', {}, { isError: true }), false);
  assert.equal(is('memory_store', { pinned: true }, { deny: 'no' }), false);
  assert.equal(changesPins('mcp__other__memory_update', {}, ok), false);
});

test('an update rewrites the preview of a listed id where it stands', () => {
  let now = recalled(['a', 'b']);
  now = recordCall(now, `${PLUGIN}memory_store`, { content: 'old', project: 'o/r' }, answered('{"id":"b"}'));
  const update = (input, text = '{"updated":true}') => recordCall(now, `${PLUGIN}memory_update`, input, answered(text));
  const after = update({ id: 'b', content: 'new\nwords \u001b' });
  assert.deepEqual(idsOf(after.recalled), ['a', 'b']);
  assert.deepEqual([after.recalled.rows[1].preview, after.stored.rows[0].preview], ['new words', 'new words']);
  // Without a new project the one a row has stays.
  assert.equal(after.stored.rows[0].project, 'o/r');
  assert.equal(update({ id: 'b', content: 'n', project: ' p/\u001bq ' }).stored.rows[0].project, 'p/ q');
  assert.equal(update({ id: 'b', content: 'x'.repeat(5000) }).recalled.rows[1].preview.length <= 200, true);
  assert.equal(update({ id: 'b', content: ' ' }).recalled.rows[1].preview, '(no text)');
  for (const input of [{ id: 'z', content: 'c' }, { id: 'b', tags: [] }, { id: 'b', content: 5 }]) {
    assert.equal(update(input), now);
  }
  assert.equal(update({ id: 'b', content: 'c' }, '{"updated":false}'), now);
});

test('the text of an answer is its text blocks, and none of an error', () => {
  assert.equal(textOfAnswer({ content: [{ type: 'text', text: 'a' }, { type: 'image' }, { type: 'text', text: 'b' }] }), 'ab');
  assert.equal(textOfAnswer(reply('a', true)), null);
  for (const odd of [undefined, null, {}, { content: 'a' }]) assert.equal(textOfAnswer(odd), null);
});

test('an entry is read whole, gone or unreadable', () => {
  assert.deepEqual(readEntry(reply(got('a', { content: 'x\u001b\r\u0085\u0007y\n\tz', project: 'o/r' })), 'a'),
    { kind: 'entry', type: 'memory', project: 'o/r', text: 'xy\n\tz' });
  assert.equal(readEntry(reply(got('a', {}, 'knowledge')), 'a').type, 'knowledge');
  assert.deepEqual(readEntry(reply('null'), 'a'), { kind: 'gone' });
  const unreadable = { kind: 'unreadable' };
  for (const answer of [reply('null', true), reply('oops'), reply('{}'), reply('[]'), reply(got('b')),
    reply(got('a', {}, 'skill')), reply(got('a', { content: 4 })), undefined]) {
    assert.deepEqual(readEntry(answer, 'a'), unreadable);
  }
  assert.equal(readEntry(reply(got('a', { content: 'x'.repeat(90000) })), 'a').kind, 'entry');
  assert.deepEqual(readEntry(reply(got('a', { content: 'x'.repeat(90001) })), 'a'), unreadable);
});

test('the pinned list is its pages, ids once each and at most 200', () => {
  assert.deepEqual(readPinsPage(reply(listed([]))), []);
  assert.deepEqual(readPinsPage(reply(listed(['a'])))[0],
    { id: 'a', type: 'memory', project: null, preview: 'text of a', isRemote: false });
  assert.equal(readPinsPage(reply(listed(['a']), true)), null);
  assert.equal(readPinsPage(reply('{"total":0}')), null);
  // Leaving an entry out would make a full page look like the last one, and the count too small.
  const odd = JSON.stringify({ entries: [{ ...entry('a'), content_type: 'memory' }, { ...entry('b\nc'), content_type: 'memory' }] });
  assert.equal(readPinsPage(reply(odd)), null);
  const pages = Array.from({ length: 11 }, (_, i) => readPinsPage(reply(listed(range(20, `p${i}-`)))));
  const pins = pinsOf([pages[0], ...pages]);
  assert.equal(pins.state, 'ready');
  assert.equal(pins.ids.length, 200);
  assert.equal(new Set(pins.ids).size, 200);
  assert.deepEqual(pins.rows.map((one) => one.id), range(20, 'p0-'));
});

test('pin, unpin and delete answers', () => {
  assert.equal(isDone('memory_pin', reply('{"success":true}')), true);
  assert.equal(isDone('memory_unpin', reply('{"success":true}')), true);
  assert.equal(isDone('memory_pin', reply('{"success":false}')), false);
  assert.equal(isDone('memory_pin', reply('{"success":true}', true)), false);
  assert.equal(readDeleted(reply('{"deleted":true}')), true);
  assert.equal(readDeleted(reply('{"deleted":false}')), false);
  assert.equal(readDeleted(reply('{"deleted":"yes"}')), null);
});

test('a not-ready answer is neither a pin nor a delete', () => {
  const notReady = reply('{"status":"not_ready","phase":"provisioning"}');
  assert.equal(isDone('memory_pin', notReady), false);
  assert.equal(readDeleted(notReady), null);
  assert.equal(readPinsPage(notReady), null);
  assert.deepEqual(readEntry(notReady, 'a'), { kind: 'unreadable' });
});

test('a failed pin says why', () => {
  const tooLong = 'Invalid arguments: hot entries are limited to 1200 characters (1300 given); shorten the memory';
  assert.equal(pinNotice(reply(tooLong, true)), 'too long to pin');
  assert.equal(pinNotice(reply('Invalid arguments: entry a not found', true)), 'could not pin');
  assert.equal(pinNotice(undefined), 'could not pin');
});

test('a fallback store is named by its ending', () => {
  assert.equal(isFallbackStore('sqlite (cortex failed)'), true);
  assert.equal(isFallbackStore('sqlite (git failed)'), true);
  assert.equal(isFallbackStore('sqlite'), false);
  assert.equal(isFallbackStore(null), false);
});

test('the confirm says when a delete reaches every machine', () => {
  const label = (hasStatus, storage, sync) => confirmLabel({ hasStatus, storage, sync });
  const every = 'Confirm forget on every machine';
  assert.equal(label(false, 'sqlite', null), every);
  assert.equal(label(true, null, null), every);
  assert.equal(label(true, 'cortex', null), every);
  assert.equal(label(true, 'postgres', null), every);
  assert.equal(label(true, 'sqlite', { joined: true }), every);
  assert.equal(label(true, 'git', null), every);
  assert.equal(label(true, 'sqlite', null), 'Confirm forget');
  assert.equal(label(true, 'git', { joined: false }), 'Confirm forget');
});

const model = (over = {}) => nowModel({
  now: EMPTY_NOW, open: null, gone: null, width: 40, storage: 'sqlite', hasStatus: true, sync: null, ...over,
});
const listOf = (made, key) => made.lists.find((one) => one.key === key);
const ready = (ids) => pinsOf([readPinsPage(reply(listed(ids)))]);
const opened = (over = {}) => ({
  list: 'recalled', id: 'a', state: 'shown', type: 'memory', project: null, text: 'whole', notice: null,
  isConfirming: false, ...over,
});
const openOf = (over, rest = {}) => listOf(model({ now: recalled(['a', 'b']), open: opened(over), ...rest }), 'recalled')
  .rows[0].open;

test('the three lists, each with what it says when empty', () => {
  assert.deepEqual(model().lists.map((one) => [one.key, one.title, one.notice, one.rows.length, one.more]), [
    ['recalled', 'RECALLED THIS SESSION', 'nothing recalled yet', 0, null],
    ['stored', 'STORED THIS SESSION', 'nothing stored yet', 0, null],
    ['pinned', 'PINNED', 'reading…', 0, null],
  ]);
  const pinned = (pins) => listOf(model({ now: { ...EMPTY_NOW, pins } }), 'pinned').notice;
  assert.equal(pinned(ready([])), 'nothing pinned');
  assert.equal(pinned({ state: 'failed' }), 'the pinned list could not be read');
  assert.equal(pinned({ state: 'unavailable' }), 'the pinned list is not available here');
  assert.equal(listOf(model({ now: recalled(['a']) }), 'recalled').notice, null);
});

test('a row is one line marked ›, cut to the pane, and a pin of a project names it apart', () => {
  const now = {
    ...recalled(['a']),
    pins: pinsOf([readPinsPage(reply(JSON.stringify({ entries: [
      { ...entry('p', { project: 'o/r', content: 'x'.repeat(100) }), content_type: 'memory' },
      { ...entry('g'), content_type: 'memory' },
    ] })))]),
  };
  const made = model({ now, width: 24 });
  assert.deepEqual(listOf(made, 'recalled').rows[0],
    { key: 'row:recalled:a', id: 'a', label: '› text of a', project: null, open: null });
  assert.deepEqual(listOf(made, 'pinned').rows.map((one) => [one.key, one.label, one.project]), [
    ['row:pinned:p', `› ${'x'.repeat(27)}…`, 'o/r'], ['row:pinned:g', '› text of g', null],
  ]);
  // A very narrow pane still says something.
  assert.equal(listOf(model({ now, width: 4 }), 'pinned').rows[0].label, `› ${'x'.repeat(7)}…`);
});

test('a project is named under a pinned row alone', () => {
  const now = recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, { id: 'a' }, answered(got('a', { project: 'o/r' })));
  assert.equal(listOf(model({ now }), 'recalled').rows[0].project, null);
});

test('the pinned heading counts the pins it knows of', () => {
  const title = (pins) => listOf(model({ now: { ...EMPTY_NOW, pins } }), 'pinned').title;
  assert.equal(title(null), 'PINNED');
  assert.equal(title({ state: 'failed' }), 'PINNED');
  assert.equal(title(ready([])), 'PINNED (0)');
  assert.equal(title(ready(['a', 'b', 'c', 'd'])), 'PINNED (4)');
  assert.equal(title(pinsOf([range(21).map((id) => ({ id }))])), 'PINNED (21)');
  assert.equal(title(pinsOf([range(200).map((id) => ({ id }))])), 'PINNED (200+)');
});

test('the fullest view in the widest pane fits in what Claude Code draws', () => {
  const full = (id) => ({ ...entry(id, { project: 'p'.repeat(200), content: 'x'.repeat(2000) }), content_type: 'memory' });
  let now = { ...EMPTY_NOW, pins: pinsOf([readPinsPage(reply(JSON.stringify({ entries: range(200).map(full) })))]) };
  for (const tool of ['memory_search', 'memory_extract']) {
    const answer = tool === 'memory_search'
      ? { results: range(200).map((id) => ({ entry: full(id), content_type: 'memory' })) }
      : { entries: range(200).map(full) };
    now = recordCall(now, `${PLUGIN}${tool}`, {}, answered(JSON.stringify(answer)));
  }
  const made = model({ now, width: 500, open: opened({ id: 'm0', text: 'y'.repeat(90000), project: 'p'.repeat(60) }) });
  const drawn = made.lists.flatMap((list) => [list.title, list.notice, list.more, ...list.rows.flatMap((row) => [
    row.key, row.label, row.project, ...(row.open ? [row.open.meta, row.open.text, row.open.notice] : []),
  ])]);
  assert.equal(made.lists.every((list) => list.rows.length === 20), true);
  assert.equal(drawn.join('').length < 99000, true);
});

test('a fallback store has no pinned rows and says why', () => {
  const now = { ...EMPTY_NOW, pins: ready(range(30)) };
  const pinned = listOf(model({ now, storage: 'sqlite (cortex failed)', gone: 'pinned' }), 'pinned');
  assert.deepEqual([pinned.notice, pinned.rows, pinned.more],
    ['no longer stored · the pinned list and actions are not available', [], null]);
});

test('a gone entry is said first in its list', () => {
  assert.equal(listOf(model({ gone: 'stored' }), 'stored').notice, 'no longer stored · nothing stored yet');
  assert.equal(listOf(model({ gone: 'stored' }), 'recalled').notice, 'nothing recalled yet');
  assert.equal(listOf(model({ now: recalled(['a']), gone: 'recalled' }), 'recalled').notice, 'no longer stored');
});

test('a list past 20 says how many are not shown', () => {
  const more = (now, key = 'recalled') => listOf(model({ now }), key).more;
  assert.equal(more(recalled(range(20))), null);
  assert.equal(more(recalled(range(25))), '+5 not shown');
  assert.equal(more(recalled(range(200))), '20 of 200 or more shown');
  assert.equal(more(withoutId(recalled(range(25)), 'm0')), '+5 not shown');
  assert.equal(more(withoutId(recalled(range(20)), 'm0')), null);
  const pins = (n) => ({ ...EMPTY_NOW, pins: pinsOf([range(n).map((id) => ({ id }))]) });
  assert.equal(more(pins(20), 'pinned'), null);
  assert.equal(more(pins(21), 'pinned'), '+1 not shown');
  assert.equal(more(pins(200), 'pinned'), '20 of 200 or more shown');
});

test('only the row of the open list and id is open', () => {
  const now = { ...recalled(['a', 'b']), pins: ready(['a']) };
  const made = model({ now, open: opened() });
  assert.notEqual(listOf(made, 'recalled').rows[0].open, null);
  assert.equal(listOf(made, 'recalled').rows[1].open, null);
  assert.equal(listOf(made, 'pinned').rows[0].open, null);
});

test('an open row: its kind and project, its text or what stands for it', () => {
  assert.deepEqual(openOf({}), {
    meta: 'memory', text: 'whole', notice: null, buttons: ['forget'], confirm: { warning: null, button: 'Confirm forget' },
  });
  assert.equal(openOf({ project: 'o/r' }).meta, 'memory · o/r');
  assert.equal(openOf({ notice: 'could not pin' }).notice, 'could not pin');
  const reading = openOf({ state: 'reading', text: '' });
  assert.deepEqual([reading.text, reading.notice, reading.buttons], [null, 'reading…', []]);
  const message = openOf({ state: 'message', text: '', notice: 'could not show this memory' });
  assert.deepEqual([message.text, message.notice, message.buttons], [null, 'could not show this memory', []]);
});

test('the buttons of an open memory', () => {
  const pinsIn = (pins) => ({ now: { ...recalled(['a', 'b']), pins } });
  assert.deepEqual(openOf({}, pinsIn(ready(['a']))).buttons, ['unpin', 'forget']);
  assert.deepEqual(openOf({}, pinsIn(ready(['z']))).buttons, ['pin', 'forget']);
  assert.deepEqual(openOf({ isConfirming: true }, pinsIn(ready([]))).buttons, ['pin', 'confirm']);
  for (const pins of [null, { state: 'failed' }, { state: 'unavailable' }]) {
    assert.deepEqual(openOf({}, pinsIn(pins)).buttons, ['forget']);
  }
  assert.deepEqual(openOf({ type: 'knowledge' }, pinsIn(ready(['a']))).buttons, []);
  assert.deepEqual(openOf({}, { storage: 'sqlite (git failed)' }).buttons, []);
  assert.equal(openOf({}, { storage: 'cortex' }).confirm.button, 'Confirm forget on every machine');
});

test('a project of combining marks is cut before it is measured', () => {
  const projectIn = (project) => recordCall(EMPTY_NOW, `${PLUGIN}memory_get`, { id: 'a' }, answered(got('a', { project })))
    .recalled.rows[0].project;
  assert.equal(projectIn(`a${'\u0301'.repeat(5000)}`).length, 200);
  // The cut leaves no half of a surrogate pair.
  assert.equal(projectIn(`a${'\u0301'.repeat(198)}\u{1f600}`), `a${'\u0301'.repeat(198)}`);
});

test('a list is called empty only when nothing is left unshown', () => {
  const session = { rows: [], older: ['x'] };
  const made = model({ now: { ...EMPTY_NOW, recalled: session, stored: session, pins: { state: 'ready', rows: [], ids: ['x'] } } });
  assert.deepEqual(made.lists.map((one) => [one.notice, one.more]), Array(3).fill([null, '+1 not shown']));
});

test('an entry was changed by a successful update or delete of its id', () => {
  const changed = (tool, text, input = { id: 'a' }, extra = {}) => changesEntry(`${PLUGIN}${tool}`, input, { ...answered(text), ...extra }, 'a');
  assert.equal(changed('memory_update', '{"updated":true}'), true);
  assert.equal(changed('memory_delete', '{"deleted":true}'), true);
  assert.equal(changed('memory_delete', '{"deleted":false}'), true);
  assert.equal(changed('memory_update', '{"updated":true}', { id: 'b' }), false);
  assert.equal(changed('memory_update', '{"status":"not_ready"}'), false);
  assert.equal(changed('memory_update', '{"updated":true}', { id: 'a' }, { isError: true }), false);
  assert.equal(changed('memory_pin', '{"updated":true}'), false);
  assert.equal(changesEntry('mcp__other__memory_update', { id: 'a' }, answered('{"updated":true}'), 'a'), false);
});

test('a row is cut wider than the reported columns: the desktop font is proportional', () => {
  const now = { ...EMPTY_NOW, pins: { state: 'ready', rows: [{ id: 'a', type: 'memory', preview: 'x'.repeat(200), project: null }], ids: ['a'] } };
  assert.equal([...listOf(model({ now, width: 34 }), 'pinned').rows[0].label].length, 42);
  assert.equal([...listOf(model({ now, width: 500 }), 'pinned').rows[0].label].length, 70);
});

const dupsOf = (groups) => ({
  state: 'ready', at: 1, scanned: 9, scannable: 9,
  groups: groups.map((ids) => ids.map((id) => rowOf(id, 'memory', `text of ${id}`, null))),
});

test('a forgotten duplicate leaves its group, and a group of one goes', () => {
  const dups = dupsOf([['a', 'b', 'c'], ['d', 'e']]);
  assert.deepEqual(withoutDup(dups, 'b'), dupsOf([['a', 'c'], ['d', 'e']]));
  assert.deepEqual(withoutDup(dups, 'd'), dupsOf([['a', 'b', 'c']]));
  assert.equal(withoutDup(dups, 'z'), dups);
  for (const other of [null, { state: 'scanning' }, { state: 'failed' }]) assert.equal(withoutDup(other, 'a'), other);
});

test('a new text rewrites the preview of a listed duplicate', () => {
  const dups = dupsOf([['a', 'b']]);
  const after = withDupText(dups, 'b', 'new\nwords');
  assert.deepEqual(after.groups[0].map((one) => one.preview), ['text of a', 'new words']);
  assert.equal(withDupText(dups, 'z', 'x'), dups);
  assert.equal(withDupText(dups, 'b', 'text of b'), dups);
  for (const other of [null, { state: 'scanning' }]) assert.equal(withDupText(other, 'a', 'x'), other);
});

test("an agent's delete or update of a duplicate changes the scan's result, and nothing else does", () => {
  const row = (id) => rowOf(id, 'memory', `text of ${id}`, null);
  const dups = { state: 'ready', at: 1, scanned: 5, scannable: 5, groups: [[row('a'), row('b')], [row('c'), row('d')]] };
  const after = (name, input, answer, ran = {}) =>
    recordDup(dups, `${PLUGIN}${name}`, input, { text: JSON.stringify(answer), ...ran });

  for (const deleted of [true, false]) {
    assert.deepEqual(after('memory_delete', { id: 'a' }, { deleted }).groups, [dups.groups[1]]);
  }
  assert.equal(after('memory_update', { id: 'b', content: 'new' }, { updated: true }).groups[0][1].preview, 'new');
  for (const same of [
    after('memory_delete', { id: 'a' }, { deleted: true }, { isError: true }),
    after('memory_delete', { id: 'z' }, { deleted: true }),
    after('memory_delete', {}, { deleted: true }),
    after('memory_delete', { id: 'a' }, {}),
    after('memory_update', { id: 'a', content: 'new' }, { updated: false }),
    after('memory_update', { id: 'a', tags: [] }, { updated: true }),
    after('memory_get', { id: 'a' }, { deleted: true }),
    recordDup(dups, 'Read', { id: 'a' }, { result: 'x' }),
  ]) assert.equal(same, dups);
  assert.equal(recordDup(null, `${PLUGIN}memory_delete`, { id: 'a' }, { text: '{"deleted":true}' }), null);
});

test('the label width follows the pane, within its bounds', () => {
  assert.deepEqual([4, 24, 40, 500].map((width) => labelWidthOf(width)), [10, 30, 50, 70]);
  // A terminal's columns are exact.
  assert.deepEqual([4, 24, 40, 500].map((width) => labelWidthOf(width, true)), [10, 24, 40, 70]);
});

const searchOf = () => ({
  kind: 'memory', query: 'q', state: 'ready', notice: null, older: [],
  rows: [
    { id: 'a', type: 'memory', project: null, preview: 'of a', isRemote: false, note: 'global' },
    { id: 'k', type: 'knowledge', project: 'o/r', preview: 'of k', isRemote: false, note: 'docs/a.md' },
    { id: '7', type: 'session', project: null, preview: 'of 7', isRemote: false, note: '2026-12-01' },
  ],
});

test('a result leaves the search results, and nothing else of the search changes', () => {
  const search = searchOf();
  const left = withoutResult(search, 'a');
  assert.deepEqual(left, { ...search, rows: search.rows.slice(1), older: ['a'] });
  assert.equal(withoutResult(search, 'none'), search);
  // A passage has an id of its own, which no memory's change means.
  assert.equal(withoutResult(search, '7'), search);
});

test('a new text rewrites a result line, and a memory note follows its project', () => {
  const search = searchOf();
  const memory = withResultText(search, 'a', 'new\ntext', 'o/r').rows[0];
  assert.deepEqual([memory.preview, memory.project, memory.note], ['new text', 'o/r', 'o/r']);
  const knowledge = withResultText(search, 'k', 'new', null).rows[1];
  assert.deepEqual([knowledge.preview, knowledge.note], ['new', 'docs/a.md']);
  assert.equal(withResultText(search, 'a', 'of a', undefined), search);
  assert.equal(withResultText(search, '7', 'new', undefined), search);
});

test('a delete or an update of any agent is applied to the results, other calls are not', () => {
  const search = searchOf();
  const run = (answer) => ({ result: 'x', text: JSON.stringify(answer) });
  const tool = (name) => `mcp__total-recall__${name}`;
  assert.deepEqual(recordResult(search, tool('memory_delete'), { id: 'a' }, run({ deleted: true })).rows.map((row) => row.id), ['k', '7']);
  assert.equal(recordResult(search, tool('memory_update'), { id: 'a', content: 'new' }, run({ updated: true })).rows[0].preview, 'new');
  assert.equal(recordResult(search, tool('memory_update'), { id: 'a', content: 'new' }, run({ updated: false })), search);
  assert.equal(recordResult(search, tool('memory_search'), {}, run({ results: [] })), search);
});

test('an update of the project alone rewrites a memory note and keeps its line', () => {
  const search = searchOf();
  const run = { result: 'x', text: JSON.stringify({ updated: true }) };
  const update = (id) => recordResult(search, 'mcp__total-recall__memory_update', { id, project: 'o/r' }, run);
  const memory = update('a').rows[0];
  assert.deepEqual([memory.preview, memory.project, memory.note], ['of a', 'o/r', 'o/r']);
  assert.equal(update('k').rows[1].note, 'docs/a.md');
});

test('a confirm label too wide for its button moves the reach into a warning above', () => {
  const long = 'Confirm forget on every machine';
  const split = { warning: 'Deletes on every machine.', button: 'Confirm forget' };
  // A terminal draws the button as `[ label ]`: four columns more.
  assert.deepEqual(confirmParts(long, 34), split);
  assert.deepEqual(confirmParts(long, 35), { warning: null, button: long });
  assert.deepEqual(confirmParts('Confirm forget', 10), { warning: null, button: 'Confirm forget' });
});

test('readStorage takes the name from a status answer, else null', () => {
  assert.equal(readStorage(reply('{"storage":"sqlite (git failed)","db":{}}')), 'sqlite (git failed)');
  for (const answer of [reply('{"storage":"sqlite"}', true), reply('{}'), reply('{"storage":""}'), reply('{"storage":3}'), reply('nope'), undefined]) {
    assert.equal(readStorage(answer), null);
  }
});

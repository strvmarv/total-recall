import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EMPTY_SEARCH, KINDS, kindsFor, searchModel, readPanelSearch, readTranscripts } from './search-logic.js';
import { TEXT_MAX } from './now-logic.js';

const reply = (text, isError = false) => ({ content: [{ type: 'text', text }], isError });
const said = (value) => reply(JSON.stringify(value));
const result = (id, extra = {}) => ({
  id, content_type: 'memory', tier: 'warm', score: 0.5, preview: `text of ${id}`, ...extra,
});
const hit = (extra = {}) => ({
  id: 12, session: 'claude-code:abc', project: 'o/r', ts: '2026-12-01T10:00:00Z', text: 'User: hello\nmore', ...extra,
});

test('the empty search and the choices', () => {
  assert.deepEqual(EMPTY_SEARCH, { kind: 'memory', query: '', state: 'idle', notice: null, rows: [], older: [] });
  assert.deepEqual(KINDS, [['memory', 'Memories'], ['knowledge', 'Knowledge'], ['session', 'Past sessions']]);
});

test('postgres has no past sessions', () => {
  assert.deepEqual(kindsFor('postgres').map(([key]) => key), ['memory', 'knowledge']);
  for (const storage of ['sqlite', 'git', 'cortex', null]) assert.equal(kindsFor(storage).length, 3, String(storage));
});

test('memory and knowledge results are rows, in their order, with a note and no text', () => {
  const found = readPanelSearch(said({
    results: [
      result('a', { project: 'o/r' }),
      result('b'),
      result('c', { content_type: 'knowledge', source: 'docs/a.md' }),
      result('d', { content_type: 'knowledge' }),
    ],
  }));
  assert.equal(found.state, 'ready');
  assert.deepEqual(found.rows[0], { id: 'a', type: 'memory', project: 'o/r', preview: 'text of a', isRemote: false, note: 'o/r' });
  assert.deepEqual(found.rows.map((row) => [row.id, row.type, row.note]), [
    ['a', 'memory', 'o/r'], ['b', 'memory', 'global'], ['c', 'knowledge', 'docs/a.md'], ['d', 'knowledge', 'no source'],
  ]);
  assert.equal(found.texts.size, 0);
});

test('a remote result keeps its text, and says when it was cut', () => {
  const remote = (id, extra) => result(id, { content_type: 'knowledge', remote: true, content: 'one\r\n\ttwo\u001b[1m', ...extra });
  const found = readPanelSearch(said({ results: [remote('a'), remote('b', { cut: true })] }));
  assert.deepEqual(found.rows.map((row) => row.isRemote), [true, true]);
  assert.equal(found.texts.get('a'), 'one\n\ttwo[1m');
  assert.equal(found.texts.get('b'), 'one\n\ttwo[1m\ncut');
});

test('a text too long to draw is cut and says so', () => {
  const found = readTranscripts(said({ results: [hit({ text: 'x'.repeat(TEXT_MAX + 1) })] }));
  assert.equal(found.texts.get('12'), `${'x'.repeat(TEXT_MAX)}\ncut`);
});

test('a cut never leaves half of a surrogate pair', () => {
  const found = readTranscripts(said({ results: [hit({ text: `${'x'.repeat(TEXT_MAX - 1)}\u{1f600}` })] }));
  assert.equal(found.texts.get('12'), `${'x'.repeat(TEXT_MAX - 1)}\ncut`);
});

test('a transcript hit is a row with its first line, project and date, and its passage', () => {
  const found = readTranscripts(said({ enabled: true, results: [hit()] }));
  assert.deepEqual(found, {
    state: 'ready',
    rows: [{ id: '12', type: 'session', project: 'o/r', preview: 'User: hello', isRemote: false, note: 'o/r · 2026-12-01' }],
    texts: new Map([['12', 'User: hello\nmore']]),
  });
  assert.equal(readTranscripts(said({ results: [hit({ ts: null })] })).rows[0].note, 'o/r');
});

test('control characters are removed from previews and texts', () => {
  const memory = readPanelSearch(said({ results: [result('a', { preview: 'one\ntwo\u0007\u009bthree' })] }));
  assert.equal(memory.rows[0].preview, 'one two three');
  const session = readTranscripts(said({ results: [hit({ text: '\n\u0007User:\u009b hi\r\n\u0000more' })] }));
  assert.equal(session.rows[0].preview, 'User: hi');
  assert.equal(session.texts.get('12'), '\nUser: hi\nmore');
});

test('a knowledge source is cleaned and cut like a preview', () => {
  const note = (source) => readPanelSearch(said({ results: [result('a', { content_type: 'knowledge', source })] })).rows[0].note;
  assert.equal(note('a\nb\u001bc'), 'a b c');
  assert.equal(note('x'.repeat(5000)), `${'x'.repeat(199)}…`);
  assert.equal(note('\n'), 'no source');
});

test('the archive off or not set up is its hint, and an empty archive its note', () => {
  const off = 'Run `total-recall transcripts enable` in a terminal to turn the archive on.';
  assert.deepEqual(readTranscripts(said({ enabled: false, hint: off })), { state: 'message', notice: off });
  const unset = 'The transcript archive is not set up in this server.';
  assert.deepEqual(readTranscripts(said({ enabled: true, available: false, hint: unset })), { state: 'message', notice: unset });
  const note = 'nothing is archived yet; run total-recall transcripts backfill';
  assert.deepEqual(readTranscripts(said({ enabled: true, results: [], note })), { state: 'message', notice: note });
  assert.equal(readTranscripts(said({ results: [hit()], note })).state, 'ready');
});

test('no results is ready with no rows', () => {
  for (const read of [readPanelSearch, readTranscripts]) {
    assert.deepEqual(read(said({ results: [] })), { state: 'ready', rows: [], texts: new Map() });
  }
});

test('an answer that is no result list is failed, never nothing found', () => {
  const answers = [
    undefined,
    reply(JSON.stringify({ results: [] }), true),
    reply('Cortex is unreachable.', true),
    reply('not json'),
    said({ status: 'not_ready' }),
    said({ results: 'none' }),
    said({ results: [null] }),
    said({ results: [{}] }),
    said({ enabled: false }),
    {},
  ];
  for (const read of [readPanelSearch, readTranscripts]) {
    for (const answer of answers) assert.deepEqual(read(answer), { state: 'failed' }, `${read.name} ${JSON.stringify(answer)}`);
  }
  assert.deepEqual(readPanelSearch(said({ results: [result('a', { remote: true })] })), { state: 'failed' });
});

test('nothing found is said of an empty answer, not of results all removed', () => {
  const notice = (older) => searchModel({
    search: { ...EMPTY_SEARCH, query: 'q', state: 'ready', older },
    pins: null, open: null, gone: null, width: 32, storage: 'sqlite', hasStatus: true, sync: null,
  }).notice;
  assert.equal(notice([]), 'nothing found');
  assert.equal(notice(['a']), null);
});

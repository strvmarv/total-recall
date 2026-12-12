import { test } from 'node:test';
import assert from 'node:assert/strict';
import { parseStatus, isDue, counterOf, countAfter, parseChoice, isBarShown, barText } from './logic.js';

const PLUGIN = 'mcp__plugin_total-recall_total-recall__';
const STANDALONE = 'mcp__total-recall__';

test('parseStatus reads one JSON object and nothing else', () => {
  assert.deepEqual(parseStatus('{"storage":"sqlite","pins":{"count":3,"tokens":157}}\n'),
    { storage: 'sqlite', pins: { count: 3, tokens: 157 } });
  assert.deepEqual(parseStatus('{"storage":null,"pins":null}'), { storage: null, pins: null });
  assert.deepEqual(parseStatus('{"storage":"sqlite","pins":{"count":0,"tokens":0}}'),
    { storage: 'sqlite', pins: { count: 0, tokens: 0 } });

  for (const stdout of ['', 'oops', '[1]', 'null', '3', '"sqlite"', '{}\n{}']) {
    assert.equal(parseStatus(stdout), null, JSON.stringify(stdout));
  }

  // Names it does not know are ignored, at the top and inside pins.
  assert.deepEqual(parseStatus('{"storage":"git","later":1,"pins":{"count":1,"tokens":40,"more":true}}'),
    { storage: 'git', pins: { count: 1, tokens: 40 } });
  // A half-formed value is unknown, never 0.
  for (const pins of ['{"count":3}', '{"tokens":3}', '{"count":-1,"tokens":0}', '{"count":0,"tokens":-1}',
    '{"count":1.5,"tokens":0}', '{"count":"3","tokens":157}', '{}', '[]', '3']) {
    assert.deepEqual(parseStatus(`{"storage":"sqlite","pins":${pins}}`), { storage: 'sqlite', pins: null }, pins);
  }
  assert.deepEqual(parseStatus('{"storage":7}'), { storage: null, pins: null });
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
    assert.equal(counterOf(`${prefix}memory_search`), 'searches');
    assert.equal(counterOf(`${prefix}kb_search`), 'searches');
    assert.equal(counterOf(`${prefix}memory_store`), 'stored');
    assert.equal(counterOf(`${prefix}memory_get`), null);
    assert.equal(counterOf(`${prefix}constructor`), null);
  }
  assert.equal(counterOf('mcp__other__memory_search'), null);
  assert.equal(counterOf('memory_search'), null);
  assert.equal(counterOf('Bash'), null);
});

test('countAfter counts only a call that succeeded', () => {
  const counts = { searches: 2, stored: 5 };
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_search`, {}), { searches: 3, stored: 5 });
  assert.deepEqual(countAfter(counts, `${STANDALONE}memory_store`, { isError: false }), { searches: 2, stored: 6 });
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_search`, { deny: 'not allowed' }), counts);
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_search`, { deny: '' }), counts);
  assert.deepEqual(countAfter(counts, `${PLUGIN}memory_store`, { isError: true }), counts);
  assert.deepEqual(countAfter(counts, 'Bash', {}), counts);
  assert.deepEqual(counts, { searches: 2, stored: 5 }, 'the input is not changed');

  // The counts are the mod's own, so a missing object or key is a true 0.
  assert.deepEqual(countAfter(undefined, `${PLUGIN}memory_search`, {}), { searches: 1, stored: 0 });
  assert.deepEqual(countAfter({ searches: 2 }, `${PLUGIN}memory_store`, {}), { searches: 2, stored: 1 });
  assert.deepEqual(countAfter({ stored: 5 }, `${PLUGIN}memory_search`, {}), { searches: 1, stored: 5 });
  assert.deepEqual(countAfter(undefined, 'Bash', {}), { searches: 0, stored: 0 });
  assert.deepEqual(countAfter({}, `${PLUGIN}memory_store`, { isError: true }), { searches: 0, stored: 0 });
});

test('parseChoice reads one word, trimmed and in any case', () => {
  for (const word of ['sidebar', 'line', 'off', 'status']) assert.equal(parseChoice(word), word);
  assert.equal(parseChoice(' Line '), 'line');
  assert.equal(parseChoice('OFF\n'), 'off');
  for (const args of ['', '   ', 'sidebar now', 'on', 'lines']) assert.equal(parseChoice(args), null, JSON.stringify(args));
});

test('isBarShown is true for sidebar and line', () => {
  assert.equal(isBarShown('sidebar'), true);
  assert.equal(isBarShown('line'), true);
  assert.equal(isBarShown('off'), false);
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

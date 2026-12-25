import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EMPTY_NOW, openModel, pinsOf, withoutDup } from './now-logic.js';
import {
  GROUPS_MAX, MEMBERS_MAX, formatBytes, readHealth, readRecall, readScan, sparkline, statsModel,
} from './stats-logic.js';

const reply = (value, isError = false) => ({
  content: [{ type: 'text', text: typeof value === 'string' ? value : JSON.stringify(value) }], isError,
});
const range = (n, head = 'm') => Array.from({ length: n }, (_, i) => `${head}${i}`);
const member = (id, preview = `text of ${id}`) => ({ id, tier: 'warm', preview, score: 0.9, createdAt: 5 });
const scan = (groups, extra = {}) => ({
  nearDuplicates: groups.map((ids) => ({ groupId: ids[0], topScore: 0.9, members: ids.map((id) => member(id)) })),
  scannedMemories: 3, scannableMemories: 3, ...extra,
});
const AT = 1_000_000_000;
const found = (groups, extra) => readScan(reply(scan(groups, extra)), AT);
const pins = (ids) => pinsOf([ids.map((id) => ({ id }))]);
const model = (over = {}) => statsModel({
  now: EMPTY_NOW, dups: null, open: null, gone: null, width: 40, storage: 'sqlite', hasStatus: true, sync: null,
  reembed: false, at: AT, ...over,
});
const recallIn = (recall, over) => model({ now: { ...EMPTY_NOW, recall }, ...over }).payoff[0];
const healthIn = (health, over) => model({ now: { ...EMPTY_NOW, health }, ...over });

test('the recall figures are ready only with a scored count and a rate', () => {
  assert.deepEqual(readRecall(reply({ hitRate: 0.4, scoredEvents: 30 })), { state: 'ready', scored: 30, hitRate: 0.4 });
  for (const answer of [reply({ hitRate: 0.4, totalEvents: 3 }), reply({ scoredEvents: 3 }), reply('oops'),
    reply({ hitRate: '0.4', scoredEvents: 3 }), reply({ hitRate: 0.4, scoredEvents: 3 }, true), undefined,
    reply({ status: 'not_ready' })]) {
    assert.deepEqual(readRecall(answer), { state: 'failed' });
  }
});

test('events with none scored have no percentage', () => {
  const recall = readRecall(reply({ hitRate: 0, scoredEvents: 0, totalEvents: 4 }));
  assert.deepEqual(recall, { state: 'ready', scored: 0, hitRate: 0 });
  const text = recallIn(recall);
  assert.equal(text, 'no scored searches in the last 7 days');
  assert.ok(!text.includes('%'));
});

test('the recall line', () => {
  assert.equal(recallIn(null), 'reading…');
  assert.equal(recallIn({ state: 'ready', scored: 30, hitRate: 0.4 }), 'used in 40% of 30 searches (7 days)');
  assert.equal(recallIn({ state: 'ready', scored: 1, hitRate: 1 }), 'used in 100% of 1 search (7 days)');
  assert.equal(recallIn({ state: 'ready', scored: 3, hitRate: 2 / 3 }), 'used in 67% of 3 searches (7 days)');
  assert.equal(recallIn({ state: 'failed' }), 'could not read the recall figures');
  assert.equal(recallIn({ state: 'unavailable' }), 'not available here');
  for (const storage of ['postgres', 'sqlite (cortex failed)']) {
    for (const recall of [null, { state: 'ready', scored: 3, hitRate: 1 }]) {
      assert.equal(recallIn(recall, { storage }), 'not available here');
    }
  }
  assert.equal(recallIn({ state: 'ready', scored: 2, hitRate: 0.5 }, { storage: 'cortex' }), 'used in 50% of 2 searches (7 days)');
});

const STORED = [0, 25, 5, 0, 0, 14, 7, 9, 13, 0, 0, 0, 19, 33];
const SEARCHED = [0, 1, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 7, 8];
const DAYS = STORED.map((stored, i) => ({ stored, searched: SEARCHED[i] }));
const HEALTH = {
  state: 'ready', databaseBytes: 89 * 1024 * 1024, folderBytes: 489 * 1024 * 1024,
  warm: { total: 145, neverRecalled: 110 }, days: DAYS,
};
const NOT_HERE = ['not available here'];

test('a sparkline is scaled to its own largest day, and no day above zero is drawn as zero', () => {
  assert.equal(sparkline(Array(14).fill(0)), '▁'.repeat(14));
  assert.equal(sparkline([0, 1, 1000]), '▁▂█');
  assert.equal(sparkline(STORED), '▁▆▂▁▁▄▂▃▄▁▁▁▅█');
});

test('bytes are read in the largest unit that fits', () => {
  assert.equal(formatBytes(0), '0 B');
  assert.equal(formatBytes(900), '900 B');
  assert.equal(formatBytes(2048), '2 KB');
  assert.equal(formatBytes(89 * 1024 * 1024), '89 MB');
  assert.equal(formatBytes(1.5 * 1024 ** 3), '1.5 GB');
});

test('the health figures are read from the engine, and anything unreadable fails them', () => {
  const printed = {
    databaseBytes: 5, folderBytes: null, warm: { total: 3, neverRecalled: 2 },
    days: [{ date: '2026-12-24', stored: 1, searched: 4 }],
  };
  assert.deepEqual(readHealth(JSON.stringify(printed)),
    { state: 'ready', databaseBytes: 5, folderBytes: null, warm: printed.warm, days: [{ stored: 1, searched: 4 }] });
  assert.deepEqual(readHealth(JSON.stringify({ databaseBytes: null, folderBytes: null, warm: null, days: null })),
    { state: 'ready', databaseBytes: null, folderBytes: null, warm: null, days: null });
  for (const bad of ['', 'oops', '[]', '{}', '{"databaseBytes":"5","folderBytes":null,"warm":null,"days":null}',
    JSON.stringify({ ...printed, warm: { total: 3 } }), JSON.stringify({ ...printed, days: [{ stored: 1 }] })]) {
    assert.deepEqual(readHealth(bad), { state: 'failed' }, bad);
  }
});

test('the storage, activity and payoff sections', () => {
  const recall = { state: 'ready', scored: 14, hitRate: 0.43 };
  const made = model({ now: { ...EMPTY_NOW, health: HEALTH, recall } });
  assert.deepEqual(made.storage, ['database 89 MB · data folder 489 MB']);
  assert.deepEqual(made.activity, ['stored    ▁▆▂▁▁▄▂▃▄▁▁▁▅█  125', 'searched  ▁▂▁▁▁▂▂▁▁▁▁▁▇█  18']);
  assert.deepEqual(made.payoff,
    ['used in 43% of 14 searches (7 days)', '110 of 145 warm memories never recalled']);
});

test('a figure nothing read is left out, and a section with none says so', () => {
  const only = (over) => healthIn({ ...HEALTH, ...over });
  assert.deepEqual(only({ databaseBytes: null }).storage, ['data folder 489 MB']);
  assert.deepEqual(only({ folderBytes: null }).storage, ['database 89 MB']);
  assert.deepEqual(only({ databaseBytes: null, folderBytes: null }).storage, NOT_HERE);
  assert.deepEqual(only({ days: null }).activity, NOT_HERE);
  assert.equal(only({ warm: null }).payoff.length, 1);
});

test('the sections before the figures are read, and where there are none', () => {
  assert.deepEqual([healthIn(null).storage, healthIn(null).activity], [['reading…'], null]);
  const gone = [
    [{ state: 'failed' }], [{ state: 'unavailable' }],
    [HEALTH, { storage: 'postgres' }], [HEALTH, { storage: 'sqlite (cortex failed)' }],
  ];
  for (const [health, over] of gone) {
    const made = healthIn(health, over);
    assert.deepEqual([made.storage, made.activity], [NOT_HERE, NOT_HERE]);
    assert.ok(!made.payoff.some((line) => line.includes('never recalled')));
  }
});

test('a scan answer is read into rows', () => {
  assert.deepEqual(found([['a', 'b']], { scannedMemories: 200, scannableMemories: 512 }), {
    state: 'ready', at: AT, scanned: 200, scannable: 512, found: 1,
    groups: [[
      { id: 'a', type: 'memory', project: null, preview: 'text of a', isRemote: false },
      { id: 'b', type: 'memory', project: null, preview: 'text of b', isRemote: false },
    ]],
  });
});

test('a scan answer that cannot be read whole is failed', () => {
  const { scannedMemories, ...older } = scan([['a', 'b']]);
  const { scannableMemories, ...partial } = scan([]);
  const bad = (one) => ({ ...scan([]), nearDuplicates: [{ members: [member('a'), one] }] });
  for (const value of [older, partial, { ...scan([]), nearDuplicates: null }, { ...scan([]), nearDuplicates: [{}] },
    { ...scan([]), nearDuplicates: [null] }, bad(member('')), bad(member('b\nc')), bad({ id: 'b' }), bad(null),
    { ...scan([]), scannedMemories: '3' }, 'oops']) {
    assert.deepEqual(readScan(reply(value), AT), { state: 'failed' }, JSON.stringify(value));
  }
  assert.deepEqual(readScan(reply(scan([]), true), AT), { state: 'failed' });
  assert.deepEqual(readScan(undefined, AT), { state: 'failed' });
});

test('a preview is drawn without its control characters', () => {
  const answer = scan([['a', 'b']]);
  answer.nearDuplicates[0].members[0].preview = 'one\u0007two\u001b';
  const made = model({ dups: readScan(reply(answer), AT) });
  assert.equal(made.dups.groups[0].rows[0].label, '› one two');
});

test('where duplicates are not available', () => {
  const none = (button, notice) => ({ button, notices: [notice], groups: [], more: null });
  const ready = found([['a', 'b']]);
  for (const storage of ['postgres', 'sqlite (git failed)']) {
    assert.deepEqual(model({ dups: ready, storage }).dups, none(false, 'not available here'));
  }
  assert.deepEqual(model({ dups: { state: 'unavailable' } }).dups, none(true, 'not available here'));
  assert.deepEqual(model({ dups: ready, reembed: true }).dups,
    none(false, 'not available until stored memories are re-embedded'));
  assert.deepEqual(model({ dups: { state: 'scanning' } }).dups, none(false, 'looking…'));
  assert.deepEqual(model({ dups: { state: 'failed' } }).dups, none(true, 'could not look for duplicates'));
  for (const reembed of [false, null]) {
    assert.deepEqual(model({ reembed }).dups, { button: true, notices: [], groups: [], more: null });
  }
});

test('a result says what was checked, how long ago, and what it did not do', () => {
  const notices = (dups, over) => model({ now: { ...EMPTY_NOW, pins: pins([]) }, dups, ...over }).dups.notices;
  const tier = 'looked for within each tier: a hot copy and a warm copy are not grouped';
  assert.deepEqual(notices(found([['a', 'b']])), ['checked 3 hot and warm memories · just now', tier]);
  assert.deepEqual(notices(found([])),
    ['checked 3 hot and warm memories · just now', 'none found among those checked', tier]);
  const capped = found([], { scannedMemories: 200, scannableMemories: 512 });
  assert.equal(notices(capped, { at: AT + 2 * 3600000 })[0], 'checked 200 of 512 hot and warm memories · 2h ago');
  assert.equal(notices(capped, { at: AT + 59999 })[0], 'checked 200 of 512 hot and warm memories · just now');
  assert.equal(notices(capped, { at: AT + 60000 })[0], 'checked 200 of 512 hot and warm memories · 1m ago');
  for (const unknown of [null, { state: 'failed' }, { state: 'unavailable' }]) {
    assert.deepEqual(notices(found([['a', 'b']]), { now: { ...EMPTY_NOW, pins: unknown } }).slice(1),
      [tier, 'pins are not marked']);
  }
  assert.equal(notices(found([['a', 'b']]), { gone: 'duplicates' }).at(-1), 'no longer stored');
  assert.ok(!notices(found([['a', 'b']]), { gone: 'recalled' }).includes('no longer stored'));
});

test('a row of a group: its key, label and whether it is pinned', () => {
  const now = { ...EMPTY_NOW, pins: pins(['b']) };
  const made = model({ now, dups: found([['a', 'b']]), width: 4 });
  assert.deepEqual(made.dups.groups, [{ more: null, rows: [
    { key: 'row:duplicates:a', id: 'a', label: '› text of…', project: null, open: null, isPinned: false },
    { key: 'row:duplicates:b', id: 'b', label: '› text of…', project: null, open: null, isPinned: true },
  ] }]);
});

test('at most 10 groups and 5 members are drawn, and a group needs two', () => {
  assert.deepEqual([GROUPS_MAX, MEMBERS_MAX], [10, 5]);
  const groups = [['one'], ...range(12, 'g').map((head) => range(7, `${head}-`))];
  const made = model({ dups: found(groups) }).dups;
  assert.equal(made.groups.length, 10);
  assert.equal(made.more, '+2 not shown');
  assert.deepEqual(made.groups[0].rows.map((row) => row.id), range(5, 'g0-'));
  assert.equal(made.groups[0].more, '+2 not shown');
  const small = model({ dups: found([['a'], []]) }).dups;
  assert.deepEqual([small.groups, small.more], [[], null]);
  assert.ok(small.notices.includes('none found among those checked'));
});

test('forgetting one of two members leaves no group', () => {
  const made = model({ dups: withoutDup(found([['a', 'b']]), 'a') });
  assert.deepEqual(made.dups.groups, []);
  assert.ok(made.dups.notices.includes('none left among those checked'));
  assert.ok(!made.dups.notices.includes('none found among those checked'));

  const rest = model({ dups: withoutDup(found([['a', 'b'], ['c', 'd']]), 'a') });
  assert.ok(!rest.dups.notices.some((one) => one.startsWith('none')));
});

const opened = (over = {}) => ({
  list: 'duplicates', id: 'a', state: 'shown', type: 'memory', project: 'o/r', text: 'whole', notice: null,
  isConfirming: false, ...over,
});
const store = { hasStatus: true, storage: 'sqlite', sync: null };

test('an open duplicate offers forget alone', () => {
  for (const known of [null, pins(['a']), pins([]), { state: 'failed' }]) {
    assert.deepEqual(openModel(opened(), known, store).buttons, ['forget']);
    assert.deepEqual(openModel(opened({ isConfirming: true }), known, store).buttons, ['confirm']);
  }
  assert.deepEqual(openModel(opened({ state: 'reading' }), null, store).buttons, []);
  assert.deepEqual(openModel(opened(), null, { ...store, storage: 'sqlite (git failed)' }).buttons, []);
});

test('only the pressed duplicate is open, with its project', () => {
  const dups = found([['a', 'b']]);
  const [first, second] = model({ dups, open: opened() }).dups.groups[0].rows;
  assert.deepEqual(first.open, {
    meta: 'memory · o/r', text: 'whole', notice: null, buttons: ['forget'], confirm: { warning: null, button: 'Confirm forget' },
  });
  assert.equal(second.open, null);
  assert.equal(model({ dups, open: opened({ list: 'pinned' }) }).dups.groups[0].rows[0].open, null);
});

test('the fullest result with a text open fits in what Claude Code draws', () => {
  const groups = range(40, 'g').map((head) => range(5, `${head.padEnd(30, '0')}-`));
  const answer = scan(groups);
  for (const group of answer.nearDuplicates) {
    for (const one of group.members) one.preview = 'x'.repeat(2000);
  }
  const made = model({
    dups: readScan(reply(answer), AT), width: 500,
    open: opened({ id: groups[0][0], text: 'y'.repeat(90000), project: 'p'.repeat(60) }),
  });
  const drawn = [...made.dups.notices, made.dups.more, ...made.dups.groups.flatMap((group) => [group.more,
    ...group.rows.flatMap((row) => [row.key, row.label,
      ...(row.open ? [row.open.meta, row.open.text, row.open.notice] : [])])])];
  assert.equal(drawn.join('').length < 99000, true);
});

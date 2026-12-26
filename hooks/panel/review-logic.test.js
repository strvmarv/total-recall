import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  answerArgv, keptRead, needsConfirm, pageOf, readReviewItem, readReviewList, refusalOf, reviewViewModel, rowKey,
} from './review-logic.js';

const HINT = 'not on your PATH on a plugin install: ask Claude for the command';
const REVERT = 'this replaces that change in the repository and on your other machines where the memory is not pinned; '
  + 'where it is pinned it is held there as an edit';

const row = (over = {}) => ({
  kind: 'new-pin', id: 'a1', state: 'open', direction: null, arrivedAt: 5, reason: null, preview: 'hello', ...over,
});
const held = (reason, over = {}) => row({
  kind: 'held-back', id: 'h1', state: null, arrivedAt: null, reason, ...over,
});
const text = (source, body, over = {}) => ({
  source, loser: null, side: null, machine: null, stamp: null, text: body, ...over,
});
const review = (over = {}) => ({
  kind: 'new-pin', state: 'open', direction: null, cause: null, hash: 'abc', machine: null, project: null,
  scope: null, unreadable: false, tooLong: false, texts: [text('local entry', 'hello')], ...over,
});
const heldBack = (reason, over = {}) => ({
  reason, state: 'shown', text: 'the secret', tags: [], project: null, scope: null, hash: 'h9', ...over,
});

const listOf = (...items) => readReviewList(JSON.stringify({ items }));
const itemOf = (reviews = [], back = null) => readReviewItem(JSON.stringify({ reviews, heldBack: back }));
const openOf = (one, item, over = {}) => ({
  key: rowKey(one), item, confirming: null, isWorking: false, notice: null, ...over,
});
const model = (over = {}) => reviewViewModel({
  isJoined: true, list: listOf(row()), open: null, pages: { waiting: 0, held: 0 }, isSyncing: false, ...over,
});
// The detail of the only row, opened on `item`.
const detailOf = (one, item, over) => model({ list: listOf(one), open: openOf(one, item, over) })
  .sections[0].rows[0].detail;
const reviewDetail = (over, more) => {
  const one = review(over);
  return detailOf(row({ kind: one.kind }), itemOf([one]), more);
};
const backDetail = (reason, over, more) => detailOf(held(reason), itemOf([], heldBack(reason, over)), more);
const keys = (detail) => detail.buttons.map((one) => one.key);
const labels = (detail) => detail.buttons.map((one) => one.label);

test('reads: a list, a null list and a broken answer', () => {
  assert.deepEqual(listOf(row()), { state: 'ready', items: [row()] });
  assert.deepEqual(readReviewList('{"items":null}'), { state: 'failed' });
  assert.deepEqual(readReviewList('nope'), { state: 'failed' });
  assert.deepEqual(readReviewItem('{"reviews":null,"heldBack":null}'), { state: 'failed' });
  assert.deepEqual(readReviewItem(''), { state: 'failed' });
  assert.deepEqual(itemOf(), { state: 'ready', reviews: [], heldBack: null });
});

test('a failed read after a good one keeps the good one', () => {
  const good = listOf(row());
  assert.equal(keptRead(good, { state: 'failed' }), good);
  assert.deepEqual(keptRead(null, { state: 'failed' }), { state: 'failed' });
  assert.equal(keptRead({ state: 'failed' }, good), good);
});

test('not joined draws nothing', () => {
  assert.deepEqual(model({ isJoined: false }), { notice: null, sections: [] });
});

test('before the first read there is nothing, a failed read says so', () => {
  assert.deepEqual(model({ list: null }), { notice: null, sections: [] });
  assert.deepEqual(model({ list: { state: 'failed' } }),
    { notice: 'could not read what is waiting', sections: [] });
  assert.deepEqual(model({ list: listOf() }), { notice: null, sections: [] });
});

test('rows: labels, previews, titles and order', () => {
  const list = listOf(
    row(), row({ kind: 'pin-edit', id: 'b' }), row({ kind: 'conflict', id: 'c', preview: '' }),
    row({ kind: 'held-delete', id: 'd', preview: null }), held('secret-detected'), held('too-large', { id: 'h2' }),
  );
  const [waiting, back] = model({ list }).sections;
  assert.equal(waiting.title, 'WAITING FOR YOU (4)');
  assert.deepEqual(waiting.rows.map((one) => [one.label, one.preview]),
    [['New pin', 'hello'], ['Pinned edit', 'hello'], ['Conflict', '(empty)'], ['Held deletion', null]]);
  assert.equal(back.title, 'HELD BACK (2)');
  assert.deepEqual(back.rows.map((one) => one.label), ['Looks like a secret', 'too-large']);
  assert.deepEqual(waiting.rows.map((one) => [one.isOpen, one.detail]), [...Array(4)].map(() => [false, null]));
});

test('an approved held deletion is listed, not counted and has no button', () => {
  const one = row({ kind: 'held-delete', state: 'approved' });
  const note = 'accepted, removed at the next sync';
  const [waiting] = model({ list: listOf(one, row({ id: 'z' })) }).sections;
  assert.equal(waiting.title, 'WAITING FOR YOU (1)');
  assert.equal(waiting.rows[0].preview, note);
  const detail = detailOf(one, itemOf([review({ kind: 'held-delete', state: 'approved' })]));
  assert.ok(detail.lines.includes(note));
  assert.deepEqual(detail.buttons, []);
});

test('two kinds with one id have different keys and open alone', () => {
  const conflict = row({ kind: 'conflict' });
  const back = held('secret-detected', { id: 'a1' });
  assert.notEqual(rowKey(conflict), rowKey(back));
  const [waiting, heldSection] = model({ list: listOf(conflict, back), open: openOf(back, null) }).sections;
  assert.equal(waiting.rows[0].isOpen, false);
  assert.equal(heldSection.rows[0].isOpen, true);
});

test('new pin: texts, fields and buttons', () => {
  const detail = reviewDetail({ machine: 'm1', project: 'p', scope: 's' });
  assert.deepEqual(detail.lines, ['this machine', 'hello', 'machine: m1', 'project: p', 'scope: s']);
  assert.deepEqual(keys(detail), ['approve', 'decline']);
  assert.deepEqual(labels(detail), ['Approve', 'Decline']);
  assert.equal(detail.warning, null);
});

test('pinned edit and conflict: labelled texts and buttons', () => {
  const edit = reviewDetail({
    kind: 'pin-edit', texts: [text('repository record', 'theirs'), text('pinned here', 'mine')],
  });
  assert.deepEqual(edit.lines, ['the repository', 'theirs', 'pinned here', 'mine']);
  assert.deepEqual(keys(edit), ['approve', 'decline']);

  const conflict = reviewDetail({
    kind: 'conflict',
    texts: [
      text('local entry', 'applied'),
      text('loser', 'one', { loser: 1, side: 'local', machine: 'm', stamp: 't' }),
      text('loser', 'two', { loser: 2 }),
    ],
  });
  assert.deepEqual(conflict.lines,
    ['this machine', 'applied', 'loser 1 (local, m, t)', 'one', 'loser 2', 'two']);
  assert.deepEqual(keys(conflict), ['keep', 'swap:1', 'swap:2']);
  assert.deepEqual(labels(conflict), ['Keep current', 'Use loser 1', 'Use loser 2']);
});

test('held deletion buttons, and the deleted text', () => {
  const detail = reviewDetail({ kind: 'held-delete', hash: null, texts: [text('repository record', 'the text')] });
  assert.deepEqual(detail.lines, ['the repository', 'the text']);
  assert.deepEqual(keys(detail), ['accept', 'restore']);
  assert.deepEqual(labels(detail), ['Delete', 'Restore']);
});

test('a conflict whose memory is deleted here waits for the held deletion', () => {
  const detail = reviewDetail({
    kind: 'conflict', texts: [text('held deletion', null), text('loser', 'one', { loser: 1 })],
  });
  assert.deepEqual(detail.lines,
    ['entry deleted here, deletion held', 'loser 1', 'one', 'deleted here: answer the held deletion first']);
  assert.deepEqual(keys(detail), []);
});

test('while another row is answered there is no button, and a line says so', () => {
  const detail = reviewDetail({}, { isOtherOut: true, notice: 'refused' });
  assert.deepEqual(detail.lines.slice(-2), ['refused', 'another answer is running']);
  assert.deepEqual(keys(detail), []);
});

test('which actions need a second press', () => {
  assert.deepEqual(
    [['approve', 'new-pin'], ['approve', 'pin-edit'], ['decline', 'new-pin'], ['decline', 'pin-edit'],
      ['keep', 'conflict'], ['swap:1', 'conflict'], ['accept', 'held-delete'], ['restore', 'held-delete'],
      ['unblock', 'held-back']].map(([action, kind]) => needsConfirm(action, kind)),
    [false, false, false, true, false, true, true, true, true],
  );
});

test('each confirm replaces the first buttons with its own and a warning', () => {
  const confirmed = (kind, action, over = {}) => {
    const detail = reviewDetail({ kind, ...over }, { confirming: action });
    return [keys(detail), detail.warning];
  };
  const loser = { texts: [text('local entry', 'a'), text('loser', 'b', { loser: 1 })] };
  assert.deepEqual(confirmed('pin-edit', 'decline'), [['confirm-decline'], REVERT]);
  assert.deepEqual(confirmed('conflict', 'swap:1', loser), [['confirm-swap:1'], REVERT]);
  assert.deepEqual(confirmed('held-delete', 'accept', { direction: 'remote' }),
    [['confirm-accept'], 'this deletes the memory here']);
  assert.deepEqual(confirmed('held-delete', 'accept', { direction: 'local' }),
    [['confirm-accept'], 'this deletes the memory from the repository and your other machines']);
  assert.deepEqual(confirmed('held-delete', 'restore', { direction: 'remote' }),
    [['confirm-restore'], 'this keeps the memory and publishes it']);
  assert.deepEqual(confirmed('held-delete', 'restore', { direction: 'local' }),
    [['confirm-restore'], 'this brings the memory back on this machine, not pinned; nothing new is published']);
  const unblock = backDetail('secret-detected', {}, { confirming: 'unblock' });
  assert.deepEqual([keys(unblock), unblock.warning], [['confirm-unblock'], 'the memory will be published']);
});

test('the revert warning is the command line\'s', () => {
  const source = readFileSync(new URL(
    '../../src/TotalRecall.Infrastructure/GitSync/ReviewService.Pins.cs', import.meta.url), 'utf8');
  // Up to the first `";`, which only the declaration's end holds. No nested repetition to backtrack over.
  const literals = /const string RevertWarning =([\s\S]*?");/.exec(source)[1];
  const engine = [...literals.matchAll(/"([^"]*)"/g)].map(([, part]) => part).join('');
  assert.equal(reviewDetail({ kind: 'pin-edit' }, { confirming: 'decline' }).warning, engine);
});

test('a confirm for a button that is gone is not drawn', () => {
  const detail = reviewDetail({}, { confirming: 'swap:3' });
  assert.deepEqual(keys(detail), ['approve', 'decline']);
  assert.equal(detail.warning, null);
});

test('held back, suspected secret: shown, with Unblock', () => {
  const detail = backDetail('secret-detected', { tags: ['x', 'y'], project: 'p', scope: 's' });
  assert.deepEqual(detail.lines, ['the secret', 'tags: x, y', 'project: p', 'scope: s']);
  assert.deepEqual([keys(detail), labels(detail)], [['unblock'], ['Unblock']]);
});

test('held back, the states with no button', () => {
  const none = { text: null, hash: null };
  const gone = backDetail('secret-detected', { ...none, state: 'gone' });
  assert.deepEqual([gone.lines, gone.buttons], [['deleted here'], []]);
  const unreadable = backDetail('secret-detected', { ...none, state: 'unreadable' });
  assert.deepEqual([unreadable.lines, unreadable.buttons], [['cannot be read here'], []]);
  const hidden = backDetail('secret-detected', { ...none, state: 'not-shown' });
  assert.deepEqual([hidden.lines, hidden.buttons], [['sync unblock h1', HINT], []]);
});

test('held back, every other reason says what would fix it', () => {
  const lines = {
    'too-large': 'its synced record is over 262,144 bytes: shorten it or split it',
    'too-many-tags': 'it has too many tags: remove some',
    'tag-too-long': 'one of its tags is too long: shorten it',
    'ineligible-id': 'its id cannot be a file name in the repository: store it as a new memory and delete this one',
    'not-encodable': 'it holds characters that cannot be written: edit the text',
    'odd-one': 'it cannot be synced (odd-one): `total-recall sync status` says more',
    constructor: 'it cannot be synced (constructor): `total-recall sync status` says more',
  };
  for (const [reason, line] of Object.entries(lines)) {
    const shown = backDetail(reason);
    assert.deepEqual([shown.lines, shown.buttons], [['the secret', line], []], reason);
    const hidden = backDetail(reason, { state: 'not-shown', text: null, hash: null });
    assert.deepEqual(hidden.lines, [line], reason);
    const unreadable = backDetail(reason, { state: 'unreadable', text: null, hash: null });
    assert.deepEqual(unreadable.lines, ['cannot be read here', line], reason);
  }
});

test('an unreadable review and one too long to draw have no button', () => {
  const unreadable = reviewDetail({ unreadable: true, hash: null, texts: [text('local entry', null)] });
  assert.deepEqual([unreadable.lines, unreadable.buttons], [['cannot be read here'], []]);
  const long = reviewDetail({ tooLong: true, hash: 'abc', texts: [text('local entry', null)] });
  assert.deepEqual([long.lines, long.buttons], [['sync review show a1', HINT], []]);
});

test('an id that starts with a dash has no button and no command', () => {
  const line = 'cannot be answered: its id starts with -';
  const one = row({ id: '-x' });
  for (const item of [itemOf([review()]), itemOf([review({ tooLong: true })]), null]) {
    const detail = detailOf(one, item, { confirming: 'approve' });
    assert.ok(detail.lines.includes(line));
    assert.ok(!detail.lines.some((l) => l.startsWith('sync ')));
    assert.deepEqual(detail.buttons, []);
  }
  const back = held('secret-detected', { id: '-h' });
  const detail = detailOf(back, itemOf([], heldBack('secret-detected', { state: 'not-shown', text: null })));
  assert.deepEqual([detail.lines, detail.buttons], [[line], []]);
});

test('working, refused, cut off, reading and no longer there', () => {
  const working = reviewDetail({}, { isWorking: true, confirming: 'approve' });
  assert.deepEqual(working, { lines: ['this machine', 'hello', 'working…'], buttons: [], warning: null });
  for (const notice of ['the database is busy\u202e', 'the answer may not have happened']) {
    const detail = reviewDetail({}, { notice });
    assert.equal(detail.lines.at(-1), notice.replace('\u202e', ''));
    assert.deepEqual(keys(detail), ['approve', 'decline']);
  }
  const one = row();
  assert.deepEqual(detailOf(one, null), { lines: ['reading…'], buttons: [], warning: null });
  assert.deepEqual(detailOf(one, { state: 'failed' }).lines, ['could not read this item']);
  assert.deepEqual(detailOf(one, itemOf()), { lines: ['no longer waiting'], buttons: [], warning: null });
});

test('a long text stays one line element; other fields are one line; hidden characters go', () => {
  const detail = reviewDetail({
    machine: 'a\nb\u200e', texts: [text('local entry', 'one\ntwo\tthree\u2028\u0007')],
  });
  assert.deepEqual(detail.lines, ['this machine', 'one\ntwo\tthree', 'machine: a b']);
  const [waiting] = model({ list: listOf(row({ preview: 'x\ny\u202e' })) }).sections;
  assert.equal(waiting.rows[0].preview, 'x y');
});

test('paging: 50 fit on one page, 51 make two, a page past the end shows the last', () => {
  const many = (n) => listOf(...Array.from({ length: n }, (_, i) => row({ id: `i${i}` })));
  const page = (n, waiting) => model({ list: many(n), pages: { waiting, held: 0 } }).sections[0];
  const fifty = page(50, 0);
  assert.deepEqual([fifty.rows.length, fifty.range, fifty.hasBack, fifty.hasMore], [50, null, false, false]);
  const first = page(51, 0);
  assert.deepEqual([first.rows.length, first.range, first.hasBack, first.hasMore], [50, '1-50 of 51', false, true]);
  const past = page(51, 7);
  assert.deepEqual([past.rows.map((one) => one.key), past.range, past.hasBack, past.hasMore],
    [[rowKey({ kind: 'new-pin', id: 'i50' })], '51-51 of 51', true, false]);
  assert.equal(past.title, 'WAITING FOR YOU (51)');
  assert.deepEqual([pageOf(3, 0), pageOf(-1, 90), pageOf(1, 100), pageOf(2, 101), pageOf(9, 101)],
    [0, 0, 1, 2, 2]);
});

test('the refusal is the text of the refused line', () => {
  assert.equal(refusalOf('refused: busy: x\nnote: y'), 'x');
  assert.equal(refusalOf('a\nrefused: stale-item: changed: look again\u202e\r\n'), 'changed: look again');
  assert.equal(refusalOf('sync review: unexpected'), null);
  assert.equal(refusalOf(''), null);
});

test('the argument list of every answer', () => {
  const item = { id: 'a1', hash: 'abc' };
  for (const verb of ['approve', 'decline', 'keep', 'accept', 'restore']) {
    assert.deepEqual(answerArgv(verb, item), ['sync', 'review', verb, 'a1', '--shown', 'abc']);
  }
  assert.deepEqual(answerArgv('swap:2', item), ['sync', 'review', 'swap', 'a1', '--shown', 'abc', '--loser', '2']);
  assert.deepEqual(answerArgv('accept', { id: 'a1', hash: null }), ['sync', 'review', 'accept', 'a1']);
  assert.deepEqual(answerArgv('unblock', item), ['sync', 'unblock', 'a1', '--shown', 'abc']);
});

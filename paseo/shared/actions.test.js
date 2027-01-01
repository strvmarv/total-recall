import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { NO_CHANGES, actionsFor, applyChange, canPin, createConfirm, groupsAfter, offReason, offText, pinState, seenAgain, shownRow } from './actions.js';

const CARD = { isShown: true, isRemote: false, type: 'memory', isPinned: false, isOff: false, isBusy: false };

test('actions of an open memory: pin or unpin, never both', () => {
  assert.deepEqual(actionsFor(CARD), ['edit', 'pin', 'forget']);
  assert.deepEqual(actionsFor({ ...CARD, isPinned: true }), ['edit', 'unpin', 'forget']);
  assert.deepEqual(actionsFor({ ...CARD, isPinned: null }), ['edit', 'forget']); // the pins are not read yet
});

test('no action on a text not shown, a knowledge or remote row, a store that is off, or while busy', () => {
  for (const change of [{ isShown: false }, { type: 'knowledge' }, { isRemote: true }, { isOff: true }, { isBusy: true }]) {
    assert.deepEqual(actionsFor({ ...CARD, ...change }), [], JSON.stringify(change));
  }
});

test('forget takes a second press, 500 ms or more after the first', () => {
  const confirm = createConfirm();
  assert.equal(confirm.press(1000), false);
  assert.equal(confirm.press(1499), false);
  assert.equal(confirm.press(1500), true);
  assert.equal(confirm.press(1600), false); // armed anew
});

test('pin is offered within the limit', () => {
  assert.equal(canPin('abc', 3), true);
  assert.equal(canPin('abcd', 3), false);
});

test('after reset, the next press is a first press again', () => {
  const confirm = createConfirm();
  confirm.press(1000);
  confirm.reset();
  assert.equal(confirm.press(60000), false);
});

const row = (id, preview) => ({ id, preview });

test('a forgotten id is gone, an edited one shows its new text where the old one still is', () => {
  let changes = applyChange(NO_CHANGES, { do: 'edit', id: 'a', text: 'new\ntext' }, 'old text, a long one');
  changes = applyChange(changes, { do: 'forget', id: 'b' });
  assert.deepEqual(changes.gone, ['b']);
  assert.equal(shownRow(row('a', 'old text, a long one'), changes).preview, 'new text');
  assert.equal(shownRow(row('a', 'old text, a…'), changes).preview, 'new text'); // a list that cuts shorter
  assert.equal(applyChange(changes, { do: 'pin', id: 'a' }), changes);
});

test('a text changed by someone else since is shown as read', () => {
  const changes = applyChange(NO_CHANGES, { do: 'edit', id: 'a', text: 'mine' }, 'old');
  assert.equal(shownRow(row('a', 'an agent wrote this'), changes).preview, 'an agent wrote this');
});

test('after two edits a list read before either shows the last', () => {
  let changes = applyChange(NO_CHANGES, { do: 'edit', id: 'a', text: 'second' }, 'first');
  changes = applyChange(changes, { do: 'edit', id: 'a', text: 'third' }, 'second');
  assert.equal(shownRow(row('a', 'first'), changes).preview, 'third');
  assert.equal(shownRow(row('a', 'second'), changes).preview, 'third');
});

test('why actions are off; a check that fails after it answered keeps its answer', () => {
  const ready = { state: 'ready', pinMaxChars: 1 };
  assert.equal(offReason({ isFallback: true, data: ready, isError: false }), 'fallback');
  assert.equal(offReason({ isFallback: false, data: { state: 'off', reason: 'locked' }, isError: false }), 'locked');
  assert.equal(offReason({ isFallback: false, data: undefined, isError: true }), 'failed');
  assert.equal(offReason({ isFallback: false, data: ready, isError: true }), null);
  assert.equal(offReason({ isFallback: false, data: undefined, isError: false }), null);
});

test('one line for each reason the actions are off', () => {
  const reasons = ['slow', 'tooOld', 'missing', 'noFolder', 'noDatabase', 'version', 'embedder', 'postgres', 'fallback', 'locked', 'failed'];
  assert.equal(new Set(reasons.map(offText)).size, reasons.length);
  assert.equal(offText('tooOld'), 'update total-recall to change memories here');
  assert.equal(offText('something new'), offText('failed'));
});

test('a forgotten member leaves its group, and a group of one goes', () => {
  const row = (id) => ({ id, preview: id });
  const groups = [[row('a'), row('b'), row('c')], [row('d'), row('e')]];
  const shown = groupsAfter(groups, { gone: ['a', 'e'], edited: { b: { from: ['b'], to: 'new' } } });
  assert.deepEqual(shown, [[{ id: 'b', preview: 'new' }, row('c')]]);
});

test('pinned or not is unknown for a memory past the end of a cut list', () => {
  const rows = [{ id: 'a' }, { id: 'b' }];
  assert.equal(pinState({ rows, total: 2 }, 'a'), true);
  assert.equal(pinState({ rows, total: 2 }, 'z'), false);
  assert.equal(pinState({ rows, total: 3 }, 'z'), null);
  assert.equal(pinState({ rows, total: 3 }, 'b'), true);
  assert.equal(pinState(null, 'a'), null);
});

test('a forgotten memory that a later read names again is shown again', () => {
  const changes = applyChange(NO_CHANGES, { do: 'forget', id: 'a' }, '', 1000);
  assert.equal(seenAgain(changes, ['a'], 999), changes); // read before the forget
  assert.equal(seenAgain(changes, ['b'], 2000), changes);
  assert.deepEqual(seenAgain(changes, ['a'], 2000).gone, []);
});

test('the app bundle does not reach the shared panel logic', () => {
  const source = fs.readFileSync(new URL('./actions.js', import.meta.url), 'utf8');
  assert.doesNotMatch(source, /from '\.\/panel\//);
});

test('an edited preview is one clean line', () => {
  const changes = applyChange(NO_CHANGES, { do: 'edit', id: 'a', text: ' a\u0007\u202e b\n\tc ' }, 'old');
  assert.equal(changes.edited.a.to, 'a b c');
});

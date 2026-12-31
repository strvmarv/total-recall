import test from 'node:test';
import assert from 'node:assert/strict';
import { NO_CHANGES, actionsFor, applyChange, canPin, createConfirm, groupsAfter, offText } from './actions.js';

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

test('a forgotten id is gone, an edited one carries its new preview', () => {
  let changes = applyChange(NO_CHANGES, { do: 'edit', id: 'a', text: 'new\ntext' });
  changes = applyChange(changes, { do: 'forget', id: 'b' });
  assert.deepEqual(changes, { gone: ['b'], edited: { a: 'new text' } });
  assert.equal(applyChange(changes, { do: 'pin', id: 'a' }), changes);
});

test('one line for each reason the actions are off', () => {
  const reasons = ['tooOld', 'missing', 'noFolder', 'noDatabase', 'version', 'embedder', 'postgres', 'fallback', 'locked', 'failed'];
  assert.equal(new Set(reasons.map(offText)).size, reasons.length);
  assert.equal(offText('tooOld'), 'update total-recall to change memories here');
  assert.equal(offText('something new'), offText('failed'));
});

test('a forgotten member leaves its group, and a group of one goes', () => {
  const row = (id) => ({ id, preview: id });
  const groups = [[row('a'), row('b'), row('c')], [row('d'), row('e')]];
  const shown = groupsAfter(groups, { gone: ['a', 'e'], edited: { b: 'new' } });
  assert.deepEqual(shown, [[{ id: 'b', preview: 'new' }, row('c')]]);
});

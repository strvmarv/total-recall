// The rules of the Memory tab's actions: what an open card offers, and what a change leaves on screen.

import { rowOf } from './panel/now-logic.js';

export const NO_CHANGES = { gone: [], edited: {} };

/** @returns {('edit' | 'pin' | 'unpin' | 'forget')[]} `isPinned` null: not known yet */
export function actionsFor({ isShown, isRemote, type, isPinned, isOff, isBusy }) {
  if (!isShown || isRemote || type !== 'memory' || isOff || isBusy) return [];
  return ['edit', ...(isPinned === null ? [] : [isPinned ? 'unpin' : 'pin']), 'forget'];
}

/** True for a second press only, and not for a double click: 500 ms or more after the first. */
export function createConfirm() {
  let armed = null;
  return {
    press(at) {
      if (armed === null || at - armed < 500) {
        armed ??= at;
        return false;
      }
      armed = null;
      return true;
    },
  };
}

export const canPin = (text, pinMaxChars) => text.length <= pinMaxChars;

/** The lists read before a change still name its memory; `changes` says what to show instead. */
export function applyChange(changes, change) {
  if (change.do === 'forget') return { ...changes, gone: [...changes.gone, change.id] };
  if (change.do !== 'edit') return changes;
  const row = rowOf(change.id, 'memory', change.text, null);
  return row ? { ...changes, edited: { ...changes.edited, [change.id]: row.preview } } : changes;
}

/**
 * The groups of a scan made before the changes: a group of one is no duplicate.
 * @template {{ id: string, preview: string }} Row
 * @param {Row[][]} groups
 * @param {{ gone: string[], edited: Record<string, string> }} changes
 * @returns {Row[][]}
 */
export function groupsAfter(groups, { gone, edited }) {
  return groups
    .map((group) => group.filter((row) => !gone.includes(row.id)).map((row) => (edited[row.id] ? { ...row, preview: edited[row.id] } : row)))
    .filter((group) => group.length > 1);
}

const OFF = {
  tooOld: 'update total-recall to change memories here',
  missing: 'no total-recall engine was found to change memories with',
  noFolder: 'name a data folder in the settings to change memories here',
  noDatabase: 'there is no memory store here yet: start an agent with total-recall once',
  version: 'the memory store is of another total-recall version: restart agents on the newest one',
  embedder: 'the memory store is being re-embedded, or was made by another model: start an agent once',
  postgres: 'memories kept in postgres cannot be changed here',
  fallback: 'the configured store is not in use, so memories cannot be changed',
  locked: 'the memory store is busy or was not closed cleanly: try again',
  failed: 'could not reach the memory store',
};

export const offText = (reason) => OFF[reason] ?? OFF.failed;

// The rules of the Memory tab's actions: what an open card offers, and what a change leaves on screen.

export const NO_CHANGES = { gone: [], goneAt: {}, edited: {} };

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
    reset() {
      armed = null;
    },
  };
}

export const canPin = (text, pinMaxChars) => text.length <= pinMaxChars;

/** Whether `id` is pinned; null when that is not known, as past the end of a list that was cut. */
export function pinState(list, id) {
  if (!list) return null;
  if (list.rows.some((row) => row.id === id)) return true;
  return list.rows.length < list.total ? null : false;
}

/** A forgotten memory that a read made since then names has been restored. */
export function seenAgain(changes, ids, readAt) {
  const back = ids.filter((id) => changes.gone.includes(id) && readAt > changes.goneAt[id]);
  return back.length === 0 ? changes : { ...changes, gone: changes.gone.filter((id) => !back.includes(id)) };
}

// As a list's preview, near enough to compare. Not the engine panel's own: its regexes are not for phones.
const previewOf = (text) => text.slice(0, 200).replace(/[\ud800-\udbff]$/, '')
  .replace(/[\u0000-\u001f\u007f-\u009f\u200b-\u200f\u2028-\u202e\u2066-\u2069]/g, ' ')
  .replace(/ +/g, ' ').trim();

/**
 * The lists read before a change still name its memory; `changes` says what to show instead.
 * `before` is the text an edit replaced.
 */
export function applyChange(changes, change, before = '', at = 0) {
  if (change.do === 'forget') {
    return { ...changes, gone: [...changes.gone, change.id], goneAt: { ...changes.goneAt, [change.id]: at } };
  }
  if (change.do !== 'edit') return changes;
  const from = [...(changes.edited[change.id]?.from ?? []), previewOf(before)];
  return { ...changes, edited: { ...changes.edited, [change.id]: { from, to: previewOf(change.text) } } };
}

// lists cut their previews at different lengths
const uncut = (preview) => preview.replace(/(…|\.\.\.)$/, '').trimEnd();

/**
 * The row with the new preview, but only while it still shows a text the panel replaced: what someone else
 * wrote since is shown as read.
 * @template {{ id: string, preview: string }} Row
 * @param {Row} row
 * @param {{ edited: Record<string, { from: string[], to: string }> }} changes
 * @returns {Row}
 */
export function shownRow(row, { edited }) {
  const change = edited[row.id];
  const isStale = change?.from.some((old) => uncut(old).startsWith(uncut(row.preview)));
  return isStale ? { ...row, preview: change.to } : row;
}

/** Why actions are off, or null. A check that fails after it has answered keeps its answer. */
export function offReason({ isFallback, data, isError }) {
  if (isFallback) return 'fallback';
  if (data?.state === 'off') return data.reason;
  return isError && !data ? 'failed' : null;
}

/**
 * The groups of a scan made before the changes: a group of one is no duplicate.
 * @template {{ id: string, preview: string }} Row
 * @param {Row[][]} groups
 * @param {{ gone: string[], edited: Record<string, { from: string[], to: string }> }} changes
 * @returns {Row[][]}
 */
export function groupsAfter(groups, changes) {
  return groups
    .map((group) => group.filter((row) => !changes.gone.includes(row.id)).map((row) => shownRow(row, changes)))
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
  slow: 'the memory store took too long to answer: try again',
  failed: 'could not reach the memory store',
};

export const offText = (reason) => OFF[reason] ?? OFF.failed;

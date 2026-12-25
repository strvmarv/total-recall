// hooks/panel/stats-logic.js — the pure rules of the panel's Stats view: no I/O, no mod API.
// What the two reports' answers say and what the view draws. A duplicate is opened and forgotten by
// the rules of now-logic.js.

import { TOKEN_WINDOWS, cutToWidth, formatCount, isObject, jsonObject, syncAgeText } from './logic.js';
import { isFallbackStore, labelWidthOf, openModel, rowOf, textOfAnswer } from './now-logic.js';

export const GROUPS_MAX = 10;
export const MEMBERS_MAX = 5;

const NOT_HERE = 'not available here';

/** Whether the store can answer the two reports: both read the local database. */
export function hasReports(storage) {
  return storage !== 'postgres' && !isFallbackStore(storage);
}

/** The recall figures of an `eval_report` answer. */
export function readRecall(answer) {
  const report = jsonObject(textOfAnswer(answer));
  const scored = report?.scoredEvents;
  const hitRate = report?.hitRate;
  return Number.isFinite(scored) && Number.isFinite(hitRate)
    ? { state: 'ready', scored, hitRate }
    : { state: 'failed' };
}

// One group's rows, or null when it or a member of it cannot be read.
const groupOf = (group) => {
  if (!isObject(group) || !Array.isArray(group.members)) return null;
  const rows = group.members.map((one) => rowOf(one?.id, 'memory', one?.preview, null));
  return rows.includes(null) ? null : rows;
};

/**
 * The scan's result from an `insights` answer that came at `at`. Anything missing or unreadable fails
 * the whole answer: a part of it would pass for a complete scan.
 */
export function readScan(answer, at) {
  const found = jsonObject(textOfAnswer(answer));
  const { scannedMemories: scanned, scannableMemories: scannable, nearDuplicates } = found ?? {};
  if (!Number.isFinite(scanned) || !Number.isFinite(scannable) || !Array.isArray(nearDuplicates)) {
    return { state: 'failed' };
  }
  const groups = nearDuplicates.map(groupOf);
  if (groups.includes(null)) return { state: 'failed' };
  // Kept apart from the groups, which go as their members are forgotten.
  const count = groups.filter((group) => group.length > 1).length;
  return { state: 'ready', at, scanned, scannable, found: count, groups };
}

// A side nothing counted is left out, and so is a window with neither.
const tokenRows = (tokens) => {
  if (!tokens) return null;
  const rows = TOKEN_WINDOWS.flatMap(([name, label]) => {
    const sides = ['in', 'out']
      .filter((side) => tokens[name][side] !== null)
      .map((side) => `${formatCount(tokens[name][side])} ${side}`);
    return sides.length > 0 ? [`${label.padEnd(8)}${sides.join(' · ')}`] : [];
  });
  return rows.length > 0 ? rows : null;
};

const recallText = (recall, isAvailable) => {
  if (!isAvailable || recall?.state === 'unavailable') return NOT_HERE;
  if (recall === null) return null;
  if (recall.state !== 'ready') return 'could not read the recall figures';
  if (recall.scored === 0) return 'no scored searches in the last 7 days';
  const searches = recall.scored === 1 ? 'search' : 'searches';
  return `used in ${Math.round(recall.hitRate * 100)}% of ${recall.scored} ${searches}`;
};

const checkedText = ({ at: made, scanned, scannable }, at) => {
  const isCapped = scannable > scanned;
  const count = isCapped ? `${scanned} of ${scannable}` : String(scanned);
  const noun = (isCapped ? scannable : scanned) === 1 ? 'memory' : 'memories';
  const age = at - made < 60000 ? 'just now' : `${syncAgeText(made, at)} ago`;
  return `checked ${count} hot and warm ${noun} · ${age}`;
};

const pastText = (length, shown) => (length > shown ? `+${length - shown} not shown` : null);

const withoutResult = (button, notice) => ({
  button, notices: notice === null ? [] : [notice], groups: [], more: null,
});

const dupsModel = ({ now, dups, open, gone, width, isTerminal, storage, hasStatus, sync, reembed, at }, isAvailable) => {
  if (!isAvailable) return withoutResult(false, NOT_HERE);
  // Before a re-embed the vectors cannot be compared.
  if (reembed === true) return withoutResult(false, 'not available until stored memories are re-embedded');
  if (dups === null) return withoutResult(true, null);
  if (dups.state === 'scanning') return withoutResult(false, 'looking…');
  if (dups.state === 'unavailable') return withoutResult(true, NOT_HERE);
  if (dups.state !== 'ready') return withoutResult(true, 'could not look for duplicates');

  const groups = dups.groups.filter((group) => group.length > 1);
  const emptyText = dups.found > 0 ? 'none left among those checked' : 'none found among those checked';
  const isPinsKnown = now.pins?.state === 'ready';
  const labelWidth = labelWidthOf(width, isTerminal);
  const rowModel = (row) => ({
    key: `row:duplicates:${row.id}`,
    id: row.id,
    label: cutToWidth(`› ${row.preview}`, labelWidth),
    project: null,
    open: open?.list === 'duplicates' && open.id === row.id
      ? openModel(open, now.pins, { storage, hasStatus, sync, isTerminal, columns: width })
      : null,
    isPinned: isPinsKnown && now.pins.ids.includes(row.id),
  });
  return {
    button: true,
    notices: [
      checkedText(dups, at),
      groups.length === 0 ? emptyText : null,
      'looked for within each tier: a hot copy and a warm copy are not grouped',
      isPinsKnown ? null : 'pins are not marked',
      gone === 'duplicates' ? 'no longer stored' : null,
    ].filter((one) => one !== null),
    groups: groups.slice(0, GROUPS_MAX).map((group) => ({
      rows: group.slice(0, MEMBERS_MAX).map(rowModel),
      more: pastText(group.length, MEMBERS_MAX),
    })),
    more: pastText(groups.length, GROUPS_MAX),
  };
};

/**
 * What the Stats view draws at `at`. `open` is the open row or null; `gone` is the list whose opened
 * entry was gone; `tokens`, `memory` and `reembed` are panel status's.
 */
export function statsModel(input) {
  const { now, storage, tokens, memory } = input;
  const isAvailable = hasReports(storage);
  return {
    tokens: tokenRows(tokens),
    recall: recallText(now.recall, isAvailable),
    memory: memory ? `${memory.hot} hot · ${memory.warm} warm · ${memory.cold} cold` : null,
    dups: dupsModel(input, isAvailable),
  };
}

// Generated from hooks/panel/stats-logic.js by scripts/sync-paseo-logic.js. Do not edit.
// hooks/panel/stats-logic.js — the pure rules of the panel's Stats view: no I/O, no mod API.
// What the two reports' answers say and what the view draws. A duplicate is opened and forgotten by
// the rules of now-logic.js.

import { cutToWidth, isObject, jsonObject, syncAgeText } from './logic.js';
import { isFallbackStore, labelWidthOf, openModel, rowOf, textOfAnswer } from './now-logic.js';

export const GROUPS_MAX = 10;
export const MEMBERS_MAX = 5;

const NOT_HERE = 'not available here';
const READING = 'reading…';
const BLOCKS = '▁▂▃▄▅▆▇█';

/** Whether the store can answer the reports and the health figures: all read the local database. */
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

const isCount = (value) => Number.isFinite(value) && value >= 0;
const isBytes = (value) => value === null || isCount(value);

/**
 * The figures `panel stats --json` printed. Anything missing or unreadable fails them whole; a value
 * the engine could not read is null and stays so.
 */
export function readHealth(stdout) {
  const failed = { state: 'failed' };
  const found = jsonObject(stdout);
  if (found === null) return failed;
  const { databaseBytes, folderBytes, warm, days } = found;
  const isWarm = warm === null || (isObject(warm) && isCount(warm.total) && isCount(warm.neverRecalled));
  const isDays = days === null
    || (Array.isArray(days) && days.every((day) => isCount(day?.stored) && isCount(day?.searched)));
  if (!isBytes(databaseBytes) || !isBytes(folderBytes) || !isWarm || !isDays) return failed;
  return {
    state: 'ready',
    databaseBytes,
    folderBytes,
    warm: warm === null ? null : { total: warm.total, neverRecalled: warm.neverRecalled },
    days: days === null ? null : days.map(({ stored, searched }) => ({ stored, searched })),
  };
}

/** One block per value, against the largest. Only zero draws the lowest block. */
export function sparkline(values) {
  const max = Math.max(...values);
  return values.map((value) => BLOCKS[value === 0 ? 0 : Math.max(1, Math.round((value / max) * 7))]).join('');
}

/** `bytes` in the largest unit that fits, with a decimal from a gigabyte up. */
export function formatBytes(bytes) {
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${unit >= 3 ? value.toFixed(1) : Math.round(value)} ${units[unit]}`;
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

const recallText = (recall, isAvailable) => {
  if (!isAvailable || recall?.state === 'unavailable') return NOT_HERE;
  if (recall === null) return null;
  if (recall.state !== 'ready') return 'could not read the recall figures';
  if (recall.scored === 0) return 'no scored searches in the last 7 days';
  const searches = recall.scored === 1 ? 'search' : 'searches';
  return `used in ${Math.round(recall.hitRate * 100)}% of ${recall.scored} ${searches} (7 days)`;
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

// The storage and activity sections, and the never-recalled line of the payoff one.
const healthModel = (health, isAvailable) => {
  const nothing = (line) => ({ storage: [line], activity: [line], never: null });
  if (!isAvailable) return nothing(NOT_HERE);
  // Nothing of the activity is drawn until it is read.
  if (health === null) return { storage: [READING], activity: null, never: null };
  if (health.state !== 'ready') return nothing(NOT_HERE);

  const sizes = [['database', health.databaseBytes], ['data folder', health.folderBytes]]
    .filter(([, bytes]) => bytes !== null)
    .map(([label, bytes]) => `${label} ${formatBytes(bytes)}`);
  const days = health.days?.length > 0 ? health.days : null;
  return {
    storage: [sizes.length > 0 ? sizes.join(' · ') : NOT_HERE],
    activity: days === null ? [NOT_HERE] : ['stored', 'searched'].map((name) => {
      const values = days.map((day) => day[name]);
      const total = values.reduce((sum, value) => sum + value, 0);
      return `${name.padEnd(10)}${sparkline(values)}  ${total}`;
    }),
    never: health.warm
      ? `${health.warm.neverRecalled} of ${health.warm.total} warm memories never recalled`
      : null,
  };
};

/**
 * What the Stats view draws at `at`. `open` is the open row or null; `gone` is the list whose opened
 * entry was gone; `reembed` is panel status's.
 */
export function statsModel(input) {
  const { now, storage } = input;
  const isAvailable = hasReports(storage);
  const { storage: sizes, activity, never } = healthModel(now.health, isAvailable);
  return {
    storage: sizes,
    activity,
    payoff: [recallText(now.recall, isAvailable) ?? READING, never].filter((line) => line !== null),
    dups: dupsModel(input, isAvailable),
  };
}

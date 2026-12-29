// Generated from hooks/panel/now-logic.js by scripts/sync-paseo-logic.js. Do not edit.
// hooks/panel/now-logic.js — the pure rules of the panel's Memory view: no I/O, no mod API.
// What a tool's answer says, what the three lists hold and what the view draws. The Stats view
// (stats-logic.js) opens its duplicates by the same rules.

import { TOOL_PREFIXES, failed, isObject, jsonObject, textOf, plainTitle, cutToWidth, movesMemories } from './logic.js';

export const PAGE = 20;
export const PINS_MAX = 200;
// Claude Code draws only the first 100,000 characters of a tree, so a longer text could not be read whole.
export const TEXT_MAX = 90000;
// The most ids one of the session's two lists remembers, shown or not.
const IDS_MAX = 200;
const ID_LENGTH = 128;
export const PREVIEW_HEAD = 1000;
export const PREVIEW_WIDTH = 200;
const PROJECT_HEAD = 200;
const PROJECT_WIDTH = 60;
// The most columns a row's label takes: sixty of them must fit, beside an open text, in what is drawn.
const LABEL_MAX = 70;
// The pane reports columns of a fixed width, and the desktop draws a row in a proportional font, which
// fits about a quarter more (seen live: 34 columns, room for about 42).
const LABEL_STRETCH = 1.25;

const emptyRows = () => ({ rows: [], older: [] });
export const EMPTY_NOW = { view: 'overview', recalled: emptyRows(), stored: emptyRows(), pins: null, recall: null, health: null };

// The server each tool-name prefix belongs to, in the order of TOOL_PREFIXES.
const SERVERS = ['plugin:total-recall:total-recall', 'total-recall'];

const nameOf = (tool) => {
  const prefix = TOOL_PREFIXES.find((one) => tool.startsWith(one));
  return prefix === undefined ? null : tool.slice(prefix.length);
};

/** The server a total-recall tool comes from, or null for another tool. */
export function serverNameOf(tool) {
  return SERVERS[TOOL_PREFIXES.findIndex((one) => tool.startsWith(one))] ?? null;
}

const isId = (id) => typeof id === 'string' && id.length >= 1 && id.length <= ID_LENGTH && !/\p{Cc}/u.test(id);
const isType = (type) => type === 'memory' || type === 'knowledge';

// The start of a text as one plain line. Marks have no width, so the length is cut as well, and that
// cut must not leave half of a surrogate pair.
export const lineOf = (text, length, width) =>
  cutToWidth(plainTitle(text.slice(0, length).replace(/[\ud800-\udbff]$/, '')), width);

// A project is free text and is drawn.
const projectOf = (project) => (typeof project === 'string' ? textOf(lineOf(project, PROJECT_HEAD, PROJECT_WIDTH)) : null);

const previewOf = (content) => lineOf(content, PREVIEW_HEAD, PREVIEW_WIDTH) || '(no text)';

/** One row, or null when the id, type or text is not one. */
export const rowOf = (id, type, content, project, isRemote = false) => (isId(id) && isType(type) && typeof content === 'string'
  ? { id, type, project: projectOf(project), preview: previewOf(content), isRemote }
  : null);

// The new rows go on top in their order; an id already listed moves there.
const withRows = (list, added) => {
  const fresh = new Map();
  for (const row of added) {
    if (row !== null && !fresh.has(row.id)) fresh.set(row.id, row);
  }
  if (fresh.size === 0) return list;
  const all = [...fresh.values(), ...list.rows.filter((one) => !fresh.has(one.id))];
  const rows = all.slice(0, PAGE);
  const older = [...all.slice(PAGE).map((one) => one.id), ...list.older.filter((id) => !fresh.has(id))]
    .slice(0, IDS_MAX - rows.length);
  return { rows, older };
};

const addedTo = (now, key, added) => {
  const list = withRows(now[key], added);
  // An answer seen again changes nothing, and then nothing is drawn again.
  return JSON.stringify(list) === JSON.stringify(now[key]) ? now : { ...now, [key]: list };
};

const without = (list, id) => (list.rows.some((one) => one.id === id) || list.older.includes(id)
  ? { rows: list.rows.filter((one) => one.id !== id), older: list.older.filter((one) => one !== id) }
  : list);

/** The lists and pins with the id gone; `now` itself when it was nowhere. */
export function withoutId(now, id) {
  const recalled = without(now.recalled, id);
  const stored = without(now.stored, id);
  const pins = now.pins?.state === 'ready' && now.pins.ids.includes(id)
    ? { state: 'ready', rows: now.pins.rows.filter((one) => one.id !== id), ids: now.pins.ids.filter((one) => one !== id) }
    : now.pins;
  return recalled === now.recalled && stored === now.stored && pins === now.pins
    ? now
    : { ...now, recalled, stored, pins };
}

/**
 * The rows of the id, wherever they are listed, with the preview of `content` and, unless `project` is
 * undefined, that project. No row moves; `now` itself when none changed.
 */
export function withText(now, id, content, project) {
  const preview = previewOf(content);
  const fix = (row) => {
    if (row.id !== id) return row;
    const next = project === undefined ? row.project : projectOf(project);
    return row.preview === preview && row.project === next ? row : { ...row, preview, project: next };
  };
  const fixed = (list) => {
    const rows = list.rows.map(fix);
    return rows.some((row, i) => row !== list.rows[i]) ? { ...list, rows } : list;
  };
  const recalled = fixed(now.recalled);
  const stored = fixed(now.stored);
  const pins = now.pins?.state === 'ready' ? fixed(now.pins) : now.pins;
  return recalled === now.recalled && stored === now.stored && pins === now.pins
    ? now
    : { ...now, recalled, stored, pins };
}

// The duplicate groups with each row passed through `fix`, which gives null to drop one. A group left
// with fewer than two goes. `dups` itself when no row changed.
const inGroups = (dups, fix) => {
  if (dups?.state !== 'ready') return dups;
  let isChanged = false;
  const groups = dups.groups.map((group) => group.map((row) => {
    const next = fix(row);
    isChanged ||= next !== row;
    return next;
  }));
  return isChanged
    ? { ...dups, groups: groups.map((group) => group.filter((row) => row !== null)).filter((group) => group.length > 1) }
    : dups;
};

/** The scan's result with the id gone; `dups` itself when it is not listed. */
export function withoutDup(dups, id) {
  return inGroups(dups, (row) => (row.id === id ? null : row));
}

/** The scan's result with the preview of `content` for the id; `dups` itself when nothing changed. */
export function withDupText(dups, id, content) {
  const preview = previewOf(content);
  return inGroups(dups, (row) => (row.id !== id || row.preview === preview ? row : { ...row, preview }));
}

// The search's results with `change` applied to the rows as a list of the Memory view. A passage of a past
// session has an id of its own, so a change of a memory never means it. `search` itself when
// nothing changed.
const inResults = (search, id, change) => {
  if (!search.rows.some((one) => one.id === id && one.type !== 'session')) return search;
  const rows = change(search.rows);
  return rows.length === search.rows.length && rows.every((row, i) => row === search.rows[i])
    ? search
    : { ...search, rows };
};

/**
 * The search with the id gone from its results, and kept in `older`: an answer emptied this way is not
 * one that found nothing. `search` itself when it is not listed.
 */
export function withoutResult(search, id) {
  const left = inResults(search, id, (rows) => rows.filter((one) => one.id !== id));
  return left === search ? search : { ...left, older: [...search.older, id] };
}

/** The search with the preview of `content` and that project for the id; an undefined one is kept. */
export function withResultText(search, id, content, project) {
  return inResults(search, id, (rows) => rows.map((row) => {
    if (row.id !== id) return row;
    const preview = content === undefined ? row.preview : previewOf(content);
    const next = project === undefined ? row.project : projectOf(project);
    if (row.preview === preview && row.project === next) return row;
    // A memory's note is its project; a knowledge entry's is its source.
    return { ...row, preview, project: next, note: row.type === 'memory' ? next ?? 'global' : row.note };
  }));
}

/** The search after a tool call of any agent; `search` itself when the call changed no result. */
export function recordResult(search, tool, input, ran) {
  if (!changesEntry(tool, input, ran, input?.id)) return search;
  if (nameOf(tool) === 'memory_delete') return withoutResult(search, input?.id);
  const content = typeof input?.content === 'string' ? input.content : undefined;
  const project = typeof input?.project === 'string' ? input.project : undefined;
  return content === undefined && project === undefined ? search : withResultText(search, input.id, content, project);
}

const searched = (answer, isKb) => (Array.isArray(answer?.results) ? answer.results : []).map((one) => {
  const entry = one?.entry;
  // Only the engine's cortex path writes a time of 0, and the local store cannot read such a row.
  return rowOf(entry?.id, one?.content_type, entry?.content, entry?.project, isKb && entry?.created_at === 0);
});

// What each tool adds: the list and the rows, read from its answer and, for a store, from the call.
const ADDS = new Map([
  ['memory_search', ['recalled', (answer) => searched(answer, false)]],
  ['kb_search', ['recalled', (answer) => searched(answer, true)]],
  ['memory_get', ['recalled', (answer) => [rowOf(answer?.entry?.id, answer?.content_type, answer?.entry?.content,
    answer?.entry?.project)]]],
  ['memory_store', ['stored', (answer, input) => [rowOf(answer?.id, input?.contentType ?? 'memory', input?.content,
    input?.project)]]],
  ['memory_extract', ['stored', (answer) => (Array.isArray(answer?.entries) ? answer.entries : [])
    .map((one) => rowOf(one?.id, 'memory', one?.content, null))]],
]);

/** The view's state after a tool call of any agent; `now` itself when the call changed nothing. */
export function recordCall(now, tool, input, ran) {
  const name = nameOf(tool);
  if (name === null || failed(ran) || typeof ran.text !== 'string') return now;
  const answer = jsonObject(ran.text);
  if (answer === null) return now;
  if (name === 'memory_delete') {
    return typeof answer.deleted === 'boolean' ? withoutId(now, input?.id) : now;
  }
  if (name === 'memory_update') {
    // An update that names no project keeps the one the entry has.
    return answer.updated === true && typeof input?.content === 'string'
      ? withText(now, input.id, input.content, typeof input.project === 'string' ? input.project : undefined)
      : now;
  }
  const adds = ADDS.get(name);
  if (adds === undefined) return now;
  const [key, rowsOf] = adds;
  return addedTo(now, key, rowsOf(answer, input));
}

/** Whether a call may have changed the pinned list, which is then read again. */
export function changesPins(tool, input, ran) {
  if (movesMemories(tool, ran)) return true;
  if (failed(ran)) return false;
  const name = nameOf(tool);
  return name === 'memory_update' || name === 'memory_import' || (name === 'memory_store' && input?.pinned === true);
}

/** Whether a call of any agent changed or deleted the entry `id`, so that a text read before is old. */
export function changesEntry(tool, input, ran, id) {
  if (failed(ran) || input?.id !== id) return false;
  const answer = jsonObject(ran.text);
  const name = nameOf(tool);
  return (name === 'memory_update' && answer?.updated === true) ||
    (name === 'memory_delete' && typeof answer?.deleted === 'boolean');
}

/** The scan's result after a tool call of any agent; `dups` itself when the call changed no duplicate. */
export function recordDup(dups, tool, input, ran) {
  if (!changesEntry(tool, input, ran, input?.id)) return dups;
  if (nameOf(tool) === 'memory_delete') return withoutDup(dups, input?.id);
  return typeof input?.content === 'string' ? withDupText(dups, input.id, input.content) : dups;
}

const joinedText = (answer) => (Array.isArray(answer?.content)
  ? answer.content.filter((one) => one?.type === 'text' && typeof one.text === 'string').map((one) => one.text).join('')
  : null);

/** The text of a `$.mcp.call` answer, or null for an error or no answer. */
export function textOfAnswer(answer) {
  return answer?.isError ? null : joinedText(answer);
}

const answerObject = (answer) => jsonObject(textOfAnswer(answer));

// Claude Code refuses a whole drawing over one control character; a text keeps its lines and tabs.
export const drawable = (text) => text.replace(/[\u0000-\u0008\u000b-\u001f\u007f-\u009f]/g, '');

/** The storage name a `status` answer gives, or null. */
export function readStorage(answer) {
  const storage = answerObject(answer)?.storage;
  return typeof storage === 'string' && storage !== '' ? storage : null;
}

// Bidirectional controls and line separators, which `drawable` lets through.
export const BIDI = /[\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]/g;

/** A text as one line that is safe to draw. */
export const plain = (text) => drawable(text).replace(BIDI, '').replace(/[\n\t]/g, ' ');

/** What `memory_get` answered for `id`: the entry, that it is gone, or nothing that can be shown. */
export function readEntry(answer, id) {
  if (textOfAnswer(answer)?.trim() === 'null') return { kind: 'gone' };
  const found = answerObject(answer);
  const entry = found?.entry;
  if (!isObject(entry) || entry.id !== id || !isType(found.content_type) || typeof entry.content !== 'string') {
    return { kind: 'unreadable' };
  }
  const text = drawable(entry.content);
  return text.length > TEXT_MAX
    ? { kind: 'unreadable' }
    : { kind: 'entry', type: found.content_type, project: projectOf(entry.project), text };
}

/**
 * The rows of one `memory_list` answer, one for each entry, or null when it is not one. An entry that
 * is no row makes the page unreadable: left out, a full page would pass for the last one.
 */
export function readPinsPage(answer) {
  const entries = answerObject(answer)?.entries;
  if (!Array.isArray(entries)) return null;
  const rows = entries.map((one) => rowOf(one?.id, one?.content_type, one?.content, one?.project));
  return rows.includes(null) ? null : rows;
}

/** The pins read, from their pages: each id once, at most 200, and the first 20 as rows. */
export function pinsOf(pages) {
  const byId = new Map();
  for (const row of pages.flat()) {
    if (byId.size < PINS_MAX && !byId.has(row.id)) byId.set(row.id, row);
  }
  return { state: 'ready', rows: [...byId.values()].slice(0, PAGE), ids: [...byId.keys()] };
}

const DONE_TOOLS = new Set(['memory_pin', 'memory_unpin']);

/** Whether `memory_pin` or `memory_unpin` answered that it did it. */
export function isDone(tool, answer) {
  return DONE_TOOLS.has(tool) && answerObject(answer)?.success === true;
}

/** `deleted` of a `memory_delete` answer, or null when it is not one. */
export function readDeleted(answer) {
  const deleted = answerObject(answer)?.deleted;
  return typeof deleted === 'boolean' ? deleted : null;
}

/** What to say of a pin that did not happen. The answer's text only picks it. */
export function pinNotice(answer) {
  return joinedText(answer)?.includes('hot entries are limited to') ? 'too long to pin' : 'could not pin';
}

/** Whether the tools answer from another store than the configured one. */
export function isFallbackStore(storage) {
  return typeof storage === 'string' && storage.endsWith(' failed)');
}

/** The second press's label: it says when a delete reaches, or may reach, every machine. */
export function confirmLabel({ hasStatus, storage, sync }) {
  const isShared = !hasStatus || storage == null || storage === 'cortex' || storage === 'postgres' ||
    sync?.joined === true ||
    (storage === 'git' && sync == null);
  return isShared ? 'Confirm forget on every machine' : 'Confirm forget';
}

/**
 * How the delete confirm is drawn in a pane of `columns`: `{ warning, button }`, where `warning` is a
 * line of its own that wraps above the button, or null. `label` is confirmLabel's answer. A terminal
 * draws the button as `[ label ]`, and a button never wraps or shrinks, so a label wider than the
 * pane is cut and the person may not see that the delete reaches other machines.
 */
export function confirmParts(label, columns) {
  const short = 'Confirm forget';
  if (label === short || label.length + 4 <= columns) return { warning: null, button: label };
  return { warning: 'Deletes on every machine.', button: short };
}

const LISTS = [
  ['recalled', 'RECALLED THIS SESSION', 'nothing recalled yet'],
  ['stored', 'STORED THIS SESSION', 'nothing stored yet'],
  ['pinned', 'PINNED', 'nothing pinned'],
];

const sessionContent = (list, empty) => {
  const isCapped = list.rows.length + list.older.length >= IDS_MAX;
  const past = list.older.length > 0 ? `+${list.older.length} not shown` : null;
  return {
    rows: list.rows,
    notice: list.rows.length === 0 && list.older.length === 0 ? empty : null,
    more: isCapped ? `${list.rows.length} of ${IDS_MAX} or more shown` : past,
  };
};

const PIN_NOTICES = { failed: 'the pinned list could not be read', unavailable: 'the pinned list is not available here' };

const pinnedContent = (pins, isFallback, empty) => {
  const none = (notice) => ({ rows: [], notice, more: null });
  if (isFallback) return none('the pinned list and actions are not available');
  if (pins === null) return none('reading…');
  if (pins.state !== 'ready') return none(PIN_NOTICES[pins.state]);
  const rest = pins.ids.length - pins.rows.length;
  const past = rest > 0 ? `+${rest} not shown` : null;
  return {
    // The heading says how many there are; at the most that is read there may be more.
    title: `PINNED (${pins.ids.length}${pins.ids.length >= PINS_MAX ? '+' : ''})`,
    rows: pins.rows,
    // Only the pinned list spans projects; a global memory names none.
    showsProject: true,
    notice: pins.ids.length === 0 ? empty : null,
    more: pins.ids.length >= PINS_MAX ? `${pins.rows.length} of ${PINS_MAX} or more shown` : past,
  };
};

const buttonsOf = (open, pins, isFallback) => {
  if (open.state !== 'shown' || open.type !== 'memory' || isFallback) return [];
  // Which of the two applies is known only from the pinned list. A duplicate has neither.
  const pin = open.list !== 'duplicates' && pins?.state === 'ready'
    ? [pins.ids.includes(open.id) ? 'unpin' : 'pin']
    : [];
  return [...pin, open.isConfirming ? 'confirm' : 'forget'];
};

/** The columns a row's label takes in a pane of `width`. */
export function labelWidthOf(width, isTerminal = false) {
  return Math.min(LABEL_MAX, Math.max(10, Math.floor(width * (isTerminal ? 1 : LABEL_STRETCH))));
}

/** What is drawn under the open row; `store` is `{ storage, hasStatus, sync, isTerminal, columns }`. */
export function openModel(open, pins, store) {
  return {
    meta: open.project ? `${open.type} · ${open.project}` : open.type,
    text: open.state === 'shown' ? open.text : null,
    notice: open.state === 'reading' ? 'reading…' : open.notice,
    buttons: buttonsOf(open, pins, isFallbackStore(store.storage)),
    confirm: confirmParts(confirmLabel(store), store.isTerminal ? store.columns : Infinity),
  };
}

/** What the Memory view draws. `open` is the open row or null; `gone` is the list whose opened entry was gone. */
export function nowModel({ now, open, gone, width, isTerminal, storage, hasStatus, sync }) {
  const isFallback = isFallbackStore(storage);
  const labelWidth = labelWidthOf(width, isTerminal);
  return {
    lists: LISTS.map(([key, title, empty]) => {
      const { rows, notice, more, title: counted = title, showsProject = false } = key === 'pinned'
        ? pinnedContent(now.pins, isFallback, empty)
        : sessionContent(now[key], empty);
      const said = [gone === key ? 'no longer stored' : null, notice].filter((one) => one !== null);
      return {
        key,
        title: counted,
        notice: said.length > 0 ? said.join(' · ') : null,
        rows: rows.map((row) => ({
          key: `row:${key}:${row.id}`,
          id: row.id,
          label: cutToWidth(`› ${row.preview}`, labelWidth),
          project: showsProject ? row.project : null,
          open: open?.list === key && open.id === row.id ? openModel(open, now.pins, { storage, hasStatus, sync, isTerminal, columns: width }) : null,
        })),
        more,
      };
    }),
  };
}

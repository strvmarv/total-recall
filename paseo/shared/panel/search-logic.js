// Generated from hooks/panel/search-logic.js by scripts/sync-paseo-logic.js. Do not edit.
// hooks/panel/search-logic.js — the pure rules of the panel's Search view: no I/O, no mod API.
// What a `panel_search` or `transcript_search` answer says, as rows and the texts kept with them.

import { isObject, jsonObject, plainTitle, cutToWidth } from './logic.js';
import {
  TEXT_MAX, PREVIEW_HEAD, PREVIEW_WIDTH, textOfAnswer, rowOf, lineOf, drawable, openModel, labelWidthOf, isFallbackStore,
} from './now-logic.js';

export const EMPTY_SEARCH = { kind: 'memory', query: '', state: 'idle', notice: null, rows: [], older: [] };
export const KINDS = [['memory', 'Memories'], ['knowledge', 'Knowledge'], ['session', 'Past sessions']];

/** The choices offered; postgres has no transcript archive. */
export function kindsFor(storage) {
  return storage === 'postgres' ? KINDS.filter(([key]) => key !== 'session') : KINDS;
}

const failed = () => ({ state: 'failed' });

const readableText = (text) => {
  const clean = drawable(text);
  // The cut must not leave half of a surrogate pair.
  return clean.length > TEXT_MAX ? `${clean.slice(0, TEXT_MAX).replace(/[\ud800-\udbff]$/, '')}\ncut` : clean;
};

// One result that is no row makes the answer unreadable: left out, it could pass for "nothing found".
const rowsOf = (results, read) => {
  const found = results.map((one) => (isObject(one) ? read(one) : null));
  if (found.includes(null)) return failed();
  return {
    state: 'ready',
    rows: found.map(({ row }) => row),
    texts: new Map(found.filter(({ text }) => text !== null).map(({ row, text }) => [row.id, text])),
  };
};

const storedResult = (one) => {
  const isRemote = one.remote === true;
  const row = rowOf(one.id, one.content_type, one.preview, one.project, isRemote);
  if (row === null || (isRemote && typeof one.content !== 'string')) return null;
  const note = row.type === 'memory'
    ? row.project ?? 'global'
    : (typeof one.source === 'string' && lineOf(one.source, PREVIEW_HEAD, PREVIEW_WIDTH)) || 'no source';
  const text = isRemote ? readableText(one.cut === true ? `${one.content}\ncut` : one.content) : null;
  return { row: { ...row, note }, text };
};

const sessionHit = (one) => {
  if (!Number.isInteger(one.id) || typeof one.text !== 'string') return null;
  const text = readableText(one.text);
  // A session row is a memory row in all but its type.
  const row = rowOf(String(one.id), 'memory', text.split('\n').find((line) => line.trim() !== '') ?? '', one.project);
  const date = typeof one.ts === 'string' ? one.ts.match(/^\d{4}-\d{2}-\d{2}/)?.[0] ?? null : null;
  const note = [row.project, date].filter((part) => part !== null).join(' · ');
  return { row: { ...row, type: 'session', note }, text };
};

/** What `panel_search` answered. */
export function readPanelSearch(answer) {
  const results = jsonObject(textOfAnswer(answer))?.results;
  return Array.isArray(results) ? rowsOf(results, storedResult) : failed();
}

/** What `transcript_search` answered; `message` is the engine's own line in place of results. */
export function readTranscripts(answer) {
  const found = jsonObject(textOfAnswer(answer));
  const message = (text) => {
    const notice = typeof text === 'string' ? plainTitle(text) : '';
    return notice === '' ? failed() : { state: 'message', notice };
  };
  if (found?.enabled === false || found?.available === false) return message(found.hint);
  if (!Array.isArray(found?.results)) return failed();
  return found.results.length === 0 && typeof found.note === 'string'
    ? message(found.note)
    : rowsOf(found.results, sessionHit);
}

const SAID = { searching: 'searching…', failed: 'search failed', unavailable: 'not available here' };

const noticeOf = ({ state, notice, rows, older }) => {
  if (state === 'message') return notice;
  // Results all removed since are not an answer that found nothing.
  if (state === 'ready') return rows.length === 0 && older.length === 0 ? 'nothing found' : null;
  return SAID[state] ?? null;
};

/** What the Search view draws. `open` is the open row or null; `gone` is the list whose opened entry was gone. */
export function searchModel({ search, pins, open, gone, width, isTerminal, storage, hasStatus, sync }) {
  // The tools answer from another store there.
  if (isFallbackStore(storage)) {
    return { isAvailable: false, kinds: [], kind: search.kind, query: '', notice: 'search is not available', rows: [] };
  }
  const kinds = kindsFor(storage);
  const labelWidth = labelWidthOf(width, isTerminal);
  const said = [gone === 'results' ? 'no longer stored' : null, noticeOf(search)].filter((one) => one !== null);
  return {
    isAvailable: true,
    kinds: kinds.map(([value, label]) => ({ value, label })),
    kind: kinds.some(([key]) => key === search.kind) ? search.kind : 'memory',
    query: search.query,
    notice: said.length > 0 ? said.join(' · ') : null,
    rows: search.rows.map((row) => ({
      key: `row:results:${row.id}`,
      id: row.id,
      label: cutToWidth(`› ${row.preview}`, labelWidth),
      note: row.note === '' ? null : row.note,
      open: open?.list === 'results' && open.id === row.id ? openModel(open, pins, { storage, hasStatus, sync, isTerminal, columns: width }) : null,
    })),
  };
}

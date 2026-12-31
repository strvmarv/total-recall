// What the panel changes and searches. Each action is one run of the engine's `panel act`, one at a time.

import { isDone, pinNotice, readDeleted, textOfAnswer } from '../shared/panel/now-logic.js';
import { jsonObject } from '../shared/panel/logic.js';
import { readPanelSearch } from '../shared/panel/search-logic.js';
import { readScan } from '../shared/panel/stats-logic.js';
import { storeOf } from './run-panel.js';
import { folderOf } from './store.js';

const LIMIT = 60_000;
const QUERY_LENGTH = 2000;
const UNSURE = 'it may not have happened';
// a change held this long behind other requests may no longer be awaited by anyone
const WAIT = 10_000;
const BUSY = 'busy with another request: nothing was changed, try again';
const UNWRITTEN = 'the memory store is busy or could not be written: try again';

/**
 * @param {{
 *   find: (options: { installDir: string }) => any,
 *   run: (options: { binary: string, args: string[], env: Record<string, string | undefined>, timeoutMs: number, input: string }) => Promise<any>,
 *   settings: () => Promise<{ installDir: string, dataDir: string }>,
 *   now: () => number, home: string | undefined, env: Record<string, string | undefined>,
 *   log: (line: string) => void,
 * }} options
 */
export function createActions({ find, run, settings, now, home, env, log }) {
  let last = Promise.resolve();

  const runOne = async (request) => {
    const { installDir, dataDir } = await settings();
    const engine = find({ installDir: folderOf(installDir, home) });
    if (engine.state !== 'ready') return { state: 'off', reason: 'missing' };
    const store = storeOf({ dataDir: folderOf(dataDir, home), env, home });
    if (!store.path) return { state: 'off', reason: 'noFolder' };
    // on standard input, so that memory text is in no process list
    const answer = await run({
      binary: engine.binary, args: ['panel', 'act'], env: store.env, timeoutMs: LIMIT, input: JSON.stringify(request),
    });
    const value = answer.value;
    if (answer.state === 'ok' && (value.state === 'done' || value.state === 'ready')) return { state: 'ok', value };
    if (answer.state === 'ok' && value.state === 'refused') return { state: 'off', reason: String(value.reason) };
    if (answer.state === 'tooOld') return { state: 'off', reason: 'tooOld' };
    log(`panel act ${request.tool ?? 'check'} failed: ${answer.reason ?? 'unreadable answer'}`);
    return { state: 'off', reason: answer.reason === 'SIGKILL' ? 'slow' : 'failed', isUnsure: true };
  };

  const act = (request, isChange = false) => {
    const asked = now();
    const next = last.then(() => (isChange && now() - asked > WAIT ? { state: 'off', reason: 'busy' } : runOne(request)));
    last = next.catch(() => {});
    return next;
  };

  const off = (answer) => ({ state: 'off', reason: answer.reason ?? 'failed' });

  return {
    /** @returns {Promise<any>} the output of memory.check, which Paseo checks */
    async check() {
      const answer = await act({});
      const limit = answer.value?.pinMaxChars;
      return answer.state === 'ok' && Number.isSafeInteger(limit) ? { state: 'ready', pinMaxChars: limit } : off(answer);
    },

    /**
     * @param {{ kind: 'memory' | 'knowledge', query: string }} input
     * @returns {Promise<any>} the output of memory.search, which Paseo checks
     */
    async search({ kind, query }) {
      // the cut must not leave half of a surrogate pair
      const cut = query.slice(0, QUERY_LENGTH).replace(/[\ud800-\udbff]$/, '');
      const answer = await act({ tool: 'panel_search', arguments: { kind, query: cut } });
      if (answer.state !== 'ok') return off(answer);
      const found = readPanelSearch(answer.value.result);
      if (found.state !== 'ready') return { state: 'off', reason: 'failed' };
      return { state: 'ready', rows: found.rows.map((row) => ({ ...row, text: found.texts.get(row.id) ?? null })) };
    },

    /**
     * @param {any} action as memory.change takes it
     * @returns {Promise<any>} the output of memory.change, which Paseo checks
     */
    async change(action) {
      const answer = await act(requestOf(action), true);
      if (answer.state !== 'ok') {
        if (answer.reason === 'busy') return { state: 'notDone', message: BUSY };
        if (answer.isUnsure) return { state: 'notDone', message: UNSURE };
        if (answer.reason === 'noProject') return { state: 'notDone', message: 'this folder names no project: choose Everywhere' };
        return off(answer);
      }
      const message = failureOf(action, answer.value.result);
      return message === null ? { state: 'done' } : { state: 'notDone', message };
    },

    /** @returns {Promise<any>} the output of memory.duplicates, which Paseo checks */
    async duplicates() {
      const answer = await act({ tool: 'insights', arguments: {} });
      if (answer.state !== 'ok') return off(answer);
      const scan = readScan(answer.value.result, now());
      if (scan.state !== 'ready') return { state: 'off', reason: 'failed' };
      const groups = scan.groups.filter((group) => group.length > 1);
      return { state: 'ready', scanned: scan.scanned, scannable: scan.scannable, groups };
    },
  };
}

function requestOf(action) {
  switch (action.do) {
    case 'add':
      return {
        tool: 'memory_store',
        arguments: { content: action.text, pinned: action.pin },
        ...(action.projectDir === null ? {} : { projectDir: action.projectDir }),
      };
    case 'edit': return { tool: 'memory_update', arguments: { id: action.id, content: action.text } };
    case 'forget': return { tool: 'memory_delete', arguments: { id: action.id } };
    default: return { tool: `memory_${action.do}`, arguments: { id: action.id } };
  }
}

// Null when the tool did it, else what to say; the tool's own text only picks it.
function failureOf(action, result) {
  const found = () => jsonObject(textOfAnswer(result));
  switch (action.do) {
    case 'add': {
      if (typeof found()?.id === 'string') return null;
      return action.pin && pinNotice(result) === 'too long to pin' ? 'too long to pin' : whyNot(result, 'could not add');
    }
    case 'edit': return found()?.updated === true ? null : whyNot(result, 'could not save');
    case 'forget': return readDeleted(result) === true ? null : whyNot(result, 'could not forget');
    case 'pin': {
      if (isDone('memory_pin', result)) return null;
      const notice = pinNotice(result);
      return notice === 'too long to pin' ? notice : whyNot(result, notice);
    }
    default: return isDone('memory_unpin', result) ? null : whyNot(result, 'could not unpin');
  }
}

function whyNot(result, otherwise) {
  const said = (result?.content ?? []).map((part) => part?.text ?? '').join('');
  if (said.includes('Content exceeds maximum length')) return 'too long to save';
  return said.includes('Internal error: SqliteException') ? UNWRITTEN : otherwise;
}

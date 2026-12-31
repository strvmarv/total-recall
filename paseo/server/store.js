// What the panel asks of the memory store. Every answer comes from one of the engine's read-only `panel` commands.

import path from 'node:path';
import { isDue, parseStatus } from '../shared/panel/logic.js';
import { drawable, plain, rowOf } from '../shared/panel/now-logic.js';
import { storeOf } from './run-panel.js';

/**
 * @param {{
 *   find: (options: { installDir: string }) => any,
 *   run: (options: { binary: string, args: string[], env: Record<string, string | undefined> }) => Promise<any>,
 *   settings: () => Promise<{ installDir: string, dataDir: string }>,
 *   now: () => number, home: string | undefined, env: Record<string, string | undefined>,
 *   log: (line: string) => void,
 * }} options
 */
export function createStore({ find, run, settings, now, home, env, log }) {
  // By settings and directory: the last answer with isDue's record of it, or the run that is out.
  const statuses = new Map();
  let changes = 0;

  // The engine is looked up for each run: an update replaces its folder while the plugin runs.
  const ask = async (args, { installDir, dataDir }) => {
    const engine = find({ installDir });
    if (engine.state !== 'ready') return { state: 'missing', version: null, value: null };
    const store = storeOf({ dataDir, env, home });
    if (!store.path) return { state: 'noFolder', version: engine.version, value: null };
    const answer = await run({ binary: engine.binary, args, env: store.env });
    if (answer.state === 'failed') log(`panel ${args[1]} failed: ${answer.reason}`);
    return { state: answer.state, version: engine.version, value: answer.value ?? null };
  };

  const folders = async () => {
    const { installDir, dataDir } = await settings();
    return { installDir: folderOf(installDir, home), dataDir: folderOf(dataDir, home) };
  };

  const readStatus = async (projectDir, where) => {
    const dir = projectDir ?? home;
    const { state, version, value } = await ask(['panel', 'status', '--json', ...(dir ? ['--project-dir', dir] : [])], where);
    const status = value && parseStatus(JSON.stringify(value));
    return {
      engine: state === 'ok' ? (status ? 'ready' : 'failed') : state,
      version,
      path: shortened(storeOf({ dataDir: where.dataDir, env, home }).path, home),
      at: now(),
      status,
    };
  };

  return {
    /** Drops the answers kept: the store has changed. */
    forget() {
      changes += 1;
      statuses.clear();
    },

    /** @param {string | null} projectDir */
    async status(projectDir) {
      const asOf = changes;
      const where = await folders();
      const key = JSON.stringify([where, projectDir]);
      const held = statuses.get(key);
      if (held?.running) return held.running;
      if (held && !isDue(held.last, now())) return held.answer;
      const running = readStatus(projectDir, where);
      // forgotten meanwhile: this answer may be of the store as it was, and is not kept
      if (asOf === changes) statuses.set(key, { running });
      try {
        const answer = await running;
        if (statuses.get(key)?.running === running) statuses.set(key, { answer, last: { at: answer.at, isOk: answer.engine === 'ready' } });
        return answer;
      } catch (error) {
        if (statuses.get(key)?.running === running) statuses.delete(key);
        throw error;
      }
    },

    /** @returns {Promise<any>} the output of memory.pins, which Paseo checks */
    async pins() {
      const { state, version, value } = await ask(['panel', 'pins', '--json'], await folders());
      if (state === 'tooOld') return { state, version };
      if (state !== 'ok') return { state };
      if (!Array.isArray(value.pins)) return { state: 'unavailable' };
      const rows = value.pins.map((one) => rowOf(one?.id, one?.content_type, one?.content, one?.project)).filter((one) => one !== null);
      return { state: 'ready', rows, total: Number.isSafeInteger(value.total) ? value.total : rows.length };
    },

    /**
     * @param {string} id
     * @returns {Promise<any>} the output of memory.get, which Paseo checks
     */
    async entry(id) {
      const { state, version, value } = await ask(['panel', 'show', id, '--json'], await folders());
      if (state === 'tooOld') return { state, version };
      if (state === 'missing' || state === 'noFolder') return { state };
      if (value?.state === 'gone') return { state: 'gone' };
      if (value?.state !== 'shown' || typeof value.text !== 'string') return { state: 'unreadable' };
      return {
        state: 'shown',
        type: value.content_type === 'knowledge' ? 'knowledge' : 'memory',
        project: typeof value.project === 'string' ? plain(value.project) : null,
        text: drawable(value.text),
      };
    },
  };
}

// A folder from the settings; empty when it is not one this machine can mean.
export function folderOf(value, home) {
  const text = value.trim();
  const folder = home && /^~(?=$|[\\/])/.test(text) ? path.join(home, text.slice(1)) : text;
  return path.isAbsolute(folder) ? folder : '';
}

const shortened = (folder, home) => (folder && home && folder.startsWith(home + path.sep)
  ? `~${folder.slice(home.length)}`
  : folder);

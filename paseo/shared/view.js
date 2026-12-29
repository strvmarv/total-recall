// What the panel draws, from what the daemon side answered. Pure.
//
// Paseo evaluates the client bundle from source, on phones with Hermes. The parts of ./panel/ that hold a regular
// expression with \p{...} are therefore used on the daemon side alone, and nothing imported here may reach them.

import { TOKEN_WINDOWS, agoText, attentionOf, formatCount, syncAgeText } from './panel/logic.js';
import { isFallbackStore, plain } from './panel/now-logic.js';

const NOT_FOUND = 'total-recall was not found on this host';
const NO_FOLDER = 'the data folder is not known on this host';
const UNREAD = 'could not read the memories';

/**
 * The Overview. What is not known is null or left out, never 0.
 * @param {{ store: any, session: any, now: number }} options `store` is null while it is first read, `session` without an agent
 */
export function overviewModel({ store, session, now }) {
  const status = store?.engine === 'ready' ? store.status : null;
  return {
    statusLine: statusLineOf(store, status, session, now),
    checked: status ? agoText(store.at, now) : null,
    attention: attentionOf({ engine: store?.engine, status, server: session?.server ?? null, now, isStalled: false }).map(conditionOf),
    session: session ? { ...session.counts, since: session.since } : null,
    memory: memoryOf(status),
    foot: [store?.path, store?.version ? `engine ${store.version}` : null].filter(Boolean),
  };
}

function statusLineOf(store, status, session, now) {
  if (!store) return 'checking';
  if (store.engine === 'missing') return NOT_FOUND;
  if (store.engine === 'noFolder') return NO_FOLDER;
  if (store.engine === 'tooOld') return `total-recall ${store.version} is too old for this panel; update it`;
  if (!status) return 'status unavailable';
  const storage = session?.server?.storage ?? status.storage;
  return ['ready', storage && plain(storage), syncText(status.sync, now)].filter(Boolean).join(' · ');
}

function syncText(sync, now) {
  if (!sync?.joined) return null;
  if (sync.lastError) return 'last try failed';
  return sync.lastSuccess === null ? 'not synced yet' : `synced ${syncAgeText(sync.lastSuccess, now)}`;
}

// The shared rows are terminal lines: a mark, the text and perhaps an indented second line.
function conditionOf([line, detail]) {
  const text = line.slice(2);
  if (line.startsWith('↑')) return { text, detail: 'update total-recall' };
  return { text, detail: detail?.trim() ?? null };
}

function memoryOf(status) {
  const { memory, pins, tokens } = status ?? {};
  if (!memory && !pins && !tokens) return null;
  const figure = (count) => (count === null ? '—' : formatCount(count));
  return {
    tiers: memory ? `${memory.hot} hot · ${memory.warm} warm · ${memory.cold} cold` : null,
    pins: pins ? `${pins.count} ${pins.count === 1 ? 'pin' : 'pins'}` : null,
    tokens: tokens
      ? TOKEN_WINDOWS.map(([name, label]) => ({ label, text: `${figure(tokens[name].in)} in · ${figure(tokens[name].out)} out` }))
      : [],
  };
}

/** What stands in place of the pinned rows, or null when there are rows to draw or nothing is known yet. */
export function pinsNotice(answer, storage) {
  if (isFallbackStore(storage)) return 'the pinned list is not available on a fallback store';
  switch (answer?.state) {
    case undefined: return null;
    case 'ready': return answer.rows.length === 0 ? 'nothing pinned' : null;
    case 'missing': return NOT_FOUND;
    case 'noFolder': return NO_FOLDER;
    case 'tooOld': return tooOldFor(answer);
    case 'unavailable': return storage === 'postgres' ? 'not available for this storage' : UNREAD;
    default: return UNREAD;
  }
}

/** What stands in place of an entry's text, or null when there is text. */
export function entryNotice(answer) {
  switch (answer.state) {
    case 'shown': return null;
    case 'gone': return 'no longer in the store';
    case 'missing': return NOT_FOUND;
    case 'noFolder': return NO_FOLDER;
    case 'tooOld': return tooOldFor(answer);
    default: return UNREAD;
  }
}

function tooOldFor({ version }) {
  return `${['total-recall', version].filter(Boolean).join(' ')} is too old to list memories; update it`;
}

/**
 * The agent the panel follows: the focused one, else the last one while it is listed, else the most recently active.
 * @param {{ focusedAgentId: string | null, lastAgentId: string | null, agentIds: readonly string[] }} options `agentIds` newest first
 * @returns {string | null}
 */
export function agentToShow({ focusedAgentId, lastAgentId, agentIds }) {
  if (focusedAgentId) return focusedAgentId;
  if (lastAgentId && agentIds.includes(lastAgentId)) return lastAgentId;
  return agentIds[0] ?? null;
}

/** Whether Paseo refused the call because the person is not the host's owner. The text is all an older app passes on. */
export function isDenied(error) {
  return error?.code === 'access_denied' || error?.code === 'permission_denied' || /\bnot authorized\b/.test(error?.message ?? '');
}

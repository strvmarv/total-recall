// What the panel draws, from what the daemon side answered. Pure.
//
// Paseo evaluates the client bundle from source, on phones with Hermes. The parts of ./panel/ that hold a regular
// expression with \p{...} are therefore used on the daemon side alone, and nothing imported here may reach them.

import { TOKEN_WINDOWS, agoText, attentionOf, formatCount, syncAgeText } from './panel/logic.js';
import { isFallbackStore, plain } from './panel/now-logic.js';

const NOT_FOUND = 'total-recall was not found on this machine';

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
    case 'tooOld': return `total-recall ${answer.version} is too old to list memories; update it`;
    case 'unavailable': return storage === 'postgres' ? 'not available for this storage' : 'could not read the memories';
    default: return 'could not read the memories';
  }
}

/**
 * The agent the panel follows: the focused one, else the last one while it is listed, else the most recently active.
 * @param {{ focusedAgentId: string | null, lastAgentId: string | null, agents: readonly { id: string, background: boolean, lastActivityAt: string }[] }} options
 * @returns {string | null}
 */
export function agentToShow({ focusedAgentId, lastAgentId, agents }) {
  if (focusedAgentId) return focusedAgentId;
  if (agents.some((one) => one.id === lastAgentId)) return lastAgentId;
  const [latest] = agents
    .filter((one) => !one.background)
    .sort((a, b) => Date.parse(b.lastActivityAt) - Date.parse(a.lastActivityAt));
  return latest?.id ?? null;
}

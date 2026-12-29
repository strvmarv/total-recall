// What an agent's timeline says of total-recall: the Claude Code panel's own rules, over Paseo's items. Pure.

import { TOOL_PREFIXES, countAfter, sessionServer } from '../shared/panel/logic.js';
import { EMPTY_NOW, changesPins, recordCall } from '../shared/panel/now-logic.js';

const PREFIX = 'mcp__total-recall__';
const FINAL = new Set(['completed', 'failed', 'canceled']);

/** @typedef {{ calls: Set<string>, counts: any, now: any, server: any, pinsRevision: number }} Fold */

/** The name the shared rules know a call by, or null when it is not total-recall's. */
export function toolNameOf(item) {
  if (item?.type !== 'tool_call') return null;
  if (item.mcp) {
    const server = String(item.mcp.server).replaceAll('-', '_');
    return server === 'total_recall' || server.endsWith('_total_recall') ? `${PREFIX}${item.mcp.tool}` : null;
  }
  const prefix = TOOL_PREFIXES.find((one) => item.name?.startsWith(one));
  return prefix === undefined ? null : `${PREFIX}${item.name.slice(prefix.length)}`;
}

/** The text a tool answered; undefined when there is none. Harnesses give it as text, as MCP blocks or parsed. */
export function answerTextOf(detail) {
  const output = detail?.output?.output ?? detail?.output;
  if (typeof output === 'string') return output;
  if (typeof output !== 'object' || output === null) return undefined;
  const blocks = Array.isArray(output) ? output : output.content;
  const texts = Array.isArray(blocks) ? blocks.filter((one) => one?.type === 'text' && typeof one.text === 'string') : [];
  return texts.length > 0 ? texts.map((one) => one.text).join('') : JSON.stringify(output);
}

/** @returns {Fold} */
export function emptyFold() {
  return { calls: new Set(), counts: countAfter(null, '', undefined, {}), now: EMPTY_NOW, server: null, pinsRevision: 0 };
}

/**
 * The fold after a timeline item; `fold` itself when the item changed nothing. A call is taken once, when it has ended.
 * @param {Fold} fold
 * @returns {Fold}
 */
export function foldItem(fold, item) {
  const tool = toolNameOf(item);
  if (tool === null || !FINAL.has(item.status) || fold.calls.has(item.callId)) return fold;
  const input = item.detail?.input;
  const ran = { isError: item.status !== 'completed', text: answerTextOf(item.detail) };
  return {
    calls: new Set(fold.calls).add(item.callId),
    counts: countAfter(fold.counts, tool, input, ran),
    now: recordCall(fold.now, tool, input, ran),
    server: sessionServer(tool, ran, false) ?? fold.server,
    pinsRevision: fold.pinsRevision + (changesPins(tool, input, ran) ? 1 : 0),
  };
}

/** What the panel is sent. */
export function viewOf({ counts, now, server, pinsRevision }, { since, turnEnds }) {
  const listOf = ({ rows, older }) => ({ rows, older: older.length });
  return { counts, recalled: listOf(now.recalled), stored: listOf(now.stored), server, since, turnEnds, pinsRevision };
}

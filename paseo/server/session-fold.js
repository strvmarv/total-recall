// What an agent's timeline says of total-recall: the Claude Code panel's own rules, over Paseo's items. Pure.

import { TOOL_PREFIXES, countAfter, isTaskTool, sessionServer, tasksAfter } from '../shared/panel/logic.js';
import { EMPTY_NOW, changesPins, recordCall } from '../shared/panel/now-logic.js';

const PREFIX = 'mcp__total-recall__';
const FINAL = new Set(['completed', 'failed', 'canceled']);

/** @typedef {{ id: string, subject: string, status: 'pending' | 'in_progress' | 'completed' }} Task */
/**
 * `tasks` is what the task tool calls made, `todo` the latest `todo` item, which wins over them.
 * @typedef {{ calls: Set<string>, counts: any, now: any, server: any, pinsRevision: number, tasks: Task[], todo: Task[] | null }} Fold
 */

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
  return { calls: new Set(), counts: countAfter(null, '', undefined, {}), now: EMPTY_NOW, server: null, pinsRevision: 0, tasks: [], todo: null };
}

const todoOf = (items) => (Array.isArray(items) ? items : []).map((one, index) => ({
  id: one.id ?? `todo-${index + 1}`,
  subject: String(one.text ?? ''),
  status: one.status ?? (one.completed ? 'completed' : 'pending'),
}));

/** A tool's own answer object, for the rules that read more than its text. */
const resultOf = (detail) => {
  const output = detail?.output?.output ?? detail?.output;
  return typeof output === 'object' && output !== null ? output : undefined;
};

/**
 * The fold after a timeline item; `fold` itself when the item changed nothing. A call is taken once, when it has ended.
 * @param {Fold} fold
 * @returns {Fold}
 */
export function foldItem(fold, item) {
  if (item?.type === 'todo') {
    const todo = todoOf(item.items);
    // an emptied list is none: what task calls made before it is gone with it, and later calls show
    return Array.isArray(item.items) && todo.length === 0 ? { ...fold, todo: null, tasks: [] } : { ...fold, todo };
  }
  const own = toolNameOf(item);
  // Claude Code's own task tools are no MCP calls, and count for the tasks alone.
  const tool = own ?? (item?.type === 'tool_call' && !item.mcp && isTaskTool(item.name) ? item.name : null);
  if (tool === null || !FINAL.has(item.status) || fold.calls.has(item.callId)) return fold;
  const input = item.detail?.input;
  const ran = { isError: item.status !== 'completed', text: answerTextOf(item.detail), result: resultOf(item.detail) };
  const calls = new Set(fold.calls).add(item.callId);
  const tasks = isTaskTool(tool) ? tasksAfter(fold.tasks, { tool, input, ran, isSubagent: false }) : fold.tasks;
  if (own === null) return { ...fold, calls, tasks };
  return {
    ...fold,
    calls,
    tasks,
    counts: countAfter(fold.counts, tool, input, ran),
    now: recordCall(fold.now, tool, input, ran),
    server: sessionServer(tool, ran, false) ?? fold.server,
    pinsRevision: fold.pinsRevision + (changesPins(tool, input, ran) ? 1 : 0),
  };
}

/** What the panel is sent. */
export function viewOf({ counts, now, server, pinsRevision, tasks, todo }, { since, turnEnds }) {
  const listOf = ({ rows, older }) => ({ rows, older: older.length });
  return {
    counts, recalled: listOf(now.recalled), stored: listOf(now.stored), server, since, turnEnds, pinsRevision,
    tasks: todo ?? tasks,
  };
}

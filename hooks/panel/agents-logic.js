// hooks/panel/agents-logic.js — the pure rules of the RUNNING section: no I/O, no mod API.
// The record is the panel's own list of the agents it has seen; it outlives the engine's list.

import { isObject, plainTitle, cutToWidth } from './logic.js';

const BUSY = new Set(['pending', 'running', 'waiting']);
const WORDS = { completed: 'done', killed: 'stopped' };
const FINAL = new Set(['done', 'failed', 'stopped']);
const OUTCOMES = { answer: 'done', aborted: 'stopped', refusal: 'failed', error: 'failed' };
const PERSON_ORIGINS = new Set(['composer', 'sdk', 'bridge']);
const AGENT_TASKS = new Set(['subagent', 'teammate']);
const ROWS_SHOWN = 8;
// The drawn row is cut to the pane; this only keeps a model-written text from filling the tree.
const DESCRIPTION_WIDTH = 200;
const FOOTNOTE = "* as of the last turn's end";

const isAgentBusy = (one) => BUSY.has(one.status);
const isLive = (one) => isAgentBusy(one) || one.status === 'idle';
const isEnded = (one) => !isLive(one);
const stringOf = (value) => (typeof value === 'string' ? value : '');

export const isBusy = (record) => record.some(isAgentBusy);
export const isIdle = (record) => record.some((one) => one.status === 'idle');
export const isPersonPrompt = (originKind) => PERSON_ORIGINS.has(originKind);

const listedAgent = (before, { id, parentId, description, type, status, startTime }) => {
  const agent = {
    id,
    parentId: parentId ?? null,
    description: stringOf(description),
    type: stringOf(type),
    status: Object.hasOwn(WORDS, status) ? WORDS[status] : status,
    startedAt: Number.isFinite(startTime) ? startTime : before?.startedAt ?? 0,
    isHidden: before?.isHidden ?? false,
    endedAs: before?.endedAs ?? null,
    // Whether the status was worked out from the agent's absence, not read from the list.
    isInferred: false,
  };
  if (isLive(agent)) agent.isHidden = false;
  if (isAgentBusy(agent)) agent.endedAs = null;

  return agent;
};

// A final status the list gave stands; otherwise the last turn end says how the agent finished.
const goneAgent = (one) => (FINAL.has(one.status) && !one.isInferred
  ? one
  : { ...one, status: one.endedAs ?? 'ended', isInferred: true });

/** The record after a read of the agent list. A hidden agent the list no longer holds is dropped. */
export function recordAgents(record, listed) {
  const unread = new Map(listed.map((one) => [one.id, one]));
  const kept = record.flatMap((one) => {
    const now = unread.get(one.id);
    if (now === undefined) return one.isHidden ? [] : [goneAgent(one)];
    unread.delete(one.id);

    return [listedAgent(one, now)];
  });

  return [...kept, ...[...unread.values()].map((one) => listedAgent(undefined, one))];
}

/** The record after an agent's turn ended for `reason`. A read may already have missed the agent. */
export function recordTurnEnd(record, agentId, reason) {
  if (!Object.hasOwn(OUTCOMES, reason)) return record;
  const endedAs = OUTCOMES[reason];

  return record.map((one) => (one.id === agentId
    ? { ...one, endedAs, status: one.isInferred ? endedAs : one.status }
    : one));
}

export const hideEnded = (record) => record.map((one) => (isEnded(one) ? { ...one, isHidden: true } : one));

/**
 * The background tasks of a hook's `background_tasks`, less the agents'; null without the field.
 * They carry no start time, so one is stamped `now` when first seen and kept from `before` after that.
 */
export function backgroundOf(tasks, before = [], now = 0) {
  if (!Array.isArray(tasks)) return null;
  const seen = new Map(before.map((one) => [one.id, one.startedAt]));

  return tasks
    .filter((one) => isObject(one) && !AGENT_TASKS.has(one.type))
    .map(({ id, type, description, status }) => ({
      id: stringOf(id),
      type: stringOf(type),
      description: stringOf(description),
      status: stringOf(status),
      startedAt: seen.get(stringOf(id)) ?? now,
    }));
}

// A theme colour for the status word, or null for one drawn dim.
const colorOf = (status) => {
  if (BUSY.has(status)) return 'claude';
  if (status === 'done' || status === 'completed') return 'success';

  return status === 'failed' ? 'error' : null;
};

// A row in parts, so that the status alone is coloured. The description comes last, so cutting a long
// row cuts nothing else.
const rowOf = (indent, status, mark, type, description) => ({
  indent,
  status: `${plainTitle(status)}${mark}`,
  color: colorOf(status),
  rest: [plainTitle(type), cutToWidth(plainTitle(description), DESCRIPTION_WIDTH)]
    .filter((part) => part !== '').map((part) => ` ${part}`).join(''),
});

// Busy first, then the newest; of equal age, the one seen later.
const byRank = (a, b) => Number(b.isHot) - Number(a.isHot) || b.startedAt - a.startedAt || b.seen - a.seen;

// The rows of the agents, as a tree, and of the background tasks, sorted. A node is hot when it or a
// descendant is busy. A parent that is not among the agents, or a cycle, puts one at the top.
function sortedRows(agents, background) {
  const byId = new Map(agents.map((one) => [one.id, one]));
  const isCyclic = (start) => {
    const seen = new Set();
    for (let one = byId.get(start.parentId); one !== undefined && !seen.has(one); one = byId.get(one.parentId)) {
      if (one === start) return true;
      seen.add(one);
    }

    return false;
  };
  const children = new Map();
  agents.forEach((one, seen) => {
    const parent = byId.has(one.parentId) && !isCyclic(one) ? one.parentId : null;
    children.set(parent, [...(children.get(parent) ?? []), { one, seen }]);
  });
  const nodesUnder = (parent, depth) => (children.get(parent) ?? []).map(({ one, seen }) => {
    const under = nodesUnder(one.id, depth + 1);

    return {
      row: rowOf('  '.repeat(depth), one.status, '', one.type, one.description),
      isHot: isAgentBusy(one) || under.some((node) => node.isHot),
      startedAt: one.startedAt,
      seen,
      under,
    };
  });
  const tasks = background.map((one, seen) => ({
    row: rowOf('', one.status, '*', one.type, one.description),
    isHot: isAgentBusy(one),
    startedAt: one.startedAt,
    seen,
    under: [],
  }));
  const flatten = (nodes) => [...nodes].sort(byRank).flatMap((node) => [node, ...flatten(node.under)]);

  return flatten([...nodesUnder(null, 0), ...tasks]);
}

/** The RUNNING section's rows and heading note, or null with nothing to list. */
export function runningOf(record, background) {
  const shown = record.filter((one) => !one.isHidden);
  const total = shown.length + background.length;
  if (total === 0) return null;

  // Under the cap the hot rows are kept first; the rest fill what is left, from the top.
  const rows = sortedRows(shown, background);
  const picked = new Set([...rows.filter((row) => row.isHot), ...rows.filter((row) => !row.isHot)].slice(0, ROWS_SHOWN));

  const busy = shown.filter(isAgentBusy).length + background.length;
  const mark = background.length > 0 ? '*' : '';

  return {
    rows: [
      ...rows.filter((node) => picked.has(node)).map((node) => node.row),
      ...(total > picked.size ? [`+${total - picked.size} more`] : []),
      // The note carries the mark exactly when there is a background task, listed or cut by the cap.
      ...(mark ? [FOOTNOTE] : []),
    ],
    note: busy > 0 ? `${busy} running${mark}` : null,
  };
}

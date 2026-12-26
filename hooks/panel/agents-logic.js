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

const listedAgent = (before, { id, parentId, description, type, status }) => {
  const agent = {
    id,
    parentId: parentId ?? null,
    description: stringOf(description),
    type: stringOf(type),
    status: Object.hasOwn(WORDS, status) ? WORDS[status] : status,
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

/** The background tasks of a hook's `background_tasks`, less the agents'; null without the field. */
export function backgroundOf(tasks) {
  if (!Array.isArray(tasks)) return null;

  return tasks
    .filter((one) => isObject(one) && !AGENT_TASKS.has(one.type))
    .map(({ type, description, status }) => ({
      type: stringOf(type),
      description: stringOf(description),
      status: stringOf(status),
    }));
}

// The description comes last, so cutting a long row cuts nothing else.
const rowText = (status, type, description) => [status, plainTitle(type), cutToWidth(plainTitle(description), DESCRIPTION_WIDTH)]
  .filter((part) => part !== '').join(' ');

// The rows of `agents` as a tree. A parent that is not among them, or a cycle, puts one at the top.
function treeRows(agents) {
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
  for (const one of agents) {
    const parent = byId.has(one.parentId) && !isCyclic(one) ? one.parentId : null;
    children.set(parent, [...(children.get(parent) ?? []), one]);
  }
  const rowsUnder = (parent, depth) => (children.get(parent) ?? []).flatMap((one) => [
    `${'  '.repeat(depth)}${rowText(one.status, one.type, one.description)}`,
    ...rowsUnder(one.id, depth + 1),
  ]);

  return rowsUnder(null, 0);
}

/** The RUNNING section's rows and heading note, or null with nothing to list. */
export function runningOf(record, background) {
  const shown = record.filter((one) => !one.isHidden);
  const total = shown.length + background.length;
  if (total === 0) return null;

  // Under the cap: live agents, then background tasks, then ended agents.
  const live = shown.filter(isLive).slice(0, ROWS_SHOWN);
  const tasks = background.slice(0, ROWS_SHOWN - live.length);
  // Of the ended agents the newest, last in the record, are kept.
  const free = ROWS_SHOWN - live.length - tasks.length;
  const ended = free > 0 ? shown.filter(isEnded).slice(-free) : [];
  const picked = new Set([...live, ...ended]);

  const busy = shown.filter(isAgentBusy).length + background.length;
  const mark = background.length > 0 ? '*' : '';
  const listed = live.length + tasks.length + ended.length;

  return {
    rows: [
      ...treeRows(shown.filter((one) => picked.has(one))),
      ...tasks.map((one) => rowText(`${plainTitle(one.status)}*`, one.type, one.description)),
      ...(total > listed ? [`+${total - listed} more`] : []),
      // The note carries the mark exactly when there is a background task, listed or cut by the cap.
      ...(mark ? [FOOTNOTE] : []),
    ],
    note: busy > 0 ? `${busy} running${mark}` : null,
  };
}

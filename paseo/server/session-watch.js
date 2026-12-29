// Follows one agent's timeline: its history, then what happens live, folded into what the panel shows.

import { emptyFold, foldItem, viewOf } from './session-fold.js';

const RESTARTS_MAX = 3;
const TURN_ENDS = new Set(['turn_completed', 'turn_failed', 'turn_canceled']);
// After each of these the rows read before may not be the conversation's any more.
const RESETS = new Set(['replacement', 'rewind', 'subscription_restored']);

/**
 * Pushes `{ type: 'session', session }` when something changed, and `{ type: 'unavailable' }` once when the timeline
 * cannot be followed. Returns the function that ends it, as the abort of `signal` does.
 * @param {{ timeline: any, push: (event: any) => void, signal: AbortSignal, maxEntries?: number, pageSize?: number, delayMs?: number }} options
 * @returns {() => void}
 */
export function watchSession({ timeline, push, signal, maxEntries = 2000, pageSize = 200, delayMs = 250 }) {
  let generation = 0;
  let fold = emptyFold();
  let since = null;
  let turnEnds = 0;
  let held = []; // live items that came while the history is read; null once it has been
  let timer = null;
  let isOver = false;
  let unsubscribe = null;

  const stop = () => {
    if (isOver) return;
    isOver = true;
    clearTimeout(timer);
    signal.removeEventListener('abort', stop);
    unsubscribe?.();
  };
  const giveUp = () => {
    if (isOver) return;
    stop();
    push({ type: 'unavailable' });
  };
  const send = () => {
    clearTimeout(timer);
    timer = null;
    push({ type: 'session', session: viewOf(fold, { since, turnEnds }) });
  };
  const sendSoon = () => {
    if (held === null) timer ??= setTimeout(send, delayMs);
  };

  // The history's items, oldest first, or null when it changed while it was read.
  const readHistory = async (isCurrent) => {
    let entries = [];
    const retired = [];
    let page = null;
    do {
      const next = await timeline.refetch({
        ...(page ? { direction: 'before', cursor: page.startCursor } : { direction: 'tail' }),
        limit: Math.min(pageSize, maxEntries - entries.length),
        projection: 'projected',
      });
      if (!isCurrent()) return null;
      if (next.reset || next.staleCursor || next.gap || next.error || (page && next.epoch !== page.epoch)) return null;
      page = next;
      entries = [...page.entries, ...entries];
      retired.push(...(page.retirements ?? []));
    } while (page.hasOlder && page.startCursor && page.entries.length > 0 && entries.length < maxEntries);
    const isRetired = ({ seqStart }) => retired.some((one) => seqStart >= one.retireFromSeq && seqStart < one.seq);
    return {
      items: entries.filter((one) => !isRetired(one)).map((one) => one.item),
      since: page.hasOlder && entries.length > 0 ? Date.parse(entries[0].timestamp) : null,
    };
  };

  const start = async () => {
    const mine = generation += 1;
    const isCurrent = () => !isOver && mine === generation;
    clearTimeout(timer);
    timer = null;
    held = [];
    try {
      for (let restarts = 0; restarts <= RESTARTS_MAX; restarts++) {
        const history = await readHistory(isCurrent);
        if (!isCurrent()) return;
        if (history === null) continue;
        fold = [...history.items, ...held].reduce(foldItem, emptyFold());
        since = history.since;
        held = null;
        send();
        return;
      }
      giveUp();
    } catch {
      if (isCurrent()) giveUp();
    }
  };

  const onEvent = ({ event }) => {
    if (isOver) return;
    if (event.type === 'timeline') {
      if (held !== null) {
        held.push(event.item);
        return;
      }
      const next = foldItem(fold, event.item);
      if (next === fold) return;
      fold = next;
      sendSoon();
    } else if (TURN_ENDS.has(event.type)) {
      turnEnds += 1;
      sendSoon();
    } else if (RESETS.has(event.type)) {
      void start();
    } else if (event.type === 'error') {
      giveUp();
    }
  };

  if (signal.aborted) {
    isOver = true;
    return stop;
  }
  signal.addEventListener('abort', stop);
  const subscription = timeline.subscribe(onEvent);
  unsubscribe = subscription;
  subscription.ready.then(() => {
    if (!isOver && generation === 0) void start(); // a reset may have started it already
  }, giveUp);
  return stop;
}

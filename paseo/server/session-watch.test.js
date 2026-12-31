import test from 'node:test';
import assert from 'node:assert/strict';
import { watchSession } from './session-watch.js';

const search = (n, status = 'completed') => ({
  type: 'tool_call', callId: `c${n}`, name: 'memory_search', status, mcp: { server: 'total-recall', tool: 'memory_search' },
  detail: { type: 'unknown', input: {}, output: { results: [{ content_type: 'memory', entry: { id: `m${n}`, content: 'text' } }] } },
});
const entry = (seq, item = search(seq)) => ({ seqStart: seq, seqEnd: seq, timestamp: new Date(seq * 1000).toISOString(), item });
const live = (item) => ({ event: { type: 'timeline', item } });
const settle = async () => { for (let i = 0; i < 20; i++) await new Promise(setImmediate); };

// An agent's timeline over `rows`, oldest first. `page` may change a page; `gate` holds a read until it resolves.
function fakeTimeline(rows = []) {
  const timeline = {
    rows, reads: [], epoch: 'e1', gate: null, isReleased: false, emit: null, ready: Promise.resolve(), page: (one) => one,
    subscribe(handler) {
      timeline.emit = (event) => { if (!timeline.isReleased) handler(event); };
      return Object.assign(() => { timeline.isReleased = true; }, { ready: timeline.ready });
    },
    async refetch(options) {
      timeline.reads.push(options);
      const all = timeline.rows.filter((one) => options.direction === 'tail' || one.seqStart < options.cursor.seq);
      const entries = all.slice(-options.limit);
      const page = timeline.page({
        epoch: timeline.epoch, reset: false, staleCursor: false, gap: false, error: null, entries,
        hasOlder: all.length > entries.length,
        startCursor: entries.length > 0 ? { epoch: timeline.epoch, seq: entries[0].seqStart } : null,
      });
      await timeline.gate;
      return page;
    },
  };
  return timeline;
}

function watch(t, timeline, options = {}) {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const abort = new AbortController();
  const pushed = [];
  const stop = watchSession({ timeline, push: (event) => pushed.push(event), signal: abort.signal, ...options });
  return { pushed, abort, stop, last: () => pushed.at(-1)?.session };
}
const tick = async (t) => { await settle(); t.mock.timers.tick(250); await settle(); };

test('history first, then live, an overlap counted once', async (t) => {
  const timeline = fakeTimeline([entry(1), entry(2, { type: 'user_message', text: 'hi' })]);
  let open;
  timeline.gate = new Promise((resolve) => { open = resolve; });
  const { pushed, last } = watch(t, timeline);
  await settle();
  timeline.emit(live(search(1)));
  timeline.emit(live(search(3)));
  await tick(t);
  assert.equal(pushed.length, 0);

  open();
  await settle();
  assert.equal(pushed.length, 1);
  assert.equal(pushed[0].type, 'session');
  assert.equal(last().counts.searches, 2);
  assert.deepEqual(last().recalled.rows.map((row) => row.id), ['m3', 'm1']);
  assert.equal(last().since, null);

  timeline.emit(live(search(4, 'running')));
  await tick(t);
  assert.equal(pushed.length, 1);
  timeline.emit(live(search(4)));
  await tick(t);
  assert.equal(last().counts.searches, 3);
});

test('pages are read backwards and folded oldest first', async (t) => {
  const timeline = fakeTimeline([1, 2, 3, 4, 5].map((n) => entry(n)));
  const { last } = watch(t, timeline, { pageSize: 2 });
  await settle();
  assert.deepEqual(last().recalled.rows.map((row) => row.id), ['m5', 'm4', 'm3', 'm2', 'm1']);
  assert.equal(last().since, null);
  assert.deepEqual(timeline.reads, [
    { direction: 'tail', limit: 2, projection: 'projected' },
    { direction: 'before', cursor: { epoch: 'e1', seq: 4 }, limit: 2, projection: 'projected' },
    { direction: 'before', cursor: { epoch: 'e1', seq: 2 }, limit: 2, projection: 'projected' },
  ]);
});

test('a longer history is cut, and the time it was read back to is told', async (t) => {
  const timeline = fakeTimeline(Array.from({ length: 2001 }, (_, i) => entry(i + 1)));
  const { last } = watch(t, timeline);
  await settle();
  assert.equal(last().counts.searches, 2000);
  assert.equal(last().since, 2000);
  assert.equal(timeline.reads.length, 10);
});

test('rows a page says were taken back are left out', async (t) => {
  const timeline = fakeTimeline([1, 2, 3, 5].map((n) => entry(n)));
  timeline.page = (one) => (one.entries.at(-1)?.seqStart === 5 ? { ...one, retirements: [{ seq: 4, retireFromSeq: 2 }] } : one);
  const { last } = watch(t, timeline, { pageSize: 2 });
  await settle();
  assert.deepEqual(last().recalled.rows.map((row) => row.id), ['m5', 'm1']);
});

for (const type of ['rewind', 'replacement', 'subscription_restored']) {
  test(`${type} reads the history again, and drops a read still out`, async (t) => {
    const timeline = fakeTimeline([entry(1), entry(2)]);
    let open;
    timeline.gate = new Promise((resolve) => { open = resolve; });
    const { pushed, last } = watch(t, timeline);
    await settle();
    timeline.emit(live(search(3)));
    timeline.rows = [entry(1)];
    timeline.epoch = 'e2';
    timeline.emit({ event: { type } });
    open();
    await tick(t);
    assert.equal(pushed.length, 1);
    assert.equal(last().counts.searches, 1);

    timeline.rows = [];
    timeline.emit({ event: { type } });
    await tick(t);
    assert.equal(last().counts.searches, 0);
  });
}

test('a burst is one push, and a turn end alone is one', async (t) => {
  const timeline = fakeTimeline();
  const { pushed, last } = watch(t, timeline);
  await settle();
  for (let n = 1; n <= 5; n++) timeline.emit(live(search(n)));
  await tick(t);
  assert.equal(pushed.length, 2);
  assert.equal(last().counts.searches, 5);

  timeline.emit({ event: { type: 'turn_completed' } });
  await tick(t);
  assert.equal(pushed.length, 3);
  assert.equal(last().turnEnds, 1);

  timeline.emit({ event: { type: 'turn_started' } });
  await tick(t);
  assert.equal(pushed.length, 3);
});

test('nothing is pushed after an abort or a stop', async (t) => {
  const timeline = fakeTimeline([entry(1)]);
  let open;
  timeline.gate = new Promise((resolve) => { open = resolve; });
  const reading = watch(t, timeline);
  await settle();
  reading.abort.abort();
  open();
  await settle();
  assert.deepEqual(reading.pushed, []);
  assert.equal(timeline.isReleased, true);

  const other = fakeTimeline();
  const pushed = [];
  const stop = watchSession({ timeline: other, push: (event) => pushed.push(event), signal: new AbortController().signal });
  await settle();
  other.emit(live(search(1)));
  stop();
  await tick(t);
  assert.equal(pushed.length, 1);
  assert.equal(other.isReleased, true);
});

test('a page that is stale once is read again; one that always is ends the watch', async (t) => {
  for (const flaw of [{ reset: true }, { staleCursor: true }, { gap: true }, { error: 'no' }]) {
    const timeline = fakeTimeline([entry(1)]);
    timeline.page = (one) => (timeline.reads.length === 1 ? { ...one, ...flaw } : one);
    const once = [];
    watchSession({ timeline, push: (event) => once.push(event), signal: new AbortController().signal });
    await settle();
    assert.equal(once[0].session.counts.searches, 1);
  }
  const timeline = fakeTimeline([entry(1)]);
  timeline.page = (one) => ({ ...one, staleCursor: true });
  const { pushed } = watch(t, timeline);
  await settle();
  assert.deepEqual(pushed, [{ type: 'unavailable' }]);
  assert.equal(timeline.reads.length, 4);
  assert.equal(timeline.isReleased, true);
});

test('pages of two epochs are not mixed', async (t) => {
  const timeline = fakeTimeline([entry(1), entry(2)]);
  timeline.page = (one) => (timeline.reads.length === 2 ? { ...one, epoch: 'other' } : one);
  const { last } = watch(t, timeline, { pageSize: 1 });
  await settle();
  assert.equal(last().counts.searches, 2);
  assert.equal(timeline.reads.length, 4);
});

test('a refused subscription, a failed read and an error event end the watch once', async (t) => {
  const refused = fakeTimeline();
  refused.ready = Promise.reject(new Error('no'));
  const failing = fakeTimeline();
  failing.refetch = () => Promise.reject(new Error('no'));
  const broken = fakeTimeline();
  for (const timeline of [refused, failing, broken]) {
    const pushed = [];
    watchSession({ timeline, push: (event) => pushed.push(event), signal: new AbortController().signal });
    await settle();
    timeline.emit({ event: { type: 'error', error: 'no' } });
    timeline.emit({ event: { type: 'error', error: 'no' } });
    await settle();
    assert.equal(pushed.filter((one) => one.type === 'unavailable').length, 1);
    assert.equal(timeline.isReleased, true);
  }
});

const reads = (...answers) => {
  let n = 0;
  return async () => {
    const answer = answers[Math.min(n++, answers.length - 1)];
    if (answer instanceof Error) throw answer;
    return answer;
  };
};

test('the context is sent with the session once read', async (t) => {
  const { last } = watch(t, fakeTimeline([entry(1)]), { readContext: reads({ used: 10, max: 100 }) });
  await tick(t);
  assert.deepEqual(last().context, { used: 10, max: 100 });
});

test('a context that cannot be read leaves the session', async (t) => {
  const { pushed, last } = watch(t, fakeTimeline([entry(1)]), { readContext: reads(new Error('gone')) });
  await tick(t);
  assert.equal(pushed.at(-1).type, 'session');
  assert.equal(last().context, null);
});

test("a turn's end reads the context again", async (t) => {
  const timeline = fakeTimeline([entry(1)]);
  const { last } = watch(t, timeline, { readContext: reads({ used: 10, max: 100 }, { used: 30, max: 100 }) });
  await tick(t);
  timeline.emit({ event: { type: 'turn_completed' } });
  await tick(t);
  assert.deepEqual(last().context, { used: 30, max: 100 });
});

test('a context read that ends after the stop pushes nothing', async (t) => {
  let answer;
  const readContext = () => new Promise((resolve) => { answer = resolve; });
  const { pushed, stop } = watch(t, fakeTimeline([entry(1)]), { readContext });
  await tick(t);
  const before = pushed.length;
  stop();
  answer({ used: 1, max: 2 });
  await tick(t);
  assert.equal(pushed.length, before);
});

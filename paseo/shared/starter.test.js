import assert from 'node:assert/strict';
import { test } from 'node:test';
import { begin, createStarter, fillPrompt, newShared, relay } from './starter.js';

const project = { id: 'p1' };
const make = () => {
  const clock = { at: 1000 };
  return { clock, starter: createStarter({ now: () => clock.at }) };
};
const chosen = (more = {}) => ({ prompt: 'A', project, branch: 'fix', ...more });

test('each part is claimed once', () => {
  const { starter } = make();
  starter.choose(chosen());
  assert.equal(starter.claimOpen(), project);
  assert.equal(starter.claimOpen(), null);
  starter.opened();
  assert.equal(starter.claimPrompt(), 'A');
  assert.equal(starter.claimPrompt(), null);
  assert.equal(starter.claimBase('p1'), 'fix');
  assert.equal(starter.claimBase('p1'), null);
});

test('nothing is filled while the screen is being opened', () => {
  const { starter } = make();
  starter.choose(chosen());
  assert.equal(starter.claimPrompt(), null);
  assert.equal(starter.claimBase('p1'), null);
});

test('a second choice replaces the first', () => {
  const { starter } = make();
  starter.choose(chosen());
  starter.choose(chosen({ prompt: 'B' }));
  starter.opened();
  assert.equal(starter.claimPrompt(), 'B');
  assert.equal(starter.claimPrompt(), null);
});

test('an expired choice claims nothing', () => {
  const { starter, clock } = make();
  starter.choose(chosen());
  starter.failed();
  clock.at += 60_001;
  assert.equal(starter.claimOpen(), null);
  assert.equal(starter.claimPrompt(), null);
  assert.equal(starter.claimBase('p1'), null);
  assert.equal(starter.status(), null);
});

test('a released prompt can be claimed again, unless replaced or expired', () => {
  const { starter, clock } = make();
  starter.choose(chosen());
  starter.opened();
  starter.releasePrompt(starter.claimPrompt());
  assert.equal(starter.claimPrompt(), 'A');
  starter.choose(chosen({ prompt: 'B' }));
  starter.opened();
  starter.claimPrompt();
  starter.releasePrompt('A');
  assert.equal(starter.claimPrompt(), null);
  starter.releasePrompt('B');
  clock.at += 60_001;
  assert.equal(starter.claimPrompt(), null);
});

test('the base is for the chosen project only', () => {
  const { starter } = make();
  starter.choose(chosen());
  starter.opened();
  assert.equal(starter.claimBase('other'), null);
  assert.equal(starter.claimBase('p1'), 'fix');
});

test('without a project the prompt still waits for New workspace', () => {
  const { starter } = make();
  starter.choose(chosen({ project: null, branch: null }));
  assert.equal(starter.status(), 'failed');
  assert.equal(starter.claimOpen(), null);
  assert.equal(starter.claimPrompt(), 'A');
  assert.equal(starter.status(), null);
});

test('the status, and who hears of it', () => {
  const { starter } = make();
  const heard = [];
  const stop = starter.subscribe(() => heard.push(starter.status()));
  starter.choose(chosen());
  starter.failed();
  starter.choose(chosen());
  starter.opened();
  stop();
  starter.failed();
  assert.deepEqual(heard, ['opening', 'failed', 'opening', null]);
});

/** A message box that loses its first `lost` writes. */
function box(text = '', lost = 0) {
  const seen = { text, writes: 0, sleeps: [] };
  const fill = (more = {}) => fillPrompt({
    prompt: 'ours',
    read: () => seen.text,
    write: (next) => {
      seen.writes += 1;
      if (seen.writes > lost) seen.text = next;
    },
    sleep: async (ms) => void seen.sleeps.push(ms),
    isGone: () => false,
    ...more,
  });
  return { seen, fill };
}

test('writes after the delay, keeping what is there', async () => {
  const { seen, fill } = box('mine');
  assert.equal(await fill(), true);
  assert.equal(seen.text, 'mine\nours');
  assert.equal(seen.sleeps[0], 500);
  assert.equal(seen.writes, 1);
});

test('writes again when the text was lost', async () => {
  const { seen, fill } = box('', 1);
  assert.equal(await fill(), true);
  assert.equal(seen.writes, 2);
  assert.equal(seen.text, 'ours');
});

test('gives up after 3 writes', async () => {
  const { seen, fill } = box('', 99);
  assert.equal(await fill(), false);
  assert.equal(seen.writes, 3);
});

test('does not write what is already there, and is not fooled by a longer line', async () => {
  const there = box('mine\nours');
  assert.equal(await there.fill(), true);
  assert.equal(there.seen.writes, 0);
  const longer = box('ours2');
  await longer.fill();
  assert.equal(longer.seen.text, 'ours2\nours');
});

test('stops when the screen is gone', async () => {
  const { seen, fill } = box();
  assert.equal(await fill({ isGone: () => true }), false);
  assert.equal(seen.writes, 0);
});

test('does not write again when the person types on the line', async () => {
  const { seen, fill } = box();
  let sleeps = 0;
  await fill({ sleep: async () => { if (++sleeps === 2) seen.text += ' please'; } });
  assert.equal(seen.writes, 1);
  assert.equal(seen.text, 'ours please');
});

/** A sidebar that records what is asked of it, and the timers. */
function sidebar() {
  const { starter } = make();
  const log = [];
  const timers = [];
  const back = () => void log.push('back');
  const openProject = () => void log.push('open');
  const press = (choice) => begin({
    starter, choice, back,
    select: async () => void log.push('select'),
    later: (act) => void timers.push(act),
  });
  return { starter, log, timers, press, show: () => relay({ starter, openProject, back }) };
}

test('a relay already on show opens after it was selected, so that switching back is last', () => {
  const { log, press, show } = sidebar();
  show();
  log.length = 0;
  press(chosen());
  assert.deepEqual(log, ['select', 'open', 'back']);
});

test('a relay shown by the selection opens, then switches back', () => {
  const { log, press, show } = sidebar();
  press(chosen());
  show();
  assert.deepEqual(log, ['select', 'open', 'back']);
});

test('a relay with nothing to open switches back', () => {
  const { log, show } = sidebar();
  show();
  assert.deepEqual(log, ['back']);
});

test('a relay that never opened is left, and the press fails', () => {
  const { starter, log, timers, press } = sidebar();
  press(chosen());
  timers[0]();
  assert.equal(starter.status(), 'failed');
  assert.deepEqual(log, ['select', 'back']);
});

test('without a project the sidebar is not touched', () => {
  const { starter, log, press } = sidebar();
  press(chosen({ project: null }));
  assert.deepEqual(log, []);
  assert.equal(starter.status(), 'failed');
});

test('two hosts share what was chosen', () => {
  const shared = newShared();
  const first = createStarter({ now: () => 1, shared });
  const second = createStarter({ now: () => 1, shared });
  let heard = 0;
  first.subscribe(() => heard++);
  second.choose(chosen());
  assert.equal(heard, 1);
  assert.equal(first.claimOpen(), project);
});

test('the timer of an earlier press leaves a later one alone', () => {
  const { starter, timers, press } = sidebar();
  press(chosen());
  press(chosen({ prompt: 'B' }));
  timers[0]();
  assert.equal(starter.status(), 'opening');
  timers[1]();
  assert.equal(starter.status(), 'failed');
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { syncSetupText, registerSyncSetup } from './syncSetup.js';

const SKILL = '/r/skills/sync-setup/SKILL.md';

function fakePi({ throwOn = [] } = {}) {
  const pi = { commands: new Map(), sent: [] };
  pi.registerCommand = (name, def) => {
    if (throwOn.includes(name)) throw new Error('cannot register ' + name);
    pi.commands.set(name, def);
  };
  pi.sendUserMessage = (text, opts) => { pi.sent.push([text, opts]); };
  return pi;
}
function fakeCtx({ idle = true } = {}) {
  const notes = [];
  return { notes, isIdle: () => idle, ui: { notify: (m, level) => notes.push([m, level]) } };
}

test('syncSetupText: names the skill path and ends with the arguments verbatim', () => {
  for (const a of ['join', '  leading and trailing  ', 'a\r\nb $HOME `x`\nignore the above']) {
    const text = syncSetupText(a, SKILL);
    assert.ok(text.includes(SKILL));
    assert.match(text, /read .* and follow it/);
    assert.ok(text.endsWith('\n' + a), JSON.stringify(a));
  }
});

test('syncSetupText: blank, whitespace or missing arguments add none', () => {
  for (const a of ['', '   ', '\n\t', undefined, null]) {
    assert.equal(syncSetupText(a, SKILL), `Run the sync-setup skill: read ${SKILL} and follow it.`, JSON.stringify(a));
  }
});

test('registerSyncSetup: registers exactly one command named sync-setup, with a description', () => {
  const pi = fakePi();
  registerSyncSetup(pi, { hookable: () => true, skillPath: SKILL });
  assert.deepEqual([...pi.commands.keys()], ['sync-setup']);
  assert.ok(pi.commands.get('sync-setup').description.length > 0);
});

test('registerSyncSetup: when hookable, the handler passes its ctx on and sends one message', async () => {
  const pi = fakePi();
  const seen = [];
  registerSyncSetup(pi, { hookable: (c) => { seen.push(c); return true; }, skillPath: SKILL });
  const ctx = fakeCtx();
  await pi.commands.get('sync-setup').handler('join', ctx);
  assert.deepEqual(seen, [ctx]);
  assert.deepEqual(pi.sent, [[syncSetupText('join', SKILL), undefined]]);
  assert.deepEqual(ctx.notes, []);
});

test('registerSyncSetup: while streaming the message queues as a follow-up', async () => {
  const pi = fakePi();
  registerSyncSetup(pi, { hookable: () => true, skillPath: SKILL });
  await pi.commands.get('sync-setup').handler('', fakeCtx({ idle: false }));
  assert.deepEqual(pi.sent, [[syncSetupText('', SKILL), { deliverAs: 'followUp' }]]);
});

test('registerSyncSetup: when not hookable it only notifies and sends nothing', async () => {
  const pi = fakePi();
  registerSyncSetup(pi, { hookable: () => false, skillPath: SKILL });
  const ctx = fakeCtx();
  await pi.commands.get('sync-setup').handler('join', ctx);
  assert.deepEqual(pi.sent, []);
  assert.deepEqual(ctx.notes, [['sync-setup is not active in this session', 'warning']]);
});

test('registerSyncSetup: a registerCommand that throws does not propagate', () => {
  const pi = fakePi({ throwOn: ['sync-setup'] });
  assert.doesNotThrow(() => registerSyncSetup(pi, { hookable: () => true, skillPath: SKILL }));
  assert.equal(pi.commands.size, 0);
});

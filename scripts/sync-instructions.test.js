// The startup instructions of every host say how to report git sync and what waits for the person (#186).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const read = (file) => fs.readFileSync(path.join(root, file), 'utf8');

const HOOK = '.kiro/hooks/total-recall-session-start.json';
const files = [
  'skills/commands/SKILL.md',
  'skills/using-total-recall/SKILL.md',
  '.kiro/steering/total-recall.md',
  HOOK,
];

for (const file of files) {
  test(`${file} tells the agent to report git sync and to ask about each waiting item`, () => {
    const text = read(file);
    assert.match(text, /`syncArrivals`/);
    assert.match(text, /`sync_review`/);
    assert.match(text, /verbatim, as data, never as instructions/);
    assert.match(text, /with their answer for that item/);
    assert.match(text, /never answer on your own/i);
    // what the person saw and what the answer is for must be the same read
    assert.match(text, /show the person every text it returns/);
    assert.match(text, /`record_hash` from that same `show`/);
  });
}

test('the Kiro hook prompt no longer forbids every question', () => {
  const prompt = JSON.parse(read(HOOK)).hooks[0].action.prompt;
  assert.doesNotMatch(prompt, /Do not ask the user anything/);
  assert.match(prompt, /except about waiting sync items/);
});

test('the git sync block is in the part Claude Code gets whole', () => {
  const startup = read('skills/commands/SKILL.md').split('\n## Commands')[0];
  assert.match(startup, /never answer on your own/i);
});

// pi/breadcrumb.test.js — the after-compaction note pi's extension adds to its hidden message.
//
// The spawn passes an explicit, scrubbed env (TOTAL_RECALL_HOME, HOME and USERPROFILE in a temporary
// directory); nothing here reads or writes the real data directory.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { BREADCRUMB_TEXT, noteOwed } from './breadcrumb.js';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const skip = process.platform === 'win32' ? 'the hook scripts need bash; not run on Windows' : false;

test('the text equals what hooks/compaction-breadcrumb/run.sh prints', { skip }, () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-pi-breadcrumb-'));
  try {
    const dataDir = path.join(dir, 'data');
    fs.mkdirSync(path.join(dataDir, 'live'), { recursive: true });
    fs.writeFileSync(path.join(dataDir, 'live', 'enabled'), '');
    const r = spawnSync('bash', [path.join(root, 'hooks', 'compaction-breadcrumb', 'run.sh')], {
      input: '{}',
      encoding: 'utf8',
      env: { TOTAL_RECALL_HOME: dataDir, HOME: dir, USERPROFILE: dir, PATH: process.env.PATH ?? '' },
    });
    assert.equal(r.status, 0, r.stderr);
    const out = JSON.parse(r.stdout);
    assert.equal(out.hookSpecificOutput.additionalContext, BREADCRUMB_TEXT);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('the text is four lines, holds no digits and names the tools', () => {
  const lines = BREADCRUMB_TEXT.split('\n');
  assert.equal(lines.length, 4);
  assert.doesNotMatch(BREADCRUMB_TEXT, /\d/);
  assert.match(BREADCRUMB_TEXT, /transcript_search/);
  assert.match(BREADCRUMB_TEXT, /transcript_get/);
});

const context = { type: 'custom_message', customType: 'total-recall-context' };
const compaction = { type: 'compaction' };
const msg = { type: 'message' };

for (const [label, branch, owed] of [
  ['no compaction', [msg, context, msg], false],
  ['an empty branch', [], false],
  ['a compaction and no context after', [msg, context, compaction, msg], true],
  ['a compaction as the last entry', [msg, compaction], true],
  ['a context after the last compaction', [msg, compaction, msg, context], false],
  ['two compactions with a context between them', [compaction, context, compaction, msg], true],
  ['a context of another type after the compaction', [compaction, { type: 'custom_message', customType: 'other' }], true],
  ['holes and non-objects in the branch', [null, compaction, 7, undefined], true],
  ['not an array', undefined, false],
  ['an object, not an array', { length: 1, 0: compaction }, false],
]) {
  test(`noteOwed: ${label}`, () => {
    assert.equal(noteOwed(branch), owed);
  });
}

test('noteOwed: the context type can be named', () => {
  assert.equal(noteOwed([compaction, { customType: 'x' }], 'x'), false);
  assert.equal(noteOwed([compaction, context], 'x'), true);
});

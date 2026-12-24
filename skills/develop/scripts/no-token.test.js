// skills/develop/scripts/no-token.test.js — no file of the skill reads a GitHub token, sets GH_TOKEN
// or still speaks of the old per-command token forms. Zero dependencies, ESM.

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const SKILL_DIR = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');

// Apply to every scanned file.
const TOKEN_PATTERNS = [
  /gh auth token/,
  /['"]auth['"]\s*,\s*['"]token['"]/,
  /\bGH_TOKEN(['"]\])?\s*=(?!=)/,
  /[{,]\s*['"]?GH_TOKEN['"]?\s*:/,
];

// Apply to code only: the `{ GH_TOKEN }` object shorthand.
const CODE_PATTERNS = [/[{,]\s*GH_TOKEN\s*[,}]/];

// Apply to `.md` files only: `history.js` has an unrelated variable `pinned`.
const WORDING_PATTERNS = [
  /pinned (gh |git |command )?forms?/i,
  /four pinned/i,
  /pinned (commands?|account)|pinned to (that|the chosen) account|, pinned(?= through|[.,)])/i,
  /account pin(ning)?\b|picked login/i,
  /ghpin\.js (command|pick)/,
];

function offends(file, line) {
  const patterns = file.endsWith('.md') ? [...TOKEN_PATTERNS, ...WORDING_PATTERNS] : [...TOKEN_PATTERNS, ...CODE_PATTERNS];
  return patterns.some((p) => p.test(line));
}

function filesUnder(dir) {
  const found = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (path.relative(SKILL_DIR, full).split(path.sep).join('/') !== 'scripts/fixtures') found.push(...filesUnder(full));
    } else if (!entry.name.endsWith('.test.js')) {
      found.push(full);
    }
  }
  return found;
}

test('no file of the skill reads a token, sets GH_TOKEN or names the removed forms', () => {
  const offenders = [];
  for (const file of filesUnder(SKILL_DIR)) {
    const name = path.relative(SKILL_DIR, file).split(path.sep).join('/');
    fs.readFileSync(file, 'utf8').split('\n').forEach((line, i) => {
      if (offends(name, line)) offenders.push(`${name}:${i + 1}`);
    });
  }
  assert.deepEqual(offenders, []);
});

test('the scan sees offenders and ignores prose', () => {
  for (const line of [
    'GH_TOKEN="$t" gh api user',
    'export GH_TOKEN=abc',
    "env['GH_TOKEN'] = t",
    'const env = { GH_TOKEN: t };',
    "spawn('gh', ['auth', 'token'])",
    'const env = { GH_TOKEN };',
    'const env = { ...process.env, GH_TOKEN, GH_HOST };',
  ]) {
    assert.equal(offends('scripts/x.js', line), true, line);
  }
  // one sample for each wording pattern, in their order
  for (const line of [
    'Run it in the pinned git form.',
    'Allow the four pinned calls.',
    'Post it with the pinned account.',
    'The run uses account pinning.',
    'Run `node ghpin.js command <jsonFile>`.',
  ]) {
    assert.equal(offends('x.md', line), true, line);
  }
  for (const line of ['an exported `GH_TOKEN` overrides the stored account', 'the issue title is pinned by `bodyHash`', 'pinned directives']) {
    assert.equal(offends('x.md', line), false, line);
  }
});

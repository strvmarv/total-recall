// scripts/paseo-package.test.js — guards the Paseo plugin that ships inside the main package.
// Users install it from the `paseo/` folder of their total-recall, or from GitHub, so nothing is
// installed or built for it: every file it needs must be there.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const read = (rel) => fs.readFileSync(path.join(ROOT, rel), 'utf8');

// What `npm publish` would pack of paseo/. On Windows npm is a .cmd file, which needs the shell.
const pack = spawnSync('npm', ['pack', '--dry-run', '--ignore-scripts', '--json'], {
  cwd: ROOT, encoding: 'utf8', shell: process.platform === 'win32', maxBuffer: 16 * 1024 * 1024,
});
const files = pack.status === 0
  ? JSON.parse(pack.stdout)[0].files.map((f) => f.path).filter((f) => f.startsWith('paseo/')).map((f) => f.slice(6))
  : null;
const skip = files === null && 'npm is not available';

test('the plugin needs nothing installed and is not published by itself', () => {
  const pkg = JSON.parse(read('paseo/package.json'));
  assert.equal(pkg.private, true);
  assert.equal(pkg.dependencies, undefined);
});

test('the overview holds no install command', () => {
  assert.doesNotMatch(read('paseo/OVERVIEW.md'), /paseo plugin add|npm install|npm i\b/);
});

test('the overview says where changes and searches can go', () => {
  const overview = read('paseo/OVERVIEW.md');
  assert.match(overview, /Cortex/);
  assert.match(overview, /background/);
});

test('the main package ships the plugin, and nothing else of paseo/', { skip }, () => {
  for (const f of ['paseo-plugin.json', 'package.json', 'index.client.tsx', 'index.server.ts', 'OVERVIEW.md', 'README.md']) {
    assert.ok(files.includes(f), f);
  }
  assert.deepEqual(files.filter((f) => /\.test\.js$|fixtures\/|node_modules|package-lock|tsconfig/.test(f)), []);
});

test('the listing media are images that exist and ship', { skip }, () => {
  const { media } = JSON.parse(read('paseo/paseo-plugin.json'));
  assert.ok(Array.isArray(media) && media.length > 0, 'the registry needs at least one image');
  for (const m of media) {
    assert.match(m, /^assets\/[\w-]+\.png$/);
    assert.ok(files.includes(m), `${m} is not packed`);
  }
});

// A module imported from outside `files` would only fail on a user's machine.
test('every relative import of a packed module is packed', { skip }, () => {
  const missing = [];
  for (const from of files.filter((f) => /\.(ts|tsx|js)$/.test(f))) {
    const text = read(`paseo/${from}`);
    for (const [, spec] of text.matchAll(/(?:\bfrom\s+|\bimport\s*\(\s*|^import\s+)["'](\.\.?\/[^"']+)["']/gm)) {
      const base = path.posix.join(path.posix.dirname(from), spec);
      const found = [base, `${base}.ts`, `${base}.tsx`, `${base}.js`].some((c) => files.includes(c));
      if (!found) missing.push(`${from} -> ${spec}`);
    }
  }
  assert.deepEqual(missing, []);
});

test('the test file is registered in SHIM_TEST_TARGETS', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/paseo-package.test.js'));
});

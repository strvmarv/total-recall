// scripts/paseo-package.test.js — guards what npm publishes from paseo/.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const PASEO = path.join(ROOT, 'paseo');
const read = (rel) => fs.readFileSync(path.join(ROOT, rel), 'utf8');
const root = JSON.parse(read('package.json'));
const pkg = JSON.parse(read('paseo/package.json'));

// What `npm publish` would pack. On Windows npm is a .cmd file, which needs the shell.
const pack = spawnSync('npm', ['pack', '--dry-run', '--ignore-scripts', '--json'], {
  cwd: PASEO, encoding: 'utf8', shell: process.platform === 'win32',
});
const files = pack.status === 0 ? JSON.parse(pack.stdout)[0].files.map((f) => f.path) : null;
const skip = files === null && 'npm is not available';

test('the package is public and names its source', () => {
  assert.equal(pkg.private, undefined);
  assert.equal(pkg.publishConfig?.access, 'public');
  assert.equal(pkg.license, root.license);
  assert.equal(pkg.repository?.url, root.repository.url);
  assert.equal(pkg.repository?.directory, 'paseo');
  assert.ok(pkg.description);
  assert.equal(pkg.dependencies, undefined);
});

test('LICENSE is the repository licence', () => {
  assert.equal(read('paseo/LICENSE'), read('LICENSE'));
});

test('the overview holds no install command', () => {
  assert.doesNotMatch(read('paseo/OVERVIEW.md'), /paseo plugin add|npm install|npm i\b/);
});

test('the overview says where changes and searches can go', () => {
  const overview = read('paseo/OVERVIEW.md');
  assert.match(overview, /Cortex/);
  assert.match(overview, /background/);
});

test('the packed files are the plugin and nothing else', { skip }, () => {
  for (const f of ['paseo-plugin.json', 'index.client.tsx', 'index.server.ts', 'OVERVIEW.md', 'README.md', 'LICENSE']) {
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

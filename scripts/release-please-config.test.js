// scripts/release-please-config.test.js — tests for release-please-config.json (release-PR mode).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { VERSION_FILES } from './sync-version.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

const ROOT = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const readJson = (rel) => JSON.parse(fs.readFileSync(path.join(ROOT, rel), 'utf8'));

const config = readJson('release-please-config.json');
const pkg = config.packages['.'];

// package.json, package-lock.json (release-type node) and the manifest (release-please's own) are not extra-files.
const NOT_EXTRA = new Set(['package.json', 'package-lock.json', '.release-please-manifest.json']);

test('bootstrap-sha is 40 hex characters', () => {
  assert.match(config['bootstrap-sha'], /^[0-9a-f]{40}$/);
});

test('release-please does not create the GitHub release or a component tag', () => {
  assert.equal(config['skip-github-release'], true);
  assert.equal(config['include-component-in-tag'], false);
  assert.equal(config['include-v-in-tag'], true);
});

test('the release pull request title pattern is exact', () => {
  assert.equal(config['pull-request-title-pattern'], 'chore: release ${version}');
});

test('one package at the root, release-type node, writing CHANGELOG.md', () => {
  assert.deepEqual(Object.keys(config.packages), ['.']);
  assert.equal(pkg['release-type'], 'node');
  assert.equal(pkg['changelog-path'], 'CHANGELOG.md');
});

test('every other version file has exactly one extra-files entry of the right type', () => {
  const extra = pkg['extra-files'];
  assert.ok(Array.isArray(extra));
  const expected = VERSION_FILES.map((v) => v.file).filter((f) => !NOT_EXTRA.has(f));
  assert.ok(expected.length > 0);
  for (const file of expected) {
    const entries = extra.filter((e) => e.path === file);
    // a lockfile keeps its version twice, and release-please needs one entry for each
    const jsonpaths = file.endsWith('package-lock.json') ? ['$.version', "$.packages[''].version"] : ['$.version'];
    assert.deepEqual(entries.map((e) => e.jsonpath), jsonpaths, `${file} jsonpaths`);
    for (const e of entries) assert.equal(e.type, file.endsWith('.yaml') ? 'yaml' : 'json', `${file} type`);
  }
  const allowed = new Set(VERSION_FILES.map((v) => v.file));
  for (const e of extra) {
    assert.ok(allowed.has(e.path), `${e.path} is a version file`);
    assert.ok(!NOT_EXTRA.has(e.path), `${e.path} is handled by release-type node or release-please`);
  }
});

test('changelog sections: feat and fix visible, the other six hidden, titles Added/Changed/Fixed', () => {
  const sections = config['changelog-sections'];
  const byType = new Map(sections.map((s) => [s.type, s]));
  assert.equal(byType.size, sections.length, 'no type listed twice');
  for (const type of ['feat', 'fix']) assert.ok(!byType.get(type).hidden, `${type} visible`);
  for (const type of ['docs', 'test', 'build', 'ci', 'chore', 'style']) {
    assert.equal(byType.get(type)?.hidden, true, `${type} hidden`);
  }
  const visible = sections.filter((s) => !s.hidden);
  assert.deepEqual([...new Set(visible.map((s) => s.section))].sort(), ['Added', 'Changed', 'Fixed']);
  assert.equal(byType.get('feat').section, 'Added');
  assert.equal(byType.get('fix').section, 'Fixed');
  for (const type of ['refactor', 'perf', 'revert']) assert.equal(byType.get(type).section, 'Changed', type);
});

test('the manifest version equals package.json', () => {
  assert.equal(readJson('.release-please-manifest.json')['.'], readJson('package.json').version);
});

test('this test file runs in test:shim', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/release-please-config.test.js'));
});

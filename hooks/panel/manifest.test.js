import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const manifest = JSON.parse(fs.readFileSync(path.join(ROOT, '.claude-plugin', 'plugin.json'), 'utf8'));

test('the Claude Code manifest declares one setting, issues, a boolean that is on by default', () => {
  assert.deepEqual(Object.keys(manifest.userConfig ?? {}), ['issues']);
  const issues = manifest.userConfig.issues;
  assert.equal(issues.type, 'boolean');
  assert.equal(issues.default, true);
  // Nothing to answer at install: a required field would ask.
  assert.notEqual(issues.required, true);
  assert.notEqual(issues.sensitive, true);
  assert.equal(typeof issues.title, 'string');
  assert.ok(issues.title.length > 0 && issues.title.length <= 60, issues.title);
  // The text says what is sent and to whom, because the person reads it where they turn it off.
  assert.match(issues.description, /api\.github\.com/);
  assert.match(issues.description, /gh/);
});

test('no other host manifest declares the setting', () => {
  for (const file of ['.github/plugin/plugin.json', '.cursor-plugin/plugin.json', '.codex-plugin/plugin.json']) {
    const other = JSON.parse(fs.readFileSync(path.join(ROOT, file), 'utf8'));
    assert.equal(other.userConfig, undefined, file);
  }
});

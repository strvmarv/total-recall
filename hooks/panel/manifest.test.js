import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const manifest = JSON.parse(fs.readFileSync(path.join(ROOT, '.claude-plugin', 'plugin.json'), 'utf8'));

test('the Claude Code manifest declares two settings, issues and pullRequests, booleans that are on by default', () => {
  assert.deepEqual(Object.keys(manifest.userConfig ?? {}), ['issues', 'pullRequests']);
  for (const key of ['issues', 'pullRequests']) {
    const setting = manifest.userConfig[key];
    assert.equal(setting.type, 'boolean', key);
    assert.equal(setting.default, true, key);
    // Nothing to answer at install: a required field would ask.
    assert.notEqual(setting.required, true, key);
    assert.notEqual(setting.sensitive, true, key);
    assert.equal(typeof setting.title, 'string', key);
    assert.ok(setting.title.length > 0 && setting.title.length <= 60, setting.title);
    // The text says what is sent and to whom, because the person reads it where they turn it off.
    assert.match(setting.description, /api\.github\.com/, key);
    assert.match(setting.description, /gh/, key);
    assert.match(setting.description, /TOTAL_RECALL_NO_UPDATE_CHECK/, key);
  }
  assert.match(manifest.userConfig.pullRequests.title, /pull requests/i);
  assert.match(manifest.userConfig.pullRequests.description, /pull requests/i);
  // The two titles tell the settings apart in the list the person sees.
  assert.notEqual(manifest.userConfig.issues.title, manifest.userConfig.pullRequests.title);
});

test('no other host manifest declares the setting', () => {
  for (const file of ['.github/plugin/plugin.json', '.cursor-plugin/plugin.json', '.codex-plugin/plugin.json']) {
    const other = JSON.parse(fs.readFileSync(path.join(ROOT, file), 'utf8'));
    assert.equal(other.userConfig, undefined, file);
  }
});

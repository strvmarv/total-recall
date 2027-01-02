// codex/manifest.test.js — guards the Codex plugin manifest, the packaging that ships it,
// and the release version sync (delegated to scripts/sync-version.js).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { SHIM_TEST_TARGETS } from '../scripts/run-shim-tests.js';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const readText = (rel) => fs.readFileSync(path.join(root, rel), 'utf8');
const readJson = (rel) => JSON.parse(readText(rel));

const pkg = readJson('package.json');
const codexManifest = readJson('.codex-plugin/plugin.json');

// ---- release version sync ----
// The list of version files lives in scripts/sync-version.js (AGENTS.md "Version sync"); its own
// tests are in scripts/sync-version.test.js. This one runs the real check on this repository:
// every version field equals package.json's, and no tracked plugin manifest is missing from the list.

test('version sync: every version file carries package.json\'s version', () => {
  const r = spawnSync(process.execPath, [path.join(root, 'scripts', 'sync-version.js'), '--check'], { cwd: root, encoding: 'utf8' });
  assert.equal(r.status, 0, r.stderr || r.stdout);
});

// ---- the Codex manifest ----

test('codex manifest identifies the plugin', () => {
  assert.equal(codexManifest.name, 'total-recall');
  assert.equal(typeof codexManifest.description, 'string');
});

for (const key of ['skills', 'hooks', 'mcpServers']) {
  test(`codex manifest: ${key} is a ./-relative path that stays inside the plugin root`, () => {
    const value = codexManifest[key];
    assert.equal(typeof value, 'string');
    assert.ok(value.startsWith('./'), `${key} starts with ./`);
    const resolved = path.resolve(root, value);
    const rel = path.relative(root, resolved);
    assert.ok(rel !== '' && !rel.startsWith('..') && !path.isAbsolute(rel), `${key} escapes the plugin root`);
  });
}

// ---- packaging ----

test('package.json ships the Codex files and runs their tests', () => {
  assert.ok(pkg.files.includes('codex/'));
  assert.ok(pkg.files.includes('.codex-plugin/'));
  assert.ok(pkg.keywords.includes('codex'));
  assert.ok(SHIM_TEST_TARGETS.includes('codex/'));
  assert.ok(SHIM_TEST_TARGETS.includes('pi/'));
  assert.equal(pkg.dependencies, undefined);
});

test('.gitattributes pins the generated MCP file and its source to LF', () => {
  const lines = readText('.gitattributes').split(/\r?\n/).map((l) => l.trim());
  assert.ok(lines.includes('codex/mcp.json text eol=lf'));
  assert.ok(lines.includes('codex/bootstrap.cjs text eol=lf'));
});

test('codex manifest: the skills and MCP targets exist', () => {
  assert.ok(fs.statSync(path.join(root, codexManifest.skills)).isDirectory());
  assert.ok(fs.statSync(path.join(root, codexManifest.mcpServers)).isFile());
});

test('codex manifest: the declared skills folder holds the sync-setup skill', () => {
  assert.ok(fs.existsSync(path.join(root, codexManifest.skills, 'sync-setup', 'SKILL.md')));
});

test('codex hooks file: the two intended events, braced ${PLUGIN_ROOT} only, with explicit context limits', () => {
  assert.ok(fs.statSync(path.join(root, codexManifest.hooks)).isFile());
  const { hooks } = readJson(codexManifest.hooks.replace(/^\.\//, ''));
  assert.deepEqual(Object.keys(hooks).sort(), ['SessionStart', 'UserPromptSubmit']);
  assert.equal(hooks.SessionStart[0].matcher, 'startup|resume|clear|compact');
  assert.equal(hooks.SessionStart[0].hooks[0].additionalContextLimit, 6000);
  assert.equal(hooks.UserPromptSubmit[0].hooks[0].additionalContextLimit, 16000);
  for (const event of Object.values(hooks)) {
    for (const group of event) {
      for (const hook of group.hooks) {
        assert.equal(hook.type, 'command');
        assert.ok(hook.command.includes('${PLUGIN_ROOT}'), hook.command);
        // Codex substitutes only the braced form; an unbraced $NAME reaches the shell (PowerShell on Windows) unexpanded.
        assert.ok(!/\$(?!\{)[A-Za-z_]+/.test(hook.command), `unbraced variable in: ${hook.command}`);
        assert.equal(typeof hook.timeout, 'number');
      }
    }
  }
});

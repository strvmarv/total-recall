import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

import { makeModCopy } from './panel-mod-copy.js';

const SCRIPT = path.join(path.dirname(fileURLToPath(import.meta.url)), 'panel-mod-copy.js');
const HOOKS = { hooks: { SessionStart: [{ matcher: 'startup', hooks: [{ type: 'command', command: 'x' }] }] } };
const MANIFEST = { name: 'total-recall', version: '1.2.3' };

function write(root, rel, content) {
  fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
  fs.writeFileSync(path.join(root, rel), content);
}

// Every file under dir with its content, links as their target.
function snapshot(dir, rel = '', out = {}) {
  for (const entry of fs.readdirSync(path.join(dir, rel), { withFileTypes: true })) {
    const child = path.join(rel, entry.name);
    if (entry.isDirectory()) snapshot(dir, child, out);
    else if (entry.isSymbolicLink()) out[child] = `-> ${fs.readlinkSync(path.join(dir, child))}`;
    else out[child] = fs.readFileSync(path.join(dir, child), 'utf8');
  }
  return out;
}

function fixture(t) {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'panel-mod-copy-'));
  t.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
  const root = path.join(tmp, 'root');
  write(root, 'package.json', JSON.stringify({
    name: 'fixture',
    files: ['hooks/', 'types/', 'models/', 'binaries/', '.claude-plugin/', '.github/plugin/', '.mcp.json', 'gone/'],
  }));
  write(root, 'hooks/hooks.json', JSON.stringify(HOOKS));
  write(root, 'hooks/panel/register.tsx', 'export const register = () => {};\n');
  write(root, 'hooks/node_modules/dep/index.js', 'dep\n');
  write(root, 'types/index.d.ts', 'export type T = string;\n');
  write(root, '.claude-plugin/plugin.json', JSON.stringify(MANIFEST));
  write(root, '.github/plugin/plugin.json', '{}');
  write(root, '.mcp.json', '{}');
  write(root, 'models/model.onnx', 'model\n');
  write(root, 'binaries/linux-x64/total-recall', 'published\n');
  write(root, 'unlisted.txt', 'not in files\n');
  return { tmp, root, dest: path.join(tmp, 'copy') };
}

const json = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));

// The copy changes neither file: the repository itself names the mod.
function assertCopy(dest) {
  assert.deepEqual(json(path.join(dest, 'hooks/hooks.json')), HOOKS);
  assert.deepEqual(json(path.join(dest, '.claude-plugin/plugin.json')), MANIFEST);
}

test('the copy holds the listed files unchanged', (t) => {
  const { root, dest } = fixture(t);
  makeModCopy(dest, { root });
  assertCopy(dest);
  for (const rel of ['package.json', 'hooks/panel/register.tsx', 'types/index.d.ts', '.github/plugin/plugin.json', '.mcp.json']) {
    assert.equal(fs.readFileSync(path.join(dest, rel), 'utf8'), fs.readFileSync(path.join(root, rel), 'utf8'), rel);
  }
  for (const rel of ['unlisted.txt', 'gone', 'hooks/node_modules']) {
    assert.equal(fs.existsSync(path.join(dest, rel)), false, rel);
  }
});

test('nothing under the root changes', (t) => {
  const { root, dest } = fixture(t);
  const before = snapshot(root);
  makeModCopy(dest, { root });
  assert.deepEqual(snapshot(root), before);
});

test('models is a link and binaries an empty real directory', (t) => {
  const { root, dest } = fixture(t);
  makeModCopy(dest, { root });
  assert.equal(fs.lstatSync(path.join(dest, 'models')).isSymbolicLink(), true);
  assert.equal(fs.realpathSync(path.join(dest, 'models')), fs.realpathSync(path.join(root, 'models')));
  const binaries = fs.lstatSync(path.join(dest, 'binaries'));
  assert.equal(binaries.isDirectory(), true);
  assert.equal(binaries.isSymbolicLink(), false);
  assert.deepEqual(fs.readdirSync(path.join(dest, 'binaries')), []);
});

test('an empty dest is used and a non-empty one throws, untouched', (t) => {
  const { root, dest } = fixture(t);
  fs.mkdirSync(dest);
  makeModCopy(dest, { root });
  assertCopy(dest);

  const other = `${dest}-2`;
  write(other, 'mine.txt', 'keep\n');
  assert.throws(() => makeModCopy(other, { root }), /not empty/);
  assert.deepEqual(snapshot(other), { 'mine.txt': 'keep\n' });
});

test('a dest inside the root throws, through a link too', (t) => {
  const { tmp, root } = fixture(t);
  const before = snapshot(root);
  assert.throws(() => makeModCopy(path.join(root, 'out'), { root }), /inside/);
  assert.throws(() => makeModCopy(root, { root }), /inside/);
  const link = path.join(tmp, 'link');
  fs.symlinkSync(root, link, 'junction');
  assert.throws(() => makeModCopy(path.join(link, 'hooks', 'new', 'deeper'), { root }), /inside/);
  assert.deepEqual(snapshot(root), before);
});

test('a dest inside the root throws whatever the case of its letters', (t) => {
  const { tmp, root } = fixture(t);
  const cased = path.join(tmp, 'ROOT');
  if (!fs.existsSync(cased)) return t.skip('the filesystem is case-sensitive');
  const before = snapshot(root);
  assert.throws(() => makeModCopy(path.join(cased, 'out'), { root }), /inside/);
  assert.throws(() => makeModCopy(path.join(cased, 'hooks', 'new', 'deeper'), { root }), /inside/);
  assert.deepEqual(snapshot(root), before);
});

test('the command copies this repository and needs a dest', (t) => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'panel mod copy '));
  t.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
  const dest = path.join(tmp, 'p');

  const run = spawnSync(process.execPath, [SCRIPT, dest], { encoding: 'utf8' });
  assert.equal(run.status, 0, run.stderr);
  assert.deepEqual(json(path.join(dest, 'hooks/hooks.json')).modules, ['./panel/register.tsx']);
  assert.equal(json(path.join(dest, '.claude-plugin/plugin.json')).types, './types/index.d.ts');
  for (const rel of ['hooks/panel/register.tsx', 'hooks/panel/draw.tsx', 'hooks/panel/logic.js',
    'hooks/panel/now.ts', 'hooks/panel/now-logic.js', 'hooks/panel/now-draw.tsx', 'hooks/panel/pane.ts', 'hooks/engine-path.js', 'pi/floor.js', 'types/index.d.ts']) {
    assert.equal(fs.existsSync(path.join(dest, rel)), true, rel);
  }

  const bare = spawnSync(process.execPath, [SCRIPT], { encoding: 'utf8' });
  assert.equal(bare.status, 2);
  assert.match(bare.stderr, /Usage/);
});

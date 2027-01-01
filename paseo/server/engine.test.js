import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { payloadIntact } from '../../scripts/fetch-binary.js';
import { findEngine } from './engine.js';

const MISSING = { state: 'missing' };

function sandbox(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-paseo-engine-'));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return fs.realpathSync(dir);
}

function write(file, content) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, content);
}

function install(root, version, { name = '@strvmarv/total-recall', binary = 'linux-x64/total-recall' } = {}) {
  write(path.join(root, 'package.json'), JSON.stringify({ name, version }));
  write(path.join(root, 'bin/start.js'), '');
  if (binary) write(path.join(root, 'binaries', binary), '');
  return root;
}

function link(target, at) {
  fs.mkdirSync(path.dirname(at), { recursive: true });
  fs.symlinkSync(target, at);
}

function claude(home, paths) {
  write(path.join(home, '.claude/plugins/installed_plugins.json'),
    JSON.stringify({ version: 2, plugins: { 'total-recall@market': paths.map((installPath) => ({ installPath })) } }));
}

const find = (dir, options = {}) => findEngine({
  installDir: '', env: {}, platform: 'linux', arch: 'x64', home: path.join(dir, 'home'), ...options,
});
const ready = (root, version, binary = 'linux-x64/total-recall') =>
  ({ state: 'ready', root, version, binary: path.join(root, 'binaries', binary) });

test('follows a link on PATH to its install', (t) => {
  const dir = sandbox(t);
  const root = install(path.join(dir, 'lib/node_modules/@strvmarv/total-recall'), '4.33.0');
  link(path.join(root, 'bin/start.js'), path.join(dir, 'bin/total-recall'));
  assert.deepEqual(find(dir, { env: { PATH: `${dir}/empty:${dir}/bin` } }), ready(root, '4.33.0'));
});

test('finds the install beside a Windows shim', (t) => {
  const dir = sandbox(t);
  const root = install(path.join(dir, 'npm/node_modules/@strvmarv/total-recall'), '4.33.0', { binary: 'win-x64/total-recall.exe' });
  write(path.join(dir, 'npm/total-recall.cmd'), '');
  assert.deepEqual(
    find(dir, { platform: 'win32', env: { PATH: `${dir}/empty;${dir}/npm` } }),
    ready(root, '4.33.0', 'win-x64/total-recall.exe'),
  );
});

test('the newest install wins, a release over its prerelease, and PATH on a tie', (t) => {
  for (const [onPath, inClaude, winner] of [
    ['4.9.0', '4.10.0', 'claude'],
    ['4.33.0', '4.33.0-beta.1', 'path'],
    ['4.33.0-beta.2', '4.33.0-beta.10', 'claude'],
    ['4.33.0', '4.33.0', 'path'],
  ]) {
    const dir = sandbox(t);
    const a = install(path.join(dir, 'a'), onPath);
    const b = install(path.join(dir, 'b'), inClaude);
    link(path.join(a, 'bin/start.js'), path.join(dir, 'bin/total-recall'));
    claude(path.join(dir, 'home'), [b]);
    assert.equal(find(dir, { env: { PATH: `${dir}/bin` } }).root, winner === 'path' ? a : b, `${onPath} ${inClaude}`);
  }
});

test('CLAUDE_CONFIG_DIR moves the installed plugins file', (t) => {
  const dir = sandbox(t);
  const root = install(path.join(dir, 'a'), '4.33.0');
  claude(dir, [root]);
  assert.deepEqual(find(dir), MISSING);
  assert.equal(find(dir, { env: { CLAUDE_CONFIG_DIR: path.join(dir, '.claude') } }).root, root);
});

test('a set install folder is the only candidate', (t) => {
  const dir = sandbox(t);
  const old = install(path.join(dir, 'old'), '4.33.0');
  claude(path.join(dir, 'home'), [install(path.join(dir, 'new'), '4.34.0')]);
  assert.equal(find(dir, { installDir: old }).root, old);
  assert.deepEqual(find(dir, { installDir: path.join(dir, 'nothing') }), MISSING);
});

test('skips what is not an install', (t) => {
  const dir = sandbox(t);
  const foreign = install(path.join(dir, 'foreign'), '9.0.0', { name: 'total-recall' });
  link(path.join(foreign, 'bin/start.js'), path.join(dir, 'p1/total-recall'));
  link(path.join(dir, 'gone'), path.join(dir, 'p2/total-recall'));
  write(path.join(dir, 'home/.claude/plugins/installed_plugins.json'), '{"plugins":');
  const root = install(path.join(dir, 'good'), '4.33.0');
  link(path.join(root, 'bin/start.js'), path.join(dir, 'p3/total-recall'));
  const relative = path.relative(process.cwd(), path.join(dir, 'p3'));

  assert.deepEqual(find(dir, { env: { PATH: `${dir}/p1:${dir}/p2:${relative}::` } }), MISSING);
  assert.equal(find(dir, { env: { PATH: `${dir}/p1:${dir}/p2:${dir}/p3` } }).root, root);
});

test('odd shapes in installed_plugins.json are skipped', (t) => {
  const dir = sandbox(t);
  const file = path.join(dir, 'home/.claude/plugins/installed_plugins.json');
  for (const content of ['null', '[]', '{"plugins":null}', '{"plugins":{"total-recall@m":null}}', '{"plugins":{"total-recall@m":[null,{"installPath":3}]}}']) {
    write(file, content);
    assert.deepEqual(find(dir), MISSING, content);
  }
});

test('nothing to look in, no engine yet, or an unsupported platform is missing', (t) => {
  const dir = sandbox(t);
  assert.deepEqual(findEngine({ installDir: '', env: {}, platform: 'linux', arch: 'x64', home: undefined }), MISSING);
  const unprovisioned = install(path.join(dir, 'a'), '4.33.0', { binary: null });
  assert.deepEqual(find(dir, { installDir: unprovisioned }), MISSING);
  const root = install(path.join(dir, 'b'), '4.33.0');
  assert.deepEqual(find(dir, { installDir: root, platform: 'darwin' }), MISSING);
});

test('judges the model files as the plugin does', (t) => {
  const registry = JSON.stringify({ models: { m: { sizeBytes: 4 } } });
  for (const [text, model, intact] of [
    [registry, 'four', true],
    [registry, 'cut', false],
    [registry, null, false],
    [registry.slice(0, 9), 'four', false],
    ['{}', null, true],
    ['{"models":{"m":{}}}', null, true],
  ]) {
    const dir = sandbox(t);
    const root = install(path.join(dir, 'a'), '4.33.0');
    write(path.join(root, 'models/registry.json'), text);
    if (model !== null) write(path.join(root, 'models/m/model.onnx'), model);
    assert.equal(find(dir, { installDir: root }).state === 'ready', intact, `${text} ${model}`);
    assert.equal(payloadIntact(root).ok, intact);
  }
});

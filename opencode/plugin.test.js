import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  createPlugin, mcpServerConfig, nodeCommand, splitFrontMatter, loadSkills, startupText,
  PLUGIN_ID, MCP_SERVER_NAME, STARTUP_KEY, FLOOR_KEY, SKILLS,
} from './plugin.js';
import defaultPlugin from './index.js';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

/** A stand-in for OpenCode's plugin context: records transforms, the prompt hook and instruction puts. */
function fakeCtx({ servers = {}, skills = {}, failPut = 0, directory = '/work' } = {}) {
  const calls = { puts: [], hooks: {} };
  const editorOf = (store) => ({
    get: (id) => store[id],
    set: (id, v) => { store[id] = v; },
    add: (v) => { store[v.id] = v; },
    list: () => Object.entries(store),
  });
  let failures = failPut;
  const ctx = {
    location: { directory },
    mcp: { transform: async (fn) => fn(editorOf(servers)) },
    skill: { transform: async (fn) => fn(editorOf(skills)) },
    session: {
      hook: async (name, fn) => { calls.hooks[name] = fn; },
      instructions: {
        entry: {
          put: async (entry) => {
            if (failures > 0) { failures -= 1; throw new Error('put failed'); }
            calls.puts.push(entry);
          },
        },
      },
    },
  };
  return { ctx, calls, servers, skills };
}

const noFloor = { resolveEngine: () => null, runFloor: async () => undefined };

test('the default export is what OpenCode loads: an id and a setup function', () => {
  assert.equal(defaultPlugin.id, PLUGIN_ID);
  assert.equal(typeof defaultPlugin.setup, 'function');
});

test('setup registers the MCP server: the launcher under node, the host named, no cwd', async () => {
  const f = fakeCtx();
  await createPlugin({ rootDir: ROOT, nodePath: process.execPath, ...noFloor }).setup(f.ctx);
  assert.deepEqual(f.servers[MCP_SERVER_NAME], {
    type: 'local',
    command: [process.execPath, path.join(ROOT, 'bin', 'start.js')],
    environment: { TOTAL_RECALL_HOST: 'opencode' },
  });
});

test('a total-recall server that is already there is left as it is', async () => {
  const mine = { type: 'local', command: ['total-recall'], environment: { TOTAL_RECALL_HOME: '/data' } };
  const f = fakeCtx({ servers: { [MCP_SERVER_NAME]: mine } });
  await createPlugin({ rootDir: ROOT, ...noFloor }).setup(f.ctx);
  assert.equal(f.servers[MCP_SERVER_NAME], mine);
});

test('nodeCommand: the recorded node when it exists, else node on PATH', () => {
  assert.equal(nodeCommand('/opt/node/bin/node', () => true), '/opt/node/bin/node');
  assert.equal(nodeCommand('/gone/node', () => false), 'node');
  assert.equal(nodeCommand(undefined), 'node');
  assert.equal(nodeCommand('', () => true), 'node');
  assert.equal(nodeCommand('/x', () => { throw new Error('boom'); }), 'node');
  assert.equal(mcpServerConfig({ rootDir: '/pkg', nodePath: '/gone', exists: () => false }).command[0], 'node');
});

test('setup registers the packaged skills with their descriptions, and keeps a skill of the same id', async () => {
  const kept = { id: 'using-total-recall', name: 'mine', description: 'mine', content: 'mine' };
  const f = fakeCtx({ skills: { 'using-total-recall': kept } });
  await createPlugin({ rootDir: ROOT, ...noFloor }).setup(f.ctx);
  assert.deepEqual(Object.keys(f.skills).sort(), SKILLS.map((s) => s.id).sort());
  assert.equal(f.skills['using-total-recall'], kept);
  const cmd = f.skills['total-recall-commands'];
  assert.equal(cmd.path, path.join(ROOT, 'skills', 'commands', 'SKILL.md'));
  assert.ok(cmd.description.length > 0);
  assert.ok(!cmd.content.startsWith('---'), 'front matter is stripped');
});

test('loadSkills leaves out a skill that cannot be read or has no description', () => {
  const files = {
    [path.join('/pkg', 'skills', 'commands', 'SKILL.md')]: '---\nname: x\n---\nbody',
  };
  const readFile = (p) => { if (p in files) return files[p]; throw new Error('ENOENT'); };
  assert.deepEqual(loadSkills({ rootDir: '/pkg', readFile }), []);
});

test('splitFrontMatter: body, name and description; text without front matter is the body', () => {
  assert.deepEqual(splitFrontMatter('---\nname: a:b\ndescription: "Use it"\n---\nHello\n'), { body: 'Hello\n', name: 'a:b', description: 'Use it' });
  assert.deepEqual(splitFrontMatter('Hello'), { body: 'Hello', name: undefined, description: undefined });
});

test('the startup text is the commands skill body with the OpenCode CLI note', () => {
  const text = startupText({ rootDir: ROOT, nodePath: '/n/node', exists: () => true });
  const body = splitFrontMatter(fs.readFileSync(path.join(ROOT, 'skills', 'commands', 'SKILL.md'), 'utf8')).body.trim();
  assert.ok(text.startsWith(body));
  assert.ok(text.includes(`"/n/node" "${path.join(ROOT, 'bin', 'start.js')}" <args>`));
  assert.equal(startupText({ rootDir: '/nowhere', readFile: () => { throw new Error('ENOENT'); } }), undefined);
});

test('the prompt hook puts the startup text once per session, and tries again after a failed put', async () => {
  const f = fakeCtx({ failPut: 1 });
  await createPlugin({ rootDir: ROOT, ...noFloor }).setup(f.ctx);
  const hook = f.calls.hooks.prompt;
  await hook({ sessionID: 's1' }); // fails
  await hook({ sessionID: 's1' });
  await hook({ sessionID: 's1' });
  await hook({ sessionID: 's2' });
  assert.deepEqual(f.calls.puts.map((p) => [p.sessionID, p.key]), [['s1', STARTUP_KEY], ['s2', STARTUP_KEY]]);
  assert.ok(f.calls.puts[0].value.includes('session_start'));
});

test('the floor is put under its own key when the engine produces one, and not again while it is unchanged', async () => {
  const f = fakeCtx({ directory: '/proj' });
  const seen = [];
  const answers = [undefined, 'PINS A', 'PINS A', 'PINS B', ''];
  const runFloor = async ({ binaryPath, payload }) => { seen.push([binaryPath, payload]); return answers.shift(); };
  await createPlugin({ rootDir: ROOT, resolveEngine: () => '/bin/engine', runFloor }).setup(f.ctx);
  for (let i = 0; i < 5; i += 1) await f.calls.hooks.prompt({ sessionID: 's1' });
  assert.deepEqual(seen[0], ['/bin/engine', { session_id: 's1', cwd: '/proj' }]);
  assert.deepEqual(f.calls.puts.filter((p) => p.key === FLOOR_KEY).map((p) => p.value), ['PINS A', 'PINS B']);
});

test('without a provisioned engine no floor runs, and a failing floor never throws into OpenCode', async () => {
  let ran = false;
  const f = fakeCtx();
  await createPlugin({ rootDir: ROOT, resolveEngine: () => null, runFloor: async () => { ran = true; } }).setup(f.ctx);
  await f.calls.hooks.prompt({ sessionID: 's1' });
  assert.equal(ran, false);
  const g = fakeCtx();
  await createPlugin({ rootDir: ROOT, resolveEngine: () => '/e', runFloor: async () => { throw new Error('boom'); } }).setup(g.ctx);
  await g.calls.hooks.prompt({ sessionID: 's1' });
  await g.calls.hooks.prompt({});
  await g.calls.hooks.prompt(undefined);
});

test('setup survives a context where every domain throws', async () => {
  const boom = async () => { throw new Error('boom'); };
  const ctx = { mcp: { transform: boom }, skill: { transform: boom }, session: { hook: boom } };
  await createPlugin({ rootDir: ROOT, ...noFloor }).setup(ctx);
});

test('the loader the install script writes imports as this plugin, with the recorded node', async () => {
  const { loaderText } = await import('../scripts/install-opencode.js');
  const os = await import('node:os');
  const { pathToFileURL } = await import('node:url');
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-oc-loader-'));
  const file = path.join(dir, 'index.mjs');
  fs.writeFileSync(file, loaderText({ pluginUrl: pathToFileURL(path.join(ROOT, 'opencode', 'plugin.js')).href, nodePath: process.execPath }));
  const mod = await import(pathToFileURL(file).href);
  assert.equal(mod.default.id, PLUGIN_ID);
  const f = fakeCtx();
  await mod.default.setup(f.ctx);
  assert.equal(f.servers[MCP_SERVER_NAME].command[0], process.execPath);
});

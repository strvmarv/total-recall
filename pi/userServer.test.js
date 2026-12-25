import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createUserServerResolver, resolveUserServer } from './userServer.js';

const HOME = path.join(path.sep, 'home', 'u');
const CWD = path.join(path.sep, 'work', 'proj');
const USER_FILE = path.join(HOME, '.pi', 'agent', 'mcp.json');
const PROJECT_FILE = path.join(CWD, '.pi', 'mcp.json');

function run({ files = {}, env = {} } = {}) {
  const read = (p) => {
    const hit = files[path.normalize(p)];
    if (hit === undefined) { const e = new Error('ENOENT'); e.code = 'ENOENT'; throw e; }
    return typeof hit === 'string' ? hit : JSON.stringify(hit);
  };
  return resolveUserServer({ env, cwd: CWD, homedir: HOME, readFile: read });
}
const entry = (e, name = 'total-recall') => ({ mcpServers: { [name]: e } });

test('no mcp.json anywhere: nothing to match, floor runs with pi\'s own environment', () => {
  assert.deepEqual(run(), { skip: false, env: {} });
});

test('a user entry with TOTAL_RECALL_* env: exactly those plain values are passed to the floor', () => {
  const files = { [USER_FILE]: entry({ command: 'total-recall', env: { TOTAL_RECALL_HOME: 'D:/store', TOTAL_RECALL_DB_PATH: 'D:/x.db', OTHER: 'y' } }) };
  assert.deepEqual(run({ files }), { skip: false, env: { TOTAL_RECALL_HOME: 'D:/store', TOTAL_RECALL_DB_PATH: 'D:/x.db' } });
});

test('server names match the way pi matches them (- and _ are the same)', () => {
  for (const name of ['total_recall', 'total-recall']) {
    const files = { [USER_FILE]: entry({ command: 'x', env: { TOTAL_RECALL_HOME: 'D:/s' } }, name) };
    assert.deepEqual(run({ files }).env, { TOTAL_RECALL_HOME: 'D:/s' }, name);
  }
});

test('a dynamic value (${VAR} or !command) cannot be matched safely: the floor is skipped', () => {
  for (const v of ['${HOME}/tr', '!echo /tmp/tr', 'pre-${X}']) {
    const files = { [USER_FILE]: entry({ command: 'x', env: { TOTAL_RECALL_HOME: v } }) };
    assert.deepEqual(run({ files }), { skip: true, env: {} }, v);
  }
});

test('a remote (url) or disabled entry means the local default store is unrelated: the floor is skipped', () => {
  assert.equal(run({ files: { [USER_FILE]: entry({ url: 'https://example.com/mcp' }) } }).skip, true);
  assert.equal(run({ files: { [USER_FILE]: entry({ command: 'x', enabled: false }) } }).skip, true);
});

test('an entry without env changes nothing', () => {
  assert.deepEqual(run({ files: { [USER_FILE]: entry({ command: 'total-recall' }) } }), { skip: false, env: {} });
});

test('other servers in the file are ignored', () => {
  const files = { [USER_FILE]: entry({ command: 'x', env: { TOTAL_RECALL_HOME: 'D:/other' } }, 'something-else') };
  assert.deepEqual(run({ files }), { skip: false, env: {} });
});

test('a project entry replaces the user entry; an override-only project entry keeps the user env', () => {
  const user = entry({ command: 'x', env: { TOTAL_RECALL_HOME: 'D:/user' } });
  assert.deepEqual(
    run({ files: { [USER_FILE]: user, [PROJECT_FILE]: entry({ command: 'y', env: { TOTAL_RECALL_HOME: 'D:/proj' } }) } }).env,
    { TOTAL_RECALL_HOME: 'D:/proj' },
  );
  assert.deepEqual(
    run({ files: { [USER_FILE]: user, [PROJECT_FILE]: entry({ exposure: 'direct' }) } }).env,
    { TOTAL_RECALL_HOME: 'D:/user' },
  );
});

test('PI_CODING_AGENT_DIR moves the user mcp.json', () => {
  const dir = path.join(path.sep, 'custom', 'agent');
  const files = { [path.join(dir, 'mcp.json')]: entry({ command: 'x', env: { TOTAL_RECALL_HOME: 'D:/c' } }) };
  assert.deepEqual(run({ files, env: { PI_CODING_AGENT_DIR: dir } }).env, { TOTAL_RECALL_HOME: 'D:/c' });
});

test('malformed or unreadable files never throw and never skip', () => {
  assert.deepEqual(run({ files: { [USER_FILE]: '{ not json' } }), { skip: false, env: {} });
  assert.deepEqual(run({ files: { [USER_FILE]: '[]' } }), { skip: false, env: {} });
  assert.deepEqual(run({ files: { [USER_FILE]: JSON.stringify({ mcpServers: null }) } }), { skip: false, env: {} });
});

// ---- the cached resolver: real files, counted reads ----

const server = (dir) => JSON.stringify(entry({ command: 'total-recall', env: { TOTAL_RECALL_HOME: dir } }));

function cached(fn) {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-mcp-'));
  const cwd = path.join(tmp, 'proj');
  const userFile = path.join(tmp, '.pi', 'agent', 'mcp.json');
  const projectFile = path.join(cwd, '.pi', 'mcp.json');
  const reads = [];
  const env = {};
  let fail = null;
  let unstatable = null;
  const resolve = createUserServerResolver({
    env,
    homedir: tmp,
    stat: (p) => {
      if (unstatable === p) { const e = new Error('EACCES'); e.code = 'EACCES'; throw e; }
      return fs.statSync(p);
    },
    readFile: (p) => {
      reads.push(p);
      if (fail === p) { const e = new Error('EACCES'); e.code = 'EACCES'; throw e; }
      return fs.readFileSync(p, 'utf8');
    },
  });
  const put = (file, text) => { fs.mkdirSync(path.dirname(file), { recursive: true }); fs.writeFileSync(file, text); };
  const count = (file) => reads.filter((p) => p === file).length;
  try {
    fn({ tmp, cwd, userFile, projectFile, env, resolve, put, count, failOn: (p) => { fail = p; }, failStatOn: (p) => { unstatable = p; } });
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
}

test('cached resolver: unchanged files are read once', () => cached(({ cwd, userFile, projectFile, resolve, put, count }) => {
  put(userFile, server('/a'));
  put(projectFile, '{}');
  for (let i = 0; i < 3; i++) assert.deepEqual(resolve(cwd), { skip: false, env: { TOTAL_RECALL_HOME: '/a' } });
  assert.equal(count(userFile), 1);
  assert.equal(count(projectFile), 1);
}));

test('cached resolver: a file that appears, changes or disappears is read again', () => cached(({ cwd, userFile, projectFile, resolve, put }) => {
  assert.deepEqual(resolve(cwd).env, {});
  put(userFile, server('/a'));
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a');
  put(userFile, server('/a-two'));
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a-two');
  put(userFile, server('/a'));
  put(projectFile, server('/project'));
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/project');
  put(projectFile, server('/project-two'));
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/project-two');
  fs.rmSync(projectFile);
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a');
  fs.rmSync(userFile);
  assert.deepEqual(resolve(cwd).env, {});
}));

test('cached resolver: a new PI_CODING_AGENT_DIR reads that directory; each working directory has its own answer', () => cached(({ tmp, cwd, userFile, env, resolve, put }) => {
  put(userFile, server('/a'));
  const other = path.join(tmp, 'other-proj');
  put(path.join(other, '.pi', 'mcp.json'), server('/other'));
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a');
  assert.equal(resolve(other).env.TOTAL_RECALL_HOME, '/other');
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a');
  env.PI_CODING_AGENT_DIR = path.join(tmp, 'agent2');
  put(path.join(env.PI_CODING_AGENT_DIR, 'mcp.json'), server('/b'));
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/b');
}));

test('cached resolver: a failed read of an existing file is tried again', () => cached(({ cwd, userFile, resolve, put, count, failOn }) => {
  put(userFile, server('/a'));
  failOn(userFile);
  assert.deepEqual(resolve(cwd).env, {});
  failOn(null);
  assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a');
  assert.equal(count(userFile), 2);
}));

test('cached resolver: a file that cannot be stamped is read on every call', () => cached(({ cwd, userFile, resolve, put, count, failStatOn }) => {
  put(userFile, server('/a'));
  failStatOn(userFile);
  for (let i = 0; i < 2; i++) assert.equal(resolve(cwd).env.TOTAL_RECALL_HOME, '/a');
  assert.equal(count(userFile), 2);
}));

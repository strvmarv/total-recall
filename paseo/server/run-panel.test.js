import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { homeOf, runEngine, runPanel, storeOf } from './run-panel.js';

const run = (script, options = {}) =>
  runPanel({ binary: process.execPath, args: ['-e', script], env: process.env, ...options });

test('one JSON object is the value', async () => {
  assert.deepEqual(await run('console.log(JSON.stringify({a:"é"}))'), { state: 'ok', value: { a: 'é' } });
});

test('the child gets the given environment and runs in the engine folder', async () => {
  const { value } = await run('console.log(JSON.stringify({x:process.env.X,cwd:process.cwd()}))', { env: { ...process.env, X: 'y' } });
  assert.equal(value.x, 'y');
  assert.equal(value.cwd, path.dirname(process.execPath));
});

test('exit 2 is an engine without the command', async () => {
  assert.deepEqual(await run('process.exit(2)'), { state: 'tooOld' });
});

test('anything else is a failure', async () => {
  assert.deepEqual(await run('console.log("{}");process.exit(1)'), { state: 'failed', reason: 'exit 1' });
  for (const script of ['console.log("not json")', 'console.log("[]")', 'console.log("null")', '']) {
    assert.deepEqual(await run(script), { state: 'failed', reason: 'no JSON object' }, script);
  }
  const missing = path.join(os.tmpdir(), 'tr-no-such-dir', 'total-recall');
  assert.deepEqual(await runPanel({ binary: missing, args: [], env: {} }), { state: 'failed', reason: 'ENOENT' });
  assert.deepEqual(await runPanel({ binary: process.execPath, args: ['\0'], env: {} }), { state: 'failed', reason: 'not started' });
});

test('input reaches the child on standard input', async () => {
  const script = 'let t="";process.stdin.on("data",d=>t+=d).on("end",()=>console.log(JSON.stringify({t})))';
  assert.deepEqual(await run(script, { input: 'é "x"' }), { state: 'ok', value: { t: 'é "x"' } });
});

test('a child that ends without reading a large input does no harm', async () => {
  assert.deepEqual(await run('process.exit(2)', { input: 'x'.repeat(1 << 20) }), { state: 'tooOld' });
  await new Promise((resolve) => setTimeout(resolve, 100)); // a late broken pipe would surface here
});

test('a run over its time is ended', async () => {
  const started = Date.now();
  assert.deepEqual(await run('setTimeout(()=>{},60000)', { timeoutMs: 200 }), { state: 'failed', reason: 'SIGKILL' });
  assert.ok(Date.now() - started < 10000);
});

test('storeOf: a set data folder wins over both variables', () => {
  const env = { TOTAL_RECALL_HOME: '/a', TOTAL_RECALL_DB_PATH: '/b/x.db', KEEP: '1' };
  assert.deepEqual(storeOf({ dataDir: '/data', env }), { env: { TOTAL_RECALL_HOME: '/data', KEEP: '1' }, path: '/data' });
  assert.equal(env.TOTAL_RECALL_DB_PATH, '/b/x.db');
});

test('storeOf: names what the engine will use', () => {
  const pathOf = (env) => storeOf({ dataDir: '', env }).path;
  assert.equal(pathOf({ TOTAL_RECALL_DB_PATH: '/b/x.db', TOTAL_RECALL_HOME: '/a' }), '/b/x.db');
  assert.equal(pathOf({ TOTAL_RECALL_DB_PATH: ' ', TOTAL_RECALL_HOME: '/a' }), '/a');
  assert.equal(pathOf({ HOME: '/home/x' }), path.join('/home/x', '.total-recall'));
  assert.equal(pathOf({ USERPROFILE: '/users/x' }), path.join('/users/x', '.total-recall'));
  assert.equal(pathOf({}), null);
});

test('storeOf: a home the environment lacks is passed on, so that the engine reads the folder that is named', () => {
  const home = path.resolve('/home/x');
  for (const env of [{}, { HOME: '' }]) {
    assert.deepEqual(storeOf({ dataDir: '', env, home }), { env: { HOME: home }, path: path.join(home, '.total-recall') });
  }
  assert.deepEqual(storeOf({ dataDir: '', env: { HOME: '/other' }, home }).env, { HOME: '/other' });
  assert.deepEqual(storeOf({ dataDir: '', env: { USERPROFILE: '/other' }, home }).env, { USERPROFILE: '/other' });
});

test('storeOf: a folder the engine would take from its own place is no folder', () => {
  const pathOf = (env) => storeOf({ dataDir: '', env }).path;
  assert.equal(pathOf({ HOME: 'here' }), null);
  assert.equal(pathOf({ TOTAL_RECALL_HOME: 'data', HOME: '/home/x' }), null);
});

test('a home that cannot be told is undefined', () => {
  assert.equal(homeOf(() => '/home/x'), '/home/x');
  assert.equal(homeOf(() => ''), undefined);
  assert.equal(homeOf(() => { throw new Error('no passwd entry'); }), undefined);
});

const engine = (script, options = {}) =>
  runEngine({ binary: process.execPath, args: ['-e', script], env: process.env, timeoutMs: 15000, ...options });

test('runEngine: the exit code and standard error', async () => {
  assert.deepEqual(await engine(''), { exitCode: 0, stderr: '' });
  assert.deepEqual(await engine('process.stderr.write("refused: busy: x");process.exitCode=1'), { exitCode: 1, stderr: 'refused: busy: x' });
});

test('runEngine: a run that did not end has no exit code', async () => {
  assert.equal((await engine('setTimeout(()=>{},60000)', { timeoutMs: 100 })).exitCode, null);
  const missing = path.join(os.tmpdir(), 'tr-no-such-dir', 'total-recall');
  assert.equal((await runEngine({ binary: missing, args: [], env: {}, timeoutMs: 100 })).exitCode, null);
});

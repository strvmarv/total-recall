// pi/liveMarker.test.js — the live-session marker the pi extension writes (Part 7).
//
// Temporary data directories only; the real writer; every env is scrubbed (no real ~/.total-recall or ~/.pi).

import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { archiveEnabled, createLiveMarker, parseSessionFileName } from './liveMarker.js';
import * as realWriter from '../hooks/live-marker/write-marker.js';
import { resolveDataDir as realResolveDataDir } from '../scripts/fetch-binary.js';

const here = path.dirname(fileURLToPath(import.meta.url));
const CASES = JSON.parse(fs.readFileSync(path.join(here, 'fixtures', 'session-file-name-cases.json'), 'utf8'));
const ID = '01a1f222-0391-72be-9b34-3529b517bd7a';
const NAME = `2026-11-19T04-47-57-842Z_${ID}.jsonl`;
const PID = 4242;
const START = Date.UTC(2026, 10, 19, 4, 0, 0);

let root;
let counter = 0;
before(() => { root = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-pi-live-')); });
after(() => { fs.rmSync(root, { recursive: true, force: true }); });

/** A temporary home with a data directory (archive on unless `archive: false`) and a sessions folder. */
function setup({ archive = true } = {}) {
  const dir = path.join(root, `case-${counter++}`);
  const dataDir = path.join(dir, 'data');
  const sessions = path.join(dir, 'sessions', '--work-proj--');
  fs.mkdirSync(path.join(dataDir, 'live'), { recursive: true });
  fs.mkdirSync(sessions, { recursive: true });
  if (archive) fs.writeFileSync(path.join(dataDir, 'live', 'enabled'), '');
  return {
    dir,
    dataDir,
    liveDir: path.join(dataDir, 'live'),
    sessions,
    env: { TOTAL_RECALL_HOME: dataDir, HOME: dir, USERPROFILE: dir },
  };
}

function ctxFor(file, cwd = '/work/proj') {
  return { cwd, sessionManager: { getSessionFile: () => file } };
}

function markerOf(s, pid = PID) {
  try { return JSON.parse(fs.readFileSync(path.join(s.liveDir, `pi-${pid}.json`), 'utf8')); } catch { return null; }
}

function liveNames(s) {
  return fs.readdirSync(s.liveDir).sort();
}

function make(s, over = {}) {
  let t = START + 60_000;
  return createLiveMarker({
    env: s.env,
    resolveUserServer: () => ({ skip: false, env: {} }),
    resolveDataDir: realResolveDataDir,
    platform: 'linux',
    pid: PID,
    processStartMs: START,
    now: () => (t += 1000),
    writer: realWriter,
    ...over,
  });
}

function sessionFile(s, name = NAME) {
  const file = path.join(s.sessions, name);
  fs.writeFileSync(file, '{"type":"session","version":3}\n');
  return file;
}

test('session file name cases agree with the engine', () => {
  for (const { name, id } of CASES.accepted) assert.equal(parseSessionFileName(name), id, name);
  for (const name of CASES.refused) assert.equal(parseSessionFileName(name), null, JSON.stringify(name));
  for (const bad of [undefined, null, 42, '', '.jsonl']) assert.equal(parseSessionFileName(bad), null, String(bad));
});

test('writes once the session file exists, with the documented shape', () => {
  const s = setup();
  const file = sessionFile(s);
  make(s).update(ctxFor(file), {});
  const m = markerOf(s);
  assert.deepEqual(Object.keys(m), ['v', 'host', 'host_pid', 'session_id', 'transcript_path', 'cwd', 'at']);
  assert.equal(m.v, 1);
  assert.equal(m.host, 'pi');
  assert.equal(m.host_pid, PID);
  assert.equal(m.session_id, ID);
  assert.equal(m.transcript_path, file);
  assert.equal(m.cwd, '/work/proj');
  assert.ok(Date.parse(m.at) > START);
  if (process.platform !== 'win32') assert.equal(fs.statSync(path.join(s.liveDir, `pi-${PID}.json`)).mode & 0o777, 0o600);
});

test('no marker before the file exists, and removeWhenNoFile removes this process\'s marker', () => {
  const s = setup();
  const lm = make(s);
  const missing = path.join(s.sessions, NAME);
  lm.update(ctxFor(missing), { removeWhenNoFile: true });
  assert.equal(markerOf(s), null);
  // the /new case: a marker for the old session, then a new session with no file yet
  const old = sessionFile(s, `2026-11-19T04-00-00-000Z_old-session.jsonl`);
  lm.update(ctxFor(old), {});
  assert.equal(markerOf(s).session_id, 'old-session');
  lm.update(ctxFor(missing), {}); // without removeWhenNoFile the marker stays
  assert.equal(markerOf(s).session_id, 'old-session');
  lm.update(ctxFor(missing), { removeWhenNoFile: true });
  assert.equal(markerOf(s), null);
  // another process's marker is never removed
  fs.writeFileSync(path.join(s.liveDir, 'pi-99.json'), '{}');
  lm.update(ctxFor(missing), { removeWhenNoFile: true });
  assert.deepEqual(liveNames(s), ['enabled', 'pi-99.json']);
});

test('rewritten for a new session id', () => {
  const s = setup();
  const lm = make(s);
  lm.update(ctxFor(sessionFile(s)), {});
  assert.equal(markerOf(s).session_id, ID);
  const next = sessionFile(s, '2026-11-19T05-00-00-000Z_next-1.jsonl');
  lm.update(ctxFor(next), {});
  assert.equal(markerOf(s).session_id, 'next-1');
  assert.equal(markerOf(s).transcript_path, next);
});

test('same fields and an at before the process started is rewritten; a later at is left untouched (same mtime)', () => {
  const s = setup();
  const file = sessionFile(s);
  const lm = make(s);
  lm.update(ctxFor(file), {});
  const markerPath = path.join(s.liveDir, `pi-${PID}.json`);
  const first = fs.readFileSync(markerPath, 'utf8');
  const past = new Date(Date.now() - 3600 * 1000);
  fs.utimesSync(markerPath, past, past);
  const mtime = fs.statSync(markerPath).mtimeMs;
  lm.update(ctxFor(file), {});
  assert.equal(fs.readFileSync(markerPath, 'utf8'), first);
  assert.equal(fs.statSync(markerPath).mtimeMs, mtime);
  // the same fields but an `at` from before this process started: a leftover, rewritten
  fs.writeFileSync(markerPath, JSON.stringify({ ...JSON.parse(first), at: new Date(START - 1).toISOString() }));
  lm.update(ctxFor(file), {});
  assert.ok(Date.parse(markerOf(s).at) >= START);
  // a different cwd is rewritten
  lm.update(ctxFor(file, '/work/other'), {});
  assert.equal(markerOf(s).cwd, '/work/other');
});

test('a foreign marker (another session id, a leftover of a crashed process) is overwritten', () => {
  const s = setup();
  const file = sessionFile(s);
  const markerPath = path.join(s.liveDir, `pi-${PID}.json`);
  for (const foreign of [
    { v: 1, host: 'pi', host_pid: PID, session_id: 'other', transcript_path: '/x/2026-01-01T00-00-00-000Z_other.jsonl', cwd: '/x', at: new Date(START + 5000).toISOString() },
    { v: 1, host: 'pi', host_pid: PID, session_id: ID, transcript_path: file, cwd: '/work/proj', at: new Date(START + 5000).toISOString(), extra: 1 },
    'not json',
  ]) {
    fs.writeFileSync(markerPath, typeof foreign === 'string' ? foreign : JSON.stringify(foreign));
    make(s).update(ctxFor(file), {});
    const m = markerOf(s);
    assert.equal(m.session_id, ID);
    assert.equal(m.transcript_path, file);
    assert.equal('extra' in m, false);
  }
});

test('a name that does not parse writes nothing', () => {
  const s = setup();
  for (const name of ['session.jsonl', '2026-01-01T00-00-00-000Z_a b.jsonl']) {
    make(s).update(ctxFor(sessionFile(s, name)), { prune: true });
  }
  assert.deepEqual(liveNames(s), ['enabled']);
});

test('nothing on win32', () => {
  const s = setup();
  make(s, { platform: 'win32' }).update(ctxFor(sessionFile(s)), { prune: true });
  assert.deepEqual(liveNames(s), ['enabled']);
});

test('nothing with the archive off', () => {
  const s = setup({ archive: false });
  make(s).update(ctxFor(sessionFile(s)), { prune: true });
  assert.deepEqual(liveNames(s), []);
  // the sentinel must be a regular file
  fs.mkdirSync(path.join(s.liveDir, 'enabled'));
  make(s).update(ctxFor(sessionFile(s)), {});
  assert.deepEqual(liveNames(s), ['enabled']);
});

test('archiveEnabled: live/enabled is a regular file', () => {
  const on = setup();
  const off = setup({ archive: false });
  assert.equal(archiveEnabled(on.dataDir), true);
  assert.equal(archiveEnabled(off.dataDir), false);
  assert.equal(archiveEnabled(path.join(off.dir, 'missing')), false);
  assert.equal(archiveEnabled(undefined), false);
});

test('nothing when the followed server cannot be followed (skip)', () => {
  const s = setup();
  make(s, { resolveUserServer: () => ({ skip: true, env: {} }) }).update(ctxFor(sessionFile(s)), {});
  assert.deepEqual(liveNames(s), ['enabled']);
});

test('the followed server\'s TOTAL_RECALL_HOME picks the data directory', () => {
  const s = setup();
  const other = setup();
  const seen = [];
  make(s, {
    resolveUserServer: (cwd) => { seen.push(cwd); return { skip: false, env: { TOTAL_RECALL_HOME: other.dataDir } }; },
  }).update(ctxFor(sessionFile(s)), {});
  assert.deepEqual(seen, ['/work/proj']);
  assert.equal(markerOf(s), null);
  assert.equal(markerOf(other).session_id, ID);
});

test('no data directory writes nothing', () => {
  const s = setup();
  make(s, { env: {} }).update(ctxFor(sessionFile(s)), {});
  assert.deepEqual(liveNames(s), ['enabled']);
});

test('prune runs only when asked', async () => {
  const s = setup();
  const file = sessionFile(s);
  const deadPid = 2147483000; // above any real pid_max: dead
  const deadName = `pi-${deadPid}.json`;
  const claudeDead = `claude-code-${deadPid}.json`;
  fs.writeFileSync(path.join(s.liveDir, deadName), '{}');
  fs.writeFileSync(path.join(s.liveDir, claudeDead), '{}');
  make(s).update(ctxFor(file), {});
  assert.deepEqual(liveNames(s), [claudeDead, 'enabled', deadName, `pi-${PID}.json`].sort());
  make(s).update(ctxFor(file), { prune: true });
  assert.deepEqual(liveNames(s), [claudeDead, 'enabled', `pi-${PID}.json`].sort());
});

test('prune runs at session_start before the session file exists', () => {
  const s = setup();
  const deadName = 'pi-2147483000.json'; // above any real pid_max: dead
  fs.writeFileSync(path.join(s.liveDir, deadName), '{}');
  const missing = path.join(s.sessions, NAME);
  make(s).update(ctxFor(missing), { removeWhenNoFile: true, prune: true });
  assert.deepEqual(liveNames(s), ['enabled']);
  // this process's marker handling is unchanged: removed for a missing file, written once it exists
  const old = sessionFile(s, '2026-11-19T04-00-00-000Z_old-session.jsonl');
  make(s).update(ctxFor(old), {});
  fs.writeFileSync(path.join(s.liveDir, deadName), '{}');
  make(s).update(ctxFor(missing), { prune: true });
  assert.deepEqual(liveNames(s), ['enabled', `pi-${PID}.json`]);
  make(s).update(ctxFor(missing), { removeWhenNoFile: true, prune: true });
  assert.deepEqual(liveNames(s), ['enabled']);
  // a file name that does not parse still prunes and writes nothing
  fs.writeFileSync(path.join(s.liveDir, deadName), '{}');
  make(s).update(ctxFor(sessionFile(s, 'session.jsonl')), { prune: true });
  assert.deepEqual(liveNames(s), ['enabled']);
});

test('a throwing writer, fileExists or resolveDataDir never throws', () => {
  const s = setup();
  const file = sessionFile(s);
  const boom = () => { throw new Error('boom'); };
  const throwingWriter = { buildMarker: boom, writeMarker: boom, prune: boom, removeMarker: boom, readMarkerFile: boom };
  const variants = [
    { writer: throwingWriter },
    { fileExists: boom },
    { resolveDataDir: boom },
    { resolveUserServer: boom },
    { archiveOn: boom },
    { now: boom },
  ];
  for (const over of variants) {
    const lm = make(s, over);
    assert.doesNotThrow(() => lm.update(ctxFor(file), { prune: true, removeWhenNoFile: true }));
    assert.doesNotThrow(() => lm.update(ctxFor(path.join(s.sessions, 'missing.jsonl')), { removeWhenNoFile: true }));
  }
  const lm = make(s);
  assert.doesNotThrow(() => lm.update({ cwd: '/x', sessionManager: { getSessionFile: boom } }, {}));
  assert.doesNotThrow(() => lm.update(undefined, undefined));
  assert.doesNotThrow(() => lm.update(ctxFor(file)));
});


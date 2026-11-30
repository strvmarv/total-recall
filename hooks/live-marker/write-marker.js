// hooks/live-marker/write-marker.js — the live-session marker writer (Claude Code, and pi through
// pi/liveMarker.js, which calls the exported functions with host `pi`).
//
// Run by hooks/live-marker/run.sh as `node write-marker.js <hostPid>` with the hook payload on
// stdin (SessionStart and UserPromptSubmit). It writes `<dataDir>/live/claude-code-<hostPid>.json`
// atomically, so the engine can find the session its host is running; after a SessionStart write
// it prunes stale markers. Nothing is trusted from here: the engine re-checks every marker.
//
// Contract: this process NEVER fails a hook. Every path exits 0 and prints nothing to stdout or
// stderr (no console output anywhere). Overall deadline 3 s; stdin is read for at most 500 ms and
// 64 KiB. Plain ESM, no dependency.

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';

export const HOST = 'claude-code';
/** The hosts a marker may name. File-name patterns are built from this list, never from input. */
export const HOSTS = ['claude-code', 'pi'];
export const DEADLINE_MS = 3000;
export const STDIN_CAP_MS = 500;
export const STDIN_CAP_BYTES = 64 * 1024;
export const MAX_PATH_CHARS = 4096;
export const MAX_PID = 2147483647;
export const PRUNE_MAX_NAMES = 200;
export const MARKER_MAX_AGE_MS = 30 * 24 * 3600 * 1000;
export const TMP_MAX_AGE_MS = 3600 * 1000;
export const MARKER_MAX_BYTES = 16 * 1024;

const SESSION_ID = /^[A-Za-z0-9._-]{1,128}$/;
const PID_ARG = /^[1-9][0-9]{0,9}$/;
const escapeRegex = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
// One pair of name patterns per host of HOSTS. The pid in a name follows PID_ARG (no 0, no leading
// zero), so only names this writer can produce are ever pruned. The engine looks only for
// `<host>-<pid>.json` with a pid of its ancestor chain (never 0 or 1, printed without leading zeros),
// so the two sides agree.
const NAME_PATTERNS = new Map(HOSTS.map((h) => [h, {
  marker: new RegExp(`^${escapeRegex(h)}-([1-9][0-9]{0,9})\\.json$`),
  tmp: new RegExp(`^${escapeRegex(h)}-[1-9][0-9]{0,9}\\.json\\.[A-Za-z0-9._-]+\\.tmp$`),
}]));

const isKnownHost = (host) => typeof host === 'string' && HOSTS.includes(host);
const isValidPid = (pid) => Number.isInteger(pid) && pid >= 1 && pid <= MAX_PID;

/** The same rule as ClaudeCodeAdapter.IsValidId: 1 to 128 of A-Za-z0-9._- . */
export function isValidSessionId(id) {
  return typeof id === 'string' && SESSION_ID.test(id);
}

/**
 * The engine's data directory rule (ConfigLoader.GetDataDir): a non-empty TOTAL_RECALL_HOME as it
 * is, else `.total-recall` under HOME when HOME is set at all (even empty), else under
 * USERPROFILE. null when nothing is set or the result is not an absolute path.
 */
export function resolveDataDir(env) {
  let dir = null;
  const trh = env.TOTAL_RECALL_HOME;
  if (typeof trh === 'string' && trh !== '') dir = trh;
  else if (typeof env.HOME === 'string') dir = path.join(env.HOME, '.total-recall');
  else if (typeof env.USERPROFILE === 'string') dir = path.join(env.USERPROFILE, '.total-recall');
  if (dir === null || dir === '' || !path.isAbsolute(dir)) return null;
  return dir;
}

function isAbsolutePathText(value) {
  return typeof value === 'string'
    && value.length > 0
    && value.length <= MAX_PATH_CHARS
    && !value.includes('\u0000')
    && path.isAbsolute(value);
}

/** A valid host pid argument as a number, else null. */
export function parsePid(arg) {
  if (typeof arg !== 'string' || !PID_ARG.test(arg)) return null;
  const n = Number(arg);
  return n >= 1 && n <= MAX_PID ? n : null;
}

/**
 * The marker object for a hook payload, or null when the payload may not be recorded (or `host` is not
 * one of HOSTS). `now`: Date or ms.
 */
export function buildMarker(payload, pid, now, host = HOST) {
  if (!isKnownHost(host)) return null;
  if (typeof payload !== 'object' || payload === null || Array.isArray(payload)) return null;
  if (!isValidPid(pid)) return null;
  if (!isValidSessionId(payload.session_id)) return null;
  if (!isAbsolutePathText(payload.transcript_path)) return null;
  if (!isAbsolutePathText(payload.cwd)) return null;
  const at = new Date(now instanceof Date ? now.getTime() : now);
  if (Number.isNaN(at.getTime())) return null;
  return {
    v: 1,
    host,
    host_pid: pid,
    session_id: payload.session_id,
    transcript_path: payload.transcript_path,
    cwd: payload.cwd,
    at: at.toISOString(),
  };
}

/**
 * Writes the marker atomically (temp file mode 0600 in live/, then rename) as `<marker.host>-<pid>.json`.
 * Returns the file name. Throws on failure, and for a host outside HOSTS or an invalid pid.
 */
export function writeMarker({ dataDir, marker }) {
  if (!isKnownHost(marker?.host) || !isValidPid(marker?.host_pid)) throw new Error('not a marker this writer may write');
  const liveDir = path.join(dataDir, 'live');
  // The mode applies only when `live/` (or a missing parent) is created here: an existing directory
  // keeps its permissions (the engine's `transcripts enable` creates it first). The marker files
  // themselves are always 0600.
  fs.mkdirSync(liveDir, { recursive: true, mode: 0o700 });
  const name = `${marker.host}-${marker.host_pid}.json`;
  const tmp = path.join(liveDir, `${name}.${process.pid}.${crypto.randomBytes(4).toString('hex')}.tmp`);
  try {
    fs.writeFileSync(tmp, JSON.stringify(marker), { flag: 'wx', mode: 0o600 });
    // rename replaces the directory entry itself: a symlink at the marker's name is replaced, never
    // written through.
    fs.renameSync(tmp, path.join(liveDir, name));
  } catch (e) {
    try { fs.unlinkSync(tmp); } catch { /* not created, or already moved */ }
    throw e;
  }
  return name;
}

function pidIsDead(pid) {
  try {
    process.kill(pid, 0);
    return false;
  } catch (e) {
    return e?.code === 'ESRCH'; // EPERM (or anything else) counts as alive
  }
}

/**
 * Deletes stale entries of `liveDir`, looking at no more than 200 names: a `<host>-<pid>.json`
 * whose pid is gone or that is more than 30 days old, and a `<host>-*.tmp` of the same family
 * more than an hour old. Only names of `host` (default claude-code); never `enabled`, `selfName`
 * or any other name. An unknown host removes nothing. Returns the number removed.
 */
export function prune({ liveDir, now, selfName, host = HOST }) {
  const patterns = isKnownHost(host) ? NAME_PATTERNS.get(host) : null;
  if (patterns === null) return 0;
  let removed = 0;
  let names;
  try {
    names = fs.readdirSync(liveDir).slice(0, PRUNE_MAX_NAMES);
  } catch {
    return 0;
  }
  for (const name of names) {
    try {
      if (name === 'enabled' || name === selfName) continue;
      const marker = patterns.marker.exec(name);
      const isTmp = !marker && patterns.tmp.test(name);
      if (!marker && !isTmp) continue;
      const file = path.join(liveDir, name);
      const st = fs.lstatSync(file);
      if (!st.isFile()) continue; // lstat: a symlink (or anything not a regular file) is never removed or followed
      const age = now - st.mtimeMs;
      const stale = isTmp
        ? age > TMP_MAX_AGE_MS
        : age > MARKER_MAX_AGE_MS || pidIsDead(Number(marker[1]));
      if (!stale) continue;
      fs.unlinkSync(file);
      removed++;
    } catch {
      // one entry failing must not stop the rest
    }
  }
  return removed;
}

/** `<dataDir>/live/<host>-<pid>.json`, or null for a host outside HOSTS, an invalid pid or no data directory. */
function markerPath(dataDir, host, pid) {
  if (!isKnownHost(host) || !isValidPid(pid) || typeof dataDir !== 'string' || dataDir === '') return null;
  return path.join(dataDir, 'live', `${host}-${pid}.json`);
}

/**
 * Removes `<dataDir>/live/<host>-<pid>.json` when lstat says it is a regular file (a symlink or a
 * directory is left alone). True when removed; false when there was nothing to remove. Throws on
 * any other error.
 */
export function removeMarker({ dataDir, host, pid }) {
  const file = markerPath(dataDir, host, pid);
  if (file === null) return false;
  let st;
  try {
    st = fs.lstatSync(file);
  } catch (e) {
    if (e?.code === 'ENOENT' || e?.code === 'ENOTDIR') return false;
    throw e;
  }
  if (!st.isFile()) return false;
  try {
    fs.unlinkSync(file);
  } catch (e) {
    if (e?.code === 'ENOENT') return false; // removed by someone else meanwhile
    throw e;
  }
  return true;
}

/** The parsed object of `<dataDir>/live/<host>-<pid>.json` when it is a regular file of at most 16 KiB, else null. Never throws. */
export function readMarkerFile({ dataDir, host, pid }) {
  try {
    const file = markerPath(dataDir, host, pid);
    if (file === null) return null;
    const st = fs.lstatSync(file);
    if (!st.isFile() || st.size > MARKER_MAX_BYTES) return null;
    // O_NOFOLLOW where the platform has it: the name cannot turn into a link between lstat and open.
    const fd = fs.openSync(file, fs.constants.O_RDONLY | (fs.constants.O_NOFOLLOW ?? 0));
    let text;
    try {
      const buf = Buffer.alloc(MARKER_MAX_BYTES + 1);
      const n = fs.readSync(fd, buf, 0, buf.length, 0);
      if (n > MARKER_MAX_BYTES) return null;
      text = buf.subarray(0, n).toString('utf8');
    } finally {
      fs.closeSync(fd);
    }
    const parsed = JSON.parse(text);
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

/**
 * All of the stream within `capMs` and `capBytes`; null when it was larger than the cap. Never
 * waits on a TTY. The stream is destroyed afterwards so an open pipe cannot keep node alive. Never rejects.
 */
export function readStdin(stream, capMs, capBytes) {
  return new Promise((resolve) => {
    if (!stream || stream.isTTY) { resolve(''); return; }
    const chunks = [];
    let size = 0;
    let overflow = false;
    let done = false;
    let timer;
    const finish = () => {
      if (done) return;
      done = true;
      clearTimeout(timer);
      try { stream.destroy(); } catch { /* already closed */ }
      resolve(overflow ? null : Buffer.concat(chunks).toString('utf8'));
    };
    try {
      timer = setTimeout(finish, capMs);
      stream.on('data', (c) => {
        const buf = Buffer.isBuffer(c) ? c : Buffer.from(String(c));
        size += buf.length;
        if (size > capBytes) { overflow = true; finish(); return; }
        chunks.push(buf);
      });
      stream.on('end', finish);
      stream.on('error', finish);
      stream.on('close', finish);
    } catch {
      finish();
    }
  });
}

/** The whole job; resolves when done and never rejects. All dependencies are injectable. */
export async function run({ argv, env, stdin, now = Date.now } = {}) {
  try {
    const pid = parsePid(argv?.[0]);
    if (pid === null) return;
    const dataDir = resolveDataDir(env ?? {});
    if (dataDir === null) return;
    const text = await readStdin(stdin, STDIN_CAP_MS, STDIN_CAP_BYTES);
    if (text === null || text === '') return;
    let payload;
    try { payload = JSON.parse(text); } catch { return; }
    const t = now();
    const marker = buildMarker(payload, pid, t);
    if (marker === null) return;
    const selfName = writeMarker({ dataDir, marker });
    if (payload.hook_event_name === 'SessionStart') {
      prune({ liveDir: path.join(dataDir, 'live'), now: t, selfName });
    }
  } catch {
    // never fail a hook
  }
}

// Run as a command, not when imported (importing in a test must never read stdin). Both paths are
// resolved, so a symlinked checkout still runs.
function isMainModule() {
  try {
    const self = fs.realpathSync(fileURLToPath(import.meta.url));
    return !!process.argv[1] && fs.realpathSync(process.argv[1]) === self;
  } catch {
    return false;
  }
}

if (isMainModule()) {
  // Even a synchronous throw here (a stdin that cannot be opened, say) must not fail the hook.
  try {
    setTimeout(() => process.exit(0), DEADLINE_MS).unref();
    run({ argv: process.argv.slice(2), env: process.env, stdin: process.stdin })
      .finally(() => process.exit(0));
  } catch {
    process.exit(0);
  }
}

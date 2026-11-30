// pi/liveMarker.js — the live-session marker for the user's pi session.
//
// The engine's transcript tools find the session their host is running through
// `<dataDir>/live/<host>-<pid>.json` (LiveSessionFinder walks its ancestors). For pi the extension runs
// in pi's own process, so it writes `pi-<process.pid>.json` through the shared Claude Code writer
// (hooks/live-marker/write-marker.js: shape, private modes, atomic rename, pruning).
//
// The marker names a session only once its file exists on disk: pi creates the file when the first
// message is persisted, after before_agent_start, and a marker written earlier would be refused by the
// engine. Every step is synchronous, prints nothing and never throws: the marker is a convenience.
// Plain ESM, no dependency.

import fs from 'node:fs';
import path from 'node:path';
import * as sharedWriter from '../hooks/live-marker/write-marker.js';

const HOST = 'pi';
const STAMP_LENGTH = 24; // YYYY-MM-DDTHH-MM-SS-mmmZ
const EXTENSION = '.jsonl';
const MAX_ID_LENGTH = 128;

function isIdChar(c) {
  return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c === '.' || c === '_' || c === '-';
}

function isStampChar(c, i) {
  switch (i) {
    case 4: case 7: case 13: case 16: case 19: return c === '-';
    case 10: return c === 'T';
    case 23: return c === 'Z';
    default: return c >= '0' && c <= '9';
  }
}

/**
 * The session id of a pi session file name `<timestamp>_<id>.jsonl`, or null. The same rule as the
 * engine's PiAdapter.TryParseFileName (checked against pi/fixtures/session-file-name-cases.json).
 */
export function parseSessionFileName(name) {
  if (typeof name !== 'string' || name.length < STAMP_LENGTH + 2 + EXTENSION.length) return null;
  if (!name.endsWith(EXTENSION)) return null;
  for (let i = 0; i < STAMP_LENGTH; i++) if (!isStampChar(name[i], i)) return null;
  if (name[STAMP_LENGTH] !== '_') return null;
  const id = name.slice(STAMP_LENGTH + 1, name.length - EXTENSION.length);
  if (id.length < 1 || id.length > MAX_ID_LENGTH) return null;
  for (const c of id) if (!isIdChar(c)) return null;
  return id;
}

/** True when the transcript archive is on: `<dataDir>/live/enabled` is a regular file. */
export function archiveEnabled(dataDir) {
  try {
    return typeof dataDir === 'string' && dataDir !== '' && fs.statSync(path.join(dataDir, 'live', 'enabled')).isFile();
  } catch {
    return false;
  }
}

function regularFileExists(file) {
  try {
    return fs.statSync(file).isFile();
  } catch {
    return false;
  }
}

/** Every field but `at` equal (and no other field), and an `at` not earlier than this process's start. */
function isCurrent(existing, marker, processStartMs) {
  if (existing === null || typeof existing !== 'object') return false;
  const keys = Object.keys(marker);
  if (Object.keys(existing).length !== keys.length) return false;
  for (const k of keys) {
    if (k === 'at') continue;
    if (existing[k] !== marker[k]) return false;
  }
  const at = typeof existing.at === 'string' ? Date.parse(existing.at) : NaN;
  return Number.isFinite(at) && at >= processStartMs;
}

/**
 * `{ update(ctx, { removeWhenNoFile, prune }) }`. The caller decides whether the session is the user's
 * (the extension's hookable rule); `update` decides whether and what to write:
 * - nothing on Windows (the engine cannot walk its ancestors there), with a followed server that cannot
 *   be followed, without a data directory, or with the archive off;
 * - no session file on disk yet: with `removeWhenNoFile` this process's marker is removed (after /new
 *   the previous session's marker must not be read for the new one);
 * - a file name that does not parse: nothing;
 * - otherwise the marker is written unless the file on disk already says the same since this process
 *   started (compared with the file, never with a memory of the last write, so a leftover of a crashed
 *   process whose pid was reused is rewritten).
 * With `prune`, ended pi processes' markers are removed once the archive checks pass, before the
 * session-file checks (this process's own marker is never pruned).
 */
export function createLiveMarker({
  env,
  resolveUserServer,
  resolveDataDir,
  platform = process.platform,
  pid = process.pid,
  processStartMs = Date.now() - process.uptime() * 1000,
  now = Date.now,
  fileExists = regularFileExists,
  archiveOn = archiveEnabled,
  writer = sharedWriter,
}) {
  const update = (ctx, { removeWhenNoFile = false, prune = false } = {}) => {
    try {
      if (platform === 'win32') return;
      const user = resolveUserServer ? resolveUserServer(ctx.cwd) : { skip: false, env: {} };
      if (!user || user.skip) return;
      const dataDir = resolveDataDir({ ...env, ...user.env });
      if (typeof dataDir !== 'string' || dataDir === '' || !archiveOn(dataDir)) return;
      // Before the session-file checks: at a fresh pi start (the only call with `prune`) the file does
      // not exist yet, and the markers of ended pi processes must still go.
      if (prune) {
        try {
          writer.prune({ liveDir: path.join(dataDir, 'live'), now: now(), selfName: `${HOST}-${pid}.json`, host: HOST });
        } catch {
          // pruning failing must not stop this process's marker
        }
      }
      const file = ctx.sessionManager.getSessionFile();
      if (typeof file !== 'string' || file === '') return;
      if (!fileExists(file)) {
        if (removeWhenNoFile) writer.removeMarker({ dataDir, host: HOST, pid });
        return;
      }
      const id = parseSessionFileName(path.basename(file));
      if (id === null) return;
      const t = now();
      const marker = writer.buildMarker({ session_id: id, transcript_path: file, cwd: ctx.cwd }, pid, t, HOST);
      if (marker === null) return;
      if (!isCurrent(writer.readMarkerFile({ dataDir, host: HOST, pid }), marker, processStartMs)) {
        writer.writeMarker({ dataDir, marker });
      }
    } catch {
      // The marker is a convenience: never a failure, never output.
    }
  };
  return { update };
}

// skills/develop/scripts/ghpin.js — the no-shell `run` tool, which acts only as the expected GitHub
// account, the `whoami` lookup and the per-run scratch directory.
// Zero dependencies, ESM.
//
//   node ghpin.js scratch
//   node ghpin.js whoami
//   node ghpin.js cleanup <jsonFile>   {dir}
//   node ghpin.js run <jsonFile>       {tool, login, args, out?, stdin?}

import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { isLogin } from './checkpoints.js';

export const SUBCOMMANDS = ['scratch', 'run', 'whoami', 'cleanup'];

// Every call talks to github.com only: a GH_HOST for another host would redirect the account lookup and `gh api repos/...`.
const GITHUB_HOST = 'github.com';
const MAX_BUFFER = 512 * 1024 * 1024;
const GIT_CRED_ARGS = ['-c', 'credential.helper=', '-c', 'credential.helper=!gh auth git-credential'];

// ---- run (no shell) ----

function text(value) {
  return value === undefined || value === null ? '' : value.toString();
}

function removeOut(out) {
  if (out) fs.rmSync(out, { force: true });
}

function lastHttpStatus(stderr) {
  let last = null;
  for (const m of stderr.matchAll(/HTTP (\d{3})/g)) last = Number(m[1]);
  return last;
}

// `git` subcommands that only read the local repository, so they need no account check.
const LOCAL_GIT_READS = ['show', 'rev-parse', 'ls-tree', 'merge-base'];

function isLocalGitRead(tool, args) {
  if (tool !== 'git') return false;
  const rest = args[0] === '-C' ? args.slice(2) : args;
  return LOCAL_GIT_READS.includes(rest[0]);
}

/**
 * The active github.com login as `{ok: true, login}`, or an `account-unknown` refusal. A refusal carries
 * no status of the lookup: a caller reads an HTTP 404 as "no write access".
 */
function activeLogin(spawn) {
  const r = spawn('gh', ['api', 'user', '--jq', '.login'], { env: { ...process.env, GH_HOST: GITHUB_HOST }, maxBuffer: MAX_BUFFER }) || {};
  const login = text(r.stdout).trim();
  if (r.status !== 0 || r.error || !isLogin(login)) {
    const stderr = text(r.stderr) || (r.error ? r.error.message : '');
    return { ok: false, status: null, httpStatus: null, error: 'account-unknown', stderr };
  }
  return { ok: true, login };
}

/** The active github.com account. */
export function whoami(deps) {
  return activeLogin((deps && deps.spawn) || spawnSync);
}

/**
 * Runs `gh` or `git` with no shell, only while the active account is `login` (local git reads are not
 * checked): the arguments are passed as an array, stdout goes only to `out` (and only on success).
 */
export function runTool(deps, input) {
  const spawn = (deps && deps.spawn) || spawnSync;
  const { tool, login, args, out, stdin } = input || {};
  if (!isLogin(login)) throw new Error('bad login');
  if (tool !== 'gh' && tool !== 'git') throw new Error('bad tool');
  if (!Array.isArray(args) || !args.every((a) => typeof a === 'string')) throw new Error('bad args');
  if (out !== undefined && typeof out !== 'string') throw new Error('bad out');
  if (stdin !== undefined && typeof stdin !== 'string') throw new Error('bad stdin');

  if (!isLocalGitRead(tool, args)) {
    const active = activeLogin(spawn);
    if (!active.ok) {
      removeOut(out);
      return active;
    }
    if (active.login.toLowerCase() !== login.toLowerCase()) {
      removeOut(out);
      return { ok: false, status: null, httpStatus: null, error: 'account-mismatch', active: active.login, stderr: '' };
    }
  }

  let input_;
  try {
    if (stdin !== undefined) input_ = fs.readFileSync(stdin);
  } catch (err) {
    removeOut(out);
    return { ok: false, status: null, httpStatus: null, error: `cannot read stdin file: ${err.code || err.message}`, stderr: '' };
  }

  const env = { ...process.env, GH_HOST: GITHUB_HOST };
  let argv = args;
  if (tool === 'git') {
    env.GIT_TERMINAL_PROMPT = '0';
    argv = [...GIT_CRED_ARGS, ...args];
  }
  const opts = { env, maxBuffer: MAX_BUFFER, shell: false, windowsHide: true };
  if (input_ !== undefined) opts.input = input_;

  const r = spawn(tool, argv, opts) || {};
  const stderr = text(r.stderr);
  const status = typeof r.status === 'number' ? r.status : null;
  const httpStatus = lastHttpStatus(stderr);
  const ok = status === 0 && !r.error;
  if (!ok) {
    removeOut(out);
    const result = { ok: false, status, httpStatus, stderr };
    const error = r.error ? (r.error.code ? `${r.error.code}: ${r.error.message}` : r.error.message) : (r.signal ? `signal ${r.signal}` : null);
    if (error) result.error = error;
    return result;
  }
  if (out) fs.writeFileSync(out, r.stdout === undefined || r.stdout === null ? Buffer.alloc(0) : r.stdout);
  return { ok: true, status, httpStatus, stderr };
}

// ---- scratch ----

const SCRATCH_PREFIX = 'develop-';
const SCRATCH_MARKER = '.develop-scratch';
const STALE_MS = 3 * 24 * 60 * 60 * 1000;

function sameDir(a, b) {
  return process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;
}

/** True when `full` is a real directory (not a link) that holds the scratch marker file. */
function isMarkedDir(full) {
  const st = fs.lstatSync(full);
  if (st.isSymbolicLink() || !st.isDirectory()) return false;
  return fs.lstatSync(path.join(full, SCRATCH_MARKER)).isFile();
}

/**
 * Newest mtime among the directory, its marker and every direct child. A directory's own mtime moves only
 * when entries are added or removed, so a live run that rewrites files in place must count through its children.
 */
function newestMtimeMs(full) {
  let newest = fs.lstatSync(full).mtimeMs;
  const note = (p) => {
    try {
      newest = Math.max(newest, fs.lstatSync(p).mtimeMs);
    } catch {
      // ignore: an entry that cannot be read does not count
    }
  };
  note(path.join(full, SCRATCH_MARKER));
  let names = [];
  try {
    names = fs.readdirSync(full);
  } catch {
    // ignore
  }
  for (const name of names) note(path.join(full, name));
  return newest;
}

/**
 * Creates this run's scratch directory (with its marker file) and returns its absolute native path.
 * Also prunes scratch directories of earlier crashed runs; pruning is best effort.
 */
export function scratch() {
  const dir = path.resolve(fs.mkdtempSync(path.join(os.tmpdir(), SCRATCH_PREFIX)));
  fs.writeFileSync(path.join(dir, SCRATCH_MARKER), '');
  try {
    const root = os.tmpdir();
    const cutoff = Date.now() - STALE_MS;
    for (const name of fs.readdirSync(root)) {
      if (!name.startsWith(SCRATCH_PREFIX)) continue;
      const full = path.join(root, name);
      if (sameDir(path.resolve(full), dir)) continue;
      try {
        if (isMarkedDir(full) && newestMtimeMs(full) < cutoff) fs.rmSync(full, { recursive: true, force: true });
      } catch {
        // best effort: ignore any one entry
      }
    }
  } catch {
    // best effort: never fail scratch
  }
  return dir;
}

const NOT_SCRATCH = { ok: false, error: 'not a scratch directory' };

/**
 * Removes a scratch directory, and only a scratch directory: a marked real directory directly under the temp directory.
 * Everything but the marker goes first and the marker last, so a partial failure leaves a directory that a retry
 * (or a later prune) still recognises. `deps.rm` is a test seam for the delete function.
 */
export function cleanup(dir, deps = {}) {
  const rm = deps.rm || fs.rmSync;
  if (typeof dir !== 'string' || dir === '' || dir.includes('\0')) return NOT_SCRATCH;
  if (dir.split(/[\\/]/).includes('..')) return NOT_SCRATCH;
  const resolved = path.resolve(dir);
  const base = path.basename(resolved);
  if (!base.startsWith(SCRATCH_PREFIX)) return NOT_SCRATCH;
  let full;
  try {
    const parent = fs.realpathSync.native(path.dirname(resolved));
    if (!sameDir(parent, fs.realpathSync.native(os.tmpdir()))) return NOT_SCRATCH;
    full = path.join(parent, base);
  } catch {
    return NOT_SCRATCH;
  }
  try {
    fs.lstatSync(full);
  } catch (err) {
    return err && err.code === 'ENOENT' ? { ok: true, removed: false } : NOT_SCRATCH;
  }
  try {
    if (!isMarkedDir(full)) return NOT_SCRATCH;
  } catch {
    return NOT_SCRATCH;
  }
  const opts = { recursive: true, force: true };
  let left = 0;
  try {
    for (const name of fs.readdirSync(full)) {
      if (name === SCRATCH_MARKER) continue;
      try {
        rm(path.join(full, name), opts);
      } catch {
        left += 1;
      }
    }
    if (left === 0) {
      rm(path.join(full, SCRATCH_MARKER), opts);
      rm(full, opts);
      return { ok: true, removed: true };
    }
  } catch {
    left = left || 1;
    try {
      // the marker may already be gone when removing the empty directory failed: restore it for a retry
      if (fs.existsSync(full) && !fs.existsSync(path.join(full, SCRATCH_MARKER))) fs.writeFileSync(path.join(full, SCRATCH_MARKER), '');
    } catch {
      // best effort
    }
  }
  return { ok: false, error: `could not remove ${resolved} fully`, left };
}

// ---- CLI ----

function readJson(file, usage) {
  if (!file) throw new Error(usage);
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

function dispatch(argv) {
  const [cmd, file] = argv;
  if (!SUBCOMMANDS.includes(cmd)) return { ok: false, error: 'unknown subcommand' };
  switch (cmd) {
    case 'scratch': return { dir: scratch() };
    case 'whoami': return whoami({ spawn: spawnSync });
    case 'cleanup': return cleanup(readJson(file, 'usage: cleanup <jsonFile>').dir);
    case 'run': return runTool({ spawn: spawnSync }, readJson(file, 'usage: run <jsonFile>'));
    default: return { ok: false, error: 'unknown subcommand' };
  }
}

function main() {
  let result;
  try {
    result = dispatch(process.argv.slice(2));
  } catch (err) {
    result = { ok: false, error: err && err.message ? err.message : 'failed' };
  }
  process.stdout.write(`${JSON.stringify(result)}\n`);
  if (result && result.ok === false) process.exitCode = 1;
}

function isMain(metaUrl) {
  try {
    return fs.realpathSync(process.argv[1]) === fs.realpathSync(fileURLToPath(metaUrl));
  } catch {
    return false;
  }
}

if (isMain(import.meta.url)) main();

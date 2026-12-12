// skills/develop/scripts/worktree.js — the state of a worktree (an unfinished git operation, the changed
// and untracked files), the worktree that holds a branch and the staging of work to save (safer-stops spec,
// "Saving work (Deliver)"). Only `stage` writes, and only to the index; none of them needs a GitHub token.
// Zero dependencies, ESM.
//
//   node worktree.js state <jsonFile>   {dir}
//   node worktree.js find <jsonFile>    {main, branch}
//   node worktree.js stage <jsonFile>   {dir, tracked, untracked}

import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const SUBCOMMANDS = ['state', 'find', 'stage'];

const MAX_BUFFER = 512 * 1024 * 1024;
// Inherited from a hook or a wrapper, any of these would make git answer for another repository than `-C`.
const REPOSITORY_VARS = ['GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE', 'GIT_COMMON_DIR', 'GIT_OBJECT_DIRECTORY', 'GIT_NAMESPACE'];
const HEADS = 'refs/heads/';

// ---- git ----

/** Runs git in `dir` with no shell and returns its stdout. An exit status in `allow` returns it too. */
function git(dir, args, allow = [], input = undefined) {
  const env = { ...process.env };
  for (const name of REPOSITORY_VARS) delete env[name];
  const r = spawnSync('git', ['--no-optional-locks', '-C', dir, ...args], {
    env, input, maxBuffer: MAX_BUFFER, shell: false, windowsHide: true,
  });
  if (r.error) throw new Error(`cannot run git: ${r.error.code || r.error.message}`);
  if (r.status !== 0 && !allow.includes(r.status)) {
    // Warnings can come first, and it is the error that names the refused path.
    const lines = r.stderr.toString().trim().split('\n');
    const why = lines.filter((l) => /^(error|fatal):/.test(l)).join('; ') || lines[0] || `exit ${r.status}`;
    throw new Error(`git ${args.find((a) => !a.startsWith('-'))} failed: ${why}`);
  }
  return r.stdout.toString();
}

function readIfPresent(file) {
  try {
    return fs.readFileSync(file, 'utf8');
  } catch (err) {
    if (err.code === 'ENOENT') return null;
    throw err;
  }
}

function shortBranch(ref) {
  return ref.startsWith(HEADS) ? ref.slice(HEADS.length) : null;
}

// ---- the unfinished operation ----

/** `rebase` or `am` in a per-worktree git dir, with the branch a rebase belongs to, or null. */
function rebaseOrAm(gitDir) {
  for (const name of ['rebase-merge', 'rebase-apply']) {
    const dir = path.join(gitDir, name);
    if (!fs.existsSync(dir)) continue;
    if (fs.existsSync(path.join(dir, 'applying'))) return { operation: 'am', rebaseBranch: null };
    // `head-name` holds `refs/heads/<branch>`, or `detached HEAD`.
    const head = readIfPresent(path.join(dir, 'head-name'));
    return { operation: 'rebase', rebaseBranch: head === null ? null : shortBranch(head.trim()) };
  }
  return null;
}

/** Whether a pseudo-ref exists. Asked of git: with reftable it is a ref and not a file in the git dir. */
function hasRef(dir, name) {
  return git(dir, ['rev-parse', '-q', '--verify', name], [1]).trim() !== '';
}

/**
 * The unfinished operation. The order matters: a rebase that stopped on a merge or a pick also has that
 * head, and it is the rebase that has to be finished.
 */
function operationIn(dir, gitDir) {
  const rebase = rebaseOrAm(gitDir);
  if (rebase) return rebase;
  let operation = null;
  // MERGE_HEAD is a file in every ref format.
  if (fs.existsSync(path.join(gitDir, 'MERGE_HEAD'))) operation = 'merge';
  else if (hasRef(dir, 'CHERRY_PICK_HEAD')) operation = 'cherry-pick';
  else if (hasRef(dir, 'REVERT_HEAD')) operation = 'revert';
  else {
    // Between the commits of a multi-commit cherry-pick or revert only the todo list is left.
    const todo = readIfPresent(path.join(gitDir, 'sequencer', 'todo'));
    const word = todo === null ? '' : todo.trim().split(/\s+/)[0];
    if (word === 'pick') operation = 'cherry-pick';
    else if (word === 'revert') operation = 'revert';
  }
  return { operation, rebaseBranch: null };
}

// ---- state ----

/** The text after the first `n` space-separated fields: a path may hold spaces. */
function after(record, n) {
  return record.split(' ').slice(n).join(' ');
}

/**
 * A submodule whose commit is unchanged and that only holds modified or untracked files (`S.M.`, `S..U`):
 * `git add` stages nothing for it.
 */
function onlyDirtySubmodule(record) {
  const [, xy, sub] = record.split(' ', 3);
  return xy[1] === 'M' && sub[0] === 'S' && sub[1] === '.' && sub.slice(2) !== '..';
}

/** Sorts the records of `git status --porcelain=v2 -z` into the lists of `state`. */
function parseStatus(text) {
  const unmerged = [];
  const tracked = new Set();
  const toStage = new Set();
  const untracked = [];
  const records = text.split('\0');
  for (let i = 0; i < records.length; i += 1) {
    const record = records[i];
    const kind = record.slice(0, 2);
    const index = record[2];
    const tree = record[3];
    if (kind === '1 ') {
      const file = after(record, 8);
      tracked.add(file);
      if (tree !== '.' && !onlyDirtySubmodule(record)) toStage.add(file);
    } else if (kind === '2 ') {
      // A rename or a copy: the original path is the next record. A rename changes it, a copy does not.
      const file = after(record, 9);
      i += 1;
      const original = records[i];
      if (index === 'R' || tree === 'R') tracked.add(original);
      tracked.add(file);
      if (tree === 'R') toStage.add(original);
      if (tree !== '.' && !onlyDirtySubmodule(record)) toStage.add(file);
    } else if (kind === 'u ') {
      unmerged.push(after(record, 10));
    } else if (kind === '? ') {
      untracked.push(record.slice(2));
    }
  }
  return { unmerged, tracked: [...tracked], toStage: [...toStage], untracked };
}

/** The state of the worktree whose root is `dir`. All paths are relative to it. */
export function state(dir) {
  // Without this a leftover directory inside the main checkout would be answered for by the main checkout.
  if (!fs.existsSync(path.join(dir, '.git'))) throw new Error('dir is not the root of a worktree');
  const gitDir = git(dir, ['rev-parse', '--absolute-git-dir']).replace(/\r?\n$/, '');
  const head = git(dir, ['symbolic-ref', '-q', 'HEAD'], [1]).trim();
  const status = git(dir, ['status', '--porcelain=v2', '-z', '--untracked-files=all']);
  const { operation, rebaseBranch } = operationIn(dir, gitDir);
  return { operation, branch: shortBranch(head), rebaseBranch, ...parseStatus(status) };
}

// ---- stage ----

/** `git add` with the paths on stdin, so no command-line limit applies. No paths is no call: `add -u` would take all. */
function add(dir, options, paths) {
  if (paths.length === 0) return;
  const args = ['--literal-pathspecs', 'add', ...options, '--pathspec-from-file=-', '--pathspec-file-nul'];
  git(dir, args, [], paths.map((p) => `${p}\0`).join(''));
}

/** Whether a directory above `file` is a symlink: git refuses such a path, and with it every other one. */
function beyondSymlink(dir, file) {
  const parents = file.split('/').slice(0, -1);
  return parents.some((_, i) => {
    try {
      return fs.lstatSync(path.join(dir, ...parents.slice(0, i + 1))).isSymbolicLink();
    } catch {
      return false;
    }
  });
}

/**
 * Stages the changes of `tracked` and the files of `untracked`, and says whether the index then differs from
 * HEAD. Only what `state` lists (`toStage`, `untracked`) is added; every other path asked for is `skipped`, so
 * that one bad entry does not lose the rest and a `.` or a directory takes nothing. Nothing is staged over an
 * unfinished operation or an unmerged path.
 */
export function stage(dir, tracked, untracked) {
  const now = state(dir);
  if (now.operation !== null) throw new Error(`an unfinished ${now.operation}: nothing staged`);
  if (now.unmerged.length) throw new Error('unmerged paths: nothing staged');
  const skipped = [];
  const listed = (asked, names) => {
    const known = new Set(names);
    return asked.filter((file) => {
      const takes = known.has(file) && !beyondSymlink(dir, file);
      if (!takes) skipped.push(file);
      return takes;
    });
  };
  const changed = listed(tracked, now.toStage);
  const created = listed(untracked, now.untracked);
  add(dir, ['-u'], changed);
  add(dir, [], created);
  return { staged: git(dir, ['diff', '--cached', '--name-only', '--ignore-submodules=none']) !== '', skipped };
}

// ---- find ----

/** `git worktree list --porcelain`; the first entry is the main checkout. */
function registrations(main) {
  const entries = [];
  for (const line of git(main, ['worktree', 'list', '--porcelain']).split(/\r?\n/)) {
    if (line.startsWith('worktree ')) entries.push({ dir: path.resolve(line.slice('worktree '.length)), branch: null });
    else if (line.startsWith('branch ')) entries[entries.length - 1].branch = shortBranch(line.slice('branch '.length));
  }
  return entries;
}

/**
 * The per-worktree git dir of each linked worktree, by worktree directory. Read from the common git dir,
 * because a worktree whose directory is gone cannot be asked.
 */
function linkedGitDirs(main) {
  const common = path.resolve(main, git(main, ['rev-parse', '--git-common-dir']).replace(/\r?\n$/, ''));
  const root = path.join(common, 'worktrees');
  const dirs = new Map();
  for (const name of fs.existsSync(root) ? fs.readdirSync(root) : []) {
    const gitDir = path.join(root, name);
    const link = readIfPresent(path.join(gitDir, 'gitdir'));
    if (link !== null) dirs.set(path.dirname(path.resolve(gitDir, link.trim())), gitDir);
  }
  return { common, dirs };
}

/**
 * The worktree that holds `branch`, checked out or in an unfinished rebase (which shows as detached), and
 * the registration of the branch whose directory is gone, if any.
 */
export function find(main, branch) {
  const entries = registrations(main);
  const { common, dirs } = linkedGitDirs(main);
  let byBranch = null;
  let byRebase = null;
  let stale = null;
  entries.forEach((entry, i) => {
    let via = null;
    if (entry.branch === branch) via = 'branch';
    else if (entry.branch === null) {
      const gitDir = i === 0 ? common : dirs.get(entry.dir);
      if (gitDir && rebaseOrAm(gitDir)?.rebaseBranch === branch) via = 'rebase';
    }
    if (via === null) return;
    const found = { dir: entry.dir, via, isMain: i === 0 };
    if (!fs.existsSync(entry.dir)) stale ??= entry.dir;
    else if (via === 'branch') byBranch ??= found;
    else byRebase ??= found;
  });
  return { ...(byBranch ?? byRebase ?? { dir: null, via: null, isMain: false }), stale };
}

// ---- CLI ----

function readInput(file, usage, fields) {
  if (!file) throw new Error(`usage: ${usage}`);
  const input = JSON.parse(fs.readFileSync(file, 'utf8'));
  for (const name of fields) {
    // An empty `-C` argument would silently mean the current directory.
    if (typeof input?.[name] !== 'string' || input[name] === '') throw new Error(`usage: ${usage}: ${name} is missing`);
  }
  return input;
}

function dispatch(argv) {
  const [cmd, file] = argv;
  if (!SUBCOMMANDS.includes(cmd)) return { ok: false, error: 'unknown subcommand' };
  switch (cmd) {
    case 'state': {
      const { dir } = readInput(file, 'state <jsonFile> {dir}', ['dir']);
      return { ok: true, ...state(dir) };
    }
    case 'find': {
      const { main, branch } = readInput(file, 'find <jsonFile> {main, branch}', ['main', 'branch']);
      return { ok: true, ...find(main, branch) };
    }
    case 'stage': {
      const usage = 'stage <jsonFile> {dir, tracked, untracked}';
      const input = readInput(file, usage, ['dir']);
      for (const name of ['tracked', 'untracked']) {
        // A NUL would split one path into two.
        const paths = input[name];
        if (!Array.isArray(paths) || !paths.every((p) => typeof p === 'string' && p !== '' && !p.includes('\0'))) {
          throw new Error(`usage: ${usage}: ${name} is not a list of paths`);
        }
      }
      return { ok: true, ...stage(input.dir, input.tracked, input.untracked) };
    }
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

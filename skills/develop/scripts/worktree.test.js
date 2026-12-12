import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const SCRIPT = path.join(path.dirname(fileURLToPath(import.meta.url)), 'worktree.js');

// Everything happens in temporary repositories: no inherited variable may point git at this repository,
// and the person's global and system configuration (hooks, rerere, signing) stay out.
const ROOT = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'worktree-test-')));
after(() => fs.rmSync(ROOT, { recursive: true, force: true }));
fs.writeFileSync(path.join(ROOT, 'gitconfig'), '');

const ENV = { ...process.env };
for (const key of Object.keys(ENV)) if (key.startsWith('GIT_')) delete ENV[key];
ENV.GIT_CONFIG_GLOBAL = path.join(ROOT, 'gitconfig');
ENV.GIT_CONFIG_NOSYSTEM = '1';
ENV.GIT_CEILING_DIRECTORIES = ROOT;

const CONFIG = [
  '-c', 'user.name=t', '-c', 'user.email=t@example.com', '-c', 'commit.gpgsign=false', '-c', 'core.autocrlf=false',
];

/** Runs git in `dir`; `fails` says the command is expected to stop (a conflict). */
function git(dir, args, { fails = false } = {}) {
  const r = spawnSync('git', [...CONFIG, '-C', dir, ...args], { env: { ...ENV, GIT_EDITOR: 'true' }, encoding: 'utf8' });
  assert.equal(r.status !== 0, fails, `git ${args.join(' ')}: ${r.stdout}${r.stderr}`);
  return r.stdout;
}

function write(dir, file, text) {
  fs.mkdirSync(path.dirname(path.join(dir, file)), { recursive: true });
  fs.writeFileSync(path.join(dir, file), text);
}

function commit(dir, file, text, message = `${file}: ${text.trim()}`) {
  write(dir, file, text);
  git(dir, ['add', '--', file]);
  git(dir, ['commit', '-q', '-m', message]);
}

let count = 0;

function tempDir() {
  count += 1;
  const dir = path.join(ROOT, `d${count}`);
  fs.mkdirSync(dir);
  return dir;
}

/** A repository on `main` with one commit holding `f`, `g` and `h`. */
function repo() {
  const dir = tempDir();
  git(dir, ['init', '-q']);
  git(dir, ['symbolic-ref', 'HEAD', 'refs/heads/main']);
  write(dir, 'g', 'g\n'.repeat(5));
  write(dir, 'h', 'h\n');
  git(dir, ['add', '--', 'g', 'h']);
  commit(dir, 'f', 'base\n');
  return dir;
}

/** `repo()` plus a branch `topic` whose change to `f` conflicts with the one on `main`; `main` is checked out. */
function diverged() {
  const dir = repo();
  git(dir, ['checkout', '-q', '-b', 'topic']);
  commit(dir, 'f', 'topic\n');
  git(dir, ['checkout', '-q', 'main']);
  commit(dir, 'f', 'main\n');
  return dir;
}

function cli(cmd, input, env = ENV) {
  const file = path.join(tempDir(), 'input.json');
  fs.writeFileSync(file, JSON.stringify(input));
  const r = spawnSync(process.execPath, [SCRIPT, cmd, file], { env, encoding: 'utf8' });
  const lines = r.stdout.split('\n').filter(Boolean);
  assert.equal(lines.length, 1, `one line of output: ${r.stdout}${r.stderr}`);
  const out = JSON.parse(lines[0]);
  assert.equal(r.status, out.ok ? 0 : 1);
  return out;
}

const state = (dir) => cli('state', { dir });

const CLEAN = {
  ok: true, operation: null, branch: 'main', rebaseBranch: null, unmerged: [], tracked: [], toStage: [], untracked: [],
};

// ---- state ----

test('state: a clean worktree', () => {
  assert.deepEqual(state(repo()), CLEAN);
});

test('state: unstaged change, staged deletion, staged rename and an untracked path with a space and a non-ASCII name', () => {
  const dir = repo();
  write(dir, 'f', 'changed\n');
  git(dir, ['rm', '-q', 'h']);
  git(dir, ['mv', 'g', 'moved g']);
  write(dir, 'a b/é.txt', 'new\n');
  const out = state(dir);
  assert.deepEqual([...out.tracked].sort(), ['f', 'g', 'h', 'moved g']);
  assert.deepEqual(out.toStage, ['f']);
  assert.deepEqual(out.untracked, ['a b/é.txt']);
  assert.deepEqual(out.unmerged, []);
  assert.equal(out.operation, null);
});

/** Stages the way a run does, with the `stage` subcommand. */
const stage = (dir, tracked, untracked) => cli('stage', { dir, tracked, untracked });

const staged = (dir) => git(dir, ['diff', '--cached', '--name-only', '--no-renames', '-z']).split('\0').filter(Boolean).sort();

test('stage: toStage and the created files are taken and nothing else, under an ignored or replaced directory too', () => {
  const dir = repo();
  write(dir, 'build/kept', 'one\n');
  write(dir, '.gitignore', 'build/\n');
  git(dir, ['add', '-f', '--', 'build/kept', '.gitignore']);
  git(dir, ['commit', '-q', '-m', 'a tracked file in an ignored directory']);

  git(dir, ['mv', 'g', 'g2']);
  fs.appendFileSync(path.join(dir, 'g2'), 'more\n');
  fs.rmSync(path.join(dir, 'h'));
  write(dir, 'build/kept', 'two\n');
  fs.rmSync(path.join(dir, 'f'));
  write(dir, 'f/theirs', 'a directory where a tracked file was\n');
  write(dir, 'new', 'new\n');

  const out = state(dir);
  assert.deepEqual([...out.toStage].sort(), ['build/kept', 'f', 'g2', 'h']);
  assert.deepEqual([...out.untracked].sort(), ['f/theirs', 'new']);
  assert.deepEqual(stage(dir, out.toStage, ['new']), STAGED);
  assert.deepEqual(staged(dir), ['build/kept', 'f', 'g', 'g2', 'h', 'new']);
  const left = state(dir);
  assert.deepEqual(left.toStage, []);
  assert.deepEqual(left.untracked, ['f/theirs']);
});

test('state: a rename seen only in the working tree stages both paths', () => {
  const dir = repo();
  fs.renameSync(path.join(dir, 'g'), path.join(dir, 'g2'));
  git(dir, ['add', '-N', '--', 'g2']);
  const out = state(dir);
  assert.deepEqual([...out.tracked].sort(), ['g', 'g2']);
  assert.deepEqual([...out.toStage].sort(), ['g', 'g2']);
});

test('state: a submodule with only dirty content is tracked and has nothing to stage', () => {
  const source = repo();
  const dir = repo();
  const names = ['modified', 'untracked', 'both', 'moved-on', 'moved-and-dirty', 'deleted'];
  for (const name of names) git(dir, ['-c', 'protocol.file.allow=always', 'submodule', 'add', '-q', source, name]);
  git(dir, ['commit', '-q', '-m', 'submodules']);
  const at = (name, file) => path.join(dir, name, file);
  fs.writeFileSync(at('modified', 'f'), 'dirty\n');
  fs.writeFileSync(at('untracked', 'extra'), 'dirty\n');
  fs.writeFileSync(at('both', 'f'), 'dirty\n');
  fs.writeFileSync(at('both', 'extra'), 'dirty\n');
  commit(path.join(dir, 'moved-on'), 'f', 'further\n');
  commit(path.join(dir, 'moved-and-dirty'), 'f', 'further\n');
  fs.writeFileSync(at('moved-and-dirty', 'h'), 'dirty\n');
  fs.rmSync(path.join(dir, 'deleted'), { recursive: true, force: true });

  const out = state(dir);
  assert.deepEqual([...out.tracked].sort(), [...names].sort());
  assert.deepEqual([...out.toStage].sort(), ['deleted', 'moved-and-dirty', 'moved-on']);
  assert.deepEqual(stage(dir, out.toStage, []), STAGED);
  git(dir, ['commit', '-q', '-m', 'saved']);
  assert.deepEqual(state(dir).toStage, []);
});

test('state: a conflicted merge', () => {
  const dir = diverged();
  git(dir, ['merge', 'topic'], { fails: true });
  assert.deepEqual(state(dir), { ...CLEAN, operation: 'merge', unmerged: ['f'] });
});

test('state: a merge resolved and not committed', () => {
  const dir = diverged();
  git(dir, ['merge', 'topic'], { fails: true });
  write(dir, 'f', 'resolved\n');
  git(dir, ['add', '--', 'f']);
  assert.deepEqual(state(dir), { ...CLEAN, operation: 'merge', tracked: ['f'] });
});

for (const backend of ['--merge', '--apply']) {
  test(`state: rebase ${backend} stopped by a conflict names its branch`, () => {
    const dir = diverged();
    git(dir, ['checkout', '-q', 'topic']);
    git(dir, ['rebase', backend, 'main'], { fails: true });
    const out = state(dir);
    assert.equal(out.operation, 'rebase');
    assert.equal(out.branch, null);
    assert.equal(out.rebaseBranch, 'topic');
    assert.deepEqual(out.unmerged, ['f']);
    assert.deepEqual(out.tracked, []);
  });
}

test('state: rebase stopped by edit, with nothing to resolve', () => {
  const dir = repo();
  git(dir, ['checkout', '-q', '-b', 'wip/x']);
  commit(dir, 'f', 'one\n');
  git(dir, ['-c', 'sequence.editor=sed -i.bak -e 1s/^pick/edit/', 'rebase', '-q', '-i', 'main']);
  assert.deepEqual(state(dir), { ...CLEAN, operation: 'rebase', branch: null, rebaseBranch: 'wip/x' });
});

test('state: rebase -r stopped on a merge reports rebase, not merge', () => {
  const dir = diverged();
  git(dir, ['checkout', '-q', '-b', 'side', 'main~1']);
  commit(dir, 'f', 'side\n');
  git(dir, ['checkout', '-q', 'topic']);
  git(dir, ['merge', 'side'], { fails: true });
  write(dir, 'f', 'merged\n');
  git(dir, ['add', '--', 'f']);
  git(dir, ['commit', '-q', '-m', 'merge side']);
  git(dir, ['checkout', '-q', 'main']);
  commit(dir, 'h', 'moved on\n');
  git(dir, ['checkout', '-q', 'topic']);
  git(dir, ['rebase', '-r', '--onto', 'main', 'main~2'], { fails: true });
  // The first stop is a plain pick; resolve until the rebase is inside the merge itself.
  for (let i = 0; i < 3 && !fs.existsSync(path.join(dir, '.git', 'MERGE_HEAD')); i += 1) {
    write(dir, 'f', `resolved ${i}\n`);
    git(dir, ['add', '--', 'f']);
    spawnSync('git', [...CONFIG, '-C', dir, 'rebase', '--continue'], { env: { ...ENV, GIT_EDITOR: 'true' } });
  }
  assert.ok(fs.existsSync(path.join(dir, '.git', 'MERGE_HEAD')), 'the rebase stopped on the merge');
  const out = state(dir);
  assert.equal(out.operation, 'rebase');
  assert.equal(out.rebaseBranch, 'topic');
});

test('state: an unfinished am', () => {
  const dir = diverged();
  const patch = path.join(tempDir(), 'topic.patch');
  fs.writeFileSync(patch, git(dir, ['format-patch', '--stdout', '-1', 'topic']));
  git(dir, ['am', patch], { fails: true });
  assert.deepEqual(state(dir), { ...CLEAN, operation: 'am' });
});

for (const operation of ['cherry-pick', 'revert']) {
  /** A repository where `<operation>` of two commits has just stopped on a conflict in the first. */
  const stopped = () => {
    const dir = repo();
    git(dir, ['checkout', '-q', '-b', 'topic']);
    commit(dir, 'f', 'one\n');
    commit(dir, 'h', 'two\n');
    if (operation === 'cherry-pick') {
      git(dir, ['checkout', '-q', 'main']);
      commit(dir, 'f', 'main\n');
      git(dir, ['cherry-pick', 'topic~1', 'topic'], { fails: true });
    } else {
      commit(dir, 'f', 'three\n');
      git(dir, ['revert', '--no-edit', 'topic~2', 'topic~1'], { fails: true });
    }
    return dir;
  };

  test(`state: ${operation} stopped by a conflict`, () => {
    const out = state(stopped());
    assert.equal(out.operation, operation);
    assert.deepEqual(out.unmerged, ['f']);
    assert.equal(out.rebaseBranch, null);
  });

  test(`state: ${operation} of two commits, stopped between them`, () => {
    const dir = stopped();
    write(dir, 'f', 'resolved\n');
    git(dir, ['add', '--', 'f']);
    git(dir, ['commit', '-q', '-m', 'resolved']);
    const head = operation === 'cherry-pick' ? 'CHERRY_PICK_HEAD' : 'REVERT_HEAD';
    assert.ok(!fs.existsSync(path.join(dir, '.git', head)), `${head} is gone`);
    const out = state(dir);
    assert.equal(out.operation, operation);
    assert.deepEqual(out.unmerged, []);
    assert.deepEqual(out.tracked, []);
  });
}

// With reftable CHERRY_PICK_HEAD and REVERT_HEAD are refs, with no file in the git dir.
const probe = spawnSync('git', ['init', '-q', '--ref-format=reftable', tempDir()], { env: ENV });
const noReftable = probe.status === 0 ? false : 'this git has no reftable';

for (const [operation, head] of [['cherry-pick', 'CHERRY_PICK_HEAD'], ['revert', 'REVERT_HEAD']]) {
  test(`state: reftable, ${operation} stopped by a conflict and then resolved but not committed`, { skip: noReftable }, () => {
    const dir = tempDir();
    git(dir, ['init', '-q', '--ref-format=reftable']);
    git(dir, ['symbolic-ref', 'HEAD', 'refs/heads/main']);
    commit(dir, 'f', 'base\n');
    git(dir, ['checkout', '-q', '-b', 'topic']);
    commit(dir, 'f', 'topic\n');
    if (operation === 'cherry-pick') {
      git(dir, ['checkout', '-q', 'main']);
      commit(dir, 'f', 'main\n');
      git(dir, ['cherry-pick', 'topic'], { fails: true });
    } else {
      commit(dir, 'f', 'later\n');
      git(dir, ['revert', '--no-edit', 'HEAD~1'], { fails: true });
    }
    assert.ok(!fs.existsSync(path.join(dir, '.git', head)), `${head} is not a file`);
    assert.equal(state(dir).operation, operation);
    assert.deepEqual(state(dir).unmerged, ['f']);

    write(dir, 'f', 'resolved\n');
    git(dir, ['add', '--', 'f']);
    const out = state(dir);
    assert.equal(out.operation, operation);
    assert.deepEqual(out.unmerged, []);
    assert.deepEqual(out.tracked, ['f']);
  });
}

test('state: a conflicted squash merge is unmerged paths with no operation', () => {
  const dir = diverged();
  git(dir, ['merge', '--squash', 'topic'], { fails: true });
  assert.deepEqual(state(dir), { ...CLEAN, unmerged: ['f'] });
});

test('state: a linked worktree reports its own operation, not the main checkout\'s', () => {
  const dir = diverged();
  const linked = path.join(tempDir(), 'linked');
  git(dir, ['worktree', 'add', '-q', linked, 'topic']);
  git(linked, ['merge', 'main'], { fails: true });
  assert.equal(state(linked).operation, 'merge');
  assert.equal(state(linked).branch, 'topic');
  assert.deepEqual(state(dir), CLEAN);
});

test('state: an inherited GIT_DIR does not redirect it', () => {
  const dir = repo();
  const other = diverged();
  git(other, ['merge', 'topic'], { fails: true });
  const env = { ...ENV, GIT_DIR: path.join(other, '.git'), GIT_WORK_TREE: other };
  assert.deepEqual(cli('state', { dir }, env), CLEAN);
});

test('state: a directory that is not a repository, a subdirectory and a missing dir are errors', () => {
  const plain = tempDir();
  const dir = repo();
  write(dir, 'sub/x', 'x\n');
  for (const input of [{ dir: plain }, { dir: path.join(dir, 'sub') }, { dir: path.join(plain, 'gone') }, {}, { dir: '' }]) {
    const out = cli('state', input);
    assert.equal(out.ok, false, JSON.stringify(input));
    assert.equal(typeof out.error, 'string');
  }
});

test('an unknown subcommand is an error', () => {
  assert.equal(cli('clean', {}).ok, false);
});

// ---- stage ----

const STAGED = { ok: true, staged: true, skipped: [] };
const NOTHING = { ok: true, staged: false, skipped: [] };
const porcelain = (dir) => git(dir, ['status', '--porcelain', '--untracked-files=all', '-z']);

test('stage: paths with spaces, non-ASCII and pathspec characters are taken literally', () => {
  const dir = repo();
  commit(dir, 'dir é/a b', 'one\n');
  commit(dir, '[x].txt', 'one\n');
  commit(dir, 'x.txt', 'one\n');
  write(dir, 'dir é/a b', 'two\n');
  write(dir, '[x].txt', 'two\n');
  write(dir, 'x.txt', 'two\n');
  write(dir, 'new é/-n f', 'new\n');
  write(dir, '[y]', 'new\n');
  write(dir, 'y', 'theirs\n');

  assert.deepEqual(stage(dir, ['dir é/a b', '[x].txt'], ['new é/-n f', '[y]']), STAGED);
  assert.deepEqual(staged(dir), ['[x].txt', '[y]', 'dir é/a b', 'new é/-n f']);
  const left = state(dir);
  assert.deepEqual(left.toStage, ['x.txt']);
  assert.deepEqual(left.untracked, ['y']);
});

test('stage: empty lists stage nothing, and staged says whether the index differs from HEAD', () => {
  const dir = repo();
  assert.deepEqual(stage(dir, [], []), NOTHING);
  write(dir, 'f', 'changed\n');
  write(dir, 'new', 'new\n');
  assert.deepEqual(stage(dir, [], []), NOTHING);
  assert.deepEqual(staged(dir), []);
  assert.deepEqual(stage(dir, [], ['new']), STAGED);
  assert.deepEqual(staged(dir), ['new']);
  assert.deepEqual(stage(dir, [], []), STAGED);
  assert.deepEqual(state(dir).toStage, ['f']);
});

test('stage: an unfinished merge is refused, conflicted or resolved, and the index is left alone', () => {
  const dir = diverged();
  git(dir, ['merge', 'topic'], { fails: true });
  write(dir, 'new', 'new\n');
  const refused = () => {
    const before = porcelain(dir);
    const out = stage(dir, [], ['new']);
    assert.equal(out.ok, false);
    assert.match(out.error, /unfinished merge|unmerged/);
    assert.equal(porcelain(dir), before);
  };
  refused();
  write(dir, 'f', 'resolved\n');
  refused();
  git(dir, ['add', '--', 'f']);
  refused();
});

test('stage: unmerged paths with no operation are refused', () => {
  const dir = diverged();
  git(dir, ['merge', '--squash', 'topic'], { fails: true });
  const before = porcelain(dir);
  const out = stage(dir, ['f'], []);
  assert.equal(out.ok, false);
  assert.match(out.error, /unmerged/);
  assert.equal(porcelain(dir), before);
});

test('stage: a dir that state refuses, a missing list and a bad path are errors', () => {
  const dir = repo();
  write(dir, 'sub/x', 'x\n');
  write(dir, 'f', 'changed\n');
  const lists = { tracked: [], untracked: [] };
  const inputs = [
    { dir: path.join(dir, 'sub'), ...lists },
    { dir: tempDir(), ...lists },
    { ...lists },
    { dir, untracked: [] },
    { dir, tracked: [] },
    { dir, tracked: 'f', untracked: [] },
    { dir, tracked: [''], untracked: [] },
    { dir, tracked: [], untracked: [1] },
    { dir, tracked: ['f\0sub/x'], untracked: [] },
  ];
  for (const input of inputs) {
    const out = cli('stage', input);
    assert.equal(out.ok, false, JSON.stringify(input));
    assert.match(out.error, /root of a worktree|^usage: stage/, JSON.stringify(input));
  }
  assert.deepEqual(staged(dir), []);
});

test('stage: `.`, a directory name and a pattern are not files, so they take nothing and come back skipped', () => {
  const dir = repo();
  write(dir, 'new/theirs', 'theirs\n');
  write(dir, 'loose', 'theirs\n');
  const names = ['.', 'new', 'new/', '*'];
  assert.deepEqual(stage(dir, ['.'], names), { ok: true, staged: false, skipped: ['.', ...names] });
  assert.deepEqual(staged(dir), []);
});

test('stage: a name that state does not list is skipped and the other paths are staged', () => {
  const dir = repo();
  commit(dir, '.gitignore', '*.log\n');
  write(dir, 'f', 'changed\n');
  write(dir, 'new', 'new\n');
  write(dir, 'build.log', 'ignored\n');
  const out = stage(dir, ['f', 'h', 'mistyped'], ['created-then-deleted', 'new', 'build.log']);
  assert.deepEqual(out, { ok: true, staged: true, skipped: ['h', 'mistyped', 'created-then-deleted', 'build.log'] });
  assert.deepEqual(staged(dir), ['f', 'new']);
});

const noSymlinks = process.platform === 'win32' ? 'needs a POSIX symlink' : false;

test('stage: paths under a tracked directory replaced by a symlink are skipped and do not block the rest', { skip: noSymlinks }, () => {
  const dir = repo();
  commit(dir, 'd/x', 'x\n');
  fs.renameSync(path.join(dir, 'd'), path.join(dir, 'moved'));
  fs.symlinkSync('moved', path.join(dir, 'd'));
  write(dir, 'f', 'changed\n');
  write(dir, 'mine', 'new\n');
  const { toStage } = state(dir);
  assert.deepEqual([...toStage].sort(), ['d/x', 'f']);
  assert.deepEqual(stage(dir, toStage, ['d/new', 'mine']), { ok: true, staged: true, skipped: ['d/x', 'd/new'] });
  assert.deepEqual(staged(dir), ['f', 'mine']);
});

test('stage: a listed path that git refuses is an error that names it, past any warning', () => {
  const dir = repo();
  git(dir, ['config', 'core.autocrlf', 'input']);
  write(dir, 'crlf', 'one\r\n');
  git(dir, ['init', '-q', 'empty repo']);
  write(dir, 'empty repo/a', 'a\n');
  const { untracked } = state(dir);
  assert.deepEqual([...untracked].sort(), ['crlf', 'empty repo/']);
  const out = stage(dir, [], untracked);
  assert.equal(out.ok, false);
  assert.match(out.error, /empty repo/);
});

// ---- find ----

/** `diverged()` with a linked worktree on `wip/dev`, which holds `topic`'s commit. */
function withWorktree() {
  const main = diverged();
  git(main, ['branch', 'wip/dev', 'topic']);
  const linked = path.join(tempDir(), 'wip dev é');
  git(main, ['worktree', 'add', '-q', linked, 'wip/dev']);
  return { main, linked };
}

const NONE = { ok: true, dir: null, via: null, isMain: false, stale: null };

test('find: by branch, from the main checkout or any other worktree', () => {
  const { main, linked } = withWorktree();
  for (const from of [main, linked]) {
    assert.deepEqual(cli('find', { main: from, branch: 'wip/dev' }), { ...NONE, dir: linked, via: 'branch' });
  }
});

test('find: the main checkout', () => {
  const { main, linked } = withWorktree();
  assert.deepEqual(cli('find', { main: linked, branch: 'main' }), { ...NONE, dir: main, via: 'branch', isMain: true });
});

test('find: a branch with no worktree', () => {
  const { main } = withWorktree();
  assert.deepEqual(cli('find', { main, branch: 'topic' }), NONE);
  assert.deepEqual(cli('find', { main, branch: 'no/such' }), NONE);
});

test('find: a worktree whose unfinished rebase is of the branch', () => {
  const { main, linked } = withWorktree();
  git(linked, ['rebase', 'main'], { fails: true });
  assert.deepEqual(cli('find', { main, branch: 'wip/dev' }), { ...NONE, dir: linked, via: 'rebase' });
});

test('find: the main checkout in the middle of a rebase of the branch', () => {
  const main = diverged();
  git(main, ['checkout', '-q', 'topic']);
  git(main, ['rebase', 'main'], { fails: true });
  assert.deepEqual(cli('find', { main, branch: 'topic' }), { ...NONE, dir: main, via: 'rebase', isMain: true });
});

test('find: a registration whose directory is gone is stale', () => {
  const { main, linked } = withWorktree();
  fs.rmSync(linked, { recursive: true, force: true });
  assert.deepEqual(cli('find', { main, branch: 'wip/dev' }), { ...NONE, stale: linked });
});

test('find: a gone directory that was rebasing the branch is stale too', () => {
  const { main, linked } = withWorktree();
  git(linked, ['rebase', 'main'], { fails: true });
  fs.rmSync(linked, { recursive: true, force: true });
  assert.deepEqual(cli('find', { main, branch: 'wip/dev' }), { ...NONE, stale: linked });
});

test('find: a directory that is not a repository and missing fields are errors', () => {
  const { main } = withWorktree();
  for (const input of [{ main: tempDir(), branch: 'main' }, { main }, { branch: 'main' }]) {
    const out = cli('find', input);
    assert.equal(out.ok, false, JSON.stringify(input));
    assert.equal(typeof out.error, 'string');
  }
});

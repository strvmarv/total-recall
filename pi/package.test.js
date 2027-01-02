import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { SHIM_TEST_TARGETS } from '../scripts/run-shim-tests.js';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const pkg = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));

test('pi manifest declares exactly the extension and it exists', () => {
  assert.deepEqual(pkg.pi, { extensions: ['./pi/extension.js'] });
  assert.ok(fs.existsSync(path.join(root, 'pi', 'extension.js')));
});

test('pi manifest declares no skills (a skill would be advertised to subagent children too)', () => {
  assert.equal(pkg.pi.skills, undefined);
});

test('files ships what the extension reads at runtime', () => {
  // hooks/: the extension imports hooks/live-marker/write-marker.js.
  for (const dir of ['pi/', 'skills/', 'scripts/', 'bin/', 'hooks/']) assert.ok(pkg.files.includes(dir), dir);
});

test('files ships the develop skill and the reviewer agents it dispatches', () => {
  assert.ok(pkg.files.includes('skills/'));
  assert.ok(pkg.files.includes('agents/'));
  for (const f of [
    ['skills', 'develop', 'SKILL.md'],
    ['agents', 'adversarial-reviewer.md'],
    ['agents', 'counterexample-reviewer.md'],
  ]) assert.ok(fs.existsSync(path.join(root, ...f)), f.join('/'));
});

test('the develop skill is reached by the extension command, not by a manifest skill', () => {
  assert.ok(fs.existsSync(path.join(root, 'skills', 'develop', 'SKILL.md')));
  assert.equal(pkg.pi.skills, undefined);
  assert.deepEqual(Object.keys(pkg.pi), ['extensions']);
});

test('files ships the sync-setup skill, which no manifest key of pi declares', () => {
  assert.ok(pkg.files.includes('skills/'));
  assert.ok(fs.existsSync(path.join(root, 'skills', 'sync-setup', 'SKILL.md')));
  assert.equal(pkg.pi.skills, undefined);
});

test('the sync-setup skill has its front matter and both ways to run the shipped engine', () => {
  const text = fs.readFileSync(path.join(root, 'skills', 'sync-setup', 'SKILL.md'), 'utf8').replace(/\r\n/g, '\n');
  const frontMatter = /^---\n([\s\S]*?)\n---\n/.exec(text)?.[1] ?? '';
  assert.match(frontMatter, /^name: sync-setup$/m);
  assert.match(frontMatter, /^description: \S.*$/m);
  assert.ok(text.includes('node "<skill dir>/../../bin/start.js"'));
  assert.ok(text.includes('node "<skill dir>/../../cursor/cli.js"'));
});

test('the sync-setup skill states the rules its review asked for', () => {
  const text = fs.readFileSync(path.join(root, 'skills', 'sync-setup', 'SKILL.md'), 'utf8').replace(/\r\n/g, '\n');
  const section = (from, to) => {
    const start = text.indexOf(from);
    const end = text.indexOf(to);
    assert.ok(start >= 0 && end > start, `${from} .. ${to}`);
    return text.slice(start, end);
  };
  const running = section('## Running the commands', '## Steps');
  assert.match(running, /Every `total-recall` command in this file, `total-recall status` included, runs the same way/);
  assert.match(section('## Steps', '### 1.'), /turn sync off or to answer a review item.*\[Later requests\]/);
  assert.match(section('### 5.', '### 6.'), /after `init --url`.*another address/);
  const run = section('### 6.', '### 7.');
  assert.match(run, /neither `ok` nor `repo-exists`/);
  assert.match(run, /report `status`, `message` and `next`, do not run `total-recall sync now`, and stop there/);
  assert.match(run, /Do not go on to step 7 or 8.*another `init` or `join` \(the same form once the person has fixed the cause, or a different one\).*they confirm it \(back to step 4\).*`repo-exists`, go to step 5/);
  assert.match(run, /When `status` is `ok` and `firstSync\.status`/);
  const later = text.slice(text.indexOf('## Later requests'));
  assert.match(later, /`decline` keeps the text pinned on this machine and sends it back at the next sync/);
  assert.match(later, /edited here.*do not answer/);
  assert.match(later, /deleted on this machine.*unpinned/);
  assert.match(later, /without its pin, `restore` also removes the pin on the other machine/);
  assert.match(later, /new temporary file.*delete it/);
});

test('the sync-setup skill and the guide keep the points of the final review', () => {
  const read = (...f) => fs.readFileSync(path.join(root, ...f), 'utf8').replace(/\r\n/g, '\n');
  const skill = read('skills', 'sync-setup', 'SKILL.md');
  assert.match(skill, /\| `public-repo` \|.*`total-recall sync doctor --name <repo> --json`.*step 4/);
  assert.match(skill, /\| `needs-auth` \|.*address.*step 4/);
  assert.match(skill, /\| `failed` \|.*`message`.*[Ss]top/);
  assert.match(skill, /long timeout.*After no output from `init` or `join`, run `total-recall sync status --json` and `total-recall sync doctor --json`/);
  assert.match(skill, /If an answer is refused, show the item again and ask the person again; never reuse an earlier answer with a new hash\./);
  assert.match(skill, /`firstSync\.counts`.*`counts` of the `total-recall sync now` rerun/);
  const guide = read('docs', 'git-sync.md');
  assert.match(guide, /On Windows.*Git Bash.*a machine known to hold it/);
  assert.match(guide, /\| `public-repo` \|.*`total-recall sync doctor --name <repo>`.*`total-recall sync init --url <address>`/);
  assert.match(guide, /git clone <address> after2 && git -C after2 log --all --oneline -S'<piece>'/);
  assert.match(guide, /`after` and `after2`\. Delete them/);
  assert.match(guide, /`total-recall sync init \[--name <repo>\] --use-existing`.*same name/);
});

test('the sync-setup skill and the guide keep the points of the second review', () => {
  const read = (...f) => fs.readFileSync(path.join(root, ...f), 'utf8').replace(/\r\n/g, '\n');
  const skill = read('skills', 'sync-setup', 'SKILL.md');
  assert.match(skill, /`mode` is `git` and `join` is `joined`, go to step 3 whatever the `status`/);
  assert.match(skill, /another repository.*`total-recall sync leave` first/);
  assert.match(skill, /`mode` is `git` and `join` is `joined`, run `total-recall sync now --json`, then do steps 7 and 8.*[Oo]therwise.*step 4/);
  assert.match(skill, /After this leave.*new name.*`total-recall sync doctor --name <repo> --json`.*new address goes straight to step 4.*old repository does not block.*step 1/);
  assert.match(skill, /never say that nothing arrived from a rerun alone/);
  const guide = read('docs', 'git-sync.md');
  assert.match(guide, /\| `failed` \|.*no `status:` line/);
  assert.match(guide, /delete the `check` folder first/);
  assert.match(guide, /prints anything, delete `purge` and `after`.*step again/);
});

test('keywords include pi-package (eligibility for the pi package gallery)', () => {
  assert.ok(pkg.keywords.includes('pi-package'));
});

test('test:shim runs the pi tests and no dependency was added', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('pi/'));
  assert.equal(pkg.dependencies, undefined);
});

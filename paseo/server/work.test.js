import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { createWork, runCommand } from './work.js';

const DIR = path.join(os.tmpdir(), 'repo');
const node = (number, updatedAt = '2026-12-01T00:00:00Z') => ({ number, title: `t${number}`, updatedAt });
const data = (searches) => ({ code: 0, stdout: JSON.stringify({ data: searches }) });
const found = (nodes, issueCount = nodes.length) => ({ issueCount, nodes });
const EMPTY = data({ pull0: found([]), pull1: found([]), issue0: found([]), issue1: found([]) });

/** A `run` that answers for git and gh, and keeps what it was asked. */
function fake({ origin = { code: 0, stdout: 'git@github.com:o/r.git\n' }, gh = EMPTY } = {}) {
  const calls = [];
  const run = async (file, args) => {
    calls.push([file, args]);
    return file === 'git' ? origin : gh;
  };
  return { run, calls };
}
const lists = (options, ask) => createWork({ run: fake(options).run }).lists({ projectDir: DIR, mine: false, issues: true, pulls: true, ...ask });

test('not a github.com origin', async () => {
  const { run, calls } = fake({ origin: { code: 0, stdout: 'git@gitlab.com:o/r.git\n' } });
  assert.deepEqual(await createWork({ run }).lists({ projectDir: DIR, mine: false, issues: true, pulls: true }), { state: 'noRepo' });
  assert.deepEqual(calls.map(([file]) => file), ['git']);
});

test('git fails, or there is no folder to ask about', async () => {
  assert.deepEqual(await lists({ origin: { code: 128, stdout: '' } }), { state: 'noRepo' });
  const { run, calls } = fake();
  for (const projectDir of ['', 'relative/dir']) {
    assert.deepEqual(await createWork({ run }).lists({ projectDir, mine: false, issues: true, pulls: true }), { state: 'noRepo' });
  }
  assert.equal(calls.length, 0);
});

test('gh is not installed, or signed out', async () => {
  assert.deepEqual(await lists({ gh: { code: 'ENOENT', stdout: '' } }), { state: 'noGh' });
  assert.deepEqual(await lists({ gh: { code: 4, stdout: '' } }), { state: 'signedOut' });
});

test('a failed or unreadable answer', async () => {
  for (const gh of [
    { code: 1, stdout: '' },
    { code: null, stdout: '' },
    { code: 0, stdout: 'x' },
    { code: 0, stdout: JSON.stringify({ errors: [{}], data: { pull0: found([]), issue0: found([]) } }) },
    data({ pull0: found([]) }),
  ]) {
    assert.deepEqual(await lists({ gh }), { state: 'failed' }, gh.stdout);
  }
});

test('both lists off asks nothing', async () => {
  const { run, calls } = fake();
  assert.deepEqual(await createWork({ run }).lists({ projectDir: DIR, mine: false, issues: false, pulls: false }), { state: 'off' });
  assert.equal(calls.length, 0);
});

test('one list off is not asked for', async () => {
  const { run, calls } = fake();
  const answer = await createWork({ run }).lists({ projectDir: DIR, mine: false, issues: false, pulls: true });
  assert.equal(answer.issues, null);
  assert.deepEqual(answer.pulls, { rows: [], more: null });
  assert.ok(!calls[1][1].join(' ').includes('is:issue'));
});

test('ready', async () => {
  const gh = data({ pull0: found([node(1)], 4), issue0: found([node(2)]) });
  const answer = await lists({ gh });
  assert.equal(answer.state, 'ready');
  assert.equal(answer.repo, 'o/r');
  assert.deepEqual(answer.pulls.rows.map((row) => row.url), ['https://github.com/o/r/pull/1']);
  assert.deepEqual(answer.pulls.more, { count: 3, href: 'https://github.com/o/r/pulls' });
  assert.deepEqual(answer.issues.rows.map((row) => row.number), [2]);
  assert.equal(answer.issues.more, null);
});

test('gh is asked for each search as a variable, on github.com', async () => {
  const { run, calls } = fake();
  await createWork({ run }).lists({ projectDir: DIR, mine: false, issues: true, pulls: true });
  assert.deepEqual(calls[0], ['git', ['-C', DIR, 'remote', 'get-url', 'origin']]);
  const args = calls[1][1];
  assert.deepEqual(args.slice(0, 4), ['api', 'graphql', '--hostname', 'github.com']);
  assert.ok(args.includes('pull0=repo:o/r is:pr is:open sort:updated-desc'));
  assert.ok(args.includes('issue0=repo:o/r is:issue is:open sort:updated-desc'));
  assert.ok(args.some((one) => one.startsWith('query=query($') && one.includes('type:ISSUE,first:50')));
});

test('mine merges both searches', async () => {
  const older = node(1, '2026-01-01T00:00:00Z');
  const newer = node(2, '2026-02-01T00:00:00Z');
  const gh = data({ pull0: found([older, newer]), pull1: found([newer]), issue0: found([node(3)], 80), issue1: found([]) });
  const { run, calls } = fake({ gh });
  const answer = await createWork({ run }).lists({ projectDir: DIR, mine: true, issues: true, pulls: true });
  assert.deepEqual(answer.pulls.rows.map((row) => row.number), [2, 1]);
  assert.equal(answer.pulls.more, null);
  assert.deepEqual(answer.issues.more, { count: null, href: 'https://github.com/o/r/issues' });
  assert.ok(calls[1][1].includes('pull0=repo:o/r is:pr is:open sort:updated-desc author:@me'));
  assert.ok(calls[1][1].includes('pull1=repo:o/r is:pr is:open sort:updated-desc assignee:@me'));
});

test('mine keeps the 50 updated last', async () => {
  const many = (from, month) => Array.from({ length: 30 }, (_, i) => node(from + i, `2026-0${month}-01T00:00:00Z`));
  const gh = data({ pull0: found(many(1, 1)), pull1: found(many(100, 2)), issue0: found([]), issue1: found([]) });
  const answer = await lists({ gh }, { mine: true });
  assert.equal(answer.pulls.rows.length, 50);
  assert.equal(answer.pulls.rows[0].number, 100);
  assert.equal(answer.pulls.more.count, null);
});

test('the real runner never rejects', async () => {
  const run = runCommand({ home: os.tmpdir(), env: process.env });
  assert.deepEqual(await run('tr-no-such-command', []), { code: 'ENOENT', stdout: '' });
  assert.deepEqual(await run(process.execPath, ['-e', 'process.stdout.write("a");process.exit(4)']), { code: 4, stdout: 'a' });
  const { stdout } = await run(process.execPath, ['-e', 'process.stdout.write(process.env.GH_PROMPT_DISABLED+" "+process.cwd())']);
  assert.ok(stdout.startsWith('1 '));
});

test('a repository gh cannot see is not an empty one', async () => {
  const stdout = JSON.stringify({
    data: { repository: null, pull0: found([]), issue0: found([]) },
    errors: [{ type: 'NOT_FOUND', path: ['repository'] }],
  });
  assert.deepEqual(await lists({ gh: { code: 1, stdout } }), { state: 'noAccess' });
});

test('the repository is asked for beside the searches', async () => {
  const { run, calls } = fake();
  await createWork({ run }).lists({ projectDir: DIR, mine: false, issues: true, pulls: true });
  const args = calls[1][1];
  assert.ok(args.includes('owner=o') && args.includes('name=r'));
  assert.ok(args.some((one) => one.includes('repository(owner:$owner,name:$name){id}')));
});

test('git is not installed', async () => {
  assert.deepEqual(await lists({ origin: { code: 'ENOENT', stdout: '' } }), { state: 'noGit' });
});

test('an expired sign-in is a sign-in to renew', async () => {
  const stdout = JSON.stringify({ message: 'Bad credentials', status: '401' });
  assert.deepEqual(await lists({ gh: { code: 1, stdout } }), { state: 'signedOut' });
});

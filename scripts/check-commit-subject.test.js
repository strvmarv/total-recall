// scripts/check-commit-subject.test.js — tests for scripts/check-commit-subject.js (the report after a merge:
// is the commit on main a conventional title).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { checkCommitSubject, main } from './check-commit-subject.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

test('a squash commit subject is valid with or without the (#number) the merge appends', () => {
  const cases = [
    ['feat: add x', { type: 'feat', scope: null, breaking: false, subject: 'add x' }],
    ['feat: add x (#12)', { type: 'feat', scope: null, breaking: false, subject: 'add x' }],
    ['fix(panel)!: x (#1234)', { type: 'fix', scope: 'panel', breaking: true, subject: 'x' }],
    ['chore: release 4.14.0 (#253)', { type: 'chore', scope: null, breaking: false, subject: 'release 4.14.0' }],
    ['chore: release 4.14.0', { type: 'chore', scope: null, breaking: false, subject: 'release 4.14.0' }],
    ['revert: feat: x (#5)', { type: 'revert', scope: null, breaking: false, subject: 'feat: x' }],
  ];
  for (const [message, expected] of cases) {
    assert.deepEqual(checkCommitSubject(message), { ok: true, ...expected }, message);
  }
});

test('only the first line counts: a body, a footer or a CRLF line ending does not matter', () => {
  assert.equal(checkCommitSubject('feat: x\n\nbody text\nRelease-As: 4.14.0').ok, true);
  assert.equal(checkCommitSubject('chore: release 4.14.0\n\nRelease-As: 4.14.0\n').ok, true);
  assert.equal(checkCommitSubject('feat: x (#7)\r\n\r\nbody\r\n').ok, true);
  assert.equal(checkCommitSubject('feat: x\rmore').ok, false, 'a lone CR is not a line ending here');
});

test('a 200-character title plus the suffix the merge appends is valid, 201 is not', () => {
  assert.equal(checkCommitSubject(`feat: ${'a'.repeat(194)} (#12345)`).ok, true);
  assert.equal(checkCommitSubject(`feat: ${'a'.repeat(195)} (#12345)`).ok, false);
});

test('the suffix is dropped once and only at the end of the line', () => {
  assert.equal(checkCommitSubject('feat: x (#1) (#2)').subject, 'x (#1)');
  assert.equal(checkCommitSubject('feat: x (#1) y').subject, 'x (#1) y');
  assert.equal(checkCommitSubject('feat: x (#)').subject, 'x (#)');
  assert.equal(checkCommitSubject('feat: (#5)').ok, false, 'nothing is left of the subject');
});

test('subjects that are not type(scope)!: subject are refused', () => {
  const bad = [
    'Revert "feat: x" (#5)',
    'Merge pull request #5 from a/b',
    'release: v4.13.0; panel shows the tokens (#246)',
    'A merge that deserves a release (#250)',
    'Bump x from 1 to 2 (#9)',
    'wip: x',
    'feat:no space',
    '\nfeat: x',
    ' feat: x',
    'feat: x \n',
    '',
    null,
    undefined,
    42,
  ];
  for (const message of bad) {
    const r = checkCommitSubject(message);
    assert.equal(r.ok, false, String(message));
    assert.match(r.problem, /type\(scope\)!: subject/, String(message));
  }
});

test('main: a valid message exits 0', () => {
  const r = main([], { COMMIT_MESSAGE: 'ci: A rate-limited model download rarely fails CI or a release (#252)' });
  assert.equal(r.code, 0);
  assert.doesNotMatch(r.out, /::error/);
  assert.match(r.out, /commit subject OK: ci/);
});

test('main: an invalid message exits 1 with an error annotation that never echoes the text', () => {
  const secret = 'Totally-Unique-Subject-Text 12345';
  const r = main([], { COMMIT_MESSAGE: `${secret} (#9)\n\nbody` });
  assert.equal(r.code, 1);
  assert.ok(r.out.startsWith('::error'));
  assert.match(r.out, /Commit subject/);
  assert.ok(!r.out.includes(secret));
  assert.ok(!r.err.includes(secret));
  assert.ok(!r.out.includes('Totally'));
});

test('main: an unset or empty COMMIT_MESSAGE exits 2', () => {
  assert.equal(main([], {}).code, 2);
  assert.equal(main([], { COMMIT_MESSAGE: undefined }).code, 2);
  assert.equal(main([], { COMMIT_MESSAGE: '' }).code, 2);
  assert.equal(main(undefined, undefined).code, 2);
});

test('the message is read from the environment only, never from an argument', () => {
  const r = main(['feat: from the command line'], {});
  assert.equal(r.code, 2);
});

test('the command line runs the check when executed', () => {
  const script = fileURLToPath(new URL('./check-commit-subject.js', import.meta.url));
  const ok = spawnSync(process.execPath, [script], { env: { ...process.env, COMMIT_MESSAGE: 'fix: y (#3)\n\nbody' }, encoding: 'utf8' });
  assert.equal(ok.status, 0);
  const bad = spawnSync(process.execPath, [script], { env: { ...process.env, COMMIT_MESSAGE: 'nope (#3)' }, encoding: 'utf8' });
  assert.equal(bad.status, 1);
  assert.match(bad.stdout, /^::error/);
  const unset = { ...process.env };
  delete unset.COMMIT_MESSAGE;
  assert.equal(spawnSync(process.execPath, [script], { env: unset, encoding: 'utf8' }).status, 2);
});

test('the test file is registered in SHIM_TEST_TARGETS', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/check-commit-subject.test.js'));
});

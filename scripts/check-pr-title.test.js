// scripts/check-pr-title.test.js — tests for scripts/check-pr-title.js (the pull request title rule).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { TYPES, checkPrTitle, main } from './check-pr-title.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

test('TYPES lists the accepted commit types', () => {
  assert.deepEqual(TYPES, ['feat', 'fix', 'perf', 'refactor', 'docs', 'test', 'build', 'ci', 'chore', 'revert', 'style']);
});

test('valid titles parse into type, scope, breaking and subject', () => {
  const cases = [
    ['feat: add x', { type: 'feat', scope: null, breaking: false, subject: 'add x' }],
    ['fix(panel): x', { type: 'fix', scope: 'panel', breaking: false, subject: 'x' }],
    ['feat!: x', { type: 'feat', scope: null, breaking: true, subject: 'x' }],
    ['fix(api)!: x', { type: 'fix', scope: 'api', breaking: true, subject: 'x' }],
    ['chore(deps-dev): bump vite', { type: 'chore', scope: 'deps-dev', breaking: false, subject: 'bump vite' }],
    ['ci: automate releases', { type: 'ci', scope: null, breaking: false, subject: 'automate releases' }],
    ['chore: release 4.14.0', { type: 'chore', scope: null, breaking: false, subject: 'release 4.14.0' }],
  ];
  for (const [title, expected] of cases) {
    assert.deepEqual(checkPrTitle(title), { ok: true, ...expected }, title);
  }
});

test('a title of exactly 200 characters is accepted', () => {
  assert.equal(checkPrTitle(`feat: ${'a'.repeat(194)}`).ok, true);
});

test('invalid titles are refused and the problem names the accepted form', () => {
  const bad = [
    'A merge that deserves a release',
    'Revert "feat: x"',
    'Bump x from 1 to 2',
    'feat:no space',
    'Feat: x',
    'feat(): x',
    'feat: ',
    'wip: x',
    ' feat: x',
    'feat: x ',
    'feat: x\nmore',
    'feat: x\r\nmore',
    `feat: ${'a'.repeat(195)}`,
    '',
    null,
    undefined,
    42,
    { title: 'feat: x' },
  ];
  for (const title of bad) {
    const r = checkPrTitle(title);
    assert.equal(r.ok, false, String(title));
    assert.match(r.problem, /type\(scope\)!: subject/, String(title));
  }
});

test('main: a valid title exits 0', () => {
  const r = main([], { PR_TITLE: 'feat: x' });
  assert.equal(r.code, 0);
  assert.doesNotMatch(r.out, /::error/);
});

test('main: an invalid title exits 1 with an error annotation that never echoes the title', () => {
  const secret = 'Totally-Unique-Title-Text 12345';
  const r = main([], { PR_TITLE: secret });
  assert.equal(r.code, 1);
  assert.ok(r.out.startsWith('::error'));
  assert.ok(!r.out.includes(secret));
  assert.ok(!r.err.includes(secret));
  assert.ok(!r.out.includes('Totally'));
});

test('main: a missing PR_TITLE exits 2', () => {
  assert.equal(main([], {}).code, 2);
  assert.equal(main([], { PR_TITLE: undefined }).code, 2);
});

test('the command line runs the check when executed', () => {
  const script = fileURLToPath(new URL('./check-pr-title.js', import.meta.url));
  const ok = spawnSync(process.execPath, [script], { env: { ...process.env, PR_TITLE: 'fix: y' }, encoding: 'utf8' });
  assert.equal(ok.status, 0);
  const bad = spawnSync(process.execPath, [script], { env: { ...process.env, PR_TITLE: 'nope' }, encoding: 'utf8' });
  assert.equal(bad.status, 1);
  assert.match(bad.stdout, /^::error/);
});

test('the test file is registered in SHIM_TEST_TARGETS', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/check-pr-title.test.js'));
});

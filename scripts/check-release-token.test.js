// scripts/check-release-token.test.js — tests for scripts/check-release-token.js (the admin check of the
// release credential).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { checkToken, main } from './check-release-token.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

const FAKE_TOKEN = 'ghp_FAKEFAKEFAKEFAKEFAKEFAKEFAKEFAKE0123';

/** A fake gh runner: answers by the api path, records the calls. */
function fakeRun({ login = 'releaser\n', admin = 'true\n', loginStatus = 0, adminStatus = 0 } = {}) {
  const calls = [];
  const run = (args) => {
    calls.push(args);
    if (args.includes('user')) return { status: loginStatus, stdout: loginStatus === 0 ? login : '' };
    return { status: adminStatus, stdout: adminStatus === 0 ? admin : '' };
  };
  return { run, calls };
}

test('an admin credential is ok and the login is returned', () => {
  const { run, calls } = fakeRun();
  const r = checkToken({ run, repository: 'strvmarv/total-recall' });
  assert.equal(r.ok, true);
  assert.equal(r.login, 'releaser');
  assert.deepEqual(calls, [
    ['api', 'user', '--jq', '.login'],
    ['api', 'repos/strvmarv/total-recall', '--jq', '.permissions.admin'],
  ]);
});

test('a credential that is not an admin is not ok', () => {
  const r = checkToken({ run: fakeRun({ admin: 'false\n' }).run, repository: 'o/r' });
  assert.equal(r.ok, false);
  assert.equal(r.login, 'releaser');
  assert.match(r.message, /not an admin/);
});

test('a gh failure or an empty login is not ok', () => {
  assert.equal(checkToken({ run: fakeRun({ loginStatus: 1 }).run, repository: 'o/r' }).ok, false);
  assert.equal(checkToken({ run: fakeRun({ adminStatus: 1 }).run, repository: 'o/r' }).ok, false);
  const empty = checkToken({ run: fakeRun({ login: '\n' }).run, repository: 'o/r' });
  assert.equal(empty.ok, false);
  assert.equal(empty.login, null);
  assert.equal(checkToken({ run: fakeRun({ login: 'a b\n' }).run, repository: 'o/r' }).ok, false);
  assert.equal(checkToken({ run: () => { throw new Error('boom'); }, repository: 'o/r' }).ok, false);
});

test('anything but the word true for admin is not ok', () => {
  for (const admin of ['', 'null\n', 'True', 'yes']) {
    assert.equal(checkToken({ run: fakeRun({ admin }).run, repository: 'o/r' }).ok, false, JSON.stringify(admin));
  }
});

test('main: exit 0 with the login for an admin, never the token', () => {
  const env = { GITHUB_REPOSITORY: 'strvmarv/total-recall', GH_TOKEN: FAKE_TOKEN };
  const r = main([], env, { run: fakeRun().run });
  assert.equal(r.code, 0);
  assert.match(r.out, /releaser/);
  assert.ok(!r.out.includes(FAKE_TOKEN) && !r.err.includes(FAKE_TOKEN));
});

test('main: exit 1 with an ::error:: when the credential is not an admin, never the token', () => {
  const env = { GITHUB_REPOSITORY: 'strvmarv/total-recall', GH_TOKEN: FAKE_TOKEN };
  const r = main([], env, { run: fakeRun({ admin: 'false' }).run });
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::.*not an admin of the repository/);
  assert.ok(!r.out.includes(FAKE_TOKEN) && !r.err.includes(FAKE_TOKEN));
  // A runner that leaks the token into its own failure text does not reach the output.
  const leaky = main([], env, { run: () => { throw new Error(`failed with ${FAKE_TOKEN}`); } });
  assert.equal(leaky.code, 1);
  assert.ok(!leaky.out.includes(FAKE_TOKEN) && !leaky.err.includes(FAKE_TOKEN));
});

test('main: exit 2 when GITHUB_REPOSITORY is missing or malformed', () => {
  assert.equal(main([], {}, { run: fakeRun().run }).code, 2);
  assert.equal(main([], { GITHUB_REPOSITORY: 'no-slash' }, { run: fakeRun().run }).code, 2);
  assert.equal(main([], { GITHUB_REPOSITORY: 'a/b/c' }, { run: fakeRun().run }).code, 2);
});

test('this test file is run by test:shim', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/check-release-token.test.js'));
});

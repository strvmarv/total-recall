// scripts/release-pending.test.js — tests for scripts/release-pending.js (which merged release pull
// request is still waiting to be tagged and finished).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { selectPending, main } from './release-pending.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

const SHA = 'a'.repeat(40);
const pr = (over = {}) => ({
  number: 250,
  title: 'chore: release 4.14.0',
  headRefName: 'release-please--branches--main',
  baseRefName: 'main',
  mergeCommit: { oid: SHA },
  ...over,
});

test('one matching pull request gives its number, version and merge commit', () => {
  assert.deepEqual(selectPending([pr()]), { found: true, number: 250, version: '4.14.0', sha: SHA });
});

test('a head branch that only starts with the release-please prefix is kept (component suffixes)', () => {
  assert.equal(selectPending([pr({ headRefName: 'release-please--branches--main--components--x' })]).found, true);
});

test('a prerelease version is accepted', () => {
  assert.equal(selectPending([pr({ title: 'chore: release 4.14.0-beta.1' })]).version, '4.14.0-beta.1');
});

test('no pull request, a non-array or an empty list gives found: false', () => {
  assert.deepEqual(selectPending([]), { found: false });
  assert.deepEqual(selectPending(null), { found: false });
});

test('a pull request on another base is not kept', () => {
  assert.deepEqual(selectPending([pr({ baseRefName: 'dev' })]), { found: false });
});

test('a pull request from another head branch is not kept, whatever its title says', () => {
  assert.deepEqual(selectPending([pr({ headRefName: 'feature/x' })]), { found: false });
  assert.deepEqual(selectPending([pr({ headRefName: 'feature/x', title: 'chore: release 9.9.9' })]), { found: false });
});

test('a plain-sentence title on a non-release branch is not kept and does not throw', () => {
  assert.deepEqual(selectPending([pr({ headRefName: 'fix/thing', title: 'fix: something else entirely' })]), { found: false });
});

test('two matching pull requests throw, naming both numbers', () => {
  assert.throws(() => selectPending([pr(), pr({ number: 251, title: 'chore: release 4.15.0' })]), (e) => {
    assert.ok(e instanceof Error);
    assert.match(e.message, /250/);
    assert.match(e.message, /251/);
    return true;
  });
});

test('a release-branch pull request with a title that is not chore: release <version> throws with the number and without the title', () => {
  for (const title of ['chore: release 4.14', 'chore: release latest', 'fix: leak SECRET-TITLE', 'chore: release 4.14.0 now', 'Chore: release 4.14.0']) {
    assert.throws(() => selectPending([pr({ number: 77, title })]), (e) => {
      assert.ok(e instanceof Error);
      assert.match(e.message, /77/);
      assert.ok(!e.message.includes(title), `the message holds the title ${JSON.stringify(title)}`);
      assert.ok(!/SECRET-TITLE/.test(e.message));
      return true;
    });
  }
});

test('a missing or malformed merge commit throws with the number', () => {
  for (const mergeCommit of [undefined, null, {}, { oid: '' }, { oid: 'not-a-sha' }, { oid: 'A'.repeat(40) }]) {
    assert.throws(() => selectPending([pr({ number: 88, mergeCommit })]), (e) => {
      assert.match(e.message, /88/);
      return true;
    });
  }
});

test('a number that is not a positive safe integer throws without the title', () => {
  for (const number of [undefined, null, '250', '250\nfound=true', 0, -1, 1.5, 2 ** 60, NaN]) {
    assert.throws(() => selectPending([pr({ number, title: 'chore: release 4.14.0' })]), (e) => {
      assert.match(e.message, /valid number/);
      assert.ok(!e.message.includes('4.14.0'));
      return true;
    });
  }
});

function tmpFile(content) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'release-pending-'));
  const file = path.join(dir, 'prs.json');
  fs.writeFileSync(file, content);
  return file;
}

test('main prints the four GITHUB_OUTPUT lines for one pending release', () => {
  const r = main(['--prs', tmpFile(JSON.stringify([pr()]))], {});
  assert.equal(r.code, 0);
  assert.equal(r.out, `found=true\nnumber=250\nversion=4.14.0\nsha=${SHA}\n`);
});

test('main prints found=false and empty fields when nothing is pending', () => {
  const r = main(['--prs', tmpFile('[]')], {});
  assert.equal(r.code, 0);
  assert.equal(r.out, 'found=false\nnumber=\nversion=\nsha=\n');
});

test('main exits 1 with an ::error:: annotation on a throw, and never prints the title', () => {
  const r = main(['--prs', tmpFile(JSON.stringify([pr({ number: 9, title: 'chore: release SECRET-TITLE' })]))], {});
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::/);
  assert.match(r.out, /9/);
  assert.ok(!/SECRET-TITLE/.test(r.out + r.err));
});

test('main exits 1 on unreadable or invalid JSON and exits 2 on a usage error', () => {
  assert.equal(main(['--prs', '/no/such/file.json'], {}).code, 1);
  assert.equal(main(['--prs', tmpFile('{not json')], {}).code, 1);
  assert.equal(main(['--prs', tmpFile('{"a":1}')], {}).code, 1);
  assert.equal(main([], {}).code, 2);
  assert.equal(main(['--bogus'], {}).code, 2);
});

test('run as a command it prints the lines and exits 0', () => {
  const script = fileURLToPath(new URL('./release-pending.js', import.meta.url));
  const r = spawnSync(process.execPath, [script, '--prs', tmpFile(JSON.stringify([pr()]))], { encoding: 'utf8' });
  assert.equal(r.status, 0);
  assert.match(r.stdout, /^found=true\n/);
});

test('the test file is listed in SHIM_TEST_TARGETS', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/release-pending.test.js'));
});

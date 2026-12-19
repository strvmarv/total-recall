// scripts/release-as-message.test.js — tests for scripts/release-as-message.js (the commit message that
// forces a release version).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { releaseAsMessage, main } from './release-as-message.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

const noTags = { current: '4.13.0', tagExists: () => false };

test('a valid version above the current one gives the commit message with the footer', () => {
  assert.equal(releaseAsMessage('4.14.0', noTags), 'chore: release 4.14.0\n\nRelease-As: 4.14.0\n');
  assert.equal(releaseAsMessage('4.14.0-beta.1', noTags), 'chore: release 4.14.0-beta.1\n\nRelease-As: 4.14.0-beta.1\n');
});

test('an invalid version throws "not a valid version" without the input', () => {
  for (const v of ['latest', '4.14', 'x', '4.14.0 ', '4.14.0\nRelease-As: 9.9.9', '', 414, null, undefined, 'v4.14.0']) {
    assert.throws(() => releaseAsMessage(v, noTags), (e) => e.message === 'not a valid version', JSON.stringify(v));
  }
});

test('a version not above the current one throws "not above the current version"', () => {
  for (const v of ['4.13.0', '4.12.0', '4.13.0-beta.1']) {
    assert.throws(() => releaseAsMessage(v, noTags), (e) => e.message === 'not above the current version', v);
  }
});

test('an existing tag throws "a tag for that version already exists"', () => {
  const seen = [];
  assert.throws(
    () => releaseAsMessage('4.14.0', { current: '4.13.0', tagExists: (v) => { seen.push(v); return true; } }),
    (e) => e.message === 'a tag for that version already exists',
  );
  assert.deepEqual(seen, ['4.14.0']);
});

test('no thrown message contains the input', () => {
  const inputs = ['4.14.0\nRelease-As: 9.9.9', '4.13.0', '4.14.0', 'zzz-secret'];
  for (const v of inputs) {
    try {
      releaseAsMessage(v, { current: '4.13.0', tagExists: () => true });
    } catch (e) {
      assert.ok(!e.message.includes('9.9.9') && !e.message.includes('zzz-secret') && !e.message.includes(v), e.message);
    }
  }
});

function tempRoot(version = '4.13.0') {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'release-as-'));
  fs.writeFileSync(path.join(root, 'package.json'), JSON.stringify({ name: 'x', version }));
  return root;
}

test('main writes the file for a valid input and exits 0', () => {
  const root = tempRoot();
  const out = path.join(root, 'msg.txt');
  const r = main(['--root', root, '--out', out], { INPUT_RELEASE_AS: '4.14.0' }, { tagExists: () => false });
  assert.equal(r.code, 0);
  assert.equal(fs.readFileSync(out, 'utf8'), 'chore: release 4.14.0\n\nRelease-As: 4.14.0\n');
  assert.ok(!r.out.includes('4.14.0'));
});

test('main exits 1 with an ::error:: and writes nothing for an invalid input, never echoing it', () => {
  const root = tempRoot();
  const out = path.join(root, 'msg.txt');
  const bad = '4.14.0\nRelease-As: 9.9.9';
  for (const input of [bad, '4.12.0', '4.14.0', undefined]) {
    const r = main(['--root', root, '--out', out], { INPUT_RELEASE_AS: input }, { tagExists: (v) => v === '4.14.0' });
    assert.equal(r.code, 1, String(input));
    assert.match(r.out, /^::error::/);
    assert.ok(!r.out.includes('9.9.9') && !r.err.includes('9.9.9'));
    assert.equal(fs.existsSync(out), false);
  }
});

test('main exits 2 when --root or --out is missing', () => {
  const root = tempRoot();
  assert.equal(main(['--out', path.join(root, 'm')], { INPUT_RELEASE_AS: '4.14.0' }).code, 2);
  assert.equal(main(['--root', root], { INPUT_RELEASE_AS: '4.14.0' }).code, 2);
  assert.equal(main(['--root'], { INPUT_RELEASE_AS: '4.14.0' }).code, 2);
});

test('main exits 1 when the checkout has no readable package.json', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'release-as-'));
  const r = main(['--root', root, '--out', path.join(root, 'm')], { INPUT_RELEASE_AS: '4.14.0' }, { tagExists: () => false });
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::/);
});

test('the default tag check asks git for refs/tags/v<version> in the root', () => {
  const root = tempRoot();
  const git = (...a) => spawnSync('git', ['-C', root, '-c', 'user.name=t', '-c', 'user.email=t@t', ...a], { encoding: 'utf8' });
  git('init', '-q');
  git('add', 'package.json');
  git('commit', '-q', '-m', 'init');
  git('tag', '-a', 'v4.14.0', '-m', 'x');
  const out = path.join(root, 'msg.txt');
  const taken = main(['--root', root, '--out', out], { INPUT_RELEASE_AS: '4.14.0' });
  assert.equal(taken.code, 1);
  assert.equal(fs.existsSync(out), false);
  const free = main(['--root', root, '--out', out], { INPUT_RELEASE_AS: '4.15.0' });
  assert.equal(free.code, 0);
  assert.ok(fs.existsSync(out));
});

test('this test file is run by test:shim', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/release-as-message.test.js'));
});

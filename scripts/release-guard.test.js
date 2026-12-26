// scripts/release-guard.test.js — tests for scripts/release-guard.js (the check that release-please only
// runs when the last release is tagged).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { decide, main } from './release-guard.js';
import { SHIM_TEST_TARGETS } from './run-shim-tests.js';

/** A temp git repo with one commit, the manifest at `version` (or the given raw text) and the given tags. */
function fixture({ version = '4.13.0', manifest, tags = [] } = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'release-guard-'));
  const git = (...args) => {
    const r = spawnSync('git', ['-C', dir, '-c', 'user.name=t', '-c', 'user.email=t@example.com', ...args], { encoding: 'utf8' });
    assert.equal(r.status, 0, `git ${args.join(' ')}: ${r.stderr}`);
  };
  git('init', '-q');
  if (manifest !== null) fs.writeFileSync(path.join(dir, '.release-please-manifest.json'), manifest ?? `${JSON.stringify({ '.': version }, null, 2)}\n`);
  fs.writeFileSync(path.join(dir, 'f.txt'), 'x');
  git('add', '-A');
  git('commit', '-q', '-m', 'x');
  for (const tag of tags) git('tag', '-a', tag, '-m', tag);
  return dir;
}

test('decide: runs release-please only when the tag exists', () => {
  const yes = decide({ version: '4.13.0', tagExists: true });
  assert.equal(yes.run, true);
  assert.equal(typeof yes.reason, 'string');
  const no = decide({ version: '4.13.0', tagExists: false });
  assert.equal(no.run, false);
  assert.notEqual(no.reason, yes.reason);
  assert.ok(!no.reason.includes('4.13.0') && !yes.reason.includes('4.13.0'));
});

test('decide: an invalid version throws a fixed message that never holds the input', () => {
  for (const version of ['', 'x', '4.13', '4.13.0 --x', 'v4.13.0', '4.13.0-latest', undefined, null, 4, '$(id)']) {
    assert.throws(() => decide({ version, tagExists: true }), (e) => e instanceof Error && e.message === 'the version in the release manifest is not a valid release version');
  }
  const messages = new Set();
  for (const version of ['a b', 'zz']) { try { decide({ version, tagExists: true }); } catch (e) { messages.add(e.message); } }
  assert.equal(messages.size, 1);
});

test('main: the tag is present, run=true goes to the output file and nothing is skipped', () => {
  const dir = fixture({ tags: ['v4.13.0'] });
  const out = path.join(dir, 'gh-output');
  const r = main(['--root', dir, '--output', out], {});
  assert.equal(r.code, 0);
  assert.equal(fs.readFileSync(out, 'utf8'), 'run=true\n');
  assert.ok(!r.out.includes('::notice::'));
});

test('main: the tag is absent, run=false and a fixed notice that the last release is not tagged yet', () => {
  const dir = fixture({ tags: ['v4.12.0'] });
  const out = path.join(dir, 'gh-output');
  const r = main(['--root', dir, '--output', out], {});
  assert.equal(r.code, 0);
  assert.equal(fs.readFileSync(out, 'utf8'), 'run=false\n');
  assert.match(r.out, /^::notice::.*not tagged yet.*by hand.*tag is still being pushed.*release-please was skipped/);
  assert.ok(!r.out.includes('4.13.0'));
});

test('main: appends to an existing output file and prints run= on stdout without --output', () => {
  const dir = fixture({ tags: ['v4.13.0'] });
  const out = path.join(dir, 'gh-output');
  fs.writeFileSync(out, 'prior=1\n');
  main(['--root', dir, '--output', out], {});
  assert.equal(fs.readFileSync(out, 'utf8'), 'prior=1\nrun=true\n');
  const r = main(['--root', dir], {});
  assert.equal(r.code, 0);
  assert.match(r.out, /^run=true$/m);
});

test('main: a lightweight tag of that name also counts, a tag of another version does not', () => {
  const dir = fixture({ tags: ['v4.13.1'] });
  assert.match(main(['--root', dir], {}).out, /^run=false$/m);
  const r = spawnSync('git', ['-C', dir, 'tag', 'v4.13.0'], { encoding: 'utf8' });
  assert.equal(r.status, 0);
  assert.match(main(['--root', dir], {}).out, /^run=true$/m);
});

test('main: fails closed on a missing, unreadable, empty or non-JSON manifest', () => {
  const missing = fixture({ manifest: null });
  const bad = fixture({ manifest: '{not json' });
  const noKey = fixture({ manifest: '{"other":"4.13.0"}' });
  const notString = fixture({ manifest: '{".":4}' });
  for (const dir of [missing, bad, noKey, notString]) {
    const out = path.join(dir, 'gh-output');
    const r = main(['--root', dir, '--output', out], {});
    assert.equal(r.code, 1, dir);
    assert.match(r.out, /^::error::/);
    assert.ok(!fs.existsSync(out), 'no run= line is written on an error');
  }
});

test('main: fails closed on an invalid version and never echoes it', () => {
  const dir = fixture({ manifest: '{".":"4.13.0 && echo pwned $(id)"}' });
  const r = main(['--root', dir], {});
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::/);
  assert.ok(!r.out.includes('pwned') && !r.err.includes('pwned'));
});

test('main: fails closed when git cannot answer (not a repository)', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'release-guard-nogit-'));
  fs.writeFileSync(path.join(dir, '.release-please-manifest.json'), '{".":"4.13.0"}\n');
  const r = main(['--root', dir], {});
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::/);
});

test('main: usage errors exit 2', () => {
  assert.equal(main([], {}).code, 2);
  assert.equal(main(['--root'], {}).code, 2);
  assert.equal(main(['--root', '.', '--bogus'], {}).code, 2);
  assert.equal(main(['--root', '.', 'extra'], {}).code, 2);
  assert.equal(main(['--root', '.', '--output'], {}).code, 2);
});

test('the test file is listed in SHIM_TEST_TARGETS', () => {
  assert.ok(SHIM_TEST_TARGETS.includes('scripts/release-guard.test.js'));
});

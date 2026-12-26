// Tests for scripts/fetch-bge-small.sh: it checks the model directory before it downloads anything.
//
// The script runs here for real, in a temporary directory, with a fake `curl` and a fake checksum tool
// first on PATH. The fake checksum tool reads the `<hex>  <path>` line from stdin, as `sha256sum -c -` does,
// and decides by file content: a file that starts with GOOD passes, anything else fails. The fake curl
// records each URL and writes FAKE_CURL_CONTENT (default `GOOD downloaded`) to the file named by -o. No
// network, no real model.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const SCRIPT = path.join(ROOT, 'scripts', 'fetch-bge-small.sh');

const FAKE_CURL = `#!/bin/sh
out=""; url=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    https://*) url="$1"; shift ;;
    *) shift ;;
  esac
done
echo "$url" >> "$FAKE_CALLS"
[ -z "\${FAKE_CURL_FAIL:-}" ] || exit 22
printf '%s' "\${FAKE_CURL_CONTENT:-GOOD downloaded}" > "$out"
`;

const FAKE_SHA = `#!/bin/sh
IFS= read -r line
path="\${line#*  }"
if [ -f "$path" ] && [ "$(head -c 4 "$path")" = "GOOD" ]; then echo "$path: OK"; exit 0; fi
echo "$path: FAILED"
exit 1
`;

/** A temp sandbox: fake tools on PATH, a calls log, a private TMPDIR and an empty model directory path. */
function sandbox() {
  const base = fs.mkdtempSync(path.join(os.tmpdir(), 'fetch-bge-'));
  const bin = path.join(base, 'bin');
  const tmp = path.join(base, 'tmp');
  fs.mkdirSync(bin);
  fs.mkdirSync(tmp);
  for (const [name, text] of [['curl', FAKE_CURL], ['sha256sum', FAKE_SHA], ['shasum', FAKE_SHA]]) {
    fs.writeFileSync(path.join(bin, name), text, { mode: 0o755 });
  }
  const dest = path.join(base, 'models', 'bge-small-en-v1.5');
  const calls = path.join(base, 'calls.txt');
  fs.writeFileSync(calls, '');
  const run = (env = {}) => {
    const r = spawnSync('sh', [SCRIPT, dest], {
      cwd: ROOT,
      encoding: 'utf8',
      env: { ...process.env, PATH: `${bin}${path.delimiter}${process.env.PATH}`, TMPDIR: tmp, FAKE_CALLS: calls, ...env },
    });
    const urls = fs.readFileSync(calls, 'utf8').split('\n').filter(Boolean);
    return { status: r.status, stdout: r.stdout, stderr: r.stderr, urls };
  };
  const put = (name, text = 'GOOD existing') => {
    fs.mkdirSync(dest, { recursive: true });
    fs.writeFileSync(path.join(dest, name), text);
  };
  return { base, dest, tmp, run, put, cleanup: () => fs.rmSync(base, { recursive: true, force: true }) };
}

const withSandbox = (fn) => () => {
  const s = sandbox();
  try {
    fn(s);
  } finally {
    s.cleanup();
  }
};

const MODEL_URL = /\/onnx\/model\.onnx$/;
const TOKENIZER_URL = /\/tokenizer\.json$/;

test('both files present and verified: exit 0 and no download', withSandbox((s) => {
  s.put('model.onnx');
  s.put('tokenizer.json');
  const r = s.run();
  assert.equal(r.status, 0, r.stderr);
  assert.deepEqual(r.urls, []);
}));

test('no model directory yet: both files are downloaded, with mode 0644, and nothing is left in TMPDIR', withSandbox((s) => {
  const r = s.run();
  assert.equal(r.status, 0, r.stderr);
  assert.equal(r.urls.length, 2);
  assert.ok(r.urls.some((u) => MODEL_URL.test(u)) && r.urls.some((u) => TOKENIZER_URL.test(u)), r.urls.join('\n'));
  for (const name of ['model.onnx', 'tokenizer.json']) {
    assert.equal(fs.readFileSync(path.join(s.dest, name), 'utf8'), 'GOOD downloaded');
    assert.equal(fs.statSync(path.join(s.dest, name)).mode & 0o777, 0o644, name);
  }
  assert.deepEqual(fs.readdirSync(s.tmp), []);
}));

test('only tokenizer.json missing: one download, for the tokenizer', withSandbox((s) => {
  s.put('model.onnx');
  const r = s.run();
  assert.equal(r.status, 0, r.stderr);
  assert.equal(r.urls.length, 1);
  assert.match(r.urls[0], TOKENIZER_URL);
}));

test('a model.onnx that fails its checksum is downloaded again, and tokenizer.json is left alone', withSandbox((s) => {
  s.put('model.onnx', 'BAD content');
  s.put('tokenizer.json');
  const r = s.run();
  assert.equal(r.status, 0, r.stderr);
  assert.equal(r.urls.length, 1);
  assert.match(r.urls[0], MODEL_URL);
  assert.equal(fs.readFileSync(path.join(s.dest, 'model.onnx'), 'utf8'), 'GOOD downloaded');
}));

test('a download that still fails its checksum exits non-zero and leaves nothing in the directory or in TMPDIR', withSandbox((s) => {
  const r = s.run({ FAKE_CURL_CONTENT: 'BAD download' });
  assert.notEqual(r.status, 0);
  assert.match(r.stdout + r.stderr, /FAILED/);
  assert.equal(r.urls.length, 1, 'the first failing download stops the script');
  assert.deepEqual(fs.existsSync(s.dest) ? fs.readdirSync(s.dest) : [], []);
  assert.deepEqual(fs.readdirSync(s.tmp), []);
}));

test('a curl that fails exits non-zero and leaves nothing in the directory or in TMPDIR', withSandbox((s) => {
  const r = s.run({ FAKE_CURL_FAIL: '1' });
  assert.notEqual(r.status, 0);
  assert.equal(r.urls.length, 1);
  assert.deepEqual(fs.existsSync(s.dest) ? fs.readdirSync(s.dest) : [], []);
  assert.deepEqual(fs.readdirSync(s.tmp), []);
}));

test('a model directory that is a symlink is checked through the link: an extra file inside it fails', withSandbox((s) => {
  const real = path.join(s.base, 'real-models');
  fs.mkdirSync(real);
  fs.writeFileSync(path.join(real, 'model.onnx'), 'GOOD existing');
  fs.writeFileSync(path.join(real, 'tokenizer.json'), 'GOOD existing');
  fs.writeFileSync(path.join(real, 'evil.bin'), 'x');
  fs.mkdirSync(path.dirname(s.dest), { recursive: true });
  fs.symlinkSync(real, s.dest);
  const r = s.run();
  assert.notEqual(r.status, 0);
  assert.match(r.stderr, /evil\.bin/);
  assert.deepEqual(r.urls, []);
}));

test('a model directory that is a symlink to a clean directory still works', withSandbox((s) => {
  const real = path.join(s.base, 'real-models');
  fs.mkdirSync(real);
  fs.writeFileSync(path.join(real, 'model.onnx'), 'GOOD existing');
  fs.writeFileSync(path.join(real, 'tokenizer.json'), 'GOOD existing');
  fs.mkdirSync(path.dirname(s.dest), { recursive: true });
  fs.symlinkSync(real, s.dest);
  const r = s.run();
  assert.equal(r.status, 0, r.stderr);
  assert.deepEqual(r.urls, []);
}));

test('.verified and .DS_Store regular files next to the two good files are accepted', withSandbox((s) => {
  s.put('model.onnx');
  s.put('tokenizer.json');
  s.put('.verified', 'whatever the engine wrote');
  s.put('.DS_Store', 'finder');
  const r = s.run();
  assert.equal(r.status, 0, r.stderr);
  assert.deepEqual(r.urls, []);
}));

test('an extra file makes the script fail, name the path and download nothing', withSandbox((s) => {
  s.put('model.onnx');
  s.put('tokenizer.json');
  s.put('extra.bin', 'x');
  const r = s.run();
  assert.notEqual(r.status, 0);
  assert.match(r.stderr, /extra\.bin/);
  assert.deepEqual(r.urls, []);
}));

test('a subdirectory makes the script fail, name the path and download nothing', withSandbox((s) => {
  s.put('model.onnx');
  s.put('tokenizer.json');
  fs.mkdirSync(path.join(s.dest, 'sub'));
  const r = s.run();
  assert.notEqual(r.status, 0);
  assert.match(r.stderr, /sub/);
  assert.deepEqual(r.urls, []);
}));

test('a symlink named model.onnx makes the script fail even though its target passes the checksum', withSandbox((s) => {
  s.put('tokenizer.json');
  const target = path.join(s.base, 'target');
  fs.writeFileSync(target, 'GOOD target');
  fs.symlinkSync(target, path.join(s.dest, 'model.onnx'));
  const r = s.run();
  assert.notEqual(r.status, 0);
  assert.match(r.stderr, /model\.onnx/);
  assert.deepEqual(r.urls, []);
}));

test('a symlink or a directory named .verified, and a symlink named .DS_Store, make the script fail', () => {
  const cases = [
    ['.verified', (s, p) => fs.symlinkSync(path.join(s.base, 'target'), p)],
    ['.verified', (s, p) => fs.mkdirSync(p)],
    ['.DS_Store', (s, p) => fs.symlinkSync(path.join(s.base, 'target'), p)],
  ];
  for (const [name, make] of cases) {
    const s = sandbox();
    try {
      fs.writeFileSync(path.join(s.base, 'target'), 'GOOD target');
      s.put('model.onnx');
      s.put('tokenizer.json');
      make(s, path.join(s.dest, name));
      const r = s.run();
      assert.notEqual(r.status, 0, name);
      assert.match(r.stderr, new RegExp(name.replace('.', '\\.')));
      assert.deepEqual(r.urls, [], name);
    } finally {
      s.cleanup();
    }
  }
});

test('the curl calls retry with growing delays: --retry 7, --retry-max-time 300 and no fixed --retry-delay', () => {
  const text = fs.readFileSync(SCRIPT, 'utf8');
  assert.match(text, /--retry 7\b/);
  assert.match(text, /--retry-max-time 300\b/);
  assert.doesNotMatch(text, /--retry-delay/);
});

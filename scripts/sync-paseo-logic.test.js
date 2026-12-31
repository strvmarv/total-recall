import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const SCRIPT = path.join(path.dirname(fileURLToPath(import.meta.url)), 'sync-paseo-logic.js');
const NAMES = ['logic.js', 'now-logic.js', 'search-logic.js', 'stats-logic.js', 'archive-logic.js', 'sync-logic.js', 'review-logic.js'];
const run = (...args) => spawnSync(process.execPath, [SCRIPT, ...args], { encoding: 'utf8' });

function makeRoot(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-paseo-logic-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  fs.mkdirSync(path.join(root, 'hooks/panel'), { recursive: true });
  fs.writeFileSync(path.join(root, 'hooks/panel/logic.js'), 'export const a = "é";\n');
  for (const name of NAMES.slice(1)) {
    fs.writeFileSync(path.join(root, 'hooks/panel', name), "import { a } from './logic.js';\n");
  }
  return root;
}

test('writes every copy, each a generated line and then the source', (t) => {
  const root = makeRoot(t);
  assert.equal(run('--root', root).status, 0);
  for (const name of NAMES) {
    assert.equal(
      fs.readFileSync(path.join(root, 'paseo/shared/panel', name), 'utf8'),
      `// Generated from hooks/panel/${name} by scripts/sync-paseo-logic.js. Do not edit.\n`
        + fs.readFileSync(path.join(root, 'hooks/panel', name), 'utf8'),
    );
  }
});

test('--check passes in step, fails on a changed or a missing copy, and writes nothing', (t) => {
  const root = makeRoot(t);
  const copy = path.join(root, 'paseo/shared/panel/logic.js');
  assert.equal(run('--check', '--root', root).status, 1);
  assert.equal(fs.existsSync(copy), false);

  run('--root', root);
  assert.equal(run('--check', '--root', root).status, 0);

  fs.appendFileSync(copy, ' ');
  const changed = run('--check', '--root', root);
  assert.equal(changed.status, 1);
  assert.match(changed.stderr, /paseo\/shared\/panel\/logic\.js/);
  assert.match(fs.readFileSync(copy, 'utf8'), / $/);

  fs.rmSync(copy);
  assert.equal(run('--check', '--root', root).status, 1);
});

test('an unknown argument is refused', () => assert.equal(run('--nope').status, 1));

test('the committed copies are in step with hooks/panel', () => {
  const { status, stderr } = run('--check');
  assert.equal(status, 0, stderr);
});

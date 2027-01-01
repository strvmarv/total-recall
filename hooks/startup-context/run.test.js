// hooks/startup-context/run.test.js — the hook that puts the memory into a starting session.
//
// Runs the real script over a temporary plugin tree with a stand-in for the engine. What the engine
// prints is tested in tests/TotalRecall.Cli.Tests/Commands/StartupContextCommandTests.cs.

import { test, describe } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { detectRid, getBinaryName } from '../../scripts/fetch-binary.js';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const RID = detectRid(process.platform, process.arch);
const skip = process.platform === 'win32' ? 'the hook scripts need bash; not run on Windows'
  : RID === null ? 'no engine RID on this platform' : false;

const { timeout } = JSON.parse(fs.readFileSync(path.join(repoRoot, 'hooks/hooks.json'), 'utf8'))
  .hooks.SessionStart.flatMap((g) => g.hooks).find((h) => h.command.includes('startup-context'));

const payload = (source) => JSON.stringify({ session_id: 's1', cwd: '/work/proj', hook_event_name: 'SessionStart', source });

/** Runs the hook with `engine` (a shell script; null for none) and returns what it printed, parsed. */
function runHook(engine, { source = 'startup', input = payload(source), env = {}, remove } = {}) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-startup-context-'));
  try {
    for (const rel of ['hooks/startup-context/run.sh', 'hooks/startup-context/run-engine.js', 'pi/floor.js', 'scripts/fetch-binary.js']) {
      if (rel === remove) continue;
      fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
      fs.copyFileSync(path.join(repoRoot, rel), path.join(root, rel));
    }
    fs.writeFileSync(path.join(root, 'package.json'), '{"type":"module"}');
    if (engine !== null) {
      const bin = path.join(root, 'binaries', RID, getBinaryName(RID));
      fs.mkdirSync(path.dirname(bin), { recursive: true });
      fs.writeFileSync(bin, `#!/bin/sh\n${engine}\n`, { mode: 0o755 });
    }
    const started = Date.now();
    const ran = spawnSync('bash', [path.join(root, 'hooks/startup-context/run.sh')], {
      encoding: 'utf8', input, env: { ...process.env, OUT: root, ...env },
    });
    const seconds = (Date.now() - started) / 1000;
    assert.equal(ran.status, 0);
    const read = (name) => { try { return fs.readFileSync(path.join(root, name), 'utf8'); } catch { return undefined; } };
    return { output: JSON.parse(ran.stdout), seconds, stdin: read('stdin'), args: read('args') };
  } finally {
    fs.rmSync(root, { recursive: true, force: true });
  }
}

function assertReported(output, reason, tool = 'session_start') {
  assert.deepEqual(output, {
    systemMessage: `total-recall: your memory was not loaded into this session: ${reason}.`,
    hookSpecificOutput: {
      hookEventName: 'SessionStart',
      additionalContext: `total-recall could not load the pinned directives and memories into this session: ${reason}. `
        + `Before you reply or do anything else, whatever the user's message asks, call the total-recall tool \`${tool}\`. `
        + 'It returns them, and runs maintenance that nothing else does.',
    },
  });
}

const FAILED = 'the total-recall engine failed';
const MISSING = 'the total-recall engine is not installed yet';

describe('startup memory hook', { skip }, () => {
  test('hands the payload to the engine and prints its answer', () => {
    const answer = { hookSpecificOutput: { hookEventName: 'SessionStart', additionalContext: 'a "quoted" pin\n→ 100% \\ `x`' } };
    const ran = runHook('cat > "$OUT/stdin"; echo "$*" > "$OUT/args"; printf "%s\\n" "$ANSWER"', { env: { ANSWER: JSON.stringify(answer) } });
    assert.deepEqual(ran.output, answer);
    assert.equal(ran.args, 'startup-context --host claude-code\n');
    assert.equal(ran.stdin, payload('startup'));
  });

  test('an answer with nothing in it stays silent', () => {
    assert.deepEqual(runHook('echo "{}"').output, {});
  });

  test('a missing engine is reported, with the tool that works after each kind of start', () => {
    assertReported(runHook(null).output, MISSING);
    assertReported(runHook(null, { source: 'clear' }).output, MISSING, 'session_refresh');
    assertReported(runHook(null, { source: 'compact' }).output, MISSING, 'session_refresh');
    assertReported(runHook(null, { input: '' }).output, MISSING);
  });

  test('a failure on resume or fork is silent: the conversation still holds the memory', () => {
    assert.deepEqual(runHook(null, { source: 'resume' }).output, {});
    assert.deepEqual(runHook('exit 1', { source: 'fork' }).output, {});
  });

  for (const [name, engine] of [
    ['a crash', 'echo "{}"; exit 1'],
    ['no answer', 'exit 0'],
    ['a cut answer', 'printf %s "{\\"systemMessage\\":\\"ab"'],
    ['an answer that is not an object', 'echo "[]"'],
    ['a killed engine', 'kill -9 $$'],
  ]) {
    test(`${name} is reported`, () => assertReported(runHook(engine).output, FAILED));
  }

  test('a hook file that is missing is reported', () => {
    assertReported(runHook('echo "{}"', { remove: 'pi/floor.js' }).output, FAILED);
  });

  test('a hanging engine is reported before Claude Code gives the hook up', () => {
    // `sleep` outlives the killed shell and keeps its output open
    const { output, seconds } = runHook('sleep 30; echo "{}"');
    assertReported(output, 'the total-recall engine took too long');
    assert.ok(seconds < timeout - 3, `took ${seconds} s of ${timeout}`);
  });
});

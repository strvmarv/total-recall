// hooks/task-nudge/run.test.js — the startup line about the panel's task tools (#229).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const script = path.join(path.dirname(fileURLToPath(import.meta.url)), 'run.sh');
const skip = process.platform === 'win32' ? 'the hook scripts need bash; not run on Windows' : false;

test('prints one short SessionStart context naming the task tools', { skip }, () => {
  const ran = spawnSync('bash', [script], { encoding: 'utf8', input: '{"source":"startup"}' });

  assert.equal(ran.status, 0);
  assert.equal(ran.stderr, '');
  const { hookSpecificOutput } = JSON.parse(ran.stdout);
  assert.equal(hookSpecificOutput.hookEventName, 'SessionStart');
  assert.equal(hookSpecificOutput.additionalContext,
    "For work of several steps, when you have no task tool of your own, track it with total-recall's "
    + 'task_create and task_update, so the person can follow it in the panel. '
    + 'A subagent only updates tasks it was given.');
  // Claude Code saves a long hook output to a file and shows the model only its start.
  assert.ok(ran.stdout.length < 500, `${ran.stdout.length} characters`);
});

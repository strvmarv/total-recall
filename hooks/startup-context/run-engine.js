// hooks/startup-context/run-engine.js — runs the engine for hooks/startup-context/run.sh, which reports
// the failures. In Node because macOS has no `timeout` command.
//
// stdin is the hook's payload, handed on to the engine. Exits 0 after printing the engine's JSON object,
// 3 when there is no engine (a hook never downloads it, see hooks/engine-path.js), 4 when it takes too
// long, and 1 for anything else.

import { spawnSync } from 'node:child_process';
import { resolveEngine } from '../../pi/floor.js';

// Under the timeout in hooks/hooks.json, because Claude Code drops the output of a hook that reaches it.
const TIMEOUT_MS = 8000;

const engine = resolveEngine();
if (!engine) process.exit(3);

const ran = spawnSync(engine, ['startup-context', '--host', 'claude-code'], {
  stdio: ['inherit', 'pipe', 'ignore'],
  encoding: 'utf8',
  timeout: TIMEOUT_MS,
  killSignal: 'SIGKILL',
  windowsHide: true,
});
if (ran.error?.code === 'ETIMEDOUT') process.exit(4);
if (ran.status !== 0) process.exit(1);

const output = JSON.parse(ran.stdout); // throws, and so exits 1, for a cut or empty answer
if (typeof output !== 'object' || output === null || Array.isArray(output)) process.exit(1);
process.stdout.write(ran.stdout.trim());

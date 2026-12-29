// Runs one read-only `panel` command of the engine, on the store the settings name.

import { execFile } from 'node:child_process';
import path from 'node:path';

/**
 * The child's environment, and the data folder or database file it will read (null when unknown).
 * @param {{ dataDir: string, env: Record<string, string | undefined> }} options
 * @returns {{ env: Record<string, string | undefined>, path: string | null }}
 */
export function storeOf({ dataDir, env }) {
  if (dataDir) {
    const child = { ...env, TOTAL_RECALL_HOME: dataDir };
    delete child.TOTAL_RECALL_DB_PATH; // it would win over the folder
    return { env: child, path: dataDir };
  }
  const home = env.HOME ?? env.USERPROFILE;
  const folder = env.TOTAL_RECALL_HOME || (home ? path.join(home, '.total-recall') : null);
  return { env: { ...env }, path: env.TOTAL_RECALL_DB_PATH?.trim() || folder };
}

/**
 * Never rejects. `tooOld`: the engine does not have the command.
 * @param {{ binary: string, args: string[], env: Record<string, string | undefined>, timeoutMs?: number }} options
 * @returns {Promise<{ state: 'ok', value: Record<string, any> } | { state: 'tooOld' } | { state: 'failed' }>}
 */
export function runPanel({ binary, args, env, timeoutMs = 15000 }) {
  return new Promise((resolve) => {
    const options = {
      env,
      cwd: path.dirname(binary),
      timeout: timeoutMs,
      killSignal: 'SIGKILL',
      maxBuffer: 32 * 1024 * 1024,
      windowsHide: true,
    };
    try {
      execFile(binary, args, options, (error, stdout) => {
        if (error) resolve({ state: error.code === 2 ? 'tooOld' : 'failed' });
        else resolve(parse(stdout));
      });
    } catch { // an argument that no process can be given
      resolve({ state: 'failed' });
    }
  });
}

function parse(stdout) {
  try {
    const value = JSON.parse(stdout);
    if (value !== null && typeof value === 'object' && !Array.isArray(value)) return { state: 'ok', value };
  } catch { /* not JSON */ }
  return { state: 'failed' };
}

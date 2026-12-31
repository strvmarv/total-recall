// Runs one `panel` command of the engine, on the store the settings name.

import { execFile } from 'node:child_process';
import path from 'node:path';

/** The home folder, or undefined: `os.homedir()` throws for a user without a passwd entry, as in some containers. */
export function homeOf(read) {
  try {
    return read() || undefined;
  } catch {
    return undefined;
  }
}

/**
 * The child's environment, and the data folder or database file it will read. A null path means that no store is
 * named: the engine would then take one from the folder it runs in, so it must not be run.
 * @param {{ dataDir: string, env: Record<string, string | undefined>, home?: string }} options
 * @returns {{ env: Record<string, string | undefined>, path: string | null }}
 */
export function storeOf({ dataDir, env, home }) {
  if (dataDir) {
    const child = { ...env, TOTAL_RECALL_HOME: dataDir };
    delete child.TOTAL_RECALL_DB_PATH; // it would win over the folder
    return { env: child, path: dataDir };
  }
  // the engine reads its home from the environment alone, and a daemon can be started without one
  const child = home && !(env.HOME ?? env.USERPROFILE) ? { ...env, HOME: home } : { ...env };
  const folder = child.TOTAL_RECALL_HOME || path.join(child.HOME ?? child.USERPROFILE ?? '', '.total-recall');
  return { env: child, path: child.TOTAL_RECALL_DB_PATH?.trim() || (path.isAbsolute(folder) ? folder : null) };
}

/**
 * Never rejects. `tooOld`: the engine does not have the command. `reason` is for the log and holds no memory text.
 * @param {{ binary: string, args: string[], env: Record<string, string | undefined>, timeoutMs?: number, input?: string }} options
 * @returns {Promise<{ state: 'ok', value: Record<string, any> } | { state: 'tooOld' } | { state: 'failed', reason: string }>}
 */
export function runPanel({ binary, args, env, timeoutMs = 15000, input }) {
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
      const child = execFile(binary, args, options, (error, stdout) => {
        if (!error) resolve(parse(stdout));
        else if (error.code === 2) resolve({ state: 'tooOld' });
        else resolve({ state: 'failed', reason: typeof error.code === 'number' ? `exit ${error.code}` : error.code ?? error.signal ?? 'unknown' });
      });
      if (input !== undefined) {
        // a child that ends without reading breaks the pipe; its exit says what happened
        child.stdin?.on('error', () => {});
        child.stdin?.end(input);
      }
    } catch { // an argument that no process can be given
      resolve({ state: 'failed', reason: 'not started' });
    }
  });
}

function parse(stdout) {
  try {
    const value = JSON.parse(stdout);
    if (value !== null && typeof value === 'object' && !Array.isArray(value)) return { state: 'ok', value };
  } catch { /* not JSON */ }
  return { state: 'failed', reason: 'no JSON object' };
}

/**
 * Runs one `sync` command, whose answer is its exit code and `refused:` line. Never rejects. `exitCode` is null
 * when it did not run to an end. What it wrote can name the repository, so it is for no log.
 * @param {{ binary: string, args: string[], env: Record<string, string | undefined>, timeoutMs: number }} options
 * @returns {Promise<{ exitCode: number | null, stderr: string }>}
 */
export function runEngine({ binary, args, env, timeoutMs }) {
  return new Promise((resolve) => {
    const options = {
      env, cwd: path.dirname(binary), timeout: timeoutMs, killSignal: 'SIGKILL', maxBuffer: 32 * 1024 * 1024, windowsHide: true,
    };
    try {
      execFile(binary, args, options, (error, stdout, stderr) => {
        const code = error ? error.code : 0;
        resolve({ exitCode: typeof code === 'number' ? code : null, stderr });
      });
    } catch {
      resolve({ exitCode: null, stderr: '' });
    }
  });
}

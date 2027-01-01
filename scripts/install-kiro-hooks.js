#!/usr/bin/env node
// Installs total-recall MCP config, steering and hooks into ~/.kiro/ if Kiro is detected.
//
// Writes:
//   ~/.kiro/settings/mcp.json  — MCP server registration (merged, non-clobbering)
//   ~/.kiro/steering/total-recall.md — always-included steering doc
//   ~/.kiro/hooks/total-recall-*.json — the hooks in the package's kiro/hooks/, one hook per file;
//     Kiro loads hooks from ~/.kiro/hooks/ in every workspace. A hook the user turned off with
//     "enabled": false stays off when its file is replaced, or when it was off in the retired file.
//     The agent hooks call the MCP server's tools, so they are not written when its entry is disabled
//     or mcp.json cannot be read. The floor hook does not get the entry's env, so it is not written
//     when that env points the server at a store of its own.
//
// Renames:
//   ~/.kiro/hooks/total-recall-prompt-submit.json to total-recall-prompt-submit.json.bak — the file
//     that held the two UserPromptSubmit hooks before they were split; left in place it would run
//     each of them twice. The .bak name keeps any edit the user made, and Kiro does not load it;
//     an earlier backup is kept and the next free name (.bak.1, .bak.2, ...) is used.
//
// Non-fatal: always resolves. If Kiro isn't present, silently skips.
// Idempotent: re-running overwrites steering and the hooks with the latest version.

import { cpSync, mkdirSync, existsSync, readdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { mergeJsonConfig } from './lib/merge-json-config.js';
import { npxEntry } from './lib/package-spec.js';
import { isRepoSelf, ROOT } from './lib/is-repo-self.js';
import { recordChange } from './lib/change-log.js';

/** Hook files an earlier version of the package shipped and this one does not. */
export const RETIRED_HOOKS = ['total-recall-prompt-submit.json'];

function kiroHome() {
  const env = process.env.KIRO_HOME;
  if (env) return env;

  const home = process.env.USERPROFILE || homedir();
  if (!home) return null;

  const kiroDir = join(home, '.kiro');
  if (existsSync(kiroDir)) return kiroDir;

  return null;
}

/** Copies one file over its destination, recording whether it was new. */
function copyOwnFile(src, dest) {
  const existed = existsSync(dest);
  cpSync(src, dest, { force: true });
  recordChange('Kiro', existed ? 'overwrote' : 'added', dest);
}

/** True when the hook file at `path` parses and every hook in it has `enabled: false`. */
function turnedOff(path) {
  try {
    const hooks = JSON.parse(readFileSync(path, 'utf8')).hooks;
    return Array.isArray(hooks) && hooks.length > 0 && hooks.every((h) => h && h.enabled === false);
  } catch {
    return false; // missing or unreadable: nothing we can read says the user turned it off
  }
}

/** The names of the hooks that are turned off in the retired files in `dir`. */
function retiredOff(dir) {
  const names = new Set();
  for (const file of RETIRED_HOOKS) {
    try {
      for (const h of JSON.parse(readFileSync(join(dir, file), 'utf8')).hooks) {
        if (h.enabled === false) names.add(h.name);
      }
    } catch { /* missing or unreadable */ }
  }
  return names;
}

/** Writes the hook file at `src` to `dest` with its hooks turned off. */
function copyTurnedOff(src, dest) {
  const existed = existsSync(dest);
  const j = JSON.parse(readFileSync(src, 'utf8'));
  for (const h of j.hooks) h.enabled = false;
  writeFileSync(dest, JSON.stringify(j, null, 2) + '\n');
  recordChange('Kiro', existed ? 'overwrote' : 'added', dest);
}

/** Settings in the MCP entry's env that choose the store; a hook file cannot see them. */
const STORE_ENV = ['TOTAL_RECALL_HOME', 'TOTAL_RECALL_DB_PATH', 'TOTAL_RECALL_USER_ID', 'HOME', 'USERPROFILE'];

/** The names in `env` that choose the store. Windows env names have no case. */
export function storeKeys(env, platform = process.platform) {
  return Object.keys(env ?? {}).filter((k) => STORE_ENV.includes(platform === 'win32' ? k.toUpperCase() : k));
}

/** Why the agent hooks, and why the floor hook, cannot be installed next to `mcpConfigPath`; null when they can. */
function hookProblems(mcpConfigPath) {
  const because = (why) => `${why}, and these hooks ask the model to call its tools`;
  let entry;
  try {
    entry = JSON.parse(readFileSync(mcpConfigPath, 'utf8'))?.mcpServers?.['total-recall'];
  } catch {
    return { agent: because(`could not read ${mcpConfigPath}`), floor: null };
  }
  if (!entry) return { agent: because(`there is no total-recall entry in ${mcpConfigPath}`), floor: null };
  const own = storeKeys(entry.env);
  return {
    agent: entry.disabled === true ? because(`the total-recall entry is disabled in ${mcpConfigPath}`) : null,
    floor: own.length === 0 ? null : `the total-recall entry in ${mcpConfigPath} sets ${own.join(', ')}, ` +
      'which the hook would not see, so it could show pins from another store',
  };
}

/** True when the hook file at `path` asks the model to act. */
function isAgentHook(path) {
  return JSON.parse(readFileSync(path, 'utf8')).hooks.some((h) => h.action.type === 'agent');
}

/** The first of `path`.bak, .bak.1, .bak.2, ... that does not exist. */
function freeBackupName(path) {
  let name = `${path}.bak`;
  for (let i = 1; existsSync(name); i++) name = `${path}.bak.${i}`;
  return name;
}

function installHooks(khome, problems) {
  const hooksSrc = join(ROOT, 'kiro', 'hooks');
  if (!existsSync(hooksSrc)) return;
  const hooksDest = join(khome, 'hooks');
  mkdirSync(hooksDest, { recursive: true });
  const names = readdirSync(hooksSrc).filter((n) => n.startsWith('total-recall-') && n.endsWith('.json')).sort();
  const wasOff = retiredOff(hooksDest);
  const skipped = new Map(); // reason -> file names
  for (const name of names) {
    const src = join(hooksSrc, name);
    const dest = join(hooksDest, name);
    const off = existsSync(dest)
      ? turnedOff(dest)
      : JSON.parse(readFileSync(src, 'utf8')).hooks.every((h) => wasOff.has(h.name));
    const problem = isAgentHook(src) ? problems.agent : problems.floor;
    // A hook that is turned off runs nothing, so it is written whatever the entry says.
    if (off) copyTurnedOff(src, dest);
    else if (!problem) copyOwnFile(src, dest);
    else skipped.set(problem, [...(skipped.get(problem) ?? []), name]);
  }
  for (const [problem, files] of skipped) {
    const detail = `${files.join(', ')}: ${problem}; any already in ${hooksDest} still run`;
    recordChange('Kiro', 'skipped', detail);
    process.stderr.write(`[total-recall:postinstall] Kiro hooks not installed: ${detail}\n`);
  }
  for (const name of RETIRED_HOOKS) {
    const stale = join(hooksDest, name);
    if (!existsSync(stale)) continue;
    const bak = freeBackupName(stale);
    renameSync(stale, bak);
    recordChange('Kiro', 'renamed', `${stale} to ${bak}`);
  }
  process.stderr.write(`[total-recall:postinstall] Kiro hooks in ${hooksDest} run in every workspace; ` +
    "a copy in a workspace's .kiro/hooks/ of a hook that is also there runs twice, so delete that workspace copy.\n");
}

export async function installKiroHooks() {
  try {
    const khome = kiroHome();
    if (!khome) return;

    if (!isRepoSelf()) {
      // --- MCP config ---
      // No cwd: Kiro does not expand ${workspaceFolder} in this file, and a cwd that does not exist
      // makes the spawn fail with ENOENT. Kiro starts the server in the workspace folder by itself.
      // Older versions of this script wrote that cwd, so an entry in the script's own form loses it.
      const mcpConfigPath = join(khome, 'settings', 'mcp.json');
      mergeJsonConfig(mcpConfigPath, 'mcpServers', npxEntry({
        env: { TOTAL_RECALL_HOST: 'kiro' }, // Kiro has no session-end event, so session_end must not wait
      }), 'Kiro', { drop: { cwd: '${workspaceFolder}' } });

      // --- Steering ---
      const steeringSrc = join(ROOT, '.kiro', 'steering', 'total-recall.md');
      const steeringDest = join(khome, 'steering');

      if (existsSync(steeringSrc)) {
        mkdirSync(steeringDest, { recursive: true });
        copyOwnFile(steeringSrc, join(steeringDest, 'total-recall.md'));
        process.stderr.write(`[total-recall:postinstall] Kiro steering installed to ${steeringDest}\n`);
      }

      // --- Hooks ---
      installHooks(khome, hookProblems(mcpConfigPath));
    }
  } catch (e) {
    recordChange('Kiro', 'failed', e.message);
    process.stderr.write(`[total-recall:postinstall] Kiro hook install failed (non-fatal): ${e.message}\n`);
  }
}

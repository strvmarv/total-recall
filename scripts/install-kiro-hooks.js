#!/usr/bin/env node
// Installs total-recall MCP config, steering and hooks into ~/.kiro/ if Kiro is detected.
//
// Writes:
//   ~/.kiro/settings/mcp.json  — MCP server registration (merged, non-clobbering)
//   ~/.kiro/steering/total-recall.md — always-included steering doc
//   ~/.kiro/hooks/total-recall-*.json — the hooks in the package's kiro/hooks/, one hook per file;
//     Kiro loads hooks from ~/.kiro/hooks/ in every workspace. A hook the user turned off with
//     "enabled": false stays off when its file is replaced. The agent hooks call the MCP server's
//     tools, so they are not written when its entry is disabled or mcp.json cannot be read.
//
// Renames:
//   ~/.kiro/hooks/total-recall-prompt-submit.json to total-recall-prompt-submit.json.bak — the file
//     that held the two UserPromptSubmit hooks before they were split; left in place it would run
//     each of them twice. The .bak name keeps any edit the user made, and Kiro does not load it.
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

/** Copies one hook file, keeping `enabled: false` when the copy it replaces had it. */
function copyHook(src, dest) {
  if (!turnedOff(dest)) { copyOwnFile(src, dest); return; }
  const j = JSON.parse(readFileSync(src, 'utf8'));
  for (const h of j.hooks) h.enabled = false;
  writeFileSync(dest, JSON.stringify(j, null, 2) + '\n');
  recordChange('Kiro', 'overwrote', dest);
}

/** Why Kiro has no total-recall tools according to `mcpConfigPath`, or null when the entry is usable. */
function mcpProblem(mcpConfigPath) {
  let entry;
  try {
    entry = JSON.parse(readFileSync(mcpConfigPath, 'utf8'))?.mcpServers?.['total-recall'];
  } catch {
    return `could not read ${mcpConfigPath}`;
  }
  if (!entry) return `there is no total-recall entry in ${mcpConfigPath}`;
  return entry.disabled === true ? `the total-recall entry is disabled in ${mcpConfigPath}` : null;
}

/** True when the hook file at `path` asks the model to act. */
function isAgentHook(path) {
  return JSON.parse(readFileSync(path, 'utf8')).hooks.some((h) => h.action.type === 'agent');
}

function installHooks(khome, problem) {
  const hooksSrc = join(ROOT, 'kiro', 'hooks');
  if (!existsSync(hooksSrc)) return;
  const hooksDest = join(khome, 'hooks');
  mkdirSync(hooksDest, { recursive: true });
  const names = readdirSync(hooksSrc).filter((n) => n.startsWith('total-recall-') && n.endsWith('.json')).sort();
  const skipped = problem ? names.filter((n) => isAgentHook(join(hooksSrc, n))) : [];
  for (const name of names) {
    if (!skipped.includes(name)) copyHook(join(hooksSrc, name), join(hooksDest, name));
  }
  if (skipped.length > 0) {
    const detail = `${skipped.join(', ')}: ${problem}, and these hooks ask the model to call its tools; ` +
      `any already in ${hooksDest} still run`;
    recordChange('Kiro', 'skipped', detail);
    process.stderr.write(`[total-recall:postinstall] Kiro hooks not installed: ${detail}\n`);
  }
  for (const name of RETIRED_HOOKS) {
    const stale = join(hooksDest, name);
    if (!existsSync(stale)) continue;
    const bak = `${stale}.bak`;
    renameSync(stale, bak);
    recordChange('Kiro', 'renamed', `${stale} to ${bak}`);
  }
  process.stderr.write(`[total-recall:postinstall] Kiro hooks installed to ${hooksDest}. They run in every workspace; ` +
    'a workspace with its own copy in .kiro/hooks/ runs each of them twice, so delete that copy.\n');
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
      // No cwd: Kiro does not expand ${workspaceFolder} in this file, and a cwd that does not exist
      // makes the spawn fail with ENOENT. Kiro starts the server in the workspace folder by itself.
      // Older versions of this script wrote that cwd, so an entry in the script's own form loses it.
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
      installHooks(khome, mcpProblem(mcpConfigPath));
    }
  } catch (e) {
    recordChange('Kiro', 'failed', e.message);
    process.stderr.write(`[total-recall:postinstall] Kiro hook install failed (non-fatal): ${e.message}\n`);
  }
}

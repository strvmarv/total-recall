#!/usr/bin/env node
// Installs total-recall MCP config, steering and hooks into ~/.kiro/ if Kiro is detected.
//
// Writes:
//   ~/.kiro/settings/mcp.json  — MCP server registration (merged, non-clobbering)
//   ~/.kiro/steering/total-recall.md — always-included steering doc
//   ~/.kiro/hooks/total-recall-*.json — the hooks in the package's kiro/hooks/, one hook per file;
//     Kiro loads hooks from ~/.kiro/hooks/ in every workspace
//
// Removes:
//   ~/.kiro/hooks/total-recall-prompt-submit.json — the file that held the two UserPromptSubmit
//     hooks before they were split; left in place it would run each of them twice
//
// Non-fatal: always resolves. If Kiro isn't present, silently skips.
// Idempotent: re-running overwrites steering and the hooks with the latest version.

import { cpSync, mkdirSync, existsSync, readdirSync, rmSync } from 'node:fs';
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

function installHooks(khome) {
  const hooksSrc = join(ROOT, 'kiro', 'hooks');
  if (!existsSync(hooksSrc)) return;
  const hooksDest = join(khome, 'hooks');
  mkdirSync(hooksDest, { recursive: true });
  const names = readdirSync(hooksSrc).filter((n) => n.startsWith('total-recall-') && n.endsWith('.json')).sort();
  for (const name of names) copyOwnFile(join(hooksSrc, name), join(hooksDest, name));
  for (const name of RETIRED_HOOKS) {
    const stale = join(hooksDest, name);
    if (!existsSync(stale)) continue;
    rmSync(stale, { force: true });
    recordChange('Kiro', 'removed', stale);
  }
  process.stderr.write(`[total-recall:postinstall] Kiro hooks installed to ${hooksDest}\n`);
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
      installHooks(khome);
    }
  } catch (e) {
    recordChange('Kiro', 'failed', e.message);
    process.stderr.write(`[total-recall:postinstall] Kiro hook install failed (non-fatal): ${e.message}\n`);
  }
}

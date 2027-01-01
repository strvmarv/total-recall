#!/usr/bin/env node
// Installs total-recall MCP config and steering into ~/.kiro/ if Kiro is detected.
//
// Writes:
//   ~/.kiro/settings/mcp.json  — MCP server registration (merged, non-clobbering)
//   ~/.kiro/steering/total-recall.md — always-included steering doc
//
// Hooks are NOT copied — they ship in the repo's .kiro/hooks/ and activate
// per-workspace (Kiro's documented activation model).
//
// Non-fatal: always resolves. If Kiro isn't present, silently skips.
// Idempotent: re-running overwrites steering with the latest version.

import { cpSync, mkdirSync, existsSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { mergeJsonConfig } from './lib/merge-json-config.js';
import { npxEntry } from './lib/package-spec.js';
import { isRepoSelf, ROOT } from './lib/is-repo-self.js';
import { recordChange } from './lib/change-log.js';

function kiroHome() {
  const env = process.env.KIRO_HOME;
  if (env) return env;

  const home = process.env.USERPROFILE || homedir();
  if (!home) return null;

  const kiroDir = join(home, '.kiro');
  if (existsSync(kiroDir)) return kiroDir;

  return null;
}

export async function installKiroHooks() {
  try {
    const khome = kiroHome();
    if (!khome) return;

    if (!isRepoSelf()) {
      // --- MCP config ---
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
        const steeringFile = join(steeringDest, 'total-recall.md');
        const existed = existsSync(steeringFile);
        mkdirSync(steeringDest, { recursive: true });
        cpSync(steeringSrc, steeringFile, { force: true });
        recordChange('Kiro', existed ? 'overwrote' : 'added', steeringFile);
        process.stderr.write(`[total-recall:postinstall] Kiro steering installed to ${steeringDest}\n`);
      }
    }
  } catch (e) {
    recordChange('Kiro', 'failed', e.message);
    process.stderr.write(`[total-recall:postinstall] Kiro hook install failed (non-fatal): ${e.message}\n`);
  }
}
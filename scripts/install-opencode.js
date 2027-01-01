#!/usr/bin/env node
// Installs the total-recall OpenCode 2 plugin if OpenCode's config directory is found.
//
// Writes:
//   <opencode config>/plugins/total-recall/index.js — a two-line loader that imports the package's
//     opencode/plugin.js by absolute path and hands it the node that ran this install. OpenCode
//     discovers a plugin directory under <config>/plugins/ in every project, so no config file is edited.
//     The plugin registers the MCP server, the skills, the startup instructions and the pinned floor.
//
// <opencode config> is $XDG_CONFIG_HOME/opencode, else ~/.config/opencode (observed on Linux with
// `opencode debug paths`; not observed on macOS or Windows). Skipped when it does not exist, and for a
// git checkout (isRepoSelf), like the other files the script copies.
//
// Non-fatal: always resolves. Idempotent: re-running rewrites the loader for the current package path.

import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { isRepoSelf, ROOT } from './lib/is-repo-self.js';
import { recordChange } from './lib/change-log.js';

export function opencodeConfigDir(env = process.env) {
  const base = env.XDG_CONFIG_HOME || join(env.USERPROFILE || env.HOME || homedir(), '.config');
  return join(base, 'opencode');
}

/** The loader's text. Both values are JSON-quoted, so a path with quotes or backslashes stays one string. */
export function loaderText({ pluginUrl, nodePath }) {
  return [
    '// Written by the @strvmarv/total-recall install script; a later install rewrites it.',
    '// Delete this folder to turn the plugin off.',
    `import { createPlugin } from ${JSON.stringify(pluginUrl)};`,
    `export default createPlugin({ nodePath: ${JSON.stringify(nodePath)} });`,
    '',
  ].join('\n');
}

export async function installOpencode() {
  try {
    const dir = opencodeConfigDir();
    if (!existsSync(dir) || isRepoSelf()) return;
    const src = join(ROOT, 'opencode', 'plugin.js');
    if (!existsSync(src)) return;
    const pluginDir = join(dir, 'plugins', 'total-recall');
    const file = join(pluginDir, 'index.js');
    const text = loaderText({ pluginUrl: pathToFileURL(src).href, nodePath: process.execPath });
    const existed = existsSync(file);
    if (existed && readFileSync(file, 'utf8') === text) return;
    mkdirSync(pluginDir, { recursive: true });
    writeFileSync(file, text);
    recordChange('OpenCode', existed ? 'overwrote' : 'added', file);
    process.stderr.write(`[total-recall:postinstall] OpenCode plugin installed to ${pluginDir}\n`);
  } catch (e) {
    recordChange('OpenCode', 'failed', e.message);
    process.stderr.write(`[total-recall:postinstall] OpenCode install failed (non-fatal): ${e.message}\n`);
  }
}

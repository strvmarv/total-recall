// Shared helper: merge a total-recall server entry into a JSON config file.
// Non-clobbering: if the key already has a total-recall entry, an entry in exactly the script's own
// form is moved to the version being installed (see package-spec.js) and gains the `env` keys of the new
// entry that it lacks (an existing value is never overwritten); any other entry is left alone.
// Non-fatal: on parse failure of an existing file, bails and logs.
//
// configPath  — absolute path to the JSON config file
// key         — the top-level key (e.g. "mcpServers", "context_servers", "servers")
// entry       — the server config object for "total-recall" (npxEntry() from package-spec.js)
// label       — host name for stderr log messages and the install summary (e.g. "Cline", "Windsurf")
// options.drop — keys an earlier version of the script wrote and no longer writes, each with the exact
//                value it wrote: an own entry holding that key with that value loses it (any other value is kept)

import { existsSync, readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname } from 'node:path';
import { recordChange } from './change-log.js';
import { decide, isOwnNpxEntry } from './package-spec.js';

/** Adds to an own entry each env key of `wanted` that it lacks. True when the entry changed. */
function addEnv(existing, wanted) {
  if (!wanted || !isOwnNpxEntry(existing)) return false;
  const env = existing.env === undefined ? {} : existing.env;
  // An env that is not an object is the user's; replacing it would lose it.
  if (env === null || typeof env !== 'object' || Array.isArray(env)) return false;
  const missing = Object.keys(wanted).filter((k) => !Object.hasOwn(env, k));
  if (missing.length === 0) return false;
  for (const k of missing) env[k] = wanted[k];
  existing.env = env;
  return true;
}

/** Removes from an own entry each key of `drop` that still holds the value given there. True when it changed. */
function dropStale(existing, drop) {
  if (!drop || !isOwnNpxEntry(existing)) return false;
  const stale = Object.keys(drop).filter((k) => Object.hasOwn(existing, k) && existing[k] === drop[k]);
  for (const k of stale) delete existing[k];
  return stale.length > 0;
}
export function mergeJsonConfig(configPath, key, entry, label, { drop } = {}) {
  let config = {};
  const existed = existsSync(configPath);
  if (existed) {
    try {
      config = JSON.parse(readFileSync(configPath, 'utf8'));
    } catch {
      process.stderr.write(`[total-recall:postinstall] ${label} config unreadable — leaving it untouched.\n`);
      return;
    }
  }

  const existing = config[key]?.['total-recall'];
  if (existing) {
    // An entry in exactly the script's own form is moved to the version being installed; an npx
    // entry that holds the package name among other arguments is kept; anything else is the user's.
    const verdict = decide(existing, entry.args[1]);
    if (verdict === 'custom') {
      process.stderr.write(`[total-recall:postinstall] ${label} already has a custom total-recall entry — preserving user config.\n`);
      return;
    }
    if (verdict === 'refresh') existing.args = [...entry.args];
    const added = addEnv(existing, entry.env);
    const dropped = dropStale(existing, drop);
    if (verdict !== 'refresh' && !added && !dropped) return;
    writeFileSync(configPath, JSON.stringify(config, null, 2) + '\n');
    recordChange(label, 'rewrote', configPath);
    process.stderr.write(`[total-recall:postinstall] ${label} MCP entry updated in ${configPath}\n`);
    return;
  }

  if (!config[key] || typeof config[key] !== 'object') config[key] = {};
  config[key]['total-recall'] = entry;
  mkdirSync(dirname(configPath), { recursive: true });
  writeFileSync(configPath, JSON.stringify(config, null, 2) + '\n');
  // Recorded only after the write succeeded: a failed write throws before this line.
  recordChange(label, existed ? 'rewrote' : 'added', configPath);
  process.stderr.write(`[total-recall:postinstall] ${label} MCP config written to ${configPath}\n`);
}
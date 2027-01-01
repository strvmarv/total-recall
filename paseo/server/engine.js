// Finds the total-recall install whose engine this plugin runs. It only reads, and never provisions.

import fs from 'node:fs';
import path from 'node:path';

const PACKAGE = '@strvmarv/total-recall';
const MISSING = { state: 'missing' };
const RIDS = { 'linux-x64': 'linux-x64', 'linux-arm64': 'linux-arm64', 'darwin-arm64': 'osx-arm64', 'win32-x64': 'win-x64' };

/**
 * @param {{ installDir: string, env: Record<string, string | undefined>, platform: string, arch: string, home: string | undefined }} options
 * @returns {{ state: 'ready', root: string, binary: string, version: string } | { state: 'missing' }}
 */
export function findEngine({ installDir, env, platform, arch, home }) {
  const rid = RIDS[`${platform}-${arch}`];
  if (!rid) return MISSING;
  const roots = installDir ? [installDir] : [...onPath(env, platform), ...inClaude(env, home)];
  let best = MISSING;
  for (const root of roots) {
    const found = engineAt(root, rid);
    if (found && (best.state === 'missing' || compareVersions(found.version, best.version) > 0)) best = found;
  }
  return best;
}

function engineAt(root, rid) {
  const version = versionOf(root);
  if (version === null) return null;
  const binary = path.join(root, 'binaries', rid, rid === 'win-x64' ? 'total-recall.exe' : 'total-recall');
  return isFile(binary) && isPayloadIntact(root) ? { state: 'ready', root, binary, version } : null;
}

// null when the directory is not an install
function versionOf(root) {
  const manifest = readJson(path.join(root, 'package.json'));
  return manifest?.name === PACKAGE && typeof manifest.version === 'string' && parseVersion(manifest.version)
    ? manifest.version
    : null;
}

function* onPath(env, platform) {
  const isWindows = platform === 'win32';
  for (const entry of (env.PATH ?? '').split(isWindows ? ';' : ':')) {
    if (!path.isAbsolute(entry)) continue;
    const command = ['total-recall', 'total-recall.cmd', 'total-recall.exe'].map((name) => path.join(entry, name)).find(isFile);
    if (command) yield installOf(command) ?? path.join(entry, 'node_modules', PACKAGE);
  }
}

function installOf(command) {
  let dir;
  try {
    dir = path.dirname(fs.realpathSync(command));
  } catch {
    return null;
  }
  while (versionOf(dir) === null) {
    const parent = path.dirname(dir);
    if (parent === dir) return null;
    dir = parent;
  }
  return dir;
}

function* inClaude(env, home) {
  const config = env.CLAUDE_CONFIG_DIR || (home ? path.join(home, '.claude') : null);
  if (!config) return;
  const plugins = readJson(path.join(config, 'plugins', 'installed_plugins.json'))?.plugins;
  for (const [key, installs] of Object.entries(plugins ?? {})) {
    if (!key.startsWith('total-recall@') || !Array.isArray(installs)) continue;
    for (const install of installs) {
      if (typeof install?.installPath === 'string') yield install.installPath;
    }
  }
}

// The rules of payloadIntact in scripts/fetch-binary.js, which this package cannot import: an extraction
// that was cut off leaves a short model.onnx or registry.json.
function isPayloadIntact(root) {
  let registry;
  try {
    registry = JSON.parse(fs.readFileSync(path.join(root, 'models', 'registry.json'), 'utf8'));
  } catch (error) {
    return error.code === 'ENOENT';
  }
  const models = registry?.models;
  if (!models || typeof models !== 'object') return true;
  return Object.entries(models).every(([name, spec]) => {
    if (typeof spec?.sizeBytes !== 'number') return true;
    try {
      return fs.statSync(path.join(root, 'models', name, 'model.onnx')).size === spec.sizeBytes;
    } catch {
      return false;
    }
  });
}

function readJson(file) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    return null;
  }
}

function isFile(file) {
  try {
    return fs.statSync(file).isFile();
  } catch {
    return false;
  }
}

function parseVersion(text) {
  const match = /^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+.*)?$/.exec(text);
  return match && { core: match.slice(1, 4).map(Number), pre: match[4]?.split('.') ?? null };
}

// SemVer precedence
function compareVersions(left, right) {
  const a = parseVersion(left);
  const b = parseVersion(right);
  for (let i = 0; i < 3; i++) {
    if (a.core[i] !== b.core[i]) return a.core[i] - b.core[i];
  }
  if (!a.pre || !b.pre) return (a.pre ? 0 : 1) - (b.pre ? 0 : 1);
  for (let i = 0; i < Math.min(a.pre.length, b.pre.length); i++) {
    const [x, y] = [a.pre[i], b.pre[i]];
    if (x === y) continue;
    const [xIsNumber, yIsNumber] = [/^\d+$/.test(x), /^\d+$/.test(y)];
    if (xIsNumber && yIsNumber) return Number(x) - Number(y);
    if (xIsNumber !== yIsNumber) return xIsNumber ? -1 : 1;
    return x < y ? -1 : 1;
  }
  return a.pre.length - b.pre.length;
}

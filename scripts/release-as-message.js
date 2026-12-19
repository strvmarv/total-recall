// scripts/release-as-message.js — builds the commit message that forces the next release version.
// Zero dependencies, ESM.
//
//   INPUT_RELEASE_AS=4.14.0 node scripts/release-as-message.js --root <checkout> --out <file>
//
// release-please reads a `Release-As: <version>` footer on any commit since the last release and uses
// that version for the next release pull request. The workflow commits this message (an empty commit)
// to main. The version is typed by a person into a workflow_dispatch form, so it is checked here first:
// it must be a valid version (no whitespace, no newline, so it cannot add a second footer), strictly
// above the version in package.json, and not already a tag. A refusal gives a fixed message that never
// repeats the input. Exit codes: 0 written, 1 refused, 2 a missing option.

import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { compareVersions } from './release-notes.js';
import { isValidVersion } from './sync-version.js';

/**
 * The commit message for `version`, or an Error with one of three fixed messages. `current` is the
 * version in package.json; `tagExists(version)` says whether `v<version>` is already a tag.
 */
export function releaseAsMessage(version, { current, tagExists }) {
  if (!isValidVersion(version)) throw new Error('not a valid version');
  if (compareVersions(version, current) <= 0) throw new Error('not above the current version');
  if (tagExists(version)) throw new Error('a tag for that version already exists');
  return `chore: release ${version}\n\nRelease-As: ${version}\n`;
}

// Workflow-command text: `%`, CR and LF are escaped so one diagnostic stays one line.
const annotate = (level, text) => `::${level}::${text.replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A')}\n`;

const USAGE = 'usage: INPUT_RELEASE_AS=<version> node scripts/release-as-message.js --root <checkout> --out <file>\n';

function option(argv, name) {
  const i = argv.indexOf(name);
  const value = i >= 0 ? argv[i + 1] : undefined;
  return value && !value.startsWith('--') ? value : null;
}

// A tag is looked up by name in the checkout, with the version as one argument (never through a shell).
const gitTagExists = (root) => (version) => spawnSync('git', ['-C', root, 'rev-parse', '-q', '--verify', `refs/tags/v${version}`], { stdio: 'ignore' }).status === 0;

/** Returns {code, out, err}; it writes only the --out file. `deps.tagExists` replaces git for a test. */
export function main(argv, env, deps = {}) {
  const root = option(argv, '--root');
  const out = option(argv, '--out');
  if (!root || !out) return { code: 2, out: '', err: `--root and --out are required\n${USAGE}` };
  let current;
  try {
    current = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8')).version;
    if (typeof current !== 'string') throw new Error('no version');
  } catch {
    return { code: 1, out: annotate('error', 'release-as: the checkout has no readable package.json version'), err: '' };
  }
  let message;
  try {
    message = releaseAsMessage(env?.INPUT_RELEASE_AS, { current, tagExists: deps.tagExists ?? gitTagExists(root) });
  } catch (e) {
    return { code: 1, out: annotate('error', `release-as: ${e.message}`), err: '' };
  }
  fs.writeFileSync(out, message);
  return { code: 0, out: 'release-as message written\n', err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/release-as-message` (no extension) leaves argv[1] without `.js`.
  for (const candidate of [process.argv[1], `${process.argv[1]}.js`]) {
    try {
      if (candidate && fs.realpathSync(candidate) === self) return true;
    } catch { /* not a file; try the next */ }
  }
  return false;
}

if (isMainModule()) {
  const r = main(process.argv.slice(2), process.env);
  if (r.out) process.stdout.write(r.out);
  if (r.err) process.stderr.write(r.err);
  process.exitCode = r.code;
}

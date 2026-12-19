// scripts/release-guard.js — decides whether release-please may run. Zero dependencies, ESM.
//
//   node scripts/release-guard.js --root <dir> [--output <file>]
//
// release-please finds the last release from the tag `v<manifest version>`. A release made by hand
// merges the version bump (the manifest included) before its tag exists; a run of release-please then
// would find no release for the manifest version, scan every commit back to the bootstrap commit and
// open a release pull request at a version nobody asked for. So release-please runs only when the tag
// `v<version in .release-please-manifest.json>` exists. The workflow reads the answer from the line
// `run=true` or `run=false`, appended to `--output` (the file `$GITHUB_OUTPUT`) or, without it, printed.
//
// Exit codes: 0 answered, 1 cannot tell (an unreadable manifest, an invalid version, git failed: the
// guard fails closed, so release-please does not run), 2 a usage error. Diagnostics go to stdout as
// GitHub Actions `::error::` and `::notice::` annotations. The version comes from a file of this
// repository and is validated before it reaches git, which runs without a shell; no message here ever
// holds it.

import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

import { isValidVersion } from './sync-version.js';

const USAGE = 'usage: node scripts/release-guard.js --root <dir> [--output <file>]';

const REASON_TAGGED = 'the last release is tagged, so release-please may run';
const REASON_UNTAGGED = 'the last release is not tagged yet, so release-please must not run';
const NOTICE = 'The last release is not tagged yet (a release is being made by hand, or its tag is still being pushed), so release-please was skipped. It runs again on the next push to main or manual run once the tag exists.';

/**
 * Whether release-please may run for the manifest's `version`. Throws an Error with a fixed message when
 * the version is not a valid release version (it never holds the input).
 */
export function decide({ version, tagExists }) {
  if (!isValidVersion(version)) throw new Error('the version in the release manifest is not a valid release version');
  return tagExists === true ? { run: true, reason: REASON_TAGGED } : { run: false, reason: REASON_UNTAGGED };
}

// Workflow-command text: `%`, CR and LF are escaped so one diagnostic stays one line.
const annotate = (level, text) => `::${level}::${text.replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A')}\n`;

const fail = (text) => ({ code: 1, out: annotate('error', text), err: '' });

// `git rev-parse -q --verify refs/tags/v<version>`: status 0 the tag exists, 1 it does not, anything else
// (not a repository, git missing) means git could not answer.
function tagExists(root, version) {
  const r = spawnSync('git', ['-C', root, 'rev-parse', '-q', '--verify', `refs/tags/v${version}`], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
  if (r.error || r.status === null) return null;
  if (r.status === 0) return true;
  if (r.status === 1) return false;
  return null;
}

/** Runs the command line. Returns {code, out, err}; it prints nothing itself. */
export function main(argv, env) { // eslint-disable-line no-unused-vars
  const usage = (msg) => ({ code: 2, out: '', err: `${msg}\n${USAGE}\n` });
  let root;
  let output;
  for (let i = 0; i < argv.length; i += 1) {
    const a = argv[i];
    if (a === '--root' || a === '--output') {
      const v = argv[i + 1];
      if (v === undefined || v.startsWith('--')) return usage(`${a} needs a value`);
      i += 1;
      if (a === '--root') root = v; else output = v;
    } else if (a.startsWith('--')) return usage(`unknown option ${a}`);
    else return usage('no arguments besides the options');
  }
  if (root === undefined) return usage('--root is required');

  let version;
  try {
    version = JSON.parse(fs.readFileSync(path.join(root, '.release-please-manifest.json'), 'utf8'))?.['.'];
  } catch {
    return fail('Release guard: cannot read the release manifest, so release-please is not run.');
  }
  let decision;
  try {
    decide({ version, tagExists: false }); // throws for an invalid version, before git is asked
    const exists = tagExists(root, version);
    if (exists === null) return fail('Release guard: git cannot say whether the tag of the last release exists, so release-please is not run.');
    decision = decide({ version, tagExists: exists });
  } catch (e) {
    return fail(`Release guard: ${e.message}, so release-please is not run.`);
  }
  const line = `run=${decision.run}\n`;
  try {
    if (output !== undefined) fs.appendFileSync(output, line);
  } catch {
    return fail('Release guard: cannot write the output file, so release-please is not run.');
  }
  const out = (output === undefined ? line : '') + (decision.run ? '' : annotate('notice', NOTICE));
  return { code: 0, out, err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/release-guard` (no extension) leaves argv[1] without `.js`.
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

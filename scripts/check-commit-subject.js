// scripts/check-commit-subject.js — checks the commit on main after a merge against the commit convention
// (`type(scope)!: subject`). The squash merge takes the pull request's title as the subject and appends
// ` (#<number>)`; release-please reads that subject. This is the report that backs up the pull request
// title check (scripts/check-pr-title.js), which a pull request can edit. Zero dependencies, ESM.
//
//   COMMIT_MESSAGE='feat: add x (#12)' node scripts/check-commit-subject.js
//
// The message comes from the environment, never from the command line, so it is never parsed as an option
// or interpolated into a shell command. Only its first line counts. Exit codes: 0 valid, 1 invalid,
// 2 COMMIT_MESSAGE is not set or is empty. The diagnostic goes to stdout as a GitHub Actions `::error::`
// annotation and never repeats the message.

import fs from 'node:fs';
import { fileURLToPath } from 'node:url';
import { annotate, checkPrTitle } from './check-pr-title.js';

// What the squash merge appends to the title. Dropped once, at the end of the line only: a title of the
// longest length the pull request check accepts would otherwise fail here by the length of the suffix.
const MERGE_SUFFIX = / \(#\d+\)$/;

/** Checks the first line of a commit message. Returns what `checkPrTitle` returns for the subject. */
export function checkCommitSubject(message) {
  if (typeof message !== 'string') return checkPrTitle(message);
  const firstLine = message.split(/\r?\n/, 1)[0];
  return checkPrTitle(firstLine.replace(MERGE_SUFFIX, ''));
}

/** Runs the check on env.COMMIT_MESSAGE. Returns {code, out, err}; it prints nothing itself. */
export function main(argv, env) {
  const message = env?.COMMIT_MESSAGE;
  if (message === undefined || message === '') {
    return { code: 2, out: '', err: 'COMMIT_MESSAGE is not set\nusage: COMMIT_MESSAGE=\'feat: add x (#1)\' node scripts/check-commit-subject.js\n' };
  }
  const r = checkCommitSubject(message);
  if (!r.ok) return { code: 1, out: annotate('error', `Commit subject: ${r.problem}`), err: '' };
  return { code: 0, out: `commit subject OK: ${r.type}${r.scope ? `(${r.scope})` : ''}${r.breaking ? '!' : ''}\n`, err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/check-commit-subject` (no extension) leaves argv[1] without `.js`.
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

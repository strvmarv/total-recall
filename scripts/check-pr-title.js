// scripts/check-pr-title.js — checks a pull request title against the commit convention
// (`type(scope)!: subject`), because the squash-merge commit takes the title and release-please reads it.
// Zero dependencies, ESM.
//
//   PR_TITLE='feat: add x' node scripts/check-pr-title.js
//
// The title comes from the environment, never from the command line, so it is never parsed as an option
// or interpolated into a shell command. Exit codes: 0 valid, 1 invalid, 2 PR_TITLE is not set. The
// diagnostic goes to stdout as a GitHub Actions `::error::` annotation and never repeats the title.

import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

export const TYPES = ['feat', 'fix', 'perf', 'refactor', 'docs', 'test', 'build', 'ci', 'chore', 'revert', 'style'];

const MAX_TITLE = 200;
const FORM = 'type(scope)!: subject';
const PATTERN = new RegExp(`^(${TYPES.join('|')})(\\(([a-z0-9][a-z0-9._/-]*)\\))?(!)?: (\\S.*)$`);

const refuse = (reason) => ({
  ok: false,
  problem: `${reason}. A title is ${FORM}, with a type of ${TYPES.join(', ')}; the scope and the ! are optional.`,
});

/** Checks one title. Returns the parts of a valid one, or {ok: false, problem}. */
export function checkPrTitle(title) {
  if (typeof title !== 'string') return refuse('the title is not text');
  if (title.length > MAX_TITLE) return refuse(`the title is longer than ${MAX_TITLE} characters`);
  if (/[\r\n\u2028\u2029]/.test(title)) return refuse('the title is more than one line');
  if (title !== title.trim()) return refuse('the title starts or ends with whitespace');
  const m = PATTERN.exec(title);
  if (!m) return refuse('the title does not match the commit convention');
  return { ok: true, type: m[1], scope: m[3] ?? null, breaking: m[4] === '!', subject: m[5] };
}

// Workflow-command text: `%`, CR and LF are escaped so one diagnostic stays one line.
export const annotate = (level, text) => `::${level}::${text.replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A')}\n`;

/** Runs the check on env.PR_TITLE. Returns {code, out, err}; it prints nothing itself. */
export function main(argv, env) {
  const title = env?.PR_TITLE;
  if (title === undefined) {
    return { code: 2, out: '', err: 'PR_TITLE is not set\nusage: PR_TITLE=\'feat: add x\' node scripts/check-pr-title.js\n' };
  }
  const r = checkPrTitle(title);
  if (!r.ok) return { code: 1, out: annotate('error', `Pull request title: ${r.problem}`), err: '' };
  return { code: 0, out: `pull request title OK: ${r.type}${r.scope ? `(${r.scope})` : ''}${r.breaking ? '!' : ''}\n`, err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/check-pr-title` (no extension) leaves argv[1] without `.js`.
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

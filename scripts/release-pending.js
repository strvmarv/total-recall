// scripts/release-pending.js — picks the merged release pull request that is still waiting to be
// tagged and finished. Zero dependencies, ESM.
//
//   gh pr list --state merged --label "autorelease: pending" --base main \
//     --json number,title,headRefName,baseRefName,mergeCommit > prs.json
//   node scripts/release-pending.js --prs prs.json >> "$GITHUB_OUTPUT"
//
// It prints `found=`, `number=`, `version=` and `sha=` lines. A pull request counts when its base is
// `main`, its head branch is release-please's (`release-please--branches--main...`) and its title is
// `chore: release <version>` with a valid version. A release-please branch whose title is not that, or
// whose merge commit is missing, is an error: it is not guessed at. More than one pending release is an
// error too, since the tag job would have to choose. A pull request title is untrusted text, so it is
// never put in an error message: the errors name the pull request number only. Exit codes: 0 ok (also
// when nothing is pending), 1 an error, 2 a usage error. Diagnostics go to stdout as GitHub Actions
// `::error::` annotations, as in release-notes.js.

import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

import { isValidVersion } from './sync-version.js';

const HEAD_PREFIX = 'release-please--branches--main';
const TITLE = /^chore: release (\S+)$/;
const OID = /^[0-9a-f]{40}$/;

/**
 * The pending release among `prs` (the JSON of `gh pr list`): `{found: false}` or
 * `{found: true, number, version, sha}`. Throws an Error that names the pull request number and
 * never its title.
 */
export function selectPending(prs) {
  const candidates = (Array.isArray(prs) ? prs : []).filter(
    (p) => p && p.baseRefName === 'main' && typeof p.headRefName === 'string' && p.headRefName.startsWith(HEAD_PREFIX),
  );
  if (candidates.length === 0) return { found: false };
  if (candidates.length > 1) {
    throw new Error(`more than one merged release pull request is pending (#${candidates.map((p) => p.number).join(', #')}); relabel the older ones by hand`);
  }
  const p = candidates[0];
  const m = typeof p.title === 'string' ? TITLE.exec(p.title) : null;
  if (!m || !isValidVersion(m[1])) {
    throw new Error(`the pending release pull request #${p.number} has a title that is not "chore: release <version>" with a valid version`);
  }
  if (!Number.isSafeInteger(p.number) || p.number <= 0) throw new Error('the pending release pull request has no valid number');
  const oid = p.mergeCommit && typeof p.mergeCommit.oid === 'string' ? p.mergeCommit.oid : '';
  if (!OID.test(oid)) throw new Error(`the pending release pull request #${p.number} has no usable merge commit`);
  return { found: true, number: p.number, version: m[1], sha: oid };
}

const annotate = (level, message) => `::${level}::${String(message).replace(/[\r\n]+/g, ' ')}\n`;

/** Runs the command. Returns {code, out, err}. */
export function main(argv) {
  const args = argv.slice();
  let file = null;
  while (args.length) {
    const a = args.shift();
    if (a === '--prs' && args.length) file = args.shift();
    else return { code: 2, out: '', err: 'usage: node scripts/release-pending.js --prs <file>\n' };
  }
  if (file === null) return { code: 2, out: '', err: 'usage: node scripts/release-pending.js --prs <file>\n' };
  let prs;
  try {
    prs = JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch (e) {
    return { code: 1, out: annotate('error', `cannot read the pull request list: ${e.code ?? 'invalid JSON'}`), err: '' };
  }
  if (!Array.isArray(prs)) return { code: 1, out: annotate('error', 'the pull request list is not a JSON array'), err: '' };
  let r;
  try {
    r = selectPending(prs);
  } catch (e) {
    return { code: 1, out: annotate('error', e.message), err: '' };
  }
  const lines = r.found
    ? [`found=true`, `number=${r.number}`, `version=${r.version}`, `sha=${r.sha}`]
    : ['found=false', 'number=', 'version=', 'sha='];
  return { code: 0, out: `${lines.join('\n')}\n`, err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/release-pending` (no extension) leaves argv[1] without `.js`.
  for (const candidate of [process.argv[1], `${process.argv[1]}.js`]) {
    try {
      if (candidate && fs.realpathSync(candidate) === self) return true;
    } catch { /* not a file; try the next */ }
  }
  return false;
}

if (isMainModule()) {
  const r = main(process.argv.slice(2));
  if (r.out) process.stdout.write(r.out);
  if (r.err) process.stderr.write(r.err);
  process.exitCode = r.code;
}

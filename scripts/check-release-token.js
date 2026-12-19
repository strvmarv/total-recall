// scripts/check-release-token.js — checks that the credential in GH_TOKEN is a user with admin rights on
// this repository. The release workflows push to main and open the release pull request with a
// personal access token that bypasses the `default` ruleset; the built-in GITHUB_TOKEN would instead
// make a push fail late, or open a pull request that starts no checks. This check says so first.
// Zero dependencies, ESM.
//
//   GH_TOKEN=... GITHUB_REPOSITORY=owner/repo node scripts/check-release-token.js
//
// The token is only read by `gh` through its own environment: this script never prints it, and it
// prints none of `gh`'s output except the login name. Exit codes: 0 admin, 1 not an admin or not
// verifiable, 2 GITHUB_REPOSITORY is not set to owner/repo.

import fs from 'node:fs';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const REPOSITORY = /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/;
const LOGIN = /^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\[bot\])?$/;

/**
 * Asks GitHub who the credential is and whether that user is an admin of `repository`. `run(args)`
 * runs `gh` with the arguments and returns {status, stdout}. Returns {ok, login, message}.
 */
export function checkToken({ run, repository }) {
  const ask = (args) => {
    try {
      const r = run(args);
      return r && r.status === 0 ? String(r.stdout ?? '').trim() : null;
    } catch {
      return null;
    }
  };
  const login = ask(['api', 'user', '--jq', '.login']);
  if (!login || !LOGIN.test(login)) {
    return { ok: false, login: null, message: 'the credential in RELEASE_PLEASE_TOKEN is not a user token that GitHub accepts (is the secret set, and has it expired?)' };
  }
  const admin = ask(['api', `repos/${repository}`, '--jq', '.permissions.admin']);
  if (admin !== 'true') {
    return { ok: false, login, message: `the credential in RELEASE_PLEASE_TOKEN (${login}) is not an admin of the repository, so it cannot push to main or open a release pull request that starts checks` };
  }
  return { ok: true, login, message: `the release credential is ${login}, an admin of the repository` };
}

// The real runner: `gh` reads GH_TOKEN from its environment. Its stderr is never forwarded.
const ghRunner = (env) => (args) => {
  const r = spawnSync('gh', args, { env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
  return { status: r.status ?? 1, stdout: r.stdout ?? '' };
};

// Workflow-command text: `%`, CR and LF are escaped so one diagnostic stays one line.
const annotate = (level, text) => `::${level}::${text.replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A')}\n`;

/** Returns {code, out, err}; it prints nothing itself. `deps.run` replaces the real `gh` for a test. */
export function main(argv, env, deps = {}) {
  const repository = env?.GITHUB_REPOSITORY;
  if (typeof repository !== 'string' || !REPOSITORY.test(repository)) {
    return { code: 2, out: '', err: 'GITHUB_REPOSITORY is not set to owner/repo\nusage: GH_TOKEN=... GITHUB_REPOSITORY=owner/repo node scripts/check-release-token.js\n' };
  }
  const run = deps.run ?? ghRunner(env);
  const r = checkToken({ run, repository });
  if (!r.ok) return { code: 1, out: annotate('error', r.message), err: '' };
  return { code: 0, out: `${r.message}\n`, err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/check-release-token` (no extension) leaves argv[1] without `.js`.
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

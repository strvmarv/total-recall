// scripts/release-automation.test.js — guards the workflows of the release automation
// (.github/workflows/pr-title.yml, release-please.yml and the ones added after them).
//
// There is no YAML parser (the repo has no dependencies for this), so each workflow is read as text.
// Every check is a function of the workflow text that returns a list of problems, so a test can also
// run it on a copy with one deliberate defect and see it fail (the style of release-workflow.test.js).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';
import { compareVersions } from './release-notes.js';
import { isValidVersion } from './sync-version.js';

/** The text of .github/workflows/<name>. */
function read(name) {
  return fs.readFileSync(fileURLToPath(new URL(`../.github/workflows/${name}`, import.meta.url)), 'utf8');
}

/** The body of a top-level job, or null. */
function jobBlock(text, name) {
  const m = new RegExp(`^  ${name}:\\n([\\s\\S]*?)(?=^  [a-z][a-z-]*:\\n|(?![\\s\\S]))`, 'm').exec(text);
  return m ? m[1] : null;
}

const STEP_START = /^      - /m; // every step is a `- ` list item at 6 spaces, whatever its first key is

/** A job's steps as [{name, text}] in order. */
function stepsOf(text, job) {
  const block = jobBlock(text, job);
  if (!block) return [];
  const i = block.indexOf('\n    steps:\n');
  if (i < 0) return [];
  const body = block.slice(i + '\n    steps:\n'.length);
  return body.split(new RegExp(`(?=${STEP_START.source})`, 'm')).filter((c) => STEP_START.test(c)).map((c) => ({
    name: (/^(?:      - |        )name: (.*)$/m.exec(c) ?? [])[1]?.trim() ?? '',
    text: c,
  }));
}

/** The lines of the workflow's top-level `key:` block (the indented lines under it), comments dropped. */
function topBlock(text, key) {
  const m = new RegExp(`^${key}:\\n((?:  .*\\n|\\n)+)`, 'm').exec(text);
  return m ? m[1].split('\n').filter((l) => l.trim() && !l.trim().startsWith('#')) : null;
}

/** The `run:` values of a job's steps, the lines of a block scalar included. */
function runTexts(text, job) {
  const out = [];
  for (const step of stepsOf(text, job)) {
    const lines = step.text.split('\n');
    const start = lines.findIndex((l) => /^ {8}run:/.test(l));
    if (start < 0) continue;
    const body = [lines[start].replace(/^ {8}run:\s*/, '')];
    for (const l of lines.slice(start + 1)) {
      if (/^ {6}\S/.test(l) || /^ {8}\S/.test(l)) break;
      body.push(l);
    }
    out.push({ step: step.name, value: body.join('\n').trim() });
  }
  return out;
}

// ---- pr-title.yml: the title check ----
//
// The workflow runs on `pull_request_target`, not `pull_request`: it then always runs the copy of
// scripts/check-pr-title.js that is on main, and a pull request cannot change the check that judges
// it. That is only safe because it checks out no pull request code and never puts the title in a
// shell command, which these checks pin.

const PR_TITLE_JOB = 'PR title';

function checkPrTitleTrigger(text) {
  const problems = [];
  if (!/^on:\n {2}pull_request_target:\n {4}types: \[opened, edited, synchronize, reopened\]\n/m.test(text)) {
    problems.push('the workflow does not trigger on pull_request_target with types [opened, edited, synchronize, reopened]');
  }
  if (/^ {2}pull_request:/m.test(text)) problems.push('the workflow also triggers on pull_request');
  return problems;
}

function checkPrTitlePermissions(text) {
  const perms = topBlock(text, 'permissions');
  if (!perms) return ['the workflow has no top-level permissions block'];
  const problems = [];
  if (perms.map((l) => l.trim()).join('|') !== 'contents: read') problems.push('the workflow permissions are not only contents: read');
  if (/^ {4}permissions:/m.test(text)) problems.push('a job sets its own permissions');
  return problems;
}

function checkPrTitleJob(text) {
  const jobs = [...text.matchAll(/^ {2}([a-z][a-z-]*):\n/gm)].map((m) => m[1]);
  if (jobs.length !== 1) return [`the workflow has ${jobs.length} jobs, not one`];
  const block = jobBlock(text, jobs[0]);
  const name = (/^ {4}name: (.*)$/m.exec(block) ?? [])[1]?.trim();
  return name === PR_TITLE_JOB ? [] : [`the job is not named "${PR_TITLE_JOB}"`];
}

function checkPrTitleCheckout(text) {
  const problems = [];
  const job = jobBlock(text, 'pr-title') ?? '';
  const checkouts = stepsOf(text, 'pr-title').filter((s) => /uses: actions\/checkout@/.test(s.text));
  if (checkouts.length !== 1) problems.push(`the job has ${checkouts.length} checkout steps, not one`);
  for (const c of checkouts) {
    if (!/uses: actions\/checkout@v5\b/.test(c.text)) problems.push('the checkout is not actions/checkout@v5');
    if (/^ +ref:/m.test(c.text)) problems.push('the checkout sets ref:, so it may fetch pull request code');
    if (/^ +repository:/m.test(c.text)) problems.push('the checkout sets repository:, so it may fetch a fork');
  }
  if (/\bref:/.test(job.replace(/^ *#.*$/gm, ''))) problems.push('the job sets a ref:, so it may fetch pull request code');
  if (/pull_request\.head/.test(text)) problems.push('the workflow mentions pull_request.head');
  return problems;
}

function checkPrTitleStep(text) {
  const problems = [];
  const steps = stepsOf(text, 'pr-title');
  const check = steps.find((s) => /^ {8}run:.*check-pr-title\.js/m.test(s.text));
  if (!check) return ['no step runs node scripts/check-pr-title.js'];
  if (!/^ {8}run: node scripts\/check-pr-title\.js$/m.test(check.text)) problems.push('the run: line is not exactly node scripts/check-pr-title.js');
  if (!/^ {8}env:\n {10}PR_TITLE: \$\{\{ github\.event\.pull_request\.title \}\}$/m.test(check.text)) {
    problems.push('the title does not reach the step through env: PR_TITLE: ${{ github.event.pull_request.title }}');
  }
  if (steps.some((s) => /^(?: {6}- | {8})(?:if|continue-on-error):/m.test(s.text))) problems.push('a step has an if: or continue-on-error:, so the check can be skipped or ignored');
  for (const r of runTexts(text, 'pr-title')) {
    if (r.value.includes('${{')) problems.push(`the run: of "${r.step}" interpolates an expression into the shell`);
  }
  const titleUses = [...text.matchAll(/github\.event\.pull_request\.title/g)].length;
  if (titleUses !== 1) problems.push(`the title expression appears ${titleUses} times, not once (in env: PR_TITLE)`);
  return problems;
}

const checkPrTitleWorkflow = (text) => [
  ...checkPrTitleTrigger(text),
  ...checkPrTitlePermissions(text),
  ...checkPrTitleJob(text),
  ...checkPrTitleCheckout(text),
  ...checkPrTitleStep(text),
];

const PR_TITLE = read('pr-title.yml');

const mutatePrTitle = (from, to) => {
  const mutated = PR_TITLE.replace(from, to);
  assert.notEqual(mutated, PR_TITLE, `pr-title.yml contains ${JSON.stringify(from)}`);
  return mutated;
};

test('pr-title.yml: triggers on pull_request_target for opened, edited, synchronize and reopened', () => {
  assert.deepEqual(checkPrTitleTrigger(PR_TITLE), []);
});

test('pr-title.yml: the permissions are only contents: read', () => {
  assert.deepEqual(checkPrTitlePermissions(PR_TITLE), []);
});

test('pr-title.yml: one job, named "PR title"', () => {
  assert.deepEqual(checkPrTitleJob(PR_TITLE), []);
});

test('pr-title.yml: the only checkout is the default one and no pull request code is fetched', () => {
  assert.deepEqual(checkPrTitleCheckout(PR_TITLE), []);
});

test('pr-title.yml: the title reaches the script through env and the run: is the bare command', () => {
  assert.deepEqual(checkPrTitleStep(PR_TITLE), []);
});

test('pr-title.yml: the whole workflow passes', () => {
  assert.deepEqual(checkPrTitleWorkflow(PR_TITLE), []);
});

test('mutation: a checkout of the pull request head is caught', () => {
  const mutated = mutatePrTitle(/(      - uses: actions\/checkout@v5\n)/, '$1        with:\n          ref: ${{ github.event.pull_request.head.sha }}\n');
  const problems = checkPrTitleCheckout(mutated);
  assert.ok(problems.some((p) => /sets ref:/.test(p)), problems.join('; '));
  assert.ok(problems.some((p) => /pull_request\.head/.test(p)), problems.join('; '));
});

test('mutation: a checkout of another repository or a second checkout is caught', () => {
  const repo = mutatePrTitle(/(      - uses: actions\/checkout@v5\n)/, '$1        with:\n          repository: ${{ github.event.pull_request.head.repo.full_name }}\n');
  assert.ok(checkPrTitleCheckout(repo).some((p) => /repository:/.test(p)));
  const twice = mutatePrTitle(/(      - uses: actions\/checkout@v5\n)/, '$1      - uses: actions/checkout@v5\n');
  assert.ok(checkPrTitleCheckout(twice).some((p) => /2 checkout steps/.test(p)));
});

test('mutation: the title interpolated into the run: is caught', () => {
  const mutated = mutatePrTitle('run: node scripts/check-pr-title.js', 'run: PR_TITLE="${{ github.event.pull_request.title }}" node scripts/check-pr-title.js');
  const problems = checkPrTitleStep(mutated);
  assert.ok(problems.some((p) => /interpolates an expression/.test(p)), problems.join('; '));
  assert.ok(problems.some((p) => /not exactly node scripts\/check-pr-title\.js/.test(p)), problems.join('; '));
});

test('mutation: a title that does not reach the step through env is caught', () => {
  const dropped = mutatePrTitle(/ +env:\n +PR_TITLE: .*\n/, '');
  assert.ok(checkPrTitleStep(dropped).some((p) => /env: PR_TITLE/.test(p)));
  const other = mutatePrTitle('PR_TITLE: ${{ github.event.pull_request.title }}', 'PR_TITLE: ${{ github.event.pull_request.body }}');
  assert.ok(checkPrTitleStep(other).some((p) => /env: PR_TITLE/.test(p)));
});

test('mutation: the plain pull_request trigger, a changed type list or extra permissions are caught', () => {
  assert.ok(checkPrTitleTrigger(mutatePrTitle('pull_request_target:', 'pull_request:')).length > 0);
  assert.ok(checkPrTitleTrigger(mutatePrTitle('[opened, edited, synchronize, reopened]', '[opened, synchronize]')).length > 0);
  assert.ok(checkPrTitlePermissions(mutatePrTitle('  contents: read\n', '  contents: read\n  pull-requests: write\n')).length > 0);
  assert.ok(checkPrTitlePermissions(mutatePrTitle('  contents: read\n', '  contents: write\n')).length > 0);
});

test('mutation: a renamed job, a second job or a skippable step is caught', () => {
  assert.ok(checkPrTitleJob(mutatePrTitle('    name: PR title\n', '    name: Check\n')).length > 0);
  assert.ok(checkPrTitleJob(`${PR_TITLE.replace(/\n*$/, '\n')}\n  other:\n    name: Other\n    runs-on: ubuntu-latest\n`).length > 0);
  assert.ok(checkPrTitleStep(mutatePrTitle('        run: node scripts/check-pr-title.js\n', '        run: node scripts/check-pr-title.js\n        continue-on-error: true\n')).some((p) => /continue-on-error/.test(p)));
});

test('helpers: stepsOf and jobBlock read another job and return nothing for a missing one', () => {
  assert.ok(stepsOf(PR_TITLE, 'pr-title').length >= 3);
  assert.deepEqual(stepsOf(PR_TITLE, 'no-such-job'), []);
  assert.equal(jobBlock(PR_TITLE, 'no-such-job'), null);
});

// ---- release-please.yml: the release pull request ----
//
// `prepare` runs on every push to main: release-please opens or updates the release pull request, and
// when it did, auto-merge is switched on (`--auto --squash`: GitHub merges it once the checks pass,
// never `--admin`). `force` runs for a workflow_dispatch with a version: it pushes one empty commit
// with a `Release-As:` footer to main, which the push then turns into a release pull request at that
// version. Both use the release credential (an admin's token) only as GH_TOKEN or `token:`.

const secretRef = '${{ secrets.RELEASE_PLEASE_TOKEN }}';

/** The step of `job` whose name is `name`, or undefined. */
const stepNamed = (text, job, name) => stepsOf(text, job).find((s) => s.name === name);

/** Index of the first step of `job` matching `pred`, or -1. */
const stepIndex = (text, job, pred) => stepsOf(text, job).findIndex(pred);

function checkRpTriggers(text) {
  const problems = [];
  const on = /^on:\n((?: {2}.*\n|\n)+)/m.exec(text)?.[1] ?? '';
  if (!/^ {2}push:\n {4}branches: \[main\]\n/m.test(on)) problems.push('the workflow does not trigger on push to branches [main] only');
  if (!/^ {2}workflow_dispatch:\n {4}inputs:\n {6}release-as:\n/m.test(on)) problems.push('the workflow_dispatch has no release-as input');
  const input = /^ {6}release-as:\n((?: {8}.*\n)+)/m.exec(on)?.[1] ?? '';
  if (!/^ {8}type: string$/m.test(input)) problems.push('the release-as input is not of type string');
  if (!/^ {8}required: false$/m.test(input)) problems.push('the release-as input is not required: false');
  if (/^ {2}(?:pull_request|pull_request_target|schedule|workflow_run):/m.test(on)) problems.push('the workflow has a trigger besides push and workflow_dispatch');
  return problems;
}

function checkRpTop(text) {
  const problems = [];
  const perms = topBlock(text, 'permissions');
  if (!perms) problems.push('the workflow has no top-level permissions block');
  else if (perms.map((l) => l.trim()).join('|') !== 'contents: read') problems.push('the workflow permissions are not only contents: read');
  if (/^ {4}permissions:/m.test(text)) problems.push('a job sets its own permissions');
  const conc = topBlock(text, 'concurrency')?.map((l) => l.trim()).join('|');
  if (conc !== 'group: release-please|cancel-in-progress: false') problems.push('concurrency is not group: release-please with cancel-in-progress: false');
  return problems;
}

function checkRpJobs(text) {
  const problems = [];
  const jobs = [...text.matchAll(/^ {2}([a-z][a-z-]*):\n/gm)].map((m) => m[1]).filter((j) => jobBlock(text, j)?.includes('runs-on:'));
  if (jobs.join(',') !== 'force,prepare') problems.push(`the jobs are ${jobs.join(',') || 'none'}, not force and prepare`);
  for (const job of ['force', 'prepare']) {
    const block = jobBlock(text, job);
    if (!block) { problems.push(`there is no ${job} job`); continue; }
    if (!/^ {4}environment: release-pr$/m.test(block)) problems.push(`the ${job} job has no environment: release-pr`);
  }
  const force = jobBlock(text, 'force') ?? '';
  if (!/^ {4}if: github\.event_name == 'workflow_dispatch' && inputs\.release-as != ''$/m.test(force)) problems.push("force does not run only for a workflow_dispatch with inputs.release-as != ''");
  const prepare = jobBlock(text, 'prepare') ?? '';
  if (!/^ {4}if: github\.event_name == 'push' \|\| \(github\.event_name == 'workflow_dispatch' && inputs\.release-as == ''\)$/m.test(prepare)) problems.push("prepare does not run only for a push or a workflow_dispatch with inputs.release-as == ''");
  return problems;
}

/** The common start of a job: checkout, setup-node (20), then the token check, in that order. */
function checkRpStart(text, job, { pushes }) {
  const problems = [];
  const steps = stepsOf(text, job);
  const iCheckout = steps.findIndex((s) => /uses: actions\/checkout@v5\b/.test(s.text));
  const iNode = steps.findIndex((s) => /uses: actions\/setup-node@v5\b/.test(s.text));
  const iToken = steps.findIndex((s) => /^ {8}run: node scripts\/check-release-token\.js$/m.test(s.text));
  if (iCheckout !== 0) problems.push(`${job}: the first step is not actions/checkout@v5`);
  if (iNode !== 1) problems.push(`${job}: the second step is not actions/setup-node@v5`);
  if (iNode >= 0 && !/^ {10}node-version: 20$/m.test(steps[iNode].text)) problems.push(`${job}: setup-node does not use node-version: 20`);
  if (iToken !== 2) problems.push(`${job}: the third step is not node scripts/check-release-token.js`);
  if (iToken >= 0 && !new RegExp(`^ {10}GH_TOKEN: ${secretRef.replace(/[$.{}]/g, '\\$&')}$`, 'm').test(steps[iToken].text)) problems.push(`${job}: the token check does not get GH_TOKEN from the release secret`);
  const checkout = steps[iCheckout]?.text ?? '';
  const hasToken = /^ {10}token: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(checkout);
  if (pushes && !hasToken) problems.push(`${job}: the checkout does not take the release token (it pushes)`);
  if (!pushes && /^ {10}token:/m.test(checkout)) problems.push(`${job}: the checkout takes a token though the job pushes nothing`);
  if (!pushes && /^ {10}ref:/m.test(checkout)) problems.push(`${job}: the checkout sets ref:`);
  return problems;
}

function checkRpForce(text) {
  const problems = checkRpStart(text, 'force', { pushes: true });
  const steps = stepsOf(text, 'force');
  const checkout = steps[0]?.text ?? '';
  if (!/^ {10}ref: main$/m.test(checkout)) problems.push('force: the checkout is not of main');
  if (!/^ {10}fetch-depth: 0$/m.test(checkout)) problems.push('force: the checkout has no fetch-depth: 0');
  const iFetch = steps.findIndex((s) => /^ {8}run: git fetch --tags\b/m.test(s.text));
  const iMsg = steps.findIndex((s) => /^ {8}run:.*node scripts\/release-as-message\.js/m.test(s.text));
  const iCommit = steps.findIndex((s) => /^ {8}run:.*\bcommit\b/m.test(s.text));
  const iPush = steps.findIndex((s) => /^ {8}run:.*\bgit push\b/m.test(s.text));
  const iNotice = steps.findIndex((s) => /::notice::/.test(s.text));
  const order = [['the tag fetch', iFetch], ['the message step', iMsg], ['the commit', iCommit], ['the push', iPush], ['the notice', iNotice]];
  for (const [label, i] of order) if (i < 0) problems.push(`force: there is no step for ${label}`);
  if (order.every(([, i]) => i >= 0) && !order.every(([, i], k) => k === 0 ? i > 2 : i > order[k - 1][1])) problems.push('force: the steps are not in order (token check, tag fetch, message, commit, push, notice)');
  if (iMsg >= 0) {
    const m = steps[iMsg].text;
    if (!/--root \.(?:\s|$)/m.test(m) || !/--out "\$RUNNER_TEMP\/[\w.-]+"/.test(m)) problems.push('force: the message step has no --root . and --out "$RUNNER_TEMP/..."');
    if (!/^ {10}INPUT_RELEASE_AS: \$\{\{ inputs\.release-as \}\}$/m.test(m)) problems.push('force: the version does not reach the message step through env: INPUT_RELEASE_AS');
  }
  if (iCommit >= 0) {
    const c = steps[iCommit].text;
    if (!c.includes("-c user.name='total-recall release'")) problems.push('force: the commit has no -c user.name');
    if (!c.includes("-c user.email='release@users.noreply.github.com'")) problems.push('force: the commit has no -c user.email');
    if (!/commit --allow-empty -F "\$RUNNER_TEMP\/[\w.-]+"/.test(c)) problems.push('force: the commit is not an empty commit from the message file (commit --allow-empty -F)');
  }
  if (iPush >= 0) {
    const p = steps[iPush].text;
    if (!/^ {8}run: git push origin HEAD:main$/m.test(p)) problems.push('force: the push is not exactly git push origin HEAD:main');
  }
  if (iNotice >= 0 && !/title of the release/i.test(steps[iNotice].text)) problems.push('force: the closing notice does not say the title of the release pull request must be checked');
  if (/--force|--force-with-lease|git push[^\n]* -f\b/.test(jobBlock(text, 'force') ?? '')) problems.push('force: a push forces');
  return problems;
}

function checkRpPrepare(text) {
  const problems = checkRpStart(text, 'prepare', { pushes: false });
  const steps = stepsOf(text, 'prepare');
  const iAction = steps.findIndex((s) => /uses: googleapis\/release-please-action@/m.test(s.text));
  if (iAction !== 3) problems.push('prepare: the fourth step is not googleapis/release-please-action');
  // The job holds the admin token, so the action is pinned to a commit, with the tag it was taken from.
  if (iAction >= 0 && !/^ {8}uses: googleapis\/release-please-action@[0-9a-f]{40} # v4$/m.test(steps[iAction].text)) problems.push('prepare: the action is not pinned as googleapis/release-please-action@<40 lowercase hex> # v4');
  const action = steps[iAction]?.text ?? '';
  const id = (/^ {8}id: (.+)$/m.exec(action) ?? [])[1]?.trim();
  if (!id) problems.push('prepare: the release-please step has no id');
  if (!/^ {10}config-file: release-please-config\.json$/m.test(action)) problems.push('prepare: the action has no config-file: release-please-config.json');
  if (!/^ {10}manifest-file: \.release-please-manifest\.json$/m.test(action)) problems.push('prepare: the action has no manifest-file: .release-please-manifest.json');
  if (!/^ {10}token: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(action)) problems.push('prepare: the action does not take the release token');
  if (/release-as:/.test(action)) problems.push('prepare: the action is given release-as (it is ignored in manifest mode)');
  const merge = steps.find((s) => /gh pr merge/.test(s.text));
  if (!merge) return [...problems, 'prepare: no step runs gh pr merge'];
  if (steps.indexOf(merge) !== iAction + 1) problems.push('prepare: the merge step does not follow the action');
  if (id && !new RegExp(`^ {8}if: steps\\.${id}\\.outputs\\.prs_created == 'true'$`, 'm').test(merge.text)) problems.push("prepare: the merge runs without if: steps.<id>.outputs.prs_created == 'true'");
  if (!/--auto --squash/.test(merge.text)) problems.push('prepare: the merge is not gh pr merge ... --auto --squash');
  if (id && !new RegExp(`^ {10}RELEASE_PR: \\$\\{\\{ steps\\.${id}\\.outputs\\.pr \\}\\}$`, 'm').test(merge.text)) problems.push('prepare: the pull request reaches the merge step through env: RELEASE_PR from the action output pr');
  if (!/jq -r \.number/.test(merge.text)) problems.push('prepare: the number is not read with jq -r .number');
  if (!/^ {10}GH_TOKEN: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(merge.text)) problems.push('prepare: the merge step does not get GH_TOKEN from the release secret');
  return problems;
}

function checkRpSafety(text) {
  const problems = [];
  if (/--admin/.test(text)) problems.push('the workflow uses --admin');
  for (const job of ['force', 'prepare']) {
    for (const r of runTexts(text, job)) {
      if (r.value.includes('${{')) problems.push(`the run: of "${r.step}" interpolates an expression into the shell`);
      if (/secrets\./i.test(r.value)) problems.push(`the run: of "${r.step}" mentions a secret`);
    }
  }
  const lines = text.split('\n');
  lines.forEach((l, i) => {
    if (!/secrets\./.test(l) || l.trim().startsWith('#')) return;
    if (!/^ +(?:GH_TOKEN|token): \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/.test(l)) problems.push(`line ${i + 1} uses a secret other than as GH_TOKEN or token:`);
  });
  if (/\becho\b[^\n]*(?:GH_TOKEN|RELEASE_PLEASE_TOKEN)/.test(text)) problems.push('the workflow echoes the token');
  if (/continue-on-error:/.test(text)) problems.push('a step has continue-on-error:');
  return problems;
}

const checkRpWorkflow = (text) => [
  ...checkRpTriggers(text),
  ...checkRpTop(text),
  ...checkRpJobs(text),
  ...checkRpForce(text),
  ...checkRpPrepare(text),
  ...checkRpSafety(text),
];

const RELEASE_PLEASE = read('release-please.yml');

const mutateRp = (from, to) => {
  const mutated = RELEASE_PLEASE.replace(from, to);
  assert.notEqual(mutated, RELEASE_PLEASE, `release-please.yml contains ${JSON.stringify(from)}`);
  return mutated;
};

test('release-please.yml: triggers are push to main and workflow_dispatch with an optional string release-as', () => {
  assert.deepEqual(checkRpTriggers(RELEASE_PLEASE), []);
});

test('release-please.yml: contents: read permissions and the release-please concurrency group', () => {
  assert.deepEqual(checkRpTop(RELEASE_PLEASE), []);
});

test('release-please.yml: two jobs, both in the release-pr environment, each with its own condition', () => {
  assert.deepEqual(checkRpJobs(RELEASE_PLEASE), []);
});

test('release-please.yml: force starts checkout, setup-node, token check, then fetches tags, builds the message, commits, pushes and notices', () => {
  assert.deepEqual(checkRpForce(RELEASE_PLEASE), []);
});

test('release-please.yml: prepare starts checkout, setup-node, token check, then runs the action and auto-merges only when a PR was created', () => {
  assert.deepEqual(checkRpPrepare(RELEASE_PLEASE), []);
});

test('release-please.yml: no --admin, no expression in a run:, the secret only as GH_TOKEN or token:', () => {
  assert.deepEqual(checkRpSafety(RELEASE_PLEASE), []);
});

test('release-please.yml: the whole workflow passes', () => {
  assert.deepEqual(checkRpWorkflow(RELEASE_PLEASE), []);
});

test('release-please.yml: the version the message script checks agrees with the helpers the tests import', () => {
  assert.equal(isValidVersion('4.14.0'), true);
  assert.ok(compareVersions('4.14.0', '4.13.0') > 0);
});

test('mutation: the release-please action on a moving tag, or a commit without the # v4 comment, is caught', () => {
  const sha = '5c625bfb5d1ff62eadeeb3772007f7f66fdcf071';
  const moving = mutateRp(`release-please-action@${sha} # v4`, 'release-please-action@v4');
  assert.ok(checkRpPrepare(moving).some((p) => /not pinned/.test(p)));
  const bare = mutateRp(`release-please-action@${sha} # v4`, `release-please-action@${sha}`);
  assert.ok(checkRpPrepare(bare).some((p) => /not pinned/.test(p)));
  const upper = mutateRp(`release-please-action@${sha} # v4`, `release-please-action@${sha.toUpperCase()} # v4`);
  assert.ok(checkRpPrepare(upper).some((p) => /not pinned/.test(p)));
});

test('mutation: --admin on the merge is caught', () => {
  assert.ok(checkRpSafety(mutateRp('gh pr merge "$number" --auto --squash', 'gh pr merge "$number" --auto --squash --admin')).some((p) => /--admin/.test(p)));
});

test('mutation: a dropped environment is caught on either job', () => {
  const first = RELEASE_PLEASE.indexOf('    environment: release-pr\n');
  assert.ok(first >= 0);
  const noForce = RELEASE_PLEASE.replace('    environment: release-pr\n', '');
  assert.ok(checkRpJobs(noForce).some((p) => /no environment/.test(p)));
  const noPrepare = RELEASE_PLEASE.slice(0, RELEASE_PLEASE.lastIndexOf('    environment: release-pr\n')) + RELEASE_PLEASE.slice(RELEASE_PLEASE.lastIndexOf('    environment: release-pr\n') + '    environment: release-pr\n'.length);
  assert.ok(checkRpJobs(noPrepare).some((p) => /no environment/.test(p)));
});

test('mutation: the input interpolated into a run: is caught', () => {
  const mutated = mutateRp('--root . --out', '--root . --version ${{ inputs.release-as }} --out');
  assert.ok(checkRpSafety(mutated).some((p) => /interpolates an expression/.test(p)));
});

test('mutation: the secret in a run:, echoed or under another key is caught', () => {
  assert.ok(checkRpSafety(mutateRp('run: node scripts/check-release-token.js', 'run: echo ${{ secrets.RELEASE_PLEASE_TOKEN }}')).length > 0);
  assert.ok(checkRpSafety(mutateRp('          RELEASE_PR: ${{ steps.release-please.outputs.pr }}', '          LEAK: ${{ secrets.RELEASE_PLEASE_TOKEN }}\n          RELEASE_PR: ${{ steps.release-please.outputs.pr }}')).some((p) => /other than as GH_TOKEN or token:/.test(p)));
});

test('mutation: a force push, a merge without the prs_created condition or a skipped token check is caught', () => {
  assert.ok(checkRpForce(mutateRp('git push origin HEAD:main', 'git push --force origin HEAD:main')).length > 0);
  assert.ok(checkRpPrepare(mutateRp(/ {8}if: steps\.release-please\.outputs\.prs_created == 'true'\n/, '')).some((p) => /prs_created/.test(p)));
  assert.ok(checkRpPrepare(mutateRp("steps.release-please.outputs.prs_created == 'true'", 'steps.release-please.outputs.prs_created')).some((p) => /prs_created/.test(p)));
  const noToken = RELEASE_PLEASE.replace(/      - name: Check the release credential\n(?: {8}.*\n)+\n?/, '');
  assert.notEqual(noToken, RELEASE_PLEASE);
  assert.ok(checkRpForce(noToken).length > 0 || checkRpPrepare(noToken).length > 0);
});

test('mutation: a checkout that comes after the token check, or a forced dispatch that fetches no tags, is caught', () => {
  assert.ok(checkRpForce(mutateRp(/ {8}run: git fetch --tags.*\n/, '        run: true\n')).some((p) => /no step for the tag fetch/.test(p)));
  assert.ok(checkRpForce(mutateRp('          ref: main\n', '')).some((p) => /not of main/.test(p)));
  assert.ok(checkRpForce(mutateRp("-c user.email='release@users.noreply.github.com' ", '')).some((p) => /user\.email/.test(p)));
});

test('mutation: a changed trigger, permission or concurrency is caught', () => {
  assert.ok(checkRpTriggers(mutateRp('    branches: [main]\n', '    branches: [main, dev]\n')).length > 0);
  assert.ok(checkRpTriggers(mutateRp('        required: false\n', '        required: true\n')).some((p) => /required/.test(p)));
  assert.ok(checkRpTop(mutateRp('  contents: read\n', '  contents: write\n')).length > 0);
  assert.ok(checkRpTop(mutateRp('  cancel-in-progress: false\n', '  cancel-in-progress: true\n')).length > 0);
});

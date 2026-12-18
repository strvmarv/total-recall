// scripts/release-automation.test.js — guards the workflows of the release automation
// (.github/workflows/pr-title.yml and the ones added after it).
//
// There is no YAML parser (the repo has no dependencies for this), so each workflow is read as text.
// Every check is a function of the workflow text that returns a list of problems, so a test can also
// run it on a copy with one deliberate defect and see it fail (the style of release-workflow.test.js).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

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

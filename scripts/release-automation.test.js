// scripts/release-automation.test.js — guards the workflows of the release automation
// (.github/workflows/pr-title.yml, release-please.yml and the ones added after them).
//
// There is no YAML parser (the repo has no dependencies for this), so each workflow is read as text.
// Every check is a function of the workflow text that returns a list of problems, so a test can also
// run it on a copy with one deliberate defect and see it fail (the style of release-workflow.test.js).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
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
// The workflow runs on `pull_request`. It first ran on `pull_request_target`, so that a pull request could
// not change the check that judges it, but GitHub blocks that event on public repositories by default and
// every run ended as `startup_failure`. On `pull_request` the workflow and the script come from the pull
// request's own merge commit, so it can edit the check; `commit-title.yml` reports a bad title after the
// merge. What stays safe is pinned here: only `contents: read`, no secret, the default checkout, and the
// title never in a shell command.

const PR_TITLE_JOB = 'PR title';

function checkPrTitleTrigger(text) {
  const problems = [];
  if (!/^on:\n {2}pull_request:\n {4}types: \[opened, edited, synchronize, reopened\]\n/m.test(text)) {
    problems.push('the workflow does not trigger on pull_request with types [opened, edited, synchronize, reopened]');
  }
  // The `on:` block only: the header comment may explain why the other event is not used.
  const events = (topBlock(text, 'on') ?? []).map((l) => (/^ {2}([a-z_]+):/.exec(l) ?? [])[1]).filter(Boolean);
  if (events.includes('pull_request_target')) problems.push('the workflow triggers on pull_request_target, which GitHub blocks on public repositories');
  if (events.join(',') !== 'pull_request') problems.push(`the workflow triggers on ${events.join(', ') || 'nothing'}, not only pull_request`);
  return problems;
}

// No secret reaches the job: a pull request can change this workflow, so a secret in it would be theirs.
function checkPrTitleSecrets(text) {
  const problems = [];
  if (/\$\{\{[^}]*\bsecrets\b/.test(text)) problems.push('the workflow uses a secret in an expression');
  if (/^\s*secrets:/m.test(text)) problems.push('the workflow passes secrets');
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
  const problems = name === PR_TITLE_JOB ? [] : [`the job is not named "${PR_TITLE_JOB}"`];
  // A skipped job counts as a pass for a required check, so nothing may make this one conditional or wait.
  if (/^ {4}(?:needs|if|environment|strategy|continue-on-error|outputs):/m.test(block)) problems.push('the job has needs, if, environment, strategy, continue-on-error or outputs');
  return problems;
}

function checkPrTitleCheckout(text, jobName = 'pr-title') {
  const problems = [];
  const job = jobBlock(text, jobName) ?? '';
  const checkouts = stepsOf(text, jobName).filter((s) => /uses: actions\/checkout@/.test(s.text));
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
  ...checkPrTitleSecrets(text),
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

test('pr-title.yml: triggers on pull_request, and only that, for opened, edited, synchronize and reopened', () => {
  assert.deepEqual(checkPrTitleTrigger(PR_TITLE), []);
});

test('pr-title.yml: the permissions are only contents: read', () => {
  assert.deepEqual(checkPrTitlePermissions(PR_TITLE), []);
});

test('pr-title.yml: no secret reaches the job', () => {
  assert.deepEqual(checkPrTitleSecrets(PR_TITLE), []);
});

test('pr-title.yml: one job, named "PR title"', () => {
  assert.deepEqual(checkPrTitleJob(PR_TITLE), []);
});

test('pr-title.yml: the only checkout is the default one, with no ref and no other repository', () => {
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

test('mutation: pull_request_target back, a second event, a changed type list or extra permissions are caught', () => {
  const target = checkPrTitleTrigger(mutatePrTitle('  pull_request:\n', '  pull_request_target:\n'));
  assert.ok(target.some((p) => /pull_request_target/.test(p)), target.join('; '));
  assert.ok(target.some((p) => /does not trigger on pull_request with/.test(p)), target.join('; '));
  const both = checkPrTitleTrigger(mutatePrTitle('  pull_request:\n', '  pull_request_target:\n    types: [opened]\n  pull_request:\n'));
  assert.ok(both.some((p) => /not only pull_request/.test(p)), both.join('; '));
  const push = checkPrTitleTrigger(mutatePrTitle(/(    types: \[opened, edited, synchronize, reopened\]\n)/, '$1  push:\n    branches: [main]\n'));
  assert.ok(push.some((p) => /push, pull_request|pull_request, push|not only pull_request/.test(p)), push.join('; '));
  assert.ok(checkPrTitleTrigger(mutatePrTitle('[opened, edited, synchronize, reopened]', '[opened, synchronize]')).length > 0);
  assert.ok(checkPrTitlePermissions(mutatePrTitle('  contents: read\n', '  contents: read\n  pull-requests: write\n')).length > 0);
  assert.ok(checkPrTitlePermissions(mutatePrTitle('  contents: read\n', '  contents: write\n')).length > 0);
});

test('mutation: a secret in an expression or a passed-on secrets block is caught', () => {
  const expr = mutatePrTitle('PR_TITLE: ${{ github.event.pull_request.title }}', 'PR_TITLE: ${{ github.event.pull_request.title }}\n          TOKEN: ${{ secrets.RELEASE_PLEASE_TOKEN }}');
  assert.ok(checkPrTitleSecrets(expr).some((p) => /secret in an expression/.test(p)));
  const passed = mutatePrTitle('    runs-on: ubuntu-latest\n', '    runs-on: ubuntu-latest\n    secrets: inherit\n');
  assert.ok(checkPrTitleSecrets(passed).some((p) => /passes secrets/.test(p)));
});

test('mutation: a job that can be skipped or made to wait (if, needs, environment, strategy, continue-on-error) is caught', () => {
  for (const line of ['if: false', 'if: github.event.action == \'opened\'', 'needs: other', 'environment: release', 'strategy:\n      matrix:\n        x: [1]', 'continue-on-error: true']) {
    const problems = checkPrTitleJob(mutatePrTitle('    runs-on: ubuntu-latest\n', `    runs-on: ubuntu-latest\n    ${line}\n`));
    assert.ok(problems.some((p) => /needs, if, environment/.test(p)), `${line}: ${problems.join('; ')}`);
  }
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

// ---- commit-title.yml: the report after the merge ----
//
// A squash commit on main whose subject is not a conventional title fails this run. It reports and blocks
// nothing: it starts only on a push to main, it is not a required check, and no workflow waits for it.

const COMMIT_TITLE = read('commit-title.yml');
const COMMIT_JOB = 'commit-title';

const mutateCommitTitle = (from, to) => {
  const mutated = COMMIT_TITLE.replace(from, to);
  assert.notEqual(mutated, COMMIT_TITLE, `commit-title.yml contains ${JSON.stringify(from)}`);
  return mutated;
};

function checkCommitTitleTrigger(text) {
  const problems = [];
  if (!/^on:\n {2}push:\n {4}branches: \[main\]\n(?! {2,})/m.test(text)) problems.push('the workflow does not trigger on a push to [main] and nothing else under push:');
  const events = (topBlock(text, 'on') ?? []).map((l) => (/^ {2}([a-z_]+):/.exec(l) ?? [])[1]).filter(Boolean);
  if (events.join(',') !== 'push') problems.push(`the workflow triggers on ${events.join(', ') || 'nothing'}, not only push`);
  return problems;
}

function checkCommitTitleJob(text) {
  const problems = [];
  if (!/^name: Commit title\n/.test(text)) problems.push('the workflow is not named "Commit title"');
  // Counted by runs-on:, because `  push:` under on: looks like a job name to the other job regexes.
  const jobs = [...text.matchAll(/^ {2}([a-z][a-z-]*):\n/gm)].map((m) => m[1]).filter((j) => jobBlock(text, j)?.includes('runs-on:'));
  if (jobs.join(',') !== COMMIT_JOB) return [...problems, `the jobs are ${jobs.join(',') || 'none'}, not ${COMMIT_JOB}`];
  const block = jobBlock(text, COMMIT_JOB);
  if (!/^ {4}name: Commit title$/m.test(block)) problems.push('the job is not named "Commit title"');
  if (/^ {4}(?:needs|if|environment|strategy|continue-on-error|outputs):/m.test(block)) problems.push('the job has needs, if, environment, strategy, continue-on-error or outputs');
  return problems;
}

function checkCommitTitleStep(text) {
  const problems = [];
  const steps = stepsOf(text, COMMIT_JOB);
  const check = steps.find((s) => /^ {8}run:.*check-commit-subject\.js/m.test(s.text));
  if (!check) return ['no step runs node scripts/check-commit-subject.js'];
  if (!/^ {8}run: node scripts\/check-commit-subject\.js$/m.test(check.text)) problems.push('the run: line is not exactly node scripts/check-commit-subject.js');
  if (!/^ {8}env:\n {10}COMMIT_MESSAGE: \$\{\{ github\.event\.head_commit\.message \}\}$/m.test(check.text)) {
    problems.push('the message does not reach the step through env: COMMIT_MESSAGE: ${{ github.event.head_commit.message }}');
  }
  if (steps.some((s) => /^(?: {6}- | {8})(?:if|continue-on-error):/m.test(s.text))) problems.push('a step has an if: or continue-on-error:, so the check can be skipped or ignored');
  for (const r of runTexts(text, COMMIT_JOB)) {
    if (r.value.includes('${{')) problems.push(`the run: of "${r.step}" interpolates an expression into the shell`);
  }
  const uses = [...text.matchAll(/github\.event\.head_commit\.message/g)].length;
  if (uses !== 1) problems.push(`the message expression appears ${uses} times, not once (in env: COMMIT_MESSAGE)`);
  return problems;
}

/** No other workflow starts on, waits for or names this one outside a comment. `others` is {file name: text}. */
function checkNothingWaitsForCommitTitle(others) {
  const problems = [];
  for (const [file, text] of Object.entries(others)) {
    const code = text.split('\n').filter((l) => !/^\s*#/.test(l)).join('\n');
    if (/Commit title|commit-title/.test(code)) problems.push(`${file} names the Commit title workflow`);
  }
  return problems;
}

const checkCommitTitleWorkflow = (text) => [
  ...checkCommitTitleTrigger(text),
  ...checkPrTitlePermissions(text),
  ...checkPrTitleSecrets(text),
  ...checkCommitTitleJob(text),
  ...checkPrTitleCheckout(text, COMMIT_JOB),
  ...checkCommitTitleStep(text),
];

function otherWorkflows() {
  const dir = new URL('../.github/workflows/', import.meta.url);
  const out = {};
  for (const f of fs.readdirSync(dir)) if (/\.ya?ml$/.test(f) && f !== 'commit-title.yml') out[f] = fs.readFileSync(new URL(f, dir), 'utf8');
  return out;
}

test('commit-title.yml: triggers on a push to main and only that', () => {
  assert.deepEqual(checkCommitTitleTrigger(COMMIT_TITLE), []);
});

test('commit-title.yml: contents: read only and no secret', () => {
  assert.deepEqual(checkPrTitlePermissions(COMMIT_TITLE), []);
  assert.deepEqual(checkPrTitleSecrets(COMMIT_TITLE), []);
});

test('commit-title.yml: one job, named "Commit title", with nothing that makes it wait or skip', () => {
  assert.deepEqual(checkCommitTitleJob(COMMIT_TITLE), []);
});

test('commit-title.yml: the only checkout is the default one', () => {
  assert.deepEqual(checkPrTitleCheckout(COMMIT_TITLE, COMMIT_JOB), []);
});

test('commit-title.yml: the message reaches the script through env and the run: is the bare command', () => {
  assert.deepEqual(checkCommitTitleStep(COMMIT_TITLE), []);
});

test('commit-title.yml: the whole workflow passes', () => {
  assert.deepEqual(checkCommitTitleWorkflow(COMMIT_TITLE), []);
});

test('commit-title.yml: no other workflow names it, so nothing waits for it', () => {
  const others = otherWorkflows();
  assert.ok(Object.keys(others).length >= 5, Object.keys(others).join(', '));
  assert.deepEqual(checkNothingWaitsForCommitTitle(others), []);
});

test('mutation: a second trigger, a branch list or a pull request trigger is caught', () => {
  assert.ok(checkCommitTitleTrigger(mutateCommitTitle('  push:\n', '  pull_request:\n    types: [opened]\n  push:\n')).some((p) => /not only push/.test(p)));
  assert.ok(checkCommitTitleTrigger(mutateCommitTitle('    branches: [main]\n', '    branches: [main, "feat/**"]\n')).some((p) => /does not trigger on a push to \[main\]/.test(p)));
  assert.ok(checkCommitTitleTrigger(mutateCommitTitle('    branches: [main]\n', '    branches: [main]\n    tags: ["v*"]\n')).some((p) => /does not trigger on a push to \[main\]/.test(p)));
  assert.ok(checkCommitTitleTrigger(mutateCommitTitle('  push:\n', '  workflow_run:\n    workflows: [X]\n  push:\n')).some((p) => /not only push/.test(p)));
});

test('mutation: extra permissions or a secret are caught', () => {
  assert.ok(checkPrTitlePermissions(mutateCommitTitle('  contents: read\n', '  contents: write\n')).length > 0);
  assert.ok(checkPrTitlePermissions(mutateCommitTitle('  contents: read\n', '  contents: read\n  issues: write\n')).length > 0);
  assert.ok(checkPrTitleSecrets(mutateCommitTitle('COMMIT_MESSAGE: ${{ github.event.head_commit.message }}', 'COMMIT_MESSAGE: ${{ github.event.head_commit.message }}\n          T: ${{ secrets.X }}')).length > 0);
});

test('mutation: a renamed or second job, a needs, an if or continue-on-error is caught', () => {
  assert.ok(checkCommitTitleJob(mutateCommitTitle('    name: Commit title\n', '    name: Check\n')).length > 0);
  assert.ok(checkCommitTitleJob(mutateCommitTitle(/^name: Commit title\n/, 'name: Other\n')).length > 0);
  assert.ok(checkCommitTitleJob(`${COMMIT_TITLE.replace(/\n*$/, '\n')}\n  other:\n    name: Other\n    runs-on: ubuntu-latest\n`).length > 0);
  assert.ok(checkCommitTitleJob(mutateCommitTitle('    runs-on: ubuntu-latest\n', '    runs-on: ubuntu-latest\n    needs: other\n')).some((p) => /needs/.test(p)));
  assert.ok(checkCommitTitleJob(mutateCommitTitle('    runs-on: ubuntu-latest\n', '    runs-on: ubuntu-latest\n    if: false\n')).some((p) => /needs, if/.test(p)));
  assert.ok(checkCommitTitleStep(mutateCommitTitle('        run: node scripts/check-commit-subject.js\n', '        run: node scripts/check-commit-subject.js\n        continue-on-error: true\n')).some((p) => /continue-on-error/.test(p)));
});

test('mutation: a message put in the run: line, a dropped env or a checkout of another ref is caught', () => {
  const inRun = checkCommitTitleStep(mutateCommitTitle('run: node scripts/check-commit-subject.js', 'run: COMMIT_MESSAGE="${{ github.event.head_commit.message }}" node scripts/check-commit-subject.js'));
  assert.ok(inRun.some((p) => /interpolates an expression/.test(p)), inRun.join('; '));
  assert.ok(inRun.some((p) => /not exactly node scripts\/check-commit-subject\.js/.test(p)), inRun.join('; '));
  assert.ok(checkCommitTitleStep(mutateCommitTitle(/ +env:\n +COMMIT_MESSAGE: .*\n/, '')).some((p) => /env: COMMIT_MESSAGE/.test(p)));
  assert.ok(checkCommitTitleStep(mutateCommitTitle('github.event.head_commit.message', 'github.event.head_commit.author.name')).some((p) => /env: COMMIT_MESSAGE/.test(p)));
  assert.ok(checkPrTitleCheckout(mutateCommitTitle(/(      - uses: actions\/checkout@v5\n)/, '$1        with:\n          ref: main\n'), COMMIT_JOB).some((p) => /sets ref:/.test(p)));
});

test('mutation: another workflow that names Commit title, or waits for it, is caught, and a comment is not', () => {
  const others = otherWorkflows();
  const tag = others['release-tag.yml'];
  assert.ok(tag.includes('workflows: [".NET CI", "Release"]'));
  assert.ok(checkNothingWaitsForCommitTitle({ ...others, 'release-tag.yml': tag.replace('workflows: [".NET CI", "Release"]', 'workflows: [".NET CI", "Release", "Commit title"]') }).length > 0);
  assert.ok(checkNothingWaitsForCommitTitle({ ...others, 'x.yml': 'needs: [commit-title]\n' }).length > 0);
  assert.deepEqual(checkNothingWaitsForCommitTitle({ ...others, 'x.yml': '# see commit-title.yml, the report after the merge\n' }), []);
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
  if (iToken >= 0 && !new RegExp(`^ {10}GH_TOKEN: ${secretRef.replace(/[\\$.{}]/g, '\\$&')}$`, 'm').test(steps[iToken].text)) problems.push(`${job}: the token check does not get GH_TOKEN from the release secret`);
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
  if (iNotice >= 0 && !/opens at that version on the next run; check its title/.test(steps[iNotice].text)) problems.push('force: the closing notice does not say the pull request opens at that version on the next run and its title is to be checked');
  if (iNotice >= 0 && /releasable commit|no pull request may open/.test(steps[iNotice].text)) problems.push('force: the closing notice says a forced version needs a releasable commit, which a dry run contradicted');
  if (iNotice >= 0 && !/needs at least one feat, fix, perf or refactor commit[^\n]*stays pending[^\n]*close the pull request before it merges/.test(steps[iNotice].text)) problems.push('force: the closing notice does not warn that a forced release needs a feat, fix, perf or refactor commit and how to recover');
  if (iNotice >= 0 && /[`$]|\s#/.test(steps[iNotice].text.split('\n').filter((l) => /::notice::/.test(l)).join('\n'))) problems.push('force: the closing notice holds a backtick, a dollar sign or a " #", which the shell or YAML would read');
  if (/--force|--force-with-lease|git push[^\n]* -f\b/.test(jobBlock(text, 'force') ?? '')) problems.push('force: a push forces');
  return problems;
}

function checkRpPrepare(text) {
  const problems = checkRpStart(text, 'prepare', { pushes: false });
  const steps = stepsOf(text, 'prepare');
  // The guard: release-please runs only when the tag of the manifest version exists. A release by hand merges
  // its version bump before its tag; a run then would scan every commit back to the bootstrap commit and open
  // a release pull request at a version nobody asked for.
  const iFetch = steps.findIndex((s) => /^ {8}run: git fetch --tags --force origin$/m.test(s.text));
  const iGuard = steps.findIndex((s) => /^ {8}run: node scripts\/release-guard\.js --root \. --output "\$GITHUB_OUTPUT"$/m.test(s.text));
  const iAction = steps.findIndex((s) => /uses: googleapis\/release-please-action@/m.test(s.text));
  if (iFetch !== 3) problems.push('prepare: the fourth step is not git fetch --tags --force origin');
  if (iGuard !== 4) problems.push('prepare: the fifth step is not node scripts/release-guard.js --root . --output "$GITHUB_OUTPUT"');
  if (iGuard >= 0 && !/^ {8}id: guard$/m.test(steps[iGuard].text)) problems.push('prepare: the guard step has no id: guard');
  if (iGuard >= 0 && /^ {8}if:/m.test(steps[iGuard].text)) problems.push('prepare: the guard step has an if:, so it can be skipped');
  if (iAction !== 5) problems.push('prepare: the sixth step is not googleapis/release-please-action');
  // The job holds the admin token, so the action is pinned to a commit, with the tag it was taken from.
  if (iAction >= 0 && !/^ {8}uses: googleapis\/release-please-action@[0-9a-f]{40} # v4$/m.test(steps[iAction].text)) problems.push('prepare: the action is not pinned as googleapis/release-please-action@<40 lowercase hex> # v4');
  const action = steps[iAction]?.text ?? '';
  const id = (/^ {8}id: (.+)$/m.exec(action) ?? [])[1]?.trim();
  if (!id) problems.push('prepare: the release-please step has no id');
  if (!/^ {8}if: steps\.guard\.outputs\.run == 'true'$/m.test(action)) problems.push("prepare: the release-please action runs without if: steps.guard.outputs.run == 'true'");
  if (!/^ {10}config-file: release-please-config\.json$/m.test(action)) problems.push('prepare: the action has no config-file: release-please-config.json');
  if (!/^ {10}manifest-file: \.release-please-manifest\.json$/m.test(action)) problems.push('prepare: the action has no manifest-file: .release-please-manifest.json');
  if (!/^ {10}token: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(action)) problems.push('prepare: the action does not take the release token');
  if (/release-as:/.test(action)) problems.push('prepare: the action is given release-as (it is ignored in manifest mode)');
  const merge = steps.find((s) => /gh pr merge/.test(s.text));
  if (!merge) return [...problems, 'prepare: no step runs gh pr merge'];
  if (steps.indexOf(merge) !== iAction + 1) problems.push('prepare: the merge step does not follow the action');
  if (id && !new RegExp(`^ {8}if: steps\\.guard\\.outputs\\.run == 'true' && steps\\.${id}\\.outputs\\.prs_created == 'true'$`, 'm').test(merge.text)) problems.push("prepare: the merge runs without if: steps.guard.outputs.run == 'true' && steps.<id>.outputs.prs_created == 'true'");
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

test('release-please.yml: prepare starts checkout, setup-node, token check, fetches the tags, runs the guard, then the action and auto-merges only when the guard allowed it and a PR was created', () => {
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
  assert.ok(checkRpForce(mutateRp('opens at that version on the next run; check its title.', 'needs at least one releasable commit.')).some((p) => /closing notice/.test(p)));
  assert.ok(checkRpForce(mutateRp('which the tag message ignores.', 'which the tag message ignores, so no pull request may open.')).some((p) => /dry run contradicted/.test(p)));
  assert.ok(checkRpForce(mutateRp('needs at least one feat, fix, perf or refactor commit', 'needs a commit')).some((p) => /how to recover/.test(p)));
  assert.ok(checkRpForce(mutateRp('close the pull request before it merges', 'wait')).some((p) => /how to recover/.test(p)));
  assert.ok(checkRpForce(mutateRp('as a Chores line', 'as a `### Chores` line')).some((p) => /backtick/.test(p)));
  assert.ok(checkRpPrepare(mutateRp(/ {8}if: steps\.guard\.outputs\.run == 'true' && steps\.release-please\.outputs\.prs_created == 'true'\n/, '')).some((p) => /prs_created/.test(p)));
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

test('mutation: a release-please run without the guard is caught', () => {
  const guardIf = "        if: steps.guard.outputs.run == 'true'\n";
  // the guard condition dropped from the action
  const noActionIf = mutateRp(`        id: release-please\n${guardIf}`, '        id: release-please\n');
  assert.ok(checkRpPrepare(noActionIf).some((p) => /action runs without if/.test(p)));
  // the guard condition dropped from the merge step
  const noMergeGuard = mutateRp("        if: steps.guard.outputs.run == 'true' && steps.release-please.outputs.prs_created == 'true'\n", "        if: steps.release-please.outputs.prs_created == 'true'\n");
  assert.ok(checkRpPrepare(noMergeGuard).some((p) => /merge runs without if/.test(p)));
  // the guard step missing, after the action, skippable, without its id or without the tag fetch
  const noGuard = RELEASE_PLEASE.replace(/      - name: Check the release guard\n(?: {8}.*\n)+\n/, '');
  assert.notEqual(noGuard, RELEASE_PLEASE);
  assert.ok(checkRpPrepare(noGuard).length > 0);
  const guardStep = /      - name: Check the release guard\n(?: {8}.*\n)+\n/.exec(RELEASE_PLEASE)[0];
  const actionStart = RELEASE_PLEASE.indexOf('      - name: Run release-please\n');
  const mergeStart = RELEASE_PLEASE.indexOf('      - name: Merge the release pull request when its checks pass\n');
  const moved = RELEASE_PLEASE.replace(guardStep, '').replace('      - name: Merge the release pull request when its checks pass\n', `${guardStep}      - name: Merge the release pull request when its checks pass\n`);
  assert.ok(actionStart >= 0 && mergeStart >= 0);
  assert.ok(checkRpPrepare(moved).some((p) => /fifth step|sixth step/.test(p)));
  assert.ok(checkRpPrepare(mutateRp('        id: guard\n', '')).some((p) => /id: guard/.test(p) || /fifth step/.test(p)));
  assert.ok(checkRpPrepare(mutateRp('        id: guard\n', "        id: guard\n        if: always()\n")).some((p) => /can be skipped/.test(p)));
  assert.ok(checkRpPrepare(mutateRp('run: git fetch --tags --force origin', 'run: git fetch origin')).some((p) => /fourth step/.test(p)));
  assert.ok(checkRpPrepare(mutateRp('--root . --output "$GITHUB_OUTPUT"', '--root . >> "$GITHUB_OUTPUT"')).some((p) => /fifth step/.test(p)));
});

test('mutation: a changed trigger, permission or concurrency is caught', () => {
  assert.ok(checkRpTriggers(mutateRp('    branches: [main]\n', '    branches: [main, dev]\n')).length > 0);
  assert.ok(checkRpTriggers(mutateRp('        required: false\n', '        required: true\n')).some((p) => /required/.test(p)));
  assert.ok(checkRpTop(mutateRp('  contents: read\n', '  contents: write\n')).length > 0);
  assert.ok(checkRpTop(mutateRp('  cancel-in-progress: false\n', '  cancel-in-progress: true\n')).length > 0);
});

// ---- release-tag.yml: the tag and finish workflow ----
//
// `pending` (no environment, no secret) asks which merged release pull request is waiting. `tag` (environment
// release) tags its merge commit M once CI is green and M is on main, and pushes only that tag after the notes
// check. `finish` (environment release) runs after `tag`, also when it failed, and relabels the pull request
// and starts release-please once the tag is at M and the Release run succeeded. The gates that end a job
// quietly are step outputs (`proceed=false`) that every later step tests.

/** The value of a job's `if:`, a folded or literal block scalar joined by spaces, or null. */
function jobIf(text, job) {
  const block = jobBlock(text, job);
  if (!block) return null;
  const lines = block.split('\n');
  const i = lines.findIndex((l) => /^ {4}if:/.test(l));
  if (i < 0) return null;
  const parts = [lines[i].replace(/^ {4}if:\s*/, '').replace(/^[>|][-+]?$/, '')];
  for (const l of lines.slice(i + 1)) {
    if (!/^ {6}\S/.test(l)) break;
    parts.push(l.trim());
  }
  return parts.join(' ').replace(/\s+/g, ' ').trim();
}

/** The value of a step's `if:` (single line), or null. */
const stepIf = (step) => (/^ {8}if: (.*)$/m.exec(step.text) ?? [])[1]?.trim() ?? null;

const RT_PENDING_IF_PARTS = [
  "github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main'",
  "github.event.workflow_run.conclusion == 'success'",
  "github.event.workflow_run.event == 'push'",
  'github.event.workflow_run.head_repository.full_name == github.repository',
  "github.event.workflow_run.name == '.NET CI' && github.event.workflow_run.head_branch == 'main'",
  "github.event.workflow_run.name == 'Release' && startsWith(github.event.workflow_run.head_branch, 'v')",
];

function checkRtTriggers(text) {
  const problems = [];
  const on = /^on:\n((?: {2}.*\n|\n)+)/m.exec(text)?.[1] ?? '';
  if (!/^ {2}workflow_run:\n {4}workflows: \[".NET CI", "Release"\]\n {4}types: \[completed\]\n/m.test(on)) {
    problems.push('the workflow does not trigger on workflow_run of ".NET CI" and "Release" with types [completed]');
  }
  if (!/^ {2}workflow_dispatch:\s*$/m.test(on)) problems.push('the workflow has no workflow_dispatch trigger');
  if (/^ {4}inputs:/m.test(on)) problems.push('the workflow_dispatch takes inputs');
  if (/^ {2}(?:push|pull_request|pull_request_target|schedule|release|issue_comment):/m.test(on)) problems.push('the workflow has a trigger besides workflow_run and workflow_dispatch');
  return problems;
}

function checkRtTop(text) {
  const problems = [];
  const perms = topBlock(text, 'permissions');
  if (!perms) problems.push('the workflow has no top-level permissions block');
  else if (perms.map((l) => l.trim()).join('|') !== 'contents: read|pull-requests: read') problems.push('the workflow permissions are not only contents: read and pull-requests: read');
  if (/^ {4}permissions:/m.test(text)) problems.push('a job sets its own permissions');
  if (/:\s*write\b/.test(text)) problems.push('the workflow grants a write permission');
  if (/^concurrency:/m.test(text)) problems.push('the workflow has a workflow-level concurrency block (it must be on the tag and finish jobs)');
  return problems;
}

function checkRtJobs(text) {
  const problems = [];
  const jobs = [...text.matchAll(/^ {2}([a-z][a-z-]*):\n/gm)].map((m) => m[1]).filter((j) => jobBlock(text, j)?.includes('runs-on:'));
  if (jobs.join(',') !== 'pending,tag,finish') problems.push(`the jobs are ${jobs.join(',') || 'none'}, not pending, tag and finish`);
  const pending = jobBlock(text, 'pending') ?? '';
  if (/^ {4}environment:/m.test(pending)) problems.push('the pending job has an environment');
  if (/secrets\./.test(pending)) problems.push('the pending job mentions a secret');
  const cond = jobIf(text, 'pending');
  if (cond === null) problems.push('the pending job has no if:');
  else {
    for (const part of RT_PENDING_IF_PARTS) if (!cond.includes(part)) problems.push(`the pending if: lacks ${part}`);
    if (!cond.startsWith("(github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main') || (")) problems.push('the pending if: is not a workflow_dispatch on main or a parenthesised set of guards');
  }
  for (const job of ['tag', 'finish']) {
    const block = jobBlock(text, job);
    if (!block) { problems.push(`there is no ${job} job`); continue; }
    if (!/^ {4}environment: release$/m.test(block)) problems.push(`the ${job} job has no environment: release`);
    if (!/^ {4}concurrency:\n {6}group: release-tag\n {6}cancel-in-progress: false\n/m.test(block)) problems.push(`the ${job} job has no concurrency of group: release-tag with cancel-in-progress: false`);
  }
  for (const job of ['pending']) {
    if (/^ {4}concurrency:/m.test(jobBlock(text, job) ?? '')) problems.push(`the ${job} job has a concurrency block`);
  }
  const tag = jobBlock(text, 'tag') ?? '';
  if (!/^ {4}needs: pending$/m.test(tag)) problems.push('tag does not have needs: pending');
  if (jobIf(text, 'tag') !== "needs.pending.outputs.found == 'true'") problems.push("tag does not run only when needs.pending.outputs.found == 'true'");
  const finish = jobBlock(text, 'finish') ?? '';
  if (!/^ {4}needs: \[pending, tag\]$/m.test(finish)) problems.push('finish does not have needs: [pending, tag]');
  if (jobIf(text, 'finish') !== "${{ !cancelled() && needs.pending.outputs.found == 'true' }}") problems.push("finish does not run with if: ${{ !cancelled() && needs.pending.outputs.found == 'true' }}");
  return problems;
}

function checkRtPending(text) {
  const problems = [];
  const steps = stepsOf(text, 'pending');
  if (!/uses: actions\/checkout@v5\b/.test(steps[0]?.text ?? '')) problems.push('pending: the first step is not actions/checkout@v5');
  if (/^ {10}(?:token|ref):/m.test(steps[0]?.text ?? '')) problems.push('pending: the checkout sets token: or ref:');
  if (!/uses: actions\/setup-node@v5\b/.test(steps[1]?.text ?? '') || !/^ {10}node-version: 20$/m.test(steps[1]?.text ?? '')) problems.push('pending: the second step is not setup-node with node-version: 20');
  const list = steps[2];
  if (!list || !/gh pr list --state merged --label "autorelease: pending" --base main\b/.test(list.text)) problems.push('pending: the third step does not run gh pr list --state merged --label "autorelease: pending" --base main');
  if (list) {
    if (!/--json number,title,headRefName,baseRefName,mergeCommit\b/.test(list.text)) problems.push('pending: gh pr list does not ask for number,title,headRefName,baseRefName,mergeCommit');
    if (!/> "\$RUNNER_TEMP\/prs\.json"/.test(list.text)) problems.push('pending: gh pr list does not write to "$RUNNER_TEMP/prs.json"');
    if (!/^ {10}GH_TOKEN: \$\{\{ github\.token \}\}$/m.test(list.text)) problems.push('pending: gh pr list does not use the built-in token');
  }
  const select = steps[3];
  if (!select || !/^ {8}id: select$/m.test(select.text) || !/node scripts\/release-pending\.js --prs "\$RUNNER_TEMP\/prs\.json"/.test(select.text)) problems.push('pending: the fourth step is not id: select running scripts/release-pending.js --prs "$RUNNER_TEMP/prs.json"');
  if (select && !/>> "\$GITHUB_OUTPUT"/.test(select.text)) problems.push('pending: the select step does not append to $GITHUB_OUTPUT');
  for (const k of ['found', 'number', 'version', 'sha']) {
    if (!new RegExp(`^ {6}${k}: \\$\\{\\{ steps\\.select\\.outputs\\.${k} \\}\\}$`, 'm').test(jobBlock(text, 'pending') ?? '')) problems.push(`pending: the job output ${k} is not steps.select.outputs.${k}`);
  }
  if (steps.some((s) => /^ {8}continue-on-error:/m.test(s.text))) problems.push('pending: a step has continue-on-error:');
  return problems;
}

/** Steps after index `from` that lack `needle` in their `if:`. */
function lackingIf(steps, from, needle, label) {
  const out = [];
  steps.forEach((s, i) => {
    if (i <= from) return;
    if (!(stepIf(s) ?? '').includes(needle)) out.push(`${label}: the step "${s.name}" does not test ${needle}`);
  });
  return out;
}

function checkRtTag(text) {
  const problems = checkRpStart(text, 'tag', { pushes: true });
  const steps = stepsOf(text, 'tag');
  const at = (re) => steps.findIndex((s) => re.test(s.text));
  const iFetch = at(/^ {8}run: git fetch --force --tags origin main$/m);
  const iGate = at(/^ {8}id: gate$/m);
  const iAnc = at(/git merge-base --is-ancestor "\$SHA" origin\/main/);
  const iCheckout = at(/git checkout --detach "\$SHA"/);
  const iSync = at(/^ {8}run: node scripts\/sync-version\.js --check --expect "\$VERSION"$/m);
  const iExisting = at(/^ {8}id: existing$/m);
  const iMsg = at(/^ {8}run: node scripts\/release-tag-message\.js "\$VERSION" --changelog CHANGELOG\.md --out "\$RUNNER_TEMP\/[\w.-]+"$/m);
  const iTag = at(/^ {8}run: .*\btag -a\b/m);
  const iNotes = at(/^ {8}run: node scripts\/release-notes\.js "v\$VERSION" --check$/m);
  const iPush = at(/^ {8}run: .*\bgit push\b/m);
  const order = [['the fetch of main and the tags', iFetch], ['the CI lookup (id gate)', iGate], ['the ancestor check', iAnc], ['the checkout of the merge commit', iCheckout], ['the version check', iSync], ['the existing-tag step (id existing)', iExisting], ['the tag message', iMsg], ['the tag', iTag], ['the notes check', iNotes], ['the push', iPush]];
  for (const [label, i] of order) if (i < 0) problems.push(`tag: there is no step for ${label}`);
  if (order.every(([, i]) => i >= 0) && !order.every(([, i], k) => (k === 0 ? i > 2 : i > order[k - 1][1]))) {
    problems.push('tag: the steps are not in order (token check, fetch, CI lookup, ancestor, checkout, version check, existing tag, message, tag, notes check, push)');
  }
  if (iGate >= 0) {
    const g = steps[iGate].text;
    if (!g.includes(`gh run list --workflow dotnet-ci.yml ${RUN_LOOKUP}`)) problems.push(`tag: the CI lookup is not gh run list --workflow dotnet-ci.yml ${RUN_LOOKUP}`);
    problems.push(...lackingEventEnv(g, ['RUN_NAME', 'RUN_SHA'], 'tag: the CI lookup'));
    if (!/proceed=false/.test(g)) problems.push('tag: the CI lookup never sets proceed=false');
    if (!/^ {10}GH_TOKEN: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(g)) problems.push('tag: the CI lookup does not get GH_TOKEN from the release secret');
    problems.push(...lackingIf(steps, iGate, "steps.gate.outputs.proceed != 'false'", 'tag'));
  }
  if (iExisting >= 0) {
    const e = steps[iExisting].text;
    if (!/git rev-parse "v\$VERSION\^\{commit\}"/.test(e) || !/= "\$SHA"/.test(e)) problems.push('tag: the existing-tag step does not compare git rev-parse "v$VERSION^{commit}" with "$SHA"');
    if (!/proceed=false/.test(e)) problems.push('tag: the existing-tag step never sets proceed=false');
    if (!/::error::[^\n]*\n\s*exit 1/.test(e)) problems.push('tag: a tag at another commit does not fail the job with ::error:: and exit 1');
    problems.push(...lackingIf(steps, iExisting, "steps.existing.outputs.proceed != 'false'", 'tag'));
  }
  if (iAnc >= 0 && !/\|\| \{ echo "::error::[^"]*"; exit 1; \}/.test(steps[iAnc].text)) problems.push('tag: a merge commit that is not on main does not fail the job');
  if (iTag >= 0) {
    const t = steps[iTag].text;
    if (!t.includes("-c user.name='total-recall release'")) problems.push('tag: the tag has no -c user.name');
    if (!t.includes("-c user.email='release@users.noreply.github.com'")) problems.push('tag: the tag has no -c user.email');
    if (!/tag -a "v\$VERSION" --cleanup=whitespace -F "\$RUNNER_TEMP\/[\w.-]+" "\$SHA"$/m.test(t)) problems.push('tag: the tag is not git tag -a "v$VERSION" --cleanup=whitespace -F <file> "$SHA"');
  }
  if (iPush >= 0 && !/^ {8}run: git push origin "refs\/tags\/v\$VERSION"$/m.test(steps[iPush].text)) problems.push('tag: the push is not exactly git push origin "refs/tags/v$VERSION"');
  if (/--force|--force-with-lease|--tags\b[^\n]*push|git push[^\n]* -f\b|git push[^\n]*--mirror/.test(runTexts(text, 'tag').map((r) => r.value).join('\n').replace(/git fetch --force --tags origin main/, ''))) problems.push('tag: a push forces or pushes more than the one tag');
  const checkout = steps[0]?.text ?? '';
  if (!/^ {10}fetch-depth: 0$/m.test(checkout)) problems.push('tag: the checkout has no fetch-depth: 0');
  return problems;
}

// GitHub's status filter can leave a successful run out (#272), so the runs are listed without it and counted here.
const RUN_LOOKUP = `--event push --commit "$SHA" --limit 100 --json conclusion --jq '[.[]|select(.conclusion=="success")]|length'`;
const EVENT_ENV = { RUN_NAME: 'name', RUN_SHA: 'head_sha', RUN_BRANCH: 'head_branch' };

/** A problem for each variable a step does not take, through env, from the run that woke the workflow. */
const lackingEventEnv = (stepText, names, label) => names
  .filter((n) => !stepText.split('\n').includes(`          ${n}: \${{ github.event.workflow_run.${EVENT_ENV[n]} }}`))
  .map((n) => `${label} does not get ${n} from github.event.workflow_run.${EVENT_ENV[n]}`);

function checkRtFinish(text) {
  const problems = checkRpStart(text, 'finish', { pushes: false });
  const steps = stepsOf(text, 'finish');
  const at = (re) => steps.findIndex((s) => re.test(s.text));
  const iTagged = at(/^ {8}id: tagged$/m);
  const iPublished = at(/^ {8}id: published$/m);
  const iRelabel = at(/issues\/\$NUMBER\/labels/);
  const iDispatch = at(/gh workflow run/);
  const order = [['the tag lookup (id tagged)', iTagged], ['the Release run lookup (id published)', iPublished], ['the relabel', iRelabel], ['the release-please dispatch', iDispatch]];
  for (const [label, i] of order) if (i < 0) problems.push(`finish: there is no step for ${label}`);
  if (order.every(([, i]) => i >= 0) && !order.every(([, i], k) => (k === 0 ? i > 2 : i > order[k - 1][1]))) problems.push('finish: the steps are not in order (token check, tag lookup, Release lookup, relabel, dispatch)');
  if (iDispatch >= 0 && iDispatch !== steps.length - 1) problems.push('finish: the release-please dispatch is not the last step');
  if (iTagged >= 0) {
    const t = steps[iTagged].text;
    if (!/git fetch --force --tags origin\b/.test(t)) problems.push('finish: the tag lookup does not fetch the tags');
    if (!/git rev-parse "v\$VERSION\^\{commit\}"/.test(t) || !/= "\$SHA"/.test(t)) problems.push('finish: the tag lookup does not hold the tag at the merge commit (git rev-parse "v$VERSION^{commit}" = "$SHA")');
    if (!/proceed=false/.test(t)) problems.push('finish: the tag lookup never sets proceed=false');
  }
  if (iPublished >= 0) {
    const p = steps[iPublished].text;
    if (!p.includes(`gh run list --workflow release.yml ${RUN_LOOKUP}`)) problems.push(`finish: the Release lookup is not gh run list --workflow release.yml ${RUN_LOOKUP}`);
    problems.push(...lackingEventEnv(p, ['RUN_NAME', 'RUN_SHA', 'RUN_BRANCH'], 'finish: the Release lookup'));
    if (!/proceed=false/.test(p)) problems.push('finish: the Release lookup never sets proceed=false');
    if (!/^ {10}GH_TOKEN: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(p)) problems.push('finish: the Release lookup does not get GH_TOKEN from the release secret');
    if (!(stepIf(steps[iPublished]) ?? '').includes("steps.tagged.outputs.proceed != 'false'")) problems.push("finish: the Release lookup does not test steps.tagged.outputs.proceed != 'false'");
  }
  if (iRelabel >= 0) {
    const r = steps[iRelabel].text;
    if (!/gh label create "autorelease: tagged"[^\n]*\|\| true/.test(r)) problems.push('finish: the label is not created first with gh label create "autorelease: tagged" ... || true');
    const iAdd = r.search(/^ {10}gh api --silent "repos\/\$GH_REPO\/issues\/\$NUMBER\/labels" -f "labels\[\]=autorelease: tagged"$/m);
    const iRemove = r.search(/^ {10}(?:if ! )?gh api --silent -X DELETE "repos\/\$GH_REPO\/issues\/\$NUMBER\/labels\/autorelease%3A%20pending"(?:; then)?$/m);
    if (iAdd < 0) problems.push('finish: the relabel does not add "autorelease: tagged" through the labels API');
    if (iRemove < 0) problems.push('finish: the relabel does not remove "autorelease: pending" through the labels API');
    if (iAdd >= 0 && iRemove >= 0 && iRemove < iAdd) problems.push('finish: the relabel removes pending before it adds tagged');
    if (/\bgh pr edit\b/.test(r.replace(/^\s*#.*$/gm, ''))) problems.push('finish: the relabel uses gh pr edit, which needs read:org');
    if (/release-as/.test(r)) problems.push('finish: the relabel handles a release-as label (forced versions are a Release-As footer)');
  }
  if (iDispatch >= 0 && !/^ {8}run: gh workflow run release-please\.yml --ref main$/m.test(steps[iDispatch].text)) problems.push('finish: the dispatch is not exactly gh workflow run release-please.yml --ref main');
  for (const i of [iRelabel, iDispatch]) {
    if (i < 0) continue;
    const cond = stepIf(steps[i]) ?? '';
    for (const id of ['tagged', 'published']) {
      if (!cond.includes(`steps.${id}.outputs.proceed != 'false'`)) problems.push(`finish: the step "${steps[i].name}" does not test steps.${id}.outputs.proceed != 'false'`);
    }
    if (!/^ {10}GH_TOKEN: \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/m.test(steps[i].text)) problems.push(`finish: the step "${steps[i].name}" does not get GH_TOKEN from the release secret`);
  }
  return problems;
}

function checkRtSafety(text) {
  const problems = [];
  if (/--admin/.test(text)) problems.push('the workflow uses --admin');
  for (const job of ['pending', 'tag', 'finish']) {
    for (const r of runTexts(text, job)) {
      if (r.value.includes('${{')) problems.push(`the run: of "${r.step}" interpolates an expression into the shell`);
      if (/secrets\./i.test(r.value)) problems.push(`the run: of "${r.step}" mentions a secret`);
    }
    for (const s of stepsOf(text, job)) {
      const runs = (/^ {8}run:/m.test(s.text)) ? runTexts(text, job).find((r) => r.step === s.name)?.value ?? '' : '';
      for (const [name, field] of [['VERSION', 'version'], ['SHA', 'sha'], ['NUMBER', 'number']]) {
        if (new RegExp(`\\$\\{?${name}\\b`).test(runs) && !new RegExp(`^ {10}${name}: \\$\\{\\{ needs\\.pending\\.outputs\\.${field} \\}\\}$`, 'm').test(s.text)) {
          problems.push(`the step "${s.name}" uses $${name} without env: ${name}: needs.pending.outputs.${field}`);
        }
      }
    }
  }
  text.split('\n').forEach((l, i) => {
    if (!/secrets\./.test(l) || l.trim().startsWith('#')) return;
    if (!/^ +(?:GH_TOKEN|token): \$\{\{ secrets\.RELEASE_PLEASE_TOKEN \}\}$/.test(l)) problems.push(`line ${i + 1} uses a secret other than as GH_TOKEN or token:`);
  });
  if (/\becho\b[^\n]*(?:GH_TOKEN|RELEASE_PLEASE_TOKEN)/.test(text)) problems.push('the workflow echoes the token');
  if (/continue-on-error:/.test(text)) problems.push('a step has continue-on-error:');
  if (/uses: (?!actions\/)/.test(text)) problems.push('a step uses an action that is not actions/*');
  if (/^ {4}environment:/m.test(jobBlock(text, 'pending') ?? '')) problems.push('the pending job has an environment');
  return problems;
}

const checkRtWorkflow = (text) => [
  ...checkRtTriggers(text),
  ...checkRtTop(text),
  ...checkRtJobs(text),
  ...checkRtPending(text),
  ...checkRtTag(text),
  ...checkRtFinish(text),
  ...checkRtSafety(text),
];

const RELEASE_TAG = read('release-tag.yml');

/** `from` replaced by `to` once, in the whole workflow or only in `scope` ('tag' or 'finish': the text from that job on). */
function mutateRt(from, to, scope = null) {
  let head = '';
  let body = RELEASE_TAG;
  if (scope) {
    const i = RELEASE_TAG.indexOf(`\n  ${scope}:\n`);
    assert.ok(i >= 0, `release-tag.yml has a ${scope} job`);
    head = RELEASE_TAG.slice(0, i);
    body = RELEASE_TAG.slice(i);
  }
  const mutated = body.replace(from, to);
  assert.notEqual(mutated, body, `release-tag.yml (${scope ?? 'whole'}) contains ${JSON.stringify(from)}`);
  return head + mutated;
}

test('release-tag.yml: triggers are workflow_run of .NET CI and Release (completed) and workflow_dispatch', () => {
  assert.deepEqual(checkRtTriggers(RELEASE_TAG), []);
});

test('release-tag.yml: read-only permissions and the release-tag concurrency group that does not cancel', () => {
  assert.deepEqual(checkRtTop(RELEASE_TAG), []);
});

test('release-tag.yml: three jobs; pending guards who may start it; tag and finish run in the release environment', () => {
  assert.deepEqual(checkRtJobs(RELEASE_TAG), []);
});

test('release-tag.yml: pending checks out, sets up node, lists the pending release pull requests and selects one', () => {
  assert.deepEqual(checkRtPending(RELEASE_TAG), []);
});

test('release-tag.yml: tag runs the checks in order and pushes the one tag only after the notes check', () => {
  assert.deepEqual(checkRtTag(RELEASE_TAG), []);
});

test('release-tag.yml: finish holds the tag at the merge commit, checks the Release run, relabels and dispatches last', () => {
  assert.deepEqual(checkRtFinish(RELEASE_TAG), []);
});

test('release-tag.yml: no --admin, no expression in a run:, the secret only as GH_TOKEN or token:', () => {
  assert.deepEqual(checkRtSafety(RELEASE_TAG), []);
});

test('release-tag.yml: the whole workflow passes', () => {
  assert.deepEqual(checkRtWorkflow(RELEASE_TAG), []);
});

test('release-tag.yml: release.yml still fires on a push of v* tags and has the name Release', () => {
  const release = read('release.yml');
  assert.match(release, /^name: Release$/m);
  assert.match(release, /^on:\n {2}push:\n {4}tags: \['v\*'\]|^on:\n {2}push:\n {4}tags:\n {6}- ['"]?v\*['"]?/m);
  assert.match(read('dotnet-ci.yml'), /^name: \.NET CI$/m);
});

test('helpers: jobIf reads a folded condition and a one-line condition', () => {
  assert.ok(jobIf(RELEASE_TAG, 'pending').startsWith("(github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main') || ("));
  assert.equal(jobIf(RELEASE_TAG, 'tag'), "needs.pending.outputs.found == 'true'");
  assert.equal(jobIf(RELEASE_TAG, 'no-such-job'), null);
});

test('mutation: dropping the workflow_run.event == push guard is caught', () => {
  const mutated = mutateRt("      github.event.workflow_run.event == 'push' &&\n", '');
  assert.ok(checkRtJobs(mutated).some((p) => /event == 'push'/.test(p)));
});

test('mutation: dropping the repository, branch or conclusion guard, or the dispatch alternative, is caught', () => {
  assert.ok(checkRtJobs(mutateRt('      github.event.workflow_run.head_repository.full_name == github.repository &&\n', '')).some((p) => /head_repository/.test(p)));
  assert.ok(checkRtJobs(mutateRt(" && github.event.workflow_run.head_branch == 'main')", ')')).some((p) => /head_branch == 'main'/.test(p)));
  assert.ok(checkRtJobs(mutateRt("github.event.workflow_run.conclusion == 'success' &&\n      ", '')).some((p) => /conclusion/.test(p)));
  assert.ok(checkRtJobs(mutateRt("(github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main') ||\n      (", '(')).length > 0);
  assert.ok(checkRtJobs(mutateRt(" && github.ref == 'refs/heads/main'", '')).some((p) => /github\.ref == 'refs\/heads\/main'/.test(p)));
});

test('mutation: an environment or a secret on the pending job is caught', () => {
  assert.ok(checkRtJobs(mutateRt('    runs-on: ubuntu-latest\n    outputs:', '    runs-on: ubuntu-latest\n    environment: release\n    outputs:')).some((p) => /pending job has an environment/.test(p)));
  assert.ok(checkRtJobs(mutateRt('GH_TOKEN: ${{ github.token }}', 'GH_TOKEN: ${{ secrets.RELEASE_PLEASE_TOKEN }}')).some((p) => /pending job mentions a secret/.test(p)));
});

test('mutation: moving the push before the notes check is caught', () => {
  const notes = 'run: node scripts/release-notes.js "v$VERSION" --check';
  const push = 'run: git push origin "refs/tags/v$VERSION"';
  const mutated = mutateRt(notes, '@@A@@').replace(push, notes).replace('@@A@@', push);
  assert.notEqual(mutated, RELEASE_TAG);
  assert.ok(checkRtTag(mutated).some((p) => /not in order|push is not exactly|no step for the notes check/.test(p)), checkRtTag(mutated).join('; '));
});

test('mutation: replacing !cancelled() with success() in finish is caught', () => {
  assert.ok(checkRtJobs(mutateRt('${{ !cancelled() && needs.pending.outputs.found', "${{ success() && needs.pending.outputs.found")).some((p) => /finish does not run with if/.test(p)));
  assert.ok(checkRtJobs(mutateRt('${{ !cancelled() && needs.pending.outputs.found == \'true\' }}', "needs.pending.outputs.found == 'true'")).some((p) => /finish does not run with if/.test(p)));
});

test('mutation: dropping the tag-at-M test from finish is caught', () => {
  const mutated = mutateRt(/ {10}if git rev-parse -q --verify "refs\/tags\/v\$VERSION" > \/dev\/null && \[ "\$\(git rev-parse "v\$VERSION\^\{commit\}"\)" = "\$SHA" \]; then\n/, '          if true; then\n', 'finish');
  assert.ok(checkRtFinish(mutated).some((p) => /hold the tag at the merge commit/.test(p)));
});

test('mutation: dropping the ancestor step is caught', () => {
  const mutated = mutateRt('git merge-base --is-ancestor "$SHA" origin/main || { echo "::error::The merge commit is not an ancestor of origin/main."; exit 1; }', 'true');
  assert.ok(checkRtTag(mutated).some((p) => /no step for the ancestor check/.test(p)));
});

test('mutation: an ancestor check that cannot fail the job is caught', () => {
  const mutated = mutateRt(' || { echo "::error::The merge commit is not an ancestor of origin/main."; exit 1; }', ' || true');
  assert.ok(checkRtTag(mutated).some((p) => /does not fail the job/.test(p)));
});

test('mutation: a tag step that does not test the gate or the existing-tag output is caught', () => {
  assert.ok(checkRtTag(mutateRt("        if: steps.gate.outputs.proceed != 'false' && steps.existing.outputs.proceed != 'false'\n        env:\n          VERSION: ${{ needs.pending.outputs.version }}\n        run: git push", "        env:\n          VERSION: ${{ needs.pending.outputs.version }}\n        run: git push")).some((p) => /does not test steps\.gate\.outputs\.proceed/.test(p)));
  assert.ok(checkRtTag(mutateRt("steps.gate.outputs.proceed != 'false' && steps.existing.outputs.proceed != 'false'\n        env:\n          SHA", "steps.gate.outputs.proceed != 'false'\n        env:\n          SHA")).some((p) => /does not test steps\.existing\.outputs\.proceed/.test(p)));
});

test('mutation: finish steps that do not test the quiet-exit outputs are caught', () => {
  const noDispatchGate = mutateRt("        if: steps.tagged.outputs.proceed != 'false' && steps.published.outputs.proceed != 'false'\n        env:\n          GH_TOKEN: ${{ secrets.RELEASE_PLEASE_TOKEN }}\n          GH_REPO: ${{ github.repository }}\n        run: gh workflow run", "        env:\n          GH_TOKEN: ${{ secrets.RELEASE_PLEASE_TOKEN }}\n          GH_REPO: ${{ github.repository }}\n        run: gh workflow run");
  assert.ok(checkRtFinish(noDispatchGate).some((p) => /does not test steps\.tagged\.outputs\.proceed/.test(p)));
  const noRelabelGate = mutateRt(" && steps.published.outputs.proceed != 'false'\n        env:\n          GH_TOKEN: ${{ secrets.RELEASE_PLEASE_TOKEN }}\n          GH_REPO: ${{ github.repository }}\n          NUMBER", "\n        env:\n          GH_TOKEN: ${{ secrets.RELEASE_PLEASE_TOKEN }}\n          GH_REPO: ${{ github.repository }}\n          NUMBER");
  assert.ok(checkRtFinish(noRelabelGate).some((p) => /does not test steps\.published\.outputs\.proceed/.test(p)));
});

test('mutation: a dispatch that is not last, a force push or --admin is caught', () => {
  assert.ok(checkRtFinish(mutateRt('gh workflow run release-please.yml --ref main', 'gh workflow run release-please.yml')).length > 0);
  assert.ok(checkRtTag(mutateRt('git push origin "refs/tags/v$VERSION"', 'git push --force origin "refs/tags/v$VERSION"')).length > 0);
  assert.ok(checkRtSafety(mutateRt('-f "labels[]=autorelease: tagged"\n', '-f "labels[]=autorelease: tagged" --admin\n')).some((p) => /--admin/.test(p)));
});

test('mutation: a relabel through gh pr edit, or one that removes pending first, is caught', () => {
  const add = '          gh api --silent "repos/$GH_REPO/issues/$NUMBER/labels" -f "labels[]=autorelease: tagged"\n';
  const note = '          # Two runs can finish one release, and the second finds pending already gone: that is done, not failed.\n';
  const remove = '          if ! gh api --silent -X DELETE "repos/$GH_REPO/issues/$NUMBER/labels/autorelease%3A%20pending"; then\n';
  assert.ok(checkRtFinish(mutateRt(add + note + remove, remove + note + add)).some((p) => /removes pending before/.test(p)));
  assert.ok(checkRtFinish(mutateRt(remove, remove + '          gh pr edit "$NUMBER" --add-label x\n')).some((p) => /needs read:org/.test(p)));
  assert.ok(checkRtFinish(mutateRt(remove, '')).some((p) => /does not remove/.test(p)));
});

test('mutation: an expression in a run:, a secret under another key or an unpinned third-party action is caught', () => {
  assert.ok(checkRtSafety(mutateRt('run: git checkout --detach "$SHA"', 'run: git checkout --detach "${{ needs.pending.outputs.sha }}"')).some((p) => /interpolates an expression/.test(p)));
  assert.ok(checkRtSafety(mutateRt('          NUMBER: ${{ needs.pending.outputs.number }}', '          LEAK: ${{ secrets.RELEASE_PLEASE_TOKEN }}\n          NUMBER: ${{ needs.pending.outputs.number }}')).some((p) => /other than as GH_TOKEN or token:/.test(p)));
  assert.ok(checkRtSafety(mutateRt('uses: actions/setup-node@v5', 'uses: someone/else@v1')).some((p) => /not actions/.test(p)));
  assert.ok(checkRtSafety(mutateRt('        env:\n          SHA: ${{ needs.pending.outputs.sha }}\n        run: git checkout --detach "$SHA"', '        run: git checkout --detach "$SHA"')).some((p) => /without env: SHA/.test(p)));
});

test('mutation: a changed trigger, permission, concurrency or a skipped token check is caught', () => {
  assert.ok(checkRtTriggers(mutateRt('workflows: [".NET CI", "Release"]', 'workflows: [".NET CI"]')).length > 0);
  assert.ok(checkRtTriggers(mutateRt('  workflow_dispatch:\n', '  workflow_dispatch:\n  push:\n')).length > 0);
  assert.ok(checkRtTop(mutateRt('  pull-requests: read\n', '  pull-requests: write\n')).length > 0);
  assert.ok(checkRtJobs(mutateRt('      cancel-in-progress: false\n', '      cancel-in-progress: true\n', 'finish')).some((p) => /finish job has no concurrency/.test(p)));
  assert.ok(checkRtJobs(mutateRt('group: release-tag', 'group: release', 'tag')).some((p) => /tag job has no concurrency/.test(p)));
  const noToken = RELEASE_TAG.replace(/      - name: Check the release credential\n(?: {8}.*\n)+\n/, '');
  assert.notEqual(noToken, RELEASE_TAG);
  assert.ok(checkRtTag(noToken).length > 0 || checkRtFinish(noToken).length > 0);
  assert.ok(checkRtJobs(mutateRt('    environment: release\n', '', 'finish')).some((p) => /finish job has no environment/.test(p)));
});

test('mutation: the concurrency group moved back to the workflow level, or dropped from one job, is caught', () => {
  const back = mutateRt('permissions:\n  contents: read\n  pull-requests: read\n', 'permissions:\n  contents: read\n  pull-requests: read\n\nconcurrency:\n  group: release-tag\n  cancel-in-progress: false\n');
  assert.ok(checkRtTop(back).some((p) => /workflow-level concurrency/.test(p)));
  const noTag = mutateRt('    concurrency:\n      group: release-tag\n      cancel-in-progress: false\n', '', 'tag');
  assert.ok(checkRtJobs(noTag).some((p) => /tag job has no concurrency/.test(p)));
  const noFinish = RELEASE_TAG.slice(0, RELEASE_TAG.lastIndexOf('    concurrency:\n')) + RELEASE_TAG.slice(RELEASE_TAG.lastIndexOf('    concurrency:\n') + '    concurrency:\n      group: release-tag\n      cancel-in-progress: false\n'.length);
  assert.ok(checkRtJobs(noFinish).some((p) => /finish job has no concurrency/.test(p)));
});

// ---- the documents describe the automated release and the pull request title rule ----

/** The text of a file of the repository, by path from the root. */
function readRepo(path) {
  return fs.readFileSync(fileURLToPath(new URL(`../${path}`, import.meta.url)), 'utf8');
}

/** The repository paths in backticks in the rows of AGENTS.md's WHERE TO LOOK table that name the release automation. */
function releasePathsOf(agents) {
  const rows = agents.split('\n').filter((l) => /^\| (Automated release|Pull request title rule|Version bump)/.test(l));
  const paths = new Set();
  for (const row of rows) {
    for (const m of row.matchAll(/`((?:scripts|\.github\/workflows)\/[A-Za-z0-9._-]+|release-please-config\.json|\.release-please-manifest\.json)`/g)) paths.add(m[1]);
    // a bare test file name after "tests" in the same row is relative to scripts/
    for (const m of row.matchAll(/`([a-z][a-z-]*\.test\.js)`/g)) paths.add(`scripts/${m[1]}`);
  }
  return [...paths];
}

/** The problems of the contributor documents: the old seven-file and `release:` commit wording, a missing mention. */
function checkDocs(agents, contributing, deliver, developDoc, exists = (path) => fs.existsSync(fileURLToPath(new URL(`../${path}`, import.meta.url)))) {
  const problems = [];
  for (const [name, text] of [['AGENTS.md', agents], ['CONTRIBUTING.md', contributing]]) {
    if (/seven[- ]file|seven (version )?files|all seven/i.test(text)) problems.push(`${name} still counts seven version files`);
    if (/`release: v0\.x\.y; …`/.test(text)) problems.push(`${name} still shows the old \`release:\` commit style`);
    if (!/ten files/i.test(text)) problems.push(`${name} does not say the version is in ten files`);
    if (/eight[- ](version )?files|all eight/i.test(text)) problems.push(`${name} still counts eight version files`);
    if (/(refactor|perf)[^.]{0,80}release[s]? nothing (alone|by itself)/i.test(text)) problems.push(`${name} says refactor or perf release nothing alone, which a dry run contradicted`);
    if (/needs at least one releasable commit/i.test(text)) problems.push(`${name} says a forced version needs a releasable commit, which a dry run contradicted`);
  }
  for (const word of ['scripts/check-pr-title.js', 'scripts/release-tag-message.js', 'release-please.yml', 'release-tag.yml', 'pr-title.yml']) {
    if (!agents.includes(word)) problems.push(`AGENTS.md does not name ${word}`);
  }
  for (const word of ['scripts/check-commit-subject.js', 'commit-title.yml']) {
    if (!agents.includes(word)) problems.push(`AGENTS.md does not name ${word}`);
    if (!contributing.includes(word)) problems.push(`CONTRIBUTING.md does not name ${word}`);
  }
  for (const [name, text] of [['AGENTS.md', agents], ['CONTRIBUTING.md', contributing]]) {
    if (/pull_request_target/.test(text)) problems.push(`${name} names pull_request_target, which GitHub blocks on public repositories and the title check no longer uses`);
    if (!/runs on `pull_request`[^\n]{0,160}\bcan edit\b/.test(text)) problems.push(`${name} does not say the PR title check runs on \`pull_request\` and that a pull request can edit it`);
    if (!/`Commit title`[^\n]*after the merge[^\n]*blocks nothing/.test(text)) problems.push(`${name} does not say \`Commit title\` reports after the merge and blocks nothing`);
  }
  if (!/forced release still needs at least one Added, Changed or Fixed entry/.test(agents)) problems.push('AGENTS.md does not warn that a forced release needs an Added, Changed or Fixed entry, or how to recover');
  if (/close the release pull request before it merges/.test(agents)) problems.push('AGENTS.md still advises closing the release pull request before it merges, which a push to main undoes');
  if (!/a closed one is recreated on the next push to `main`[^\n]*`Release-As:` commit stays in history[^\n]*durable fix[^\n]*`feat`, `fix`, `perf` or `refactor` commit[^\n]*edit the `CHANGELOG\.md` section in the release pull request/.test(agents)) problems.push('AGENTS.md does not say a closed release pull request is recreated and what the durable fix is');
  if (!/A breaking change is released even when its type is hidden[^\n]*the annotated tag carries only the title line and the summary/.test(agents)) problems.push('AGENTS.md does not say a breaking change under a hidden type is released with a tag of title and summary only');
  if (!/did not end `cancelled`[^\n]*dispatch again/.test(agents)) problems.push('AGENTS.md does not tell a forced dispatch to be checked for `cancelled` and repeated');
  if (!agents.includes('scripts/release-guard.js')) problems.push('AGENTS.md does not name scripts/release-guard.js');
  if (!/`prepare` skips release-please \(with a notice\) while that tag is missing[^\n]*merging a release made by hand before its tag exists is safe/.test(agents)) problems.push('AGENTS.md does not say prepare skips release-please while the manifest version is untagged');
  if (!/The tag must exist before release pull requests resume[^\n]*the next push to `main`, or a manual run of the `Release PR` workflow with no version, restarts them/.test(agents)) problems.push('AGENTS.md manual fallback does not say the tag must exist before release pull requests resume and what restarts them');
  if (!/fixing `CHANGELOG\.md` on a later commit does not help, because the job reads it at M[^\n]*The only path is to tag by hand[^\n]*git tag -a v<version> --cleanup=whitespace -F <file> <M>[^\n]*release-notes\.js v<version> --check[^\n]*git push origin v<version>/.test(agents)) problems.push('AGENTS.md does not give the by-hand recovery of a failed tag job');
  if (!/CI failed on the merge commit M[^\n]*re-run that `\.NET CI` run on M/.test(agents)) problems.push('AGENTS.md does not say what to do when CI fails on the merge commit');
  if (!/use "Re-run failed jobs", not "Re-run all jobs"[^\n]*a full re-run finds no pending pull request, because the relabel has already happened/.test(agents)) problems.push('AGENTS.md does not say to re-run only the failed jobs of finish');
  if (!/forces a version[^.]*\.[^.]*at least one `feat`, `fix`, `perf` or `refactor`|forces a version[^\n]*at least one `feat`, `fix`, `perf` or `refactor`/.test(contributing)) problems.push('CONTRIBUTING.md does not say how a version is forced and what it needs');
  if (/no other section than Added, Changed and Fixed/.test(agents)) problems.push('AGENTS.md says only Added, Changed and Fixed appear, but a forced version adds a Chores line');
  if (!/newer one wins/.test(agents)) problems.push('AGENTS.md does not say the newer Release-As wins');
  if (!/never edit `package.json` alone/.test(agents)) problems.push('AGENTS.md manual fallback does not say never to edit package.json alone');
  const named = releasePathsOf(agents);
  if (named.length < 8) problems.push(`AGENTS.md rows name only ${named.length} release paths`);
  for (const path of named) if (!exists(path)) problems.push(`AGENTS.md names ${path}, which does not exist`);
  if (!/autorelease: tagged/.test(agents)) problems.push('AGENTS.md does not give the manual fallback its relabel step');
  if (!/conventional/i.test(contributing) || !/PR title/i.test(contributing)) problems.push('CONTRIBUTING.md has no rule on the pull request title');
  if (/\*\*Title:\*\* the issue's title as pinned by `bodyHash`/.test(deliver) && !/when the repository requires conventional/.test(deliver)) problems.push('deliver.md: a PR title is still the issue title with no type');
  if (!/`docs: <issue title>`/.test(deliver)) problems.push('deliver.md does not say the Parent track spec PR is `docs: <issue title>`');
  if (!/`<type>: <issue title>`/.test(deliver)) problems.push('deliver.md does not say the PR title is `<type>: <issue title>`');
  if (!/when the repository requires/i.test(deliver) || !/otherwise the issue's title/i.test(deliver)) problems.push('deliver.md makes the typed title unconditional');
  if (!/<type>: <issue title>/.test(developDoc) || !/when the repository requires/i.test(developDoc)) problems.push('docs/develop.md does not say the typed title applies when the repository requires it');
  if (/This repository requires/.test(developDoc)) problems.push('docs/develop.md words the rule as this repository\'s, in generic skill text');
  return problems;
}

const docsOf = () => ({
  agents: readRepo('AGENTS.md'),
  contributing: readRepo('CONTRIBUTING.md'),
  deliver: readRepo('skills/develop/deliver.md'),
  develop: readRepo('docs/develop.md'),
});

test('the documents describe the ten files, the pipeline and the pull request title rule', () => {
  const d = docsOf();
  assert.deepEqual(checkDocs(d.agents, d.contributing, d.deliver, d.develop), []);
});

test('the paths the AGENTS.md release rows name are found, and are many', () => {
  const named = releasePathsOf(docsOf().agents);
  for (const path of ['scripts/check-pr-title.js', '.github/workflows/release-tag.yml', 'release-please-config.json', 'scripts/release-automation.test.js']) assert.ok(named.includes(path), path);
  for (const path of named) assert.ok(fs.existsSync(fileURLToPath(new URL(`../${path}`, import.meta.url))), `${path} does not exist`);
});

test('mutation: the old wording, a missing script name, a missing path or an untyped or unconditional title is caught', () => {
  const d = docsOf();
  const run = (o = {}) => checkDocs(o.agents ?? d.agents, o.contributing ?? d.contributing, o.deliver ?? d.deliver, o.develop ?? d.develop, o.exists);
  assert.ok(run({ agents: d.agents + '\nSeven-file version sync\n' }).some((p) => /seven/.test(p)));
  assert.ok(run({ contributing: d.contributing + '\nall SEVEN files\n' }).some((p) => /seven/.test(p)));
  assert.ok(run({ contributing: d.contributing + '\nCommit with `release: v0.x.y; …`\n' }).some((p) => /old `release:`/.test(p)));
  assert.ok(run({ agents: d.agents.replaceAll('release-tag.yml', 'x') }).some((p) => /release-tag\.yml/.test(p)));
  assert.ok(run({ agents: d.agents.replaceAll('commit-title.yml', 'x') }).some((p) => /AGENTS\.md does not name commit-title\.yml/.test(p)));
  assert.ok(run({ contributing: d.contributing.replaceAll('scripts/check-commit-subject.js', 'x') }).some((p) => /CONTRIBUTING\.md does not name scripts\/check-commit-subject\.js/.test(p)));
  assert.ok(run({ agents: d.agents + '\nThe title check runs on pull_request_target.\n' }).some((p) => /names pull_request_target/.test(p)));
  assert.ok(run({ contributing: d.contributing + '\npull_request_target\n' }).some((p) => /names pull_request_target/.test(p)));
  assert.ok(run({ agents: d.agents.replaceAll('can edit', 'cannot change') }).some((p) => /can edit it/.test(p)));
  assert.ok(run({ contributing: d.contributing.replaceAll('runs on `pull_request`', 'runs on a pull request') }).some((p) => /CONTRIBUTING\.md does not say the PR title check/.test(p)));
  assert.ok(run({ contributing: d.contributing.replaceAll('blocks nothing', 'is required') }).some((p) => /Commit title/.test(p)));
  assert.ok(run({ agents: d.agents.replaceAll('after the merge', 'later') }).some((p) => /Commit title/.test(p)));
  assert.ok(run({ agents: d.agents + '\nrefactor releases nothing alone\n' }).some((p) => /dry run contradicted/.test(p)));
  assert.ok(run({ contributing: d.contributing + '\nperf releases nothing by itself\n' }).some((p) => /dry run contradicted/.test(p)));
  assert.ok(run({ agents: d.agents + '\nA forced version needs at least one releasable commit.\n' }).some((p) => /forced version/.test(p)));
  assert.ok(run({ agents: d.agents.replace('A forced release still needs at least one Added', 'x') }).some((p) => /Added, Changed or Fixed entry/.test(p)));
  assert.ok(run({ agents: d.agents + '\nclose the release pull request before it merges.\n' }).some((p) => /still advises closing/.test(p)));
  assert.ok(run({ agents: d.agents.replace('a closed one is recreated on the next push to `main`', 'x') }).some((p) => /is recreated and what the durable fix is/.test(p)));
  assert.ok(run({ agents: d.agents.replace('A breaking change is released even when its type is hidden', 'x') }).some((p) => /hidden type/.test(p)));
  assert.ok(run({ agents: d.agents.replace('did not end `cancelled`', 'x') }).some((p) => /`cancelled`/.test(p)));
  assert.ok(run({ agents: d.agents.replaceAll('scripts/release-guard.js', 'x') }).some((p) => /release-guard\.js/.test(p)));
  assert.ok(run({ agents: d.agents.replace('`prepare` skips release-please (with a notice) while that tag is missing', 'x') }).some((p) => /skips release-please/.test(p)));
  assert.ok(run({ agents: d.agents.replace('The tag must exist before release pull requests resume', 'x') }).some((p) => /before release pull requests resume/.test(p)));
  assert.ok(run({ agents: d.agents.replace('does not help, because the job reads it at M', 'x') }).some((p) => /failed tag job/.test(p)));
  assert.ok(run({ agents: d.agents.replace('CI failed on the merge commit M', 'x') }).some((p) => /CI fails on the merge commit/.test(p)));
  assert.ok(run({ agents: d.agents.replace('use "Re-run failed jobs", not "Re-run all jobs"', 'x') }).some((p) => /failed jobs of finish/.test(p)));
  assert.ok(run({ contributing: d.contributing.replace('A maintainer forces a version', 'x') }).some((p) => /CONTRIBUTING\.md does not say how a version is forced/.test(p)));
  assert.ok(run({ agents: d.agents + '\nno other section than Added, Changed and Fixed appears\n' }).some((p) => /Chores line/.test(p)));
  assert.ok(run({ agents: d.agents.replace('the newer one wins', 'x') }).some((p) => /newer Release-As/.test(p)));
  assert.ok(run({ agents: d.agents.replace('never edit `package.json` alone', 'x') }).some((p) => /package\.json alone/.test(p)));
  assert.ok(run({ exists: (path) => path !== 'scripts/release-pending.js' }).some((p) => /release-pending\.js, which does not exist/.test(p)));
  assert.ok(run({ deliver: d.deliver.replaceAll('`docs: <issue title>`', 'the title') }).some((p) => /Parent track/.test(p)));
  assert.ok(run({ deliver: d.deliver.replaceAll('`<type>: <issue title>`', 'the title') }).some((p) => /deliver\.md/.test(p)));
  assert.ok(run({ deliver: d.deliver.replaceAll('when the repository requires', 'for every repository') }).some((p) => /unconditional/.test(p)));
  assert.ok(run({ develop: d.develop.replaceAll('When the repository requires', 'for every repository') }).some((p) => /docs\/develop\.md/.test(p)));
  assert.ok(run({ develop: d.develop + '\nThis repository requires a title.\n' }).some((p) => /generic skill text/.test(p)));
});

// The two lookups run for real: each step's script under `bash -e` with a stub `gh` that records its arguments and
// answers through the script's own --jq with the real jq.
const noShell = process.platform === 'win32' || spawnSync('jq', ['--version']).status !== 0;
const SHA = 'a'.repeat(40);
const OTHER_SHA = 'b'.repeat(40);

function runLookup(job, id, { env = {}, runs = [] } = {}) {
  const step = stepsOf(RELEASE_TAG, job).find((st) => st.text.split('\n').includes(`        id: ${id}`));
  const script = step.text.split('        run: |\n')[1].replace(/^ {10}/gm, '');
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-lookup-'));
  try {
    const args = path.join(dir, 'args');
    const output = path.join(dir, 'output');
    fs.writeFileSync(path.join(dir, 'runs.json'), JSON.stringify(runs));
    fs.writeFileSync(path.join(dir, 'gh'), `#!/bin/sh
printf '%s\\n' "$*" >> '${args}'
while [ $# -gt 1 ]; do [ "$1" = --jq ] && exec jq -r "$2" '${path.join(dir, 'runs.json')}'; shift; done
exit 2
`, { mode: 0o755 });
    fs.writeFileSync(output, '');
    const r = spawnSync('bash', ['-e', '-c', script], {
      encoding: 'utf8',
      env: { PATH: `${dir}${path.delimiter}${process.env.PATH}`, GITHUB_OUTPUT: output, SHA, VERSION: '1.2.3', RUN_NAME: '', RUN_SHA: '', RUN_BRANCH: '', ...env },
    });
    assert.equal(r.status, 0, r.stderr);
    return { output: fs.readFileSync(output, 'utf8').trim(), calls: fs.existsSync(args) ? fs.readFileSync(args, 'utf8').trim().split('\n') : [] };
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

/** The behaviour both lookups share. `own` is the env of the run that proves success; `others` are events that do not. */
function lookupBehaviour(job, id, workflow, own, others) {
  const opts = { skip: noShell };
  test(`release-tag.yml ${id}: the successful run that woke the job is proof, with no query`, opts, () => {
    assert.deepEqual(runLookup(job, id, { env: own }), { output: 'proceed=true', calls: [] });
  });
  test(`release-tag.yml ${id}: otherwise a success among the commit's runs is found, without a status filter`, opts, () => {
    const r = runLookup(job, id, { runs: [{ conclusion: 'failure' }, { conclusion: 'success' }] });
    assert.equal(r.output, 'proceed=true');
    assert.equal(r.calls.length, 1);
    assert.match(r.calls[0], new RegExp(`^run list --workflow ${workflow} --event push --commit ${SHA} --limit 100 `));
    assert.doesNotMatch(r.calls[0], /--status/);
  });
  test(`release-tag.yml ${id}: with no successful run it does not proceed`, opts, () => {
    for (const runs of [[], [{ conclusion: 'failure' }, { conclusion: '' }, { conclusion: 'cancelled' }]]) {
      assert.match(runLookup(job, id, { runs }).output, /^proceed=false$/);
    }
  });
  test(`release-tag.yml ${id}: another run's event is not proof`, opts, () => {
    for (const env of others) {
      const r = runLookup(job, id, { env, runs: [] });
      assert.equal(r.output, 'proceed=false', JSON.stringify(env));
      assert.equal(r.calls.length, 1, JSON.stringify(env));
    }
  });
}

const RELEASE_EVENT = { RUN_NAME: 'Release', RUN_SHA: SHA, RUN_BRANCH: 'v1.2.3' };
const CI_EVENT = { RUN_NAME: '.NET CI', RUN_SHA: SHA, RUN_BRANCH: 'main' };
lookupBehaviour('tag', 'gate', 'dotnet-ci.yml', CI_EVENT, [RELEASE_EVENT, { ...CI_EVENT, RUN_SHA: OTHER_SHA }]);
lookupBehaviour('finish', 'published', 'release.yml', RELEASE_EVENT, [CI_EVENT, { ...RELEASE_EVENT, RUN_SHA: OTHER_SHA }, { ...RELEASE_EVENT, RUN_BRANCH: 'v1.2.3-beta.1' }]);

test('mutation: a lookup that reads the workflow\'s own commit, or filters by status, is caught', () => {
  // Each job has its own env lines and lookup, so each is mutated on its own.
  for (const [check, job, workflow] of [[checkRtTag, 'tag', 'dotnet-ci.yml'], [checkRtFinish, 'finish', 'release.yml']]) {
    const block = jobBlock(RELEASE_TAG, job);
    const mutateJob = (from, to) => {
      assert.ok(block.includes(from), `${job} has no ${from}`);
      return RELEASE_TAG.replace(block, () => block.replace(from, () => to));
    };
    const sha = check(mutateJob('RUN_SHA: ${{ github.event.workflow_run.head_sha }}', 'RUN_SHA: ${{ github.sha }}'));
    assert.ok(sha.some((p) => /does not get RUN_SHA/.test(p)), `${job}: ${sha.join('; ')}`);
    const status = check(mutateJob(`--workflow ${workflow} --event push`, `--workflow ${workflow} --status success --event push`));
    assert.ok(status.some((p) => /lookup is not/.test(p)), `${job}: ${status.join('; ')}`);
  }
});

// The relabel runs for real too. Two runs can finish the same release, so pending may already be gone.
function runRelabel({ removeStatus = 0, labels = ['autorelease: tagged'], listStatus = 0 } = {}) {
  const step = stepsOf(RELEASE_TAG, 'finish').find((st) => st.name === 'Mark the release pull request as tagged');
  const script = step.text.split('        run: |\n')[1].replace(/^ {10}/gm, '');
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-relabel-'));
  try {
    fs.writeFileSync(path.join(dir, 'gh'), `#!/bin/sh
case "$*" in
  *"-X DELETE"*) exit ${removeStatus} ;;
  *--jq*) printf '%s' '${labels.join('\n')}'; exit ${listStatus} ;;
esac
exit 0
`, { mode: 0o755 });
    return spawnSync('bash', ['-e', '-c', script], {
      encoding: 'utf8',
      env: { PATH: `${dir}${path.delimiter}${process.env.PATH}`, GH_REPO: 'o/r', NUMBER: '1' },
    }).status;
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('release-tag.yml: relabelling succeeds when pending is removed, or another run removed it already', { skip: noShell }, () => {
  assert.equal(runRelabel(), 0);
  assert.equal(runRelabel({ removeStatus: 1 }), 0);
});

test('release-tag.yml: relabelling fails when pending is still there, or the labels cannot be read', { skip: noShell }, () => {
  assert.notEqual(runRelabel({ removeStatus: 1, labels: ['autorelease: tagged', 'autorelease: pending'] }), 0);
  assert.notEqual(runRelabel({ removeStatus: 1, labels: [], listStatus: 1 }), 0);
});

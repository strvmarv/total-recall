// scripts/ci-model-cache.test.js — guards the Actions cache of the bge-small model in
// .github/workflows/dotnet-ci.yml (restore and save) and .github/workflows/release.yml (restore only).
//
// There is no YAML parser (the repo has no dependencies for this), so each workflow is read as text.
// Every check is a function of the workflow text that returns a list of problems, so a test can also
// run it on a copy with one deliberate defect and see it fail (the style of release-workflow.test.js).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

const read = (name) => fs.readFileSync(fileURLToPath(new URL(`../.github/workflows/${name}`, import.meta.url)), 'utf8');
const CI = read('dotnet-ci.yml');

const FETCH_RUN = 'sh scripts/fetch-bge-small.sh';
const CACHE_PATH = 'models/bge-small-en-v1.5';
const CACHE_KEY = "bge-small-${{ hashFiles('scripts/fetch-bge-small.sh') }}";
const CI_JOBS = ['build-and-test', 'aot-sync-smoke'];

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

/** True when the step has the line `key: value` (step keys at 8 spaces, or `- ` at 6 for the first key). */
const hasKey = (step, key, value) => new RegExp(`^(?: {6}- | {8})${key}: ${value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*$`, 'm').test(step.text);
/** True when the `with:` mapping of the step has `key: value` (10 spaces). */
const hasWith = (step, key, value) => new RegExp(`^ {10}${key}: ${value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*$`, 'm').test(step.text);

const isFetch = (s) => hasKey(s, 'run', FETCH_RUN);
const usesAction = (s, action) => hasKey(s, 'uses', action);

function checkCiJob(text, job) {
  const problems = [];
  const steps = stepsOf(text, job);
  if (steps.length === 0) return [`dotnet-ci.yml has no ${job} job`];
  const iFetch = steps.findIndex(isFetch);
  if (iFetch < 0) return [`${job}: no step runs ${FETCH_RUN}`];

  const iRestore = steps.findIndex((s) => usesAction(s, 'actions/cache/restore@v4'));
  if (iRestore < 0) problems.push(`${job}: no actions/cache/restore@v4 step`);
  else {
    const r = steps[iRestore];
    if (iRestore > iFetch) problems.push(`${job}: the cache restore comes after the fetch step`);
    if (!hasKey(r, 'id', 'model-cache')) problems.push(`${job}: the restore step does not have id: model-cache`);
    if (!hasWith(r, 'path', CACHE_PATH)) problems.push(`${job}: the restore step path is not ${CACHE_PATH}`);
    if (!hasWith(r, 'key', CACHE_KEY)) problems.push(`${job}: the restore step key is not ${CACHE_KEY}`);
  }

  const iSave = steps.findIndex((s) => usesAction(s, 'actions/cache/save@v4'));
  if (iSave < 0) problems.push(`${job}: no actions/cache/save@v4 step`);
  else {
    const s = steps[iSave];
    if (iSave !== iFetch + 1) problems.push(`${job}: the cache save is not the step right after the fetch step`);
    if (!hasKey(s, 'if', "steps.model-cache.outputs.cache-hit != 'true'")) problems.push(`${job}: the save step has no if: steps.model-cache.outputs.cache-hit != 'true'`);
    if (!hasWith(s, 'path', CACHE_PATH)) problems.push(`${job}: the save step path is not ${CACHE_PATH}`);
    if (!hasWith(s, 'key', CACHE_KEY)) problems.push(`${job}: the save step key is not ${CACHE_KEY}`);
  }
  return problems;
}

const checkCi = (text) => CI_JOBS.flatMap((job) => checkCiJob(text, job));

test('dotnet-ci.yml: build-and-test and aot-sync-smoke restore the model cache before the fetch and save it right after', () => {
  assert.deepEqual(checkCi(CI), []);
});

// ---- mutations: each deliberate defect must be reported ----

/** The text of the first step of `job` that satisfies `pred`. */
const stepText = (text, job, pred) => stepsOf(text, job).find(pred).text;

/** Replace the first occurrence of `from` inside the job block with `to`. */
function inJob(text, job, from, to) {
  const block = jobBlock(text, job);
  const at = text.indexOf(block);
  assert.ok(block.includes(from), `fixture: ${job} holds the text being mutated`);
  return text.slice(0, at) + block.replace(from, to) + text.slice(at + block.length);
}

const isRestore = (s) => usesAction(s, 'actions/cache/restore@v4');
const isSave = (s) => usesAction(s, 'actions/cache/save@v4');

const mutations = {
  'no restore step': (t, job) => inJob(t, job, stepText(t, job, isRestore), ''),
  'no save step': (t, job) => inJob(t, job, stepText(t, job, isSave), ''),
  'the restore after the fetch step': (t, job) => {
    const restore = stepText(t, job, isRestore);
    const fetch = stepText(t, job, isFetch);
    return inJob(inJob(t, job, restore, ''), job, fetch, fetch + restore);
  },
  'the save before the fetch step': (t, job) => {
    const save = stepText(t, job, isSave);
    const fetch = stepText(t, job, isFetch);
    return inJob(inJob(t, job, save, ''), job, fetch, save + fetch);
  },
  'the save without its if': (t, job) => inJob(t, job, "        if: steps.model-cache.outputs.cache-hit != 'true'\n", ''),
  'a key that does not hash the script': (t, job) => inJob(t, job, "hashFiles('scripts/fetch-bge-small.sh')", "'v1'"),
  'a restore with another id': (t, job) => inJob(t, job, '        id: model-cache\n', '        id: cache\n'),
  'a different path': (t, job) => inJob(t, job, `          path: ${CACHE_PATH}`, '          path: models'),
};

for (const [label, mutate] of Object.entries(mutations)) {
  for (const job of CI_JOBS) {
    test(`dotnet-ci.yml mutation (${job}): ${label} is reported`, () => {
      const problems = checkCi(mutate(CI, job));
      assert.ok(problems.length > 0, `expected a problem for: ${label}`);
      assert.ok(problems.some((p) => p.startsWith(`${job}:`)), problems.join('\n'));
    });
  }
}

test('dotnet-ci.yml mutation: one job left without the cache steps is reported for that job only', () => {
  let t = CI;
  t = inJob(t, 'aot-sync-smoke', stepText(t, 'aot-sync-smoke', isRestore), '');
  t = inJob(t, 'aot-sync-smoke', stepText(t, 'aot-sync-smoke', isSave), '');
  const problems = checkCi(t);
  assert.ok(problems.length >= 2);
  assert.ok(problems.every((p) => p.startsWith('aot-sync-smoke:')), problems.join('\n'));
});

// ---- release.yml: the publish job restores the cache and nothing in the file ever writes one ----

const RELEASE = read('release.yml');

function checkReleaseCache(text) {
  const problems = [];
  const steps = stepsOf(text, 'publish');
  if (steps.length === 0) return ['release.yml has no publish job'];
  const iFetch = steps.findIndex(isFetch);
  if (iFetch < 0) problems.push(`publish: no step runs ${FETCH_RUN}`);
  const iRestore = steps.findIndex((s) => usesAction(s, 'actions/cache/restore@v4'));
  if (iRestore < 0) problems.push('publish: no actions/cache/restore@v4 step');
  else {
    const r = steps[iRestore];
    if (iFetch >= 0 && iRestore > iFetch) problems.push('publish: the cache restore comes after the fetch step');
    if (!hasWith(r, 'path', CACHE_PATH)) problems.push(`publish: the restore step path is not ${CACHE_PATH}`);
    if (!hasWith(r, 'key', CACHE_KEY)) problems.push(`publish: the restore step key is not ${CACHE_KEY}`);
  }
  for (const job of ['check-version', 'build']) {
    if (stepsOf(text, job).some((s) => /actions\/cache\//.test(s.text))) problems.push(`${job}: a cache step (the release workflow restores the cache in publish only)`);
  }
  // A release run reads the cache that main saved and never writes one: no save action, no combined
  // restore-and-save action, and no setup action with a `cache:` input (it saves in its post step).
  if (/uses: actions\/cache\/save\b/.test(text)) problems.push('release.yml uses actions/cache/save');
  if (/uses: actions\/cache@/.test(text)) problems.push('release.yml uses actions/cache@ (restore and save)');
  if (/^\s*cache:/m.test(text)) problems.push('release.yml has a cache: input line');
  return problems;
}

test('release.yml: the publish job restores the model cache before the fetch and never saves a cache', () => {
  assert.deepEqual(checkReleaseCache(RELEASE), []);
});

const RESTORE_STEP = `      - name: Restore the bge-small model cache
        uses: actions/cache/restore@v4
        with:
          path: ${CACHE_PATH}
          key: ${CACHE_KEY}

`;
const SAVE_STEP = `      - name: Save the bge-small model cache
        uses: actions/cache/save@v4
        with:
          path: ${CACHE_PATH}
          key: ${CACHE_KEY}

`;

const releaseMutations = {
  'no restore step': (t) => inJob(t, 'publish', stepText(t, 'publish', isRestore), ''),
  'a save step added after the fetch': (t) => inJob(t, 'publish', stepText(t, 'publish', isFetch), stepText(t, 'publish', isFetch) + SAVE_STEP),
  'the combined actions/cache@v4 step added': (t) => inJob(t, 'publish', stepText(t, 'publish', isFetch), stepText(t, 'publish', isFetch) + SAVE_STEP.replace('actions/cache/save@v4', 'actions/cache@v4')),
  'a cache: input on setup-node': (t) => inJob(t, 'publish', '          node-version: 22\n', '          node-version: 22\n          cache: npm\n'),
  'the restore in another job': (t) => inJob(inJob(t, 'publish', stepText(t, 'publish', isRestore), ''), 'check-version', '\n    steps:\n', `\n    steps:\n${RESTORE_STEP}`),
  'the restore after the fetch step': (t) => inJob(inJob(t, 'publish', stepText(t, 'publish', isRestore), ''), 'publish', stepText(t, 'publish', isFetch), stepText(t, 'publish', isFetch) + RESTORE_STEP),
  'a different key': (t) => inJob(t, 'publish', "hashFiles('scripts/fetch-bge-small.sh')", "'v1'"),
};

for (const [label, mutate] of Object.entries(releaseMutations)) {
  test(`release.yml mutation: ${label} is reported`, () => {
    assert.ok(checkReleaseCache(mutate(RELEASE)).length > 0, `expected a problem for: ${label}`);
  });
}

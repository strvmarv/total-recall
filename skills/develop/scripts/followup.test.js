import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { readFixture } from './golden.js';
import { collectItems } from './followup.js';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SCRIPT = path.join(HERE, 'followup.js');

const cases = readFixture('followup-cases');
const byName = (name) => cases.find((c) => c.name === name);

/** The four fetched texts of a case, as `gh api graphql --paginate` writes them. */
function rawOf(c) {
  return Object.fromEntries(['threads', 'reviews', 'comments', 'checks'].map((k) => [k, JSON.stringify(c[k])]));
}

for (const c of cases) {
  test(c.name, () => {
    const got = collectItems(rawOf(c), c.permissions);
    assert.equal(got.ok, true);
    const { absent, ...expect } = c.expect;
    for (const [key, value] of Object.entries(expect)) assert.deepStrictEqual(got[key], value, key);
    for (const text of absent ?? []) assert.ok(!JSON.stringify(got).includes(text), `${text} is not in the result`);
  });
}

// ---- the CLI ----

/** Writes a case's files to a fresh directory and runs `followup.js items` on them. */
function items(raw, permissions) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-followup-'));
  const file = (name) => path.join(dir, name);
  const input = { permissionsFile: file('permissions.json'), outFile: file('items.json') };
  for (const [kind, text] of Object.entries(raw)) {
    input[`${kind}File`] = file(`${kind}.json`);
    fs.writeFileSync(input[`${kind}File`], text);
  }
  if (permissions !== undefined) fs.writeFileSync(input.permissionsFile, JSON.stringify(permissions));
  fs.writeFileSync(file('input.json'), JSON.stringify(input));
  const r = spawnSync(process.execPath, [SCRIPT, 'items', file('input.json')], { encoding: 'utf8' });
  const written = fs.existsSync(input.outFile) ? JSON.parse(fs.readFileSync(input.outFile, 'utf8')) : null;
  fs.rmSync(dir, { recursive: true, force: true });
  return { status: r.status, out: JSON.parse(r.stdout), written, outFile: input.outFile };
}

/** Whether the run failed, wrote nothing and said nothing of what it read. */
function refused(raw) {
  assert.throws(() => collectItems(raw, {}));
  const r = items(raw, {});
  assert.equal(r.status, 1);
  assert.equal(r.out.ok, false);
  assert.equal(r.written, null);
  assert.ok(!JSON.stringify(r.out).includes('Please also cover'), 'the error quotes nothing fetched');
}

test('an incomplete page set is ok:false', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  for (const kind of ['threads', 'reviews', 'comments']) {
    const raw = rawOf(base);
    raw[kind] = raw[kind].replace('"hasNextPage":false', '"hasNextPage":true');
    refused(raw);
  }
  const checks = rawOf(byName('queued-check-running'));
  checks.checks = checks.checks.replace('"hasNextPage":false', '"hasNextPage":true');
  refused(checks);
  refused({ ...rawOf(base), comments: rawOf(base).comments.slice(0, -5) });
  refused({ ...rawOf(base), checks: '' });
});

test('a page with errors is ok:false', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  for (const kind of ['threads', 'reviews', 'comments', 'checks']) {
    const raw = rawOf(base);
    raw[kind] = JSON.stringify({ ...base[kind], errors: [{ message: 'rate limited' }] });
    refused(raw);
  }
});

test('only a commit without a status rollup may have no connection', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  for (const [kind, name] of [['threads', 'reviewThreads'], ['reviews', 'reviews'], ['comments', 'comments']]) {
    const page = structuredClone(base[kind]);
    page.data.repository.pullRequest[name] = null;
    refused({ ...rawOf(base), [kind]: JSON.stringify(page) });
  }
  const none = structuredClone(base.checks);
  none.data.repository.pullRequest.commits.nodes[0].commit.statusCheckRollup = { contexts: null };
  refused({ ...rawOf(base), checks: JSON.stringify(none) });
  // The head moved between two pages: the first promised more checks.
  const first = structuredClone(byName('queued-check-running').checks);
  first.data.repository.pullRequest.commits.nodes[0].commit.statusCheckRollup.contexts.pageInfo = { hasNextPage: true, endCursor: 'x' };
  refused({ ...rawOf(base), checks: `${JSON.stringify(first)}${JSON.stringify(base.checks)}` });
});

test('every page of a connection is read', () => {
  const base = byName('writer-own-unmarked-comment-is-item');
  const first = structuredClone(base.comments);
  first.data.repository.pullRequest.comments.pageInfo = { hasNextPage: true, endCursor: 'x' };
  const second = structuredClone(base.comments);
  second.data.repository.pullRequest.comments.nodes[0].databaseId = 102;
  const raw = { ...rawOf(base), comments: `${JSON.stringify(first)}${JSON.stringify(second)}` };
  assert.deepEqual(collectItems(raw, base.permissions).items.map((i) => i.id), ['comment:101', 'comment:102']);
});

test('items writes the items file and prints only the summary', () => {
  const c = byName('writer-own-unmarked-comment-is-item');
  const r = items(rawOf(c), c.permissions);
  assert.equal(r.status, 0);
  assert.deepEqual(r.out, { ok: true, complete: true, needPermissions: [], work: true, outFile: r.outFile });
  assert.deepEqual(r.written, collectItems(rawOf(c), c.permissions));
});

test('work is a new item or a failing check', () => {
  const work = (name) => {
    const c = byName(name);
    return items(rawOf(c), c.permissions).out.work;
  };
  assert.equal(work('answered-thread-second-run-not-new'), false);
  assert.equal(work('two-replies-then-newer-escalates'), false);
  assert.equal(work('queued-check-running'), false);
  assert.equal(work('each-failing-conclusion'), true);
});

test('items writes nothing while a permission is missing, and a missing permissions file is empty', () => {
  const c = byName('writer-own-unmarked-comment-is-item');
  const r = items(rawOf(c), undefined);
  assert.equal(r.status, 0);
  assert.deepEqual(r.out, { ok: true, complete: false, needPermissions: ['alice'], work: false, outFile: null });
  assert.equal(r.written, null);
});

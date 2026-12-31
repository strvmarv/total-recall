import assert from 'node:assert/strict';
import { test } from 'node:test';
import { DEFAULT_TEMPLATES, ageText, fillTemplate, filterRows, rowsOf } from './work.js';

const node = { number: 7, title: 'Fix the thing', updatedAt: '2026-12-01T00:00:00Z', author: { login: 'ann' }, assignees: { nodes: [] } };
const pullNode = { ...node, isDraft: false, reviewDecision: 'APPROVED', mergeable: 'MERGEABLE', headRefName: 'fix', isCrossRepository: false };
const pull = (more) => rowsOf([{ ...pullNode, ...more }], 'o/r', 'pull')[0];
const issue = (more) => rowsOf([{ ...node, ...more }], 'o/r', 'issue')[0];

test('a pull request row', () => {
  assert.deepEqual(pull(), {
    kind: 'pull', number: 7, title: 'Fix the thing', url: 'https://github.com/o/r/pull/7', person: 'ann',
    updatedAt: Date.parse('2026-12-01T00:00:00Z'), state: 'approved', branch: 'fix',
  });
});

test('only a branch of the same repository is kept', () => {
  assert.equal(pull({ isCrossRepository: true }).branch, null);
  assert.equal(pull({ isCrossRepository: undefined }).branch, null);
  assert.equal(issue({ headRefName: 'x', isCrossRepository: false }).branch, null);
});

test('state words of a pull request', () => {
  const checks = (state) => ({ commits: { nodes: [{ commit: { statusCheckRollup: { state } } }] } });
  assert.equal(pull({ isDraft: true }).state, 'draft');
  assert.equal(pull(checks('FAILURE')).state, 'checks failed');
  assert.equal(pull({ mergeable: 'CONFLICTING' }).state, 'merge conflict');
  assert.equal(pull({ reviewDecision: 'CHANGES_REQUESTED' }).state, 'changes requested');
  assert.equal(pull(checks('PENDING')).state, 'checks running');
  assert.equal(pull({ reviewDecision: 'REVIEW_REQUIRED' }).state, 'in review');
});

test('state words of an issue', () => {
  assert.equal(issue({ closedByPullRequestsReferences: { totalCount: 1 } }).state, 'has a pull request');
  assert.equal(issue({ assignees: { totalCount: 1, nodes: [{ login: 'bo' }] } }).state, 'assigned');
  assert.equal(issue().state, null);
});

test('the assignee is shown before the author', () => {
  assert.equal(issue({ assignees: { totalCount: 1, nodes: [{ login: 'bo' }] } }).person, 'bo');
  assert.equal(issue({ author: null }).person, null);
});

test('an entry without a number and a title is dropped', () => {
  assert.deepEqual(rowsOf([null, {}, { number: 0, title: 'x' }, { number: 3 }], 'o/r', 'issue'), []);
});

test('the default templates', () => {
  assert.equal(fillTemplate(DEFAULT_TEMPLATES.issue, issue()), 'Work on issue #7: https://github.com/o/r/issues/7');
  assert.equal(fillTemplate(DEFAULT_TEMPLATES.pull, pull()), 'Review pull request #7: https://github.com/o/r/pull/7');
});

test('a title is put in once, as one plain line', () => {
  const row = { number: 7, url: 'u', title: 'a {url}\nb\u0007\u202Ec' };
  assert.equal(fillTemplate('{title} | {number}', row), 'a {url} b c | 7');
});

test('an unknown placeholder stays', () => {
  assert.equal(fillTemplate('{nope} {number}', issue()), '{nope} 7');
});

test('the filter matches title, number and person, ignoring case', () => {
  const rows = [issue()];
  for (const text of ['FIX', '#7', '7', 'ann', '  ']) assert.equal(filterRows(rows, text).length, 1, text);
  assert.equal(filterRows(rows, 'zzz').length, 0);
});

test('an age is short', () => {
  const at = 1_000_000_000;
  assert.equal(ageText(at, at + 20_000), 'now');
  assert.equal(ageText(at, at + 5 * 60_000), '5m');
  assert.equal(ageText(at, at + 3 * 3_600_000), '3h');
  assert.equal(ageText(at, at + 49 * 3_600_000), '2d');
  assert.equal(ageText(null, at), null);
});

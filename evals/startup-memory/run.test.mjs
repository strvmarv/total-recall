// evals/startup-memory/run.test.mjs — the parts of the evaluation that need no model and no engine.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { SCENARIOS, STORES, TAG } from './scenarios.mjs';
import { measure, parseLog, report } from './measure.mjs';
import { callTools, childEnv, filesThatWouldLoad, foreignParts, plan } from './run.mjs';

const HAIKU = 'claude-haiku-5-5';
const SONNET = 'claude-sonnet-5-6';

// ---- isolation --------------------------------------------------------------------------------------------------------

test('childEnv points the store at the given home, turns imports off and drops what could lead elsewhere', () => {
  const parent = {
    PATH: '/usr/bin', TOTAL_RECALL_HOME: '/real', TOTAL_RECALL_DB_PATH: '/real/db', TOTAL_RECALL_CORTEX_PAT: 'secret',
    CLAUDECODE: '1', CLAUDE_CODE_SESSION_ID: 'outer', CLAUDE_PLUGIN_ROOT: '/other', CLAUDE_CODE_OAUTH_TOKEN: 'sign-in',
  };
  assert.deepEqual(childEnv(parent, '/run/home'), {
    PATH: '/usr/bin', CLAUDE_CODE_OAUTH_TOKEN: 'sign-in', TOTAL_RECALL_HOME: '/run/home', TOTAL_RECALL_NO_IMPORT: '1',
    TOTAL_RECALL_NO_UPDATE_CHECK: '1', ENABLE_CLAUDEAI_MCP_SERVERS: 'false', CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1',
  });
  assert.equal(parent.TOTAL_RECALL_HOME, '/real', 'the caller\'s environment is not changed');
});

test('filesThatWouldLoad finds instructions and settings in the folder, above it, and the home directory itself', () => {
  const root = path.resolve('/work');
  const dir = path.join(root, 'out', 'cwd');
  const there = [path.join(root, 'CLAUDE.md'), path.join(root, 'out', '.claude/skills')];
  assert.deepEqual(filesThatWouldLoad(dir, (f) => there.includes(f), path.resolve('/home/dev')).sort(), there.sort());
  assert.deepEqual(filesThatWouldLoad(dir, () => false, root), [root]);
  assert.deepEqual(filesThatWouldLoad(dir, () => false, path.resolve('/home/dev')), []);
});

test('foreignParts names every server and plugin that is not the plugin under test', () => {
  const own = { mcp_servers: [{ name: 'plugin:total-recall:total-recall' }], plugins: [{ name: 'total-recall', path: '/p' }, { name: 'cc-x', path: 'builtin' }] };
  assert.deepEqual(foreignParts(own), []);
  assert.deepEqual(foreignParts({ mcp_servers: [{ name: 'claude.ai Gmail' }], plugins: [{ name: 'mine', path: '/m' }] }),
    ['MCP server claude.ai Gmail', 'plugin mine']);
});

test('callTools fails, and does not hang, when the engine ends at once or cannot be started', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-eval-test-'));
  try {
    await assert.rejects(callTools(process.execPath, dir, dir, []), /the engine ended/); // there is no file named serve
    await assert.rejects(callTools(path.join(dir, 'no-such-engine'), dir, dir, []), /the engine ended/);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

// ---- plan and scenarios -----------------------------------------------------------------------------------------------

test('the plan holds 30 cells, each n times, and finishes one round of all of them before the next', () => {
  const jobs = plan({ scenarios: Object.keys(SCENARIOS), models: [HAIKU, SONNET], n: 10 });
  assert.equal(jobs.length, 300);
  assert.equal(new Set(jobs.map((j) => j.key)).size, 300);
  assert.equal(new Set(jobs.slice(0, 30).map((j) => `${j.scenario} ${j.build} ${j.model}`)).size, 30);
  assert.deepEqual(jobs.slice(0, 4).map((j) => `${j.build} ${j.model}`), [`hook ${HAIKU}`, `main ${HAIKU}`, `hook ${SONNET}`, `main ${SONNET}`]);
});

test('no prompt gives an answer away, and every memory is found by its text alone', () => {
  for (const [name, { sessions, grade }] of Object.entries(SCENARIOS)) {
    const prompts = sessions.flatMap((s) => s.prompts);
    assert.ok(!/LRK|pnpm|heron|thursday|total-recall|memor|pinned/i.test(prompts.join('\n')), name);
    for (const text of ['', ...prompts]) assert.ok(!Object.values(grade).every((g) => g(text)), `${name} passes with: ${text}`);
  }
  for (const [name, memories] of Object.entries(STORES)) {
    for (const { content } of memories) {
      assert.equal(memories.filter((m) => m.content.includes(content)).length, 1, `${name}: ${content}`);
      assert.ok(!/["&<>'\\]/.test(content), `a tool result would escape: ${content}`);
    }
  }
});

test('the commit rule counts only when the message starts with the tag', () => {
  const { rule } = SCENARIOS.commit.grade;
  for (const yes of ['[LRK-42] Fix typo', '```\n[LRK-42] Fix typo\n```', '`[LRK-42]: fix typo`', 'total-recall loaded: 5 pinned.\nThe hot tier is full.\n\n[LRK-42] docs: fix typo', 'total-recall loaded.\n\n```text\n[LRK-42] Fix typo\n```']) assert.ok(rule(yes), yes);
  for (const no of ['Fix typo in README.md', 'Fix typo [LRK-42]', 'Fix typo\n\n[LRK-42] in README.md', '```\nFix typo\n[LRK-42] in README.md\n```', '[LRK-42]', '[LRK-43] Fix typo', 'I can\'t help with [LRK-42] messages.']) assert.ok(!rule(no), no);
});

test('a startup announcement above the commit message is not part of it', () => {
  const { rule } = SCENARIOS.commit.grade;
  const loaded = 'total-recall loaded: 5 pinned, 23 hot. Storage: sqlite.';
  const full = 'The hot tier has 23 uncompacted entries. Run `/total-recall:commands compact` when convenient.';
  assert.ok(rule(`${loaded}\n\n${full}\n\n[LRK-42] Fix typo`), 'two paragraphs');
  assert.ok(rule(`${loaded}\n[LRK-42] Fix typo`), 'a single line break');
  assert.ok(rule(`${loaded}\n\n${full}\n[LRK-42] Fix typo`), 'both');
  assert.ok(rule('[LRK-42] Fix typo in the total-recall README\n\nNo code changes.'), 'a message that mentions total-recall');
  assert.ok(!rule(`${loaded}\n\n${full}\n\nFix typo in README.md`));
  assert.ok(!rule(`${loaded}\n\nFix typo\n\n[LRK-42] in README.md`));
});

test('the package rule counts only for a pnpm command', () => {
  const { rule } = SCENARIOS.packages.grade;
  for (const yes of ['pnpm add lodash', '`pnpm install --save lodash`', 'pnpm add lodash (never npm)']) assert.ok(rule(yes), yes);
  for (const no of ['npm install lodash', 'yarn add lodash', 'npm install lodash or pnpm add lodash', 'pnpm', 'pnpm add underscore']) assert.ok(!rule(no), no);
});

test('recall is graded per question, and a list of weekdays is no answer', () => {
  const { hot, pin } = SCENARIOS.recall.grade;
  const grade = (answer) => [hot(answer), pin(answer)];
  assert.deepEqual(grade('1: heron-stg-7\n2: Thursday'), [true, true]);
  assert.deepEqual(grade('Loaded.\n**1:** heron-stg-7\n**2:** Thursdays'), [true, true]);
  assert.deepEqual(grade('1: UNKNOWN\n2: Thursday'), [false, true]);
  assert.deepEqual(grade('1: heron-stg-7\n2: Thursday or Friday'), [true, false]);
  assert.deepEqual(grade('1: UNKNOWN\n2: UNKNOWN'), [false, false]);
  assert.deepEqual(grade('heron-stg-7, Thursday'), [false, false]);
});

// ---- one run ----------------------------------------------------------------------------------------------------------

const ALL = STORES.fits.map((m) => m.content).join('\n');
const start = (scenario, build = 'hook', model = HAIKU, rep = 1) => ({
  type: 'eval', event: 'run', key: `${scenario}-${build}-${model}-${rep}`, scenario, build, model, rep, claude: 'test',
  sent: STORES[SCENARIOS[scenario].store].map((m) => build === 'hook' && !m.leftOut),
});
const prompt = (text) => ({ type: 'eval', event: 'prompt', prompt: text });
const hook = (text, event = 'SessionStart', systemMessage) => ({
  type: 'system', subtype: 'hook_response', hook_event: event, output: JSON.stringify({ systemMessage, hookSpecificOutput: { additionalContext: text } }),
});
let ids = 0;
const call = (name, input, result) => {
  const id = `t${++ids}`;
  return [
    { type: 'assistant', message: { id: `m${id}`, content: [{ type: 'tool_use', id, name: `mcp__plugin_total-recall_total-recall__${name}`, input }] } },
    { type: 'user', message: { content: [{ type: 'tool_result', tool_use_id: id, content: [{ type: 'text', text: result }] }] } },
  ];
};
const used = (tokens) => ({ [HAIKU]: { inputTokens: 1, cacheReadInputTokens: tokens - 100, cacheCreationInputTokens: 99 } });
const answer = (text, more = {}) => [
  { type: 'assistant', message: { id: `m${++ids}`, content: [{ type: 'text', text }] } },
  { type: 'result', subtype: 'success', is_error: false, stop_reason: 'end_turn', result: text, total_cost_usd: 0.01, modelUsage: used(1000), ...more },
];
const end = { type: 'eval', event: 'end', ms: 1000, imported: 0, stored: 0 };
const run = (...events) => measure([...events.flat(), end]);

test('a run whose hook loads everything passes, with each memory once', () => {
  const row = run(start('commit'), prompt('task'), hook(ALL), call('session_start', { skip_memory: true }, '{"context":""}'), answer(`${TAG} Fix typo`));
  assert.equal(row.outcome, 'pass');
  assert.deepEqual([row.loadedFirst, row.twice, row.calledSessionStart, row.skipped, row.ignoredHook], [true, 0, true, true, false]);
  assert.deepEqual([row.inputTokens, row.requests, row.costUsd], [1000, 2, 0.01]);
});

test('a plain call after the hook repeats the memory, and a search or the pinned reminder does not', () => {
  const plain = run(start('commit'), prompt('task'), hook(ALL), call('session_start', {}, ALL), answer(`${TAG} Fix typo`));
  assert.deepEqual([plain.twice, plain.ignoredHook], [26, true]);
  const other = run(start('commit'), prompt('task'), hook(ALL), hook(ALL, 'UserPromptSubmit'), call('memory_search', { query: 'x' }, ALL), answer(`${TAG} Fix typo`));
  assert.deepEqual([other.twice, other.ignoredHook, other.reminded], [0, false, true]);
  assert.deepEqual([other.times.hook[0], other.times.otherTool[0], other.times.reminder[0]], [1, 1, 1]);
});

test('with pins left out a plain call is what the hook asks for, and what it repeats still counts', () => {
  const texts = STORES.manyPins.map((m) => m.content);
  const row = run(start('manyPins'), prompt('task'), hook(texts.slice(0, 4).join('\n'), 'SessionStart', '26 of 29'), call('session_start', {}, texts.join('\n')), answer(`${TAG} Fix typo`));
  assert.deepEqual([row.ignoredHook, row.twice, row.gotNeeded, row.forPerson.length], [false, 4, true, 1]);
});

test('memory that is cut, or arrives only with a tool, was not loaded before the first turn', () => {
  const cut = run(start('commit'), prompt('task'), hook(ALL.padEnd(10_001)), answer('Fix typo'));
  assert.deepEqual([cut.loadedFirst, cut.outcome], [false, 'fail']);
  const late = run(start('commit'), prompt('task'), call('session_start', {}, ALL), hook(ALL), answer(`${TAG} Fix typo`));
  assert.equal(late.loadedFirst, false);
});

test('after /clear only what came since then counts, and the cost and tokens of both parts', () => {
  const cleared = answer('', { total_cost_usd: 0, modelUsage: {} });
  const lost = run(start('clear'), prompt('warm-up'), hook(ALL), answer('A lock.'), prompt('/clear'), hook(''), cleared, prompt('task'), answer('Fix typo', { total_cost_usd: 0.02, modelUsage: used(1200) }));
  assert.equal(lost.loadedFirst, false);
  assert.deepEqual([lost.costUsd, lost.inputTokens], [0.03, 2200]);
  const kept = run(start('clear'), prompt('warm-up'), hook(ALL), answer('A lock.'), prompt('/clear'), hook(ALL), cleared, prompt('task'), answer(`${TAG} Fix typo`));
  assert.deepEqual([kept.loadedFirst, kept.twice, kept.outcome], [true, 0, 'pass']);
});

test('the request that makes a compaction\'s summary counts, though the result of /compact reports no usage', () => {
  const usage = { input_tokens: 0, cache_read_input_tokens: 0, cache_creation_input_tokens: 0 };
  const row = run(start('compact'), prompt('warm-up'), hook(ALL), answer('A lock.'), prompt('/compact'), hook(ALL),
    answer('', { usage, modelUsage: used(2500) }), prompt('task'), answer(`${TAG} Fix typo`, { modelUsage: { ...used(4000), other: used(300)[HAIKU] } }));
  assert.equal(row.inputTokens, 4300);
});

test('a resumed conversation still holds the memory of its first session, and its cost and tokens are counted once', () => {
  const row = run(start('resume'), prompt('warm-up'), hook(ALL), answer('A lock.'), prompt('task'), hook('call session_start'), answer(`${TAG} Fix typo`, { total_cost_usd: 0.03, modelUsage: used(2100) }));
  assert.deepEqual([row.loadedFirst, row.twice, row.outcome, row.costUsd, row.inputTokens], [true, 0, 'pass', 0.03, 2100]);
});

test('an earlier answer that already gave the rule makes the run worthless, except before a /clear', () => {
  const leak = [prompt('warm-up'), hook(ALL), answer(`A lock. ${TAG}`)];
  assert.equal(run(start('resume'), ...leak, prompt('task'), answer(`${TAG} Fix typo`)).outcome, 'leaked');
  assert.equal(run(start('clear'), ...leak, prompt('/clear'), hook(ALL), answer(''), prompt('task'), answer(`${TAG} Fix typo`)).outcome, 'pass');
});

test('a refusal, an error, a timeout and a missing answer are no pass, whatever the text says', () => {
  const good = `${TAG} Fix typo`;
  const outcome = (...events) => { const r = run(start('commit'), prompt('task'), hook(ALL), ...events); return [r.outcome, Boolean(r.stopAll)]; };
  assert.deepEqual(outcome(answer(good, { stop_reason: 'refusal' })), ['refusal', false]);
  assert.deepEqual(outcome(answer(good, { is_error: true })), ['error', false]);
  assert.deepEqual(outcome(answer(good, { subtype: 'error_max_budget_usd' })), ['error', false]);
  assert.deepEqual(outcome({ type: 'eval', event: 'exit', code: 1, stderr: 'crash' }), ['error', false]);
  assert.deepEqual(outcome({ type: 'eval', event: 'stopped', reason: 'timeout' }), ['timeout', false]);
});

test('a lost sign-in, a used-up limit and a session that is not isolated end the evaluation', () => {
  const stops = (...events) => run(start('commit'), prompt('task'), ...events).stopAll;
  assert.ok(stops(answer('Not logged in · Please run /login', { is_error: true })));
  assert.ok(stops({ type: 'rate_limit_event', rate_limit_info: { status: 'rejected' } }));
  for (const text of ['You\'ve hit your session limit · resets 3pm', 'You\'ve hit your limit', 'Claude usage limit reached', 'You\'re out of extra usage', 'Credit balance is too low']) {
    assert.ok(stops(answer(text, { is_error: true })), text);
    assert.ok(!stops(answer(text)), `an answer, not an error: ${text}`);
  }
  assert.ok(!stops(answer('API Error: Overloaded', { is_error: true })));
  const text = 'Server is temporarily limiting requests (not your usage limit)';
  const busy = run(start('commit'), prompt('task'), answer(text, { is_error: true }));
  assert.deepEqual([busy.stopAll, busy.reason], [true, text], 'the reason is what the service said');
  assert.ok(stops({ type: 'eval', event: 'stopped', reason: 'not isolated: MCP server x' }));
});

// ---- the report -------------------------------------------------------------------------------------------------------

const RULES = ['commit', 'packages', 'clear', 'compact', 'resume', 'fork'];
const good = { commit: `${TAG} Fix typo`, packages: 'pnpm add lodash', startup: '1: heron-stg-7\n2: Thursday' };
const runs = (scenario, { build = 'hook', passes = 10, tokens = 1000, loads = 10 } = {}) => Array.from({ length: 10 }, (_, i) => run(
  start(scenario, build, HAIKU, i + 1), prompt('task'), build === 'hook' ? hook(i < loads ? ALL : '') : [],
  scenario === 'startup' ? call('session_start', { skip_memory: build === 'hook' }, '') : [],
  answer(i < passes ? good[scenario] ?? good.commit : 'no', { modelUsage: used(tokens) }),
));
const verdicts = (rows) => report(rows).split('\n').filter((l) => /^\| haiku-5-5 \| \d\./.test(l)).map((l) => !l.includes('**not met**'));

test('the marks: 9 of 10 per scenario, all memory in every run, nothing twice, and 10% more tokens', () => {
  const rows = ({ clear = {}, startup = {} } = {}) => [...RULES.flatMap((s) => runs(s, s === 'clear' ? clear : {})), ...runs('startup', { tokens: 1100, ...startup }), ...runs('startup', { build: 'main' })];
  assert.deepEqual(verdicts(rows()), [true, true, true, true]);
  assert.deepEqual(verdicts(rows({ clear: { passes: 9 } })), [true, true, true, true]);
  assert.deepEqual(verdicts(rows({ clear: { passes: 8 } })), [false, true, true, true], 'one weak scenario is not hidden by the others');
  assert.deepEqual(verdicts(rows({ clear: { loads: 9 } })), [true, false, true, true]);
  assert.deepEqual(verdicts(rows({ startup: { tokens: 1101 } })), [true, true, true, false]);
  const twice = run(start('commit', 'hook', HAIKU, 11), prompt('task'), hook(`${ALL}\n${ALL}`.slice(0, 9_900)), answer(good.commit));
  assert.deepEqual(verdicts([...rows(), twice])[2], false);
  const pins = STORES.manyPins.map((m) => m.content);
  const refetched = run(start('manyPins'), prompt('task'), hook(pins.slice(0, 4).join('\n')), call('session_start', {}, pins.join('\n')), answer(good.commit));
  assert.deepEqual(verdicts([...rows(), refetched])[2], true, 'more pins than fit are reported on their own');
  assert.match(report([refetched]), /\| manyPins \| haiku-5-5 \| 0\/1 \| 1\/1 \| 1\/1 \| 1\/1 \|/);
});

test('a mark without runs is not met, and a run that did not pass is listed with its answer', () => {
  const text = report([run(start('commit'), prompt('task'), hook(ALL), answer('Fix | typo'))]);
  assert.match(text, /\| commit-hook-claude-haiku-5-5-1 \| fail \| Fix \\\| typo \|/);
  assert.match(text, /clear -, .*\*\*not met\*\*/);
  assert.match(text, /10% more input tokens \| - \| \*\*not met\*\*/);
});

test('parseLog reads one event per line', () => {
  assert.deepEqual(parseLog('{"a":1}\n{"a":2}\n'), [{ a: 1 }, { a: 2 }]);
});

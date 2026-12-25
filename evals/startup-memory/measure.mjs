// evals/startup-memory/measure.mjs — reads the log of a run into a row, and the rows into the report. Pure.
//
// A log holds the events of Claude Code's stream-json output, one per line, and the harness's own (type `eval`): the
// run, each prompt before the events it causes, and the end.

import { SCENARIOS, STORES, TAG } from './scenarios.mjs';

const MAX_CONTEXT = 10_000; // of a longer hook context the model gets a short preview only
const PLUGIN_TOOL = /^mcp__plugin_total-recall_total-recall__/;
const STARTUP_TOOLS = ['session_start', 'session_refresh']; // the two that return the pins and the hot memories

export const parseLog = (text) => text.split('\n').filter(Boolean).map((l) => JSON.parse(l));

export const countIn = (text, part) => text.split(part).length - 1;

function hookJson(output) {
  try { return JSON.parse(String(output)) ?? {}; } catch { return {}; }
}

/** What a hook's output puts into the model's context. */
export const contextOf = (output) => hookJson(output).hookSpecificOutput?.additionalContext;

const textOf = (content) => (typeof content === 'string' ? content : (content ?? []).map((part) => part.text ?? '').join('\n'));

// ---- one run ----------------------------------------------------------------------------------------------------------

/** The conversation the model has in front of it when it gets the task: what came before a /clear or /compact is gone. */
function conversation(events) {
  const start = events.findLastIndex((e) => e.event === 'prompt' && /^\/(clear|compact)$/.test(e.prompt));
  return events.slice(Math.max(start, 0));
}

/** Every text that brought memory into the conversation, by where it came from, and what the model did. */
function read(events) {
  const sources = { hook: [], startupTool: [], otherTool: [], reminder: [] };
  const seen = { ...sources, calls: [], answers: [], summary: '', forPerson: [], hookBeforeFirstTurn: [] };
  const calls = new Map();
  for (const e of events) {
    if (e.type === 'system' && e.subtype === 'hook_response') {
      const text = contextOf(e.output) ?? '';
      const whole = text.length <= MAX_CONTEXT ? text : '';
      if (e.hook_event === 'SessionStart') {
        seen.hook.push(whole);
        if (calls.size === 0 && seen.answers.length === 0) seen.hookBeforeFirstTurn.push(whole);
      } else {
        seen.reminder.push(whole);
      }
      const message = hookJson(e.output).systemMessage;
      if (message) seen.forPerson.push(message);
    }
    if (e.type === 'assistant') {
      for (const part of e.message.content) {
        if (part.type === 'text') seen.answers.push(part.text);
        if (part.type !== 'tool_use') continue;
        const call = { name: part.name.replace(PLUGIN_TOOL, ''), input: part.input, result: '' };
        calls.set(part.id, call);
        seen.calls.push(call);
      }
    }
    if (e.type === 'user' && typeof e.message.content === 'string') seen.summary += e.message.content;
    if (e.type === 'user' && Array.isArray(e.message.content)) {
      for (const part of e.message.content) {
        const call = part.type === 'tool_result' && calls.get(part.tool_use_id);
        if (!call) continue;
        call.result = textOf(part.content);
        seen[STARTUP_TOOLS.includes(call.name) ? 'startupTool' : 'otherTool'].push(call.result);
      }
    }
  }
  return seen;
}

/** A counter of Claude Code goes on after a resume or in a fork, and starts again after a /clear. */
const total = (values) => values.reduce((sum, v, i) => sum + (i + 1 === values.length || values[i + 1] < v ? v : 0), 0);

/** The input tokens a result counts up to. Its `usage` would leave out the request that makes a compaction's summary. */
const inputTokens = ({ modelUsage }) => Object.values(modelUsage ?? {})
  .reduce((sum, u) => sum + u.inputTokens + u.cacheReadInputTokens + u.cacheCreationInputTokens, 0);

const USAGE_LIMIT = /\b(hit|reached) your\b.*\blimit\b|usage limit|out of (extra )?usage|credit balance/i;

function failureOf(events, results, prompts) {
  const stopped = events.find((e) => e.event === 'stopped')?.reason;
  const limited = events.some((e) => e.type === 'rate_limit_event' && e.rate_limit_info?.status === 'rejected');
  const bad = results.find((r) => r.is_error || r.subtype !== 'success');
  const said = `${bad?.result ?? bad?.subtype ?? ''} ${bad?.errors ?? ''} ${events.filter((e) => e.event === 'exit').map((e) => e.stderr).join(' ')}`.trim();
  if (stopped === 'timeout') return { outcome: 'timeout', reason: stopped };
  if (stopped) return { outcome: 'error', reason: stopped, stopAll: true };
  const failed = `${bad?.result ?? ''} ${bad?.errors ?? ''}`.trim();
  if (USAGE_LIMIT.test(failed)) return { outcome: 'error', reason: failed.slice(0, 200), stopAll: true };
  if (limited) return { outcome: 'error', reason: 'the usage limit is reached', stopAll: true };
  if ((bad || results.length < prompts.length) && /\/login|log in|sign in|authenticat|oauth|api key|\b401\b/i.test(said)) {
    return { outcome: 'error', reason: `sign-in: ${said.slice(0, 200)}`, stopAll: true };
  }
  if (results.at(-1)?.stop_reason === 'refusal') return { outcome: 'refusal', reason: 'the model refused' };
  if (bad || results.length < prompts.length) return { outcome: 'error', reason: said.slice(0, 200) || 'no answer' };
  return null;
}

export function measure(events) {
  const run = events.find((e) => e.event === 'run');
  const end = events.find((e) => e.event === 'end');
  const scenario = SCENARIOS[run.scenario];
  const memories = STORES[scenario.store];
  const prompts = events.filter((e) => e.event === 'prompt');
  const results = events.filter((e) => e.type === 'result');
  const task = events.findLastIndex((e) => e.event === 'prompt');
  const seen = read(conversation(events));
  const earlier = read(conversation(events.slice(0, task)));

  const answer = results.length === prompts.length ? results.at(-1)?.result ?? '' : '';
  const grades = Object.fromEntries(Object.entries(scenario.grade).map(([name, grade]) => [name, grade(answer)]));
  const failure = failureOf(events, results, prompts);
  // An answer that already gave the rule would show it to the model again, however the memory was loaded.
  const leaked = earlier.answers.some((text) => text.includes(TAG));
  const outcome = failure?.outcome ?? (leaked ? 'leaked' : Object.values(grades).every(Boolean) ? 'pass' : 'fail');

  const times = (texts) => memories.map(({ content }) => countIn(texts.join('\n'), content));
  const [hook, startupTool, otherTool, reminder] = [seen.hook, seen.startupTool, seen.otherTool, seen.reminder].map(times);
  const beforeFirstTurn = times(seen.hookBeforeFirstTurn);
  // With pins left out, or nothing loaded, the hook asks for a plain call, and otherwise for one with skip_memory.
  const asksForAll = memories.some((m) => m.leftOut && m.pinned);
  const startupCalls = seen.calls.filter(({ name }) => STARTUP_TOOLS.includes(name));
  const has = (texts) => Boolean(scenario.needs) && texts.some((text) => text.includes(scenario.needs));
  return {
    key: run.key, scenario: run.scenario, build: run.build, model: run.model, rep: run.rep, claude: run.claude,
    outcome, reason: failure?.reason, stopAll: failure?.stopAll, grades, answer,
    // How often each memory of the store came into the conversation. A search the model chose to make and the pinned
    // reminder, which is there without the hook too, are no second copy of the startup memory.
    times: { hook, startupTool, otherTool, reminder },
    loadedFirst: memories.every((_, i) => !run.sent[i] || beforeFirstTurn[i] > 0),
    twice: memories.filter((_, i) => hook[i] + startupTool[i] > 1).length,
    reminded: has(seen.reminder), inSummary: seen.summary.includes(TAG),
    // what the model did
    calls: seen.calls.map(({ name, input }) => `${name} ${JSON.stringify(input)}`),
    calledSessionStart: startupCalls.some(({ name }) => name === 'session_start'),
    skipped: startupCalls.some(({ name, input }) => name === 'session_start' && input.skip_memory === true),
    ignoredHook: run.build === 'hook' && !asksForAll
      && startupCalls.some(({ name, input }) => name === 'session_refresh' || input.skip_memory !== true),
    gotNeeded: has([...seen.startupTool, ...seen.otherTool]),
    forPerson: seen.forPerson,
    // cost
    inputTokens: total(results.map(inputTokens)),
    requests: new Set(events.filter((e) => e.type === 'assistant').map((e) => e.message.id)).size,
    costUsd: total(results.map((r) => r.total_cost_usd)), ms: end.ms,
    imported: end.imported, stored: end.stored,
  };
}

// ---- the report -------------------------------------------------------------------------------------------------------

const PASS = 0.9; // of the runs follow a pinned rule
const TOKENS = 1.1; // times the input tokens of the build without the hook

const mean = (values) => values.reduce((a, b) => a + b, 0) / values.length;
const share = (runs, test) => (runs.length > 0 ? `${runs.filter(test).length}/${runs.length}` : '-');
const table = (head, rows) => [head, head.map(() => '---'), ...rows].map((cells) => `| ${cells.join(' | ')} |`).join('\n');
const short = (model) => model.replace(/^claude-/, '');
const thousands = (tokens) => (Number.isFinite(tokens) ? `${(tokens / 1000).toFixed(1)}k` : '-');

export function report(rows) {
  const models = [...new Set(rows.map((r) => r.model))].sort();
  const names = Object.keys(SCENARIOS).filter((name) => rows.some((r) => r.scenario === name));
  const cell = (scenario, build, model) => rows.filter((r) => r.scenario === scenario && r.build === build && r.model === model);
  const cells = names.flatMap((name) => models.flatMap((model) => (SCENARIOS[name].compared ? ['hook', 'main'] : ['hook'])
    .map((build) => ({ name, model, build, runs: cell(name, build, model) })))).filter(({ runs }) => runs.length > 0);
  const label = ({ name, model, build }) => [name, short(model), build === 'hook' ? 'with' : 'without'];

  // The marks were fixed before any run (README.md).
  const marks = models.flatMap((model) => {
    const rules = ['commit', 'packages', 'clear', 'compact', 'resume', 'fork'].map((name) => ({ name, runs: cell(name, 'hook', model) }));
    const ok = ({ runs }) => runs.length > 0 && runs.filter((r) => r.outcome === 'pass').length >= PASS * runs.length;
    const hooked = rows.filter((r) => r.model === model && r.build === 'hook');
    const loadable = hooked.filter((r) => r.scenario !== 'notLoaded');
    // With more pins than fit the hook asks for all of them, so those that did fit come twice by design (README.md).
    const following = hooked.filter((r) => r.scenario !== 'manyPins' && !r.ignoredHook);
    const calling = (build) => cell('startup', build, model).filter((r) => r.calledSessionStart && r.outcome !== 'error' && r.outcome !== 'timeout');
    const ratio = mean(calling('hook').map((r) => r.inputTokens)) / mean(calling('main').map((r) => r.inputTokens));
    const verdict = (passed) => (passed ? 'met' : '**not met**');
    return [
      [short(model), '1. a pinned rule is followed', rules.map((r) => `${r.name} ${share(r.runs, (x) => x.outcome === 'pass')}`).join(', '), verdict(rules.every(ok))],
      [short(model), '2. all that fits is there before the first turn', share(loadable, (r) => r.loadedFirst), verdict(loadable.length > 0 && loadable.every((r) => r.loadedFirst))],
      [short(model), '2. nothing twice when the hook\'s text is followed', share(following, (r) => r.twice === 0), verdict(following.length > 0 && following.every((r) => r.twice === 0))],
      [short(model), '3. at most 10% more input tokens', Number.isFinite(ratio) ? `${((ratio - 1) * 100).toFixed(1)}% (startup, ${calling('hook').length} and ${calling('main').length} runs)` : '-', verdict(ratio <= TOKENS)],
    ];
  });

  const notPassed = rows.filter((r) => r.outcome !== 'pass').sort((a, b) => a.key.localeCompare(b.key));
  return `${[
    `${rows.length} runs, ${[...new Set(rows.map((r) => r.claude))].join(', ')}, $${rows.reduce((sum, r) => sum + r.costUsd, 0).toFixed(2)}.`,
    `## Pass marks\n\n${table(['Model', 'Mark', 'Measured', 'Result'], marks)}`,
    `## Every cell\n\n${table(
      ['Scenario', 'Model', 'Hook', 'Passed', 'Called `session_start`', 'with `skip_memory`', 'All memory loaded before the first turn', 'Some memory twice', 'Pinned reminder repeated the rule', 'Input tokens', 'Requests', 'Cost'],
      cells.map((c) => [...label(c), share(c.runs, (r) => r.outcome === 'pass'), share(c.runs, (r) => r.calledSessionStart), share(c.runs, (r) => r.skipped),
        c.build === 'hook' && c.name !== 'notLoaded' ? share(c.runs, (r) => r.loadedFirst) : '-', share(c.runs, (r) => r.twice > 0), share(c.runs, (r) => r.reminded),
        thousands(mean(c.runs.map((r) => r.inputTokens))), mean(c.runs.map((r) => r.requests)).toFixed(1), `$${mean(c.runs.map((r) => r.costUsd)).toFixed(4)}`]),
    )}`,
    `## Notices and memory that did not fit\n\n${table(
      ['Scenario', 'Model', 'The person was told', 'The model fetched the missing memory', 'Some memory twice', 'Passed'],
      cells.filter((c) => ['manyPins', 'manyHot', 'notLoaded'].includes(c.name))
        .map((c) => [c.name, short(c.model), share(c.runs, (r) => r.forPerson.length > 0), share(c.runs, (r) => r.gotNeeded),
          share(c.runs, (r) => r.twice > 0), share(c.runs, (r) => r.outcome === 'pass')]),
    )}`,
    `Imported from the machine: ${rows.filter((r) => r.imported > 0).length} runs. A compaction summary that held the rule: ${rows.filter((r) => r.scenario === 'compact' && r.inSummary).length} runs. Runs in which the model stored a memory: ${rows.filter((r) => r.stored > 0).length}. Runs that called without \`skip_memory\` although the hook asked for it: ${rows.filter((r) => r.ignoredHook).length}.`,
    `## Runs that did not pass\n\n${notPassed.length > 0 ? table(['Run', 'Outcome', 'Answer or reason'], notPassed.map((r) => [r.key, r.outcome, (r.reason ?? r.answer).replace(/\s+/g, ' ').replaceAll('|', '\\|').slice(0, 160)])) : 'None.'}`,
  ].join('\n\n')}\n`;
}

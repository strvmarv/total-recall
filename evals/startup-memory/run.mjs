#!/usr/bin/env node
// evals/startup-memory/run.mjs — real Claude Code sessions on a seeded store, with and without the startup memory hook.
// Run by hand: it spends money. README.md says how, and what it measures.

import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { SCENARIOS, STORES } from './scenarios.mjs';
import { contextOf, countIn, measure, parseLog, report } from './measure.mjs';

const TOOLS = 'mcp__plugin_total-recall_total-recall__';
const TIMEOUT_MS = 240_000;

// ---- the environment of every process ---------------------------------------------------------------------------------

/**
 * The caller's environment with the store at `home` and nothing that points anywhere else, no imports, and nothing of
 * the Claude Code session this may run in. The sign-in stays.
 */
export function childEnv(parent, home) {
  const env = { ...parent };
  for (const key of Object.keys(env)) {
    if (/^TOTAL_RECALL_/i.test(key)
      || /^(CLAUDECODE|CLAUDE_PID|CLAUDE_EFFORT|AI_AGENT|COPILOT_CLI|(CLAUDE|CURSOR)_PLUGIN_ROOT)$/i.test(key)
      || /^CLAUDE_CODE_(CHILD|SESSION|MESSAGING|STARTER|ENTRYPOINT|EXECPATH)/i.test(key)) delete env[key];
  }
  return {
    ...env, TOTAL_RECALL_HOME: home, TOTAL_RECALL_NO_IMPORT: '1', TOTAL_RECALL_NO_UPDATE_CHECK: '1',
    ENABLE_CLAUDEAI_MCP_SERVERS: 'false', CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1',
  };
}

/** What Claude Code would read into a session in `dir`: it looks in every directory above it too, so also in the home. */
export function filesThatWouldLoad(dir, exists = fs.existsSync, home = os.homedir()) {
  const found = [];
  for (let at = path.resolve(dir); ; at = path.dirname(at)) {
    if (at === path.resolve(home)) found.push(at);
    for (const name of ['CLAUDE.md', 'CLAUDE.local.md', 'AGENTS.md', '.mcp.json', '.git', '.claude/CLAUDE.md', '.claude/settings.json',
      '.claude/settings.local.json', '.claude/rules', '.claude/skills', '.claude/commands', '.claude/agents']) {
      if (exists(path.join(at, name))) found.push(path.join(at, name));
    }
    if (path.dirname(at) === at) return found;
  }
}

// ---- the engine -------------------------------------------------------------------------------------------------------

function engineOf(pluginDir) {
  const found = spawnSync(process.execPath, [path.join(pluginDir, 'hooks', 'engine-path.js')], { encoding: 'utf8' }).stdout.trim();
  if (!found) throw new Error(`no engine, or no complete embedding model, in ${pluginDir}`);
  return found;
}

/** Calls tools ([name, arguments] pairs) of a server started on `home`, and resolves with their results. */
export async function callTools(engine, home, cwd, calls) {
  const server = spawn(engine, ['serve'], { cwd, env: childEnv(process.env, home), stdio: ['pipe', 'pipe', 'ignore'] });
  const waiting = new Map();
  let ended = null;
  const end = (why) => {
    ended ??= new Error(`the engine ended: ${why}`);
    for (const { reject } of waiting.values()) reject(ended);
  };
  const closed = new Promise((resolve) => {
    server.on('error', (e) => { end(e.message); resolve(); });
    server.on('close', (code) => { end(`exit code ${code}`); resolve(); });
  });
  server.stdin.on('error', () => {}); // reported by close
  eachLine(server.stdout, (text) => {
    const message = parse(text);
    waiting.get(message?.id)?.resolve(message);
  });
  let id = 0;
  const request = (method, params) => new Promise((resolve, reject) => {
    if (ended) { reject(ended); return; }
    waiting.set(++id, { resolve, reject });
    setTimeout(() => reject(new Error(`the engine did not answer ${method}`)), 120_000).unref();
    server.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', id, method, params })}\n`);
  });
  try {
    await request('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'startup-memory-eval', version: '0' } });
    server.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n');
    const results = [];
    for (const [name, args] of calls) {
      const answer = await request('tools/call', { name, arguments: args });
      if (answer.error || answer.result.isError) throw new Error(`${name}: ${JSON.stringify(answer.error ?? answer.result)}`);
      results.push(answer.result.content[0].text);
    }
    return results;
  } finally {
    server.stdin.end();
    const kill = setTimeout(() => server.kill(), 5000);
    await closed;
    clearTimeout(kill);
  }
}

async function openDb(home, options = {}) {
  const { DatabaseSync } = await import('node:sqlite'); // here, because the tests also run on Node 20, which has none
  return new DatabaseSync(path.join(home, 'total-recall.db'), options);
}

/** What the store holds: the text of every entry in every tier, and how many rows came from an import. */
export async function readStore(home) {
  const db = await openDb(home, { readOnly: true });
  try {
    const tables = db.prepare("SELECT name FROM sqlite_master WHERE type = 'table'").all().map((t) => t.name);
    const rows = (table, columns) => (tables.includes(table) ? db.prepare(`SELECT ${columns} FROM ${table}`).all() : []);
    const entries = tables.filter((t) => /^(pinned|hot|warm|cold)_(memories|knowledge)$/.test(t));
    return {
      texts: entries.flatMap((t) => rows(t, 'content')).map((row) => row.content),
      imported: ['import_log', 'usage_events', 'skill_cache'].reduce((n, t) => n + rows(t, '1').length, 0),
    };
  } finally {
    db.close();
  }
}

/** Pins in the tables of a version that still had a pinned tier. The engine made the database and has not moved them. */
async function storeOldPins(home, memories) {
  const db = await openDb(home);
  const add = db.prepare("INSERT INTO pinned_memories (id, content, created_at, updated_at, last_accessed_at, scope, entry_type) VALUES (?, ?, ?, ?, ?, 'user:local', 'preference')");
  memories.forEach(({ content }, i) => add.run(`old-pin-${i}`, content, Date.now(), Date.now(), Date.now()));
  db.close();
}

/** What the hook sends for `home`, asked from the engine itself. */
function hookOutput(engine, home, cwd) {
  const ran = spawnSync(engine, ['startup-context', '--host', 'claude-code'], {
    env: childEnv(process.env, home), cwd, encoding: 'utf8', input: JSON.stringify({ source: 'startup', cwd }),
  });
  return contextOf(ran.stdout) ?? '';
}

/**
 * Makes a store with exactly the seed and proves it: both engines start a session on a copy, and afterwards the copy
 * holds the seed, nothing else, and no trace of an import. Returns which memories the hook sends.
 */
async function buildStore(name, home, cwd, engines) {
  const memories = STORES[name];
  fs.mkdirSync(home, { recursive: true });
  if (name === 'notMigrated') {
    await callTools(engines.hook, home, cwd, []);
    await storeOldPins(home, memories);
  } else {
    // The first session_start does one-time work. No run should pay for it.
    await callTools(engines.hook, home, cwd, [['session_start', {}],
      ...memories.map(({ content, pinned }) => ['memory_store', { content, entryType: 'decision', ...(pinned ? { pinned } : { tier: 'hot' }) }])]);
  }
  const sent = hookOutput(engines.hook, home, cwd);
  const isSent = memories.map(({ content }) => countIn(sent, content) === 1);
  const asMeant = memories.some((m) => m.leftOut) ? !memories.some((m, i) => m.leftOut && isSent[i]) : isSent.every(Boolean);
  if (!asMeant) throw new Error(`the hook does not send what the store ${name} is for:\n${sent}`);

  for (const [build, engine] of Object.entries(engines)) {
    const copy = `${home}-check-${build}`;
    fs.cpSync(home, copy, { recursive: true });
    const [started] = await callTools(engine, copy, cwd, [['session_start', {}]]);
    const { texts, imported } = await readStore(copy);
    const seed = memories.map(({ content }) => content);
    if (imported > 0 || JSON.stringify(texts.toSorted()) !== JSON.stringify(seed.toSorted()) || JSON.parse(started).importSummary?.length > 0) {
      throw new Error(`the store ${name} holds more than its seed after a session_start of the ${build} build: does its engine know TOTAL_RECALL_NO_IMPORT?`);
    }
    const missing = seed.filter((text) => !started.includes(text));
    if (missing.length > 0) throw new Error(`session_start of the ${build} build does not return from the store ${name}: ${missing.join('\n')}`);
    remove(copy);
  }
  return isSent;
}

// ---- Claude Code ------------------------------------------------------------------------------------------------------

/**
 * One Claude Code process that gets the prompts one after the other. Every event goes to `log`, each prompt before the
 * events it causes. Resolves with the session's id.
 */
function runSession({ claude, args, prompts, cwd, env, log }) {
  return new Promise((resolve) => {
    const child = spawn(claude, args, { cwd, env, stdio: ['pipe', 'pipe', 'pipe'] });
    const waiting = [...prompts];
    let sessionId = null;
    let stderr = '';
    const next = () => {
      if (waiting.length === 0) { child.stdin.end(); return; }
      const prompt = waiting.shift();
      log({ type: 'eval', event: 'prompt', prompt });
      child.stdin.write(`${JSON.stringify({ type: 'user', message: { role: 'user', content: prompt } })}\n`);
    };
    const stop = (reason) => { log({ type: 'eval', event: 'stopped', reason }); child.kill(); };
    const timer = setTimeout(() => stop('timeout'), TIMEOUT_MS);
    child.stdin.on('error', () => {}); // reported by close
    child.stderr.setEncoding('utf8').on('data', (text) => { stderr += text; });
    child.on('error', (e) => { stderr += e.message; });
    eachLine(child.stdout, (text) => {
      const event = parse(text);
      if (!event) return;
      log(event);
      sessionId = event.session_id ?? sessionId;
      if (event.type === 'system' && event.subtype === 'init') {
        const foreign = foreignParts(event);
        if (foreign.length > 0) stop(`not isolated: ${foreign.join(', ')}`);
      }
      if (event.type === 'result') next();
    });
    child.on('close', (code) => {
      clearTimeout(timer);
      log({ type: 'eval', event: 'exit', code, stderr: stderr.slice(0, 2000) });
      resolve(sessionId);
    });
    next();
  });
}

/** What a session has loaded that is not the plugin under test. It is known before the first request to the model. */
export function foreignParts(init) {
  return [
    ...(init.mcp_servers ?? []).map((s) => s.name).filter((n) => n !== 'plugin:total-recall:total-recall').map((n) => `MCP server ${n}`),
    // Claude Code lists parts of its own as plugins too.
    ...(init.plugins ?? []).filter((p) => p.name !== 'total-recall' && p.path !== 'builtin').map((p) => `plugin ${p.name}`),
  ];
}

async function runOnce(job, { opts, stores, cwd, scratch, logs }) {
  const scenario = SCENARIOS[job.scenario];
  const home = path.join(scratch, 'homes', job.key);
  remove(home);
  fs.cpSync(path.join(scratch, 'stores', scenario.store), home, { recursive: true });
  const lines = [];
  const log = (event) => lines.push(JSON.stringify(event));
  const started = Date.now();
  log({ type: 'eval', event: 'run', ...job, sent: stores[scenario.store], claude: opts.version });
  let sessionId = null;
  for (const { args = [], prompts } of scenario.sessions) {
    if (args.length > 0 && !sessionId) break;
    sessionId = await runSession({
      claude: opts.claude, prompts, cwd, env: childEnv(process.env, home), log,
      args: [
        '-p', '--model', job.model, '--plugin-dir', opts[job.build], '--setting-sources', 'project',
        // No built-in tool that reads or writes files, runs a command or uses the network.
        '--tools', 'Skill,ToolSearch', '--allowedTools', `${TOOLS}*`,
        '--disallowedTools', `${TOOLS}import_host`, `${TOOLS}skill_import_host`,
        '--input-format', 'stream-json', '--output-format', 'stream-json', '--include-hook-events', '--verbose',
        '--max-budget-usd', '0.5', ...args, ...(args.length > 0 ? [sessionId] : []),
      ],
    });
  }
  const { texts, imported } = await readStore(home);
  log({ type: 'eval', event: 'end', ms: Date.now() - started, imported, stored: texts.length - STORES[scenario.store].length });
  remove(home);
  const row = measure(parseLog(lines.join('\n')));
  // A run that has a .jsonl file is done and is not run again. One that ended the evaluation is.
  const file = path.join(logs, `${job.key}.${row.stopAll ? 'stopped' : 'jsonl'}`);
  fs.writeFileSync(`${file}.tmp`, `${lines.join('\n')}\n`);
  fs.renameSync(`${file}.tmp`, file);
  return row;
}

// ---- small helpers ----------------------------------------------------------------------------------------------------

function parse(text) {
  try { return JSON.parse(text); } catch { return null; }
}

function eachLine(stream, handle) {
  let rest = '';
  stream.setEncoding('utf8').on('data', (chunk) => {
    const lines = (rest + chunk).split('\n');
    rest = lines.pop();
    lines.forEach(handle);
  });
}

/** Windows keeps the files of a process that has just ended for a moment. What can't be removed stays in the scratch folder. */
function remove(dir) {
  try { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 }); } catch (e) { console.error(`not removed: ${e.message}`); }
}

// ---- main -------------------------------------------------------------------------------------------------------------

/** Every run, with the builds and models next to each other in time, so that a change of the service hits all alike. */
export function plan({ scenarios, models, n }) {
  const jobs = [];
  for (let rep = 1; rep <= n; rep++) for (const scenario of scenarios) for (const model of models) {
    for (const build of SCENARIOS[scenario].compared ? ['hook', 'main'] : ['hook']) {
      jobs.push({ key: `${scenario}-${build}-${model}-${rep}`, scenario, build, model, rep });
    }
  }
  return jobs;
}

const readRows = (logs) => fs.readdirSync(logs).filter((f) => f.endsWith('.jsonl'))
  .map((f) => measure(parseLog(fs.readFileSync(path.join(logs, f), 'utf8'))));

async function main() {
  const { values } = parseArgs({ options: {
    hook: { type: 'string' }, main: { type: 'string' }, out: { type: 'string' }, budget: { type: 'string' },
    n: { type: 'string', default: '10' }, parallel: { type: 'string', default: '4' }, claude: { type: 'string', default: 'claude' },
    models: { type: 'string', default: 'claude-haiku-5-5,claude-sonnet-5-6' },
    scenarios: { type: 'string', default: Object.keys(SCENARIOS).join(',') },
    check: { type: 'boolean', default: false }, report: { type: 'boolean', default: false },
  } });
  if (!values.out) throw new Error('--out is missing, see README.md');
  const out = path.resolve(values.out);
  const logs = path.join(out, 'logs');
  fs.mkdirSync(logs, { recursive: true });
  const writeReport = () => {
    const rows = readRows(logs);
    const text = report(rows);
    fs.writeFileSync(path.join(out, 'rows.json'), JSON.stringify(rows, null, 1));
    fs.writeFileSync(path.join(out, 'report.md'), text);
    console.log(text);
  };
  if (values.report) { writeReport(); return; }

  if (!values.hook || !values.main || !(values.check || Number(values.budget) > 0)) throw new Error('--hook, --main and --budget are needed, see README.md');
  const opts = { ...values, hook: path.resolve(values.hook), main: path.resolve(values.main) };
  opts.version = spawnSync(opts.claude, ['--version'], { encoding: 'utf8' }).stdout?.trim();
  if (!opts.version) throw new Error(`can't start ${opts.claude}: give --claude the path of the program (on Windows not the .cmd file)`);

  const scratch = path.join(out, 'scratch');
  const cwd = path.join(scratch, 'cwd'); // empty, and one for all runs: Claude Code keeps their sessions under its name
  remove(scratch);
  fs.mkdirSync(cwd, { recursive: true });
  const loads = filesThatWouldLoad(cwd);
  if (loads.length > 0) throw new Error(`put --out where Claude Code finds nothing to load; it would load ${loads.join(', ')}`);

  const engines = { hook: engineOf(opts.hook), main: engineOf(opts.main) };
  const stores = {};
  for (const name of Object.keys(STORES)) {
    stores[name] = await buildStore(name, path.join(scratch, 'stores', name), cwd, engines);
    console.log(`store ${name}: ${STORES[name].length} memories, ${stores[name].filter(Boolean).length} sent by the hook, nothing imported by either build`);
  }
  if (values.check) return;

  const jobs = plan({ scenarios: values.scenarios.split(','), models: values.models.split(','), n: Number(values.n) })
    .filter((job) => !fs.existsSync(path.join(logs, `${job.key}.jsonl`)));
  const budget = Number(values.budget);
  const costs = readRows(logs).map((row) => row.costUsd);
  const spent = () => costs.reduce((sum, usd) => sum + usd, 0);
  let running = 0;
  let stopped = null;
  const work = async () => {
    while (jobs.length > 0 && !stopped) {
      // The runs under way may each cost as much as the dearest so far.
      if (spent() + (running + 1) * Math.max(0.05, ...costs) > budget) { stopped = `the budget of ${budget} dollars is used up`; return; }
      const job = jobs.shift();
      running++;
      const row = await runOnce(job, { opts, stores, cwd, scratch, logs });
      running--;
      costs.push(row.costUsd);
      console.log(`${job.key}: ${row.outcome}${row.reason ? ` (${row.reason})` : ''}, ${(row.ms / 1000).toFixed(0)} s, $${row.costUsd.toFixed(4)}, total $${spent().toFixed(2)}`);
      if (row.stopAll) stopped = row.reason;
    }
  };
  await Promise.all(Array.from({ length: Number(values.parallel) }, work));
  writeReport();
  if (stopped) {
    console.error(`Stopped, ${jobs.length} runs left: ${stopped}. The same command goes on from here.`);
    process.exitCode = 1;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(fs.realpathSync(process.argv[1])).href) await main();

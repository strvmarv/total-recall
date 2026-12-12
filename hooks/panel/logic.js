// hooks/panel/logic.js — the pure logic of the panel mod: no imports, no I/O, no mod API.
// register.tsx draws with it and logic.test.js runs it under Node 20.

const AFTER_SUCCESS_MS = 60000;
const AFTER_FAILURE_MS = 10000;

const TOOL_PREFIXES = ['mcp__plugin_total-recall_total-recall__', 'mcp__total-recall__'];
const TOOL_COUNTERS = new Map([
  ['memory_search', 'searches'],
  ['kb_search', 'searches'],
  ['memory_store', 'stored'],
]);

const CHOICES = ['sidebar', 'line', 'off', 'status'];

const isObject = (value) => typeof value === 'object' && value !== null && !Array.isArray(value);
const isCount = (value) => Number.isInteger(value) && value >= 0;

// The pins of a status, or null unless both numbers are there.
const pinsOf = (pins) => (isObject(pins) && isCount(pins.count) && isCount(pins.tokens)
  ? { count: pins.count, tokens: pins.tokens }
  : null);

// The counts are the mod's own, so a missing object or key is a true 0.
const countsOf = (counts) => ({ ...counts, searches: counts?.searches ?? 0, stored: counts?.stored ?? 0 });

/**
 * The output of `panel status --json`, or null when it is not one JSON object. A part that is
 * missing or half-formed is null, never 0; names this version does not know are dropped.
 */
export function parseStatus(stdout) {
  let value;
  try {
    value = JSON.parse(stdout);
  } catch {
    return null;
  }
  if (!isObject(value)) return null;
  const { storage, pins } = value;
  return {
    storage: typeof storage === 'string' ? storage : null,
    pins: pinsOf(pins),
  };
}

/** Whether to ask the engine again; `last` is the previous attempt, or null before the first. */
export function isDue(last, now) {
  return last == null || now - last.at >= (last.isOk ? AFTER_SUCCESS_MS : AFTER_FAILURE_MS);
}

/** The counter a tool call belongs to, or null. */
export function counterOf(toolName) {
  const prefix = TOOL_PREFIXES.find((p) => toolName.startsWith(p));
  return prefix === undefined ? null : TOOL_COUNTERS.get(toolName.slice(prefix.length)) ?? null;
}

/** The counts after a tool call: one more when a counted tool was neither denied nor errored. */
export function countAfter(counts, toolName, ran) {
  const known = countsOf(counts);
  const counter = counterOf(toolName);
  if (counter === null || ran.deny !== undefined || ran.isError) return known;
  return { ...known, [counter]: known[counter] + 1 };
}

/** The command's word, or null for anything else. */
export function parseChoice(args) {
  const word = args.trim().toLowerCase();
  return CHOICES.includes(word) ? word : null;
}

// There is no sidebar yet, so `sidebar` draws the bar too.
export function isBarShown(choice) {
  return choice === 'sidebar' || choice === 'line';
}

function pinsText({ count, tokens }) {
  if (count === 0) return '0 pins';
  return `${count} ${count === 1 ? 'pin' : 'pins'} ~${tokens} tok`;
}

/** The bar's line, without its `Hide` button. */
export function barText({ engine, status, counts }) {
  const parts = ['● total-recall'];
  if (engine === 'missing') parts.push('engine not installed yet');
  if (engine === 'failed') parts.push('status unavailable');
  const pins = engine === 'ready' ? pinsOf(status?.pins) : null;
  if (pins) parts.push(pinsText(pins));
  const { searches, stored } = countsOf(counts);
  parts.push(`searches ${searches}`, `stored ${stored}`);
  return parts.join(' · ');
}

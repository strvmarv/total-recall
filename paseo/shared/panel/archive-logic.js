// Generated from hooks/panel/archive-logic.js by scripts/sync-paseo-logic.js. Do not edit.
// hooks/panel/archive-logic.js — the pure rules of the Sync view's transcript archive upkeep: no I/O, no
// mod API. What `transcripts backfill|embed --progress json` prints and what the panel says of a job.

import { jsonObject } from './logic.js';
import { plain } from './now-logic.js';

const REASON_MAX = 200;
const END_STATES = ['done', 'busy', 'interrupted', 'failed'];
const VERBS = { backfill: 'backfilling…', embed: 'embedding…' };
const BUTTONS = { backfill: 'Backfill', embed: 'Embed' };

const countOrNull = (value) => (Number.isInteger(value) && value >= 0 ? value : null);
const textOrNull = (value) => (typeof value === 'string' ? value : null);
const counts = (found, names) => Object.fromEntries(names.map((name) => [name, countOrNull(found[name])]));

/** The whole lines a new piece of output completes, and the text still waiting for its end. */
export function splitLines(buffer, piece) {
  const lines = `${buffer}${piece}`.split('\n');
  const rest = lines.pop();
  return { lines: lines.map((line) => line.replace(/\r$/, '')), rest };
}

/** One line of the command's output, or null when it is not a progress or end object. */
export function readProgressLine(line) {
  const found = jsonObject(line);
  if (found?.type === 'sessions') {
    return { type: 'sessions', host: textOrNull(found.host), ...counts(found, ['done', 'total']) };
  }
  if (found?.type === 'embed') return { type: 'embed', ...counts(found, ['embedded', 'total', 'remaining']) };
  if (found?.type !== 'end' || !END_STATES.includes(found.state)) return null;
  return {
    type: 'end',
    state: found.state,
    reason: textOrNull(found.reason),
    ...counts(found, ['failedFiles', 'embedded', 'remaining', 'couldNotEmbed']),
  };
}

/** The line of a running job. `progress` is its latest progress object, or null before the first. */
export function progressText(kind, progress) {
  const verb = VERBS[kind];
  if (progress?.type === 'sessions' && progress.done !== null && progress.total !== null) {
    return `${verb} ${progress.done}/${progress.total} sessions`;
  }
  if (progress?.type === 'embed' && progress.embedded !== null && progress.total !== null) {
    return `${verb} embedded ${progress.embedded} of ${progress.total}`;
  }
  return verb;
}

const headOf = (kind, state) => ({
  done: `${kind} finished`,
  busy: kind === 'backfill' ? 'backfill imported; an embed run is already active' : 'an embed run is already active',
  interrupted: `${kind} was interrupted; run it again`,
  failed: `${kind} failed`,
}[state]);

// The engine's words, as one line that cannot reorder the panel's, and no half of a surrogate pair.
const reasonOf = (reason) => plain(reason ?? '').slice(0, REASON_MAX).replace(/[\ud800-\udbff]$/, '');

/** How a job ended, in one line. `end` is its end object, or null when the process gave none. */
export function endingText(kind, end, exitCode) {
  if (end === null) return `${kind} did not finish; run it again`;
  const parts = [
    [end.failedFiles, end.failedFiles === 1 ? 'file failed' : 'files failed'],
    [end.embedded, 'embedded'],
    [end.remaining, 'wait for embedding'],
    [end.couldNotEmbed, 'could not be embedded'],
  ].filter(([count]) => count > 0).map(([count, words]) => `${count} ${words}`).join(', ');
  const reason = reasonOf(end.reason);
  return `${headOf(kind, end.state)}${parts === '' ? '' : `: ${parts}`}${reason === '' ? '' : ` (${reason})`}`;
}

export const cutOffText = (kind) => `the last ${kind} was cut off; press ${BUTTONS[kind]} to continue`;

/** `enabled` is what the read after the failure shows; undefined when it shows nothing. */
export const turnOffFailedText = (enabled) => (enabled === false
  ? 'off; the next engine start finishes turning it off'
  : 'did not fully turn off; press Turn off again');

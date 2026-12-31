// Generated from hooks/panel/sync-logic.js by scripts/sync-paseo-logic.js. Do not edit.
// hooks/panel/sync-logic.js — the pure rules of the panel's Sync view: no I/O, no mod API.
// What `panel sync --json` printed and what the view draws of it.

import { isObject, jsonObject, syncAgeText } from './logic.js';
import { BIDI, plain } from './now-logic.js';
import { progressText, turnOffFailedText } from './archive-logic.js';

export { BIDI, plain };

export const HINT = 'not on your PATH on a plugin install: ask Claude for the command';
const UNKNOWN = 'unknown';
const UNCOUNTED = {
  absent: 'nothing stored yet',
  upgrade: 'not counted: needs an upgrade',
  unreadable: 'not counted: could not be read',
};

const DESCRIPTION = 'share memories between machines through a private git repository you own';
const KEEP_PRIVATE = 'keep the repository private: it holds your memories in plain text';
const KEPT = 'memories and the repository are kept';
// The engine cuts an address it shows at this length.
const CUT_LENGTH = 500;
const DONE = { join: 'joined', start: 'started', leave: 'left git sync' };

const isText = (value) => typeof value === 'string';
const isCount = (value) => Number.isInteger(value) && value >= 0;
const textOrNull = (value) => (isText(value) ? plain(value) : null);
const countOrNull = (value) => (isCount(value) ? value : null);

// One git section, or null when it is half-formed: an unknown state, or one without what it says.
const gitOf = (git) => {
  if (!isObject(git)) return null;
  const { state } = git;
  const where = { remote: textOrNull(git.remote), branch: textOrNull(git.branch) };
  if (state === 'notSetUp') return { state };
  if (state === 'notJoined') return { state, ...where };
  if (state === 'broken') return { state, reason: textOrNull(git.reason) };
  if (state === 'unavailable') return isText(git.storage) ? { state, storage: plain(git.storage) } : null;
  const { lastSuccess, lastError } = git;
  const isReadable = (lastSuccess === null || Number.isFinite(lastSuccess)) && typeof lastError === 'boolean';
  if (state !== 'joined' || !isReadable) return null;
  return {
    state, ...where, lastSuccess, lastError, waiting: countOrNull(git.waiting), blocked: countOrNull(git.blocked),
  };
};

const countsOf = (counts) => (isObject(counts)
  ? Object.fromEntries(['sessions', 'chunks', 'waiting', 'failed'].map((name) => [name, countOrNull(counts[name])]))
  : null);

const embedderOf = (embedder) => (isObject(embedder) && typeof embedder.ready === 'boolean'
  ? { ready: embedder.ready, reason: textOrNull(embedder.reason) }
  : null);

// Null is an archive with no run yet; `undefined` is a run that cannot be read, of which nothing is said.
const lastRunOf = (run) => {
  if (run === null) return null;
  if (!Number.isFinite(run?.at)) return undefined;
  return { at: run.at, embedded: countOrNull(run.embedded), how: textOrNull(run.how) };
};

// The archive section, or null when it is half-formed: a supported one is counted or says why not.
const archiveOf = (archive) => {
  if (!isObject(archive)) return null;
  const { enabled, supported } = archive;
  if (typeof enabled !== 'boolean' || typeof supported !== 'boolean') return null;
  if (!supported) return { enabled, supported };
  const counts = countsOf(archive.counts);
  const uncounted = Object.hasOwn(UNCOUNTED, archive.uncounted) ? archive.uncounted : null;
  if (counts === null && uncounted === null) return null;
  return {
    enabled, supported, counts, uncounted, embedder: embedderOf(archive.embedder), lastRun: lastRunOf(archive.lastRun),
    running: typeof archive.running === 'boolean' ? archive.running : null,
  };
};

/**
 * What `panel sync --json` printed: `ready` with the two sections, a half-formed one null, or `failed`
 * when it is not one JSON object.
 */
export function readPanelSync(stdout) {
  const found = jsonObject(stdout);
  return found === null
    ? { state: 'failed' }
    : { state: 'ready', git: gitOf(found.git), archive: archiveOf(found.archive) };
}

const present = (lines) => lines.filter((line) => line !== null && line !== '');
const whereText = ({ remote, branch }) => present([remote, branch]).join(' · ');
const above = (count, words) => (count > 0 ? `${count} ${words}` : null);

const joinedLines = (git, isSyncing) => [
  git.lastError ? 'last try failed' : null,
  whereText(git),
  above(git.waiting, 'waiting for you'),
  above(git.blocked, 'held back'),
  isSyncing ? 'syncing…' : null,
];

const GIT_LINES = {
  joined: joinedLines,
  // The desktop has the field and its buttons in the place of the commands.
  notJoined: (git, isSyncing, isDesktop) => [
    'not joined on this machine', whereText(git),
    ...(isDesktop ? [DESCRIPTION] : ['total-recall sync join <address>', HINT]),
  ],
  notSetUp: (git, isSyncing, isDesktop) => (isDesktop ? [DESCRIPTION] : [
    DESCRIPTION,
    'total-recall sync join <address>',
    'for an empty repository:',
    'total-recall sync init --url <address>',
    HINT,
  ]),
  broken: (git) => ['sync cannot run here', git.reason],
  unavailable: (git) => [`git sync is not available with ${git.storage} storage`],
};

// The states with an address field, on the desktop, and those that can be left.
const WITH_FORM = ['notSetUp', 'notJoined'];
const WITH_LEAVE = ['joined', 'notJoined', 'broken'];

// What the field holds until something is typed: the known repository, unless what is shown of it is
// not the whole address.
const prefillOf = ({ remote }) => (
  isText(remote) && !remote.includes('***') && remote.length < CUT_LENGTH ? remote : '');

const gitSection = (git, { ending, isSyncing, isSettingUp, now, setup, isDesktop, leaveConfirm, typed }) => {
  const isJoined = git?.state === 'joined';
  const running = setup?.running ?? null;
  // One setup command or sync at a time: while one is out there is nothing to press.
  const isIdle = !isSyncing && !isSettingUp && running === null;
  const leave = isIdle && WITH_LEAVE.includes(git?.state) ? (leaveConfirm ? 'confirm' : 'leave') : null;
  let note = null;
  if (isJoined) note = git.lastSuccess === null ? 'not synced yet' : `synced ${syncAgeText(git.lastSuccess, now)}`;
  const lines = git === null ? [UNKNOWN] : GIT_LINES[git.state](git, isSyncing, isDesktop);
  const hasForm = isDesktop && isIdle && WITH_FORM.includes(git?.state);
  return {
    key: 'git',
    title: 'GIT SYNC',
    note,
    lines: present([
      ...lines,
      ...(setup?.lines ?? []),
      running === null ? null : `${running}…`,
      ending === null || ending === undefined ? null : plain(ending),
      leave === 'confirm' ? KEPT : null,
    ]),
    buttons: [
      isJoined && isIdle ? { key: 'sync-now', label: 'Sync now' } : null,
      hasForm ? { key: 'sync-join', label: 'Join' } : null,
      hasForm ? { key: 'sync-start', label: 'Start new (empty repository)' } : null,
      leave === 'leave' ? { key: 'sync-leave', label: 'Leave' } : null,
      leave === 'confirm' ? { key: 'sync-leave-confirm', label: 'Confirm leave' } : null,
    ].filter((button) => button !== null),
    form: hasForm ? { value: typed ?? prefillOf(git) } : null,
  };
};

const sizeText = ({ sessions, chunks }) => present([
  sessions === null ? null : `${sessions} sessions`,
  chunks === null ? null : `${chunks} chunks`,
]).join(', ');

const lastRunText = (run, now) => {
  if (run === undefined) return null;
  if (run === null) return 'no embed run yet';
  const what = present([run.embedded === null ? null : `${run.embedded} embedded`, run.how]).join(', ');
  return present([`last embed ${syncAgeText(run.at, now)} ago`, what]).join(': ');
};

const offLines = ({ counts, uncounted }) => [
  'stores your prompts and the replies, on this machine only, never synced',
  counts !== null && (counts.sessions > 0 || counts.chunks > 0) ? sizeText(counts) : null,
  counts === null ? UNCOUNTED[uncounted] : null,
  'run in a terminal:',
  'total-recall transcripts enable',
  HINT,
];

const onLines = ({ counts, uncounted, embedder, lastRun }, now) => {
  if (counts === null) return [UNCOUNTED[uncounted]];
  let words = null;
  if (embedder !== null) {
    words = embedder.ready ? 'embedder ready' : present(['words only', embedder.reason]).join(': ');
  }
  return [
    sizeText(counts),
    above(counts.waiting, 'waiting for embedding'),
    above(counts.failed, 'could not be embedded'),
    words,
    lastRunText(lastRun, now),
  ];
};

const TERMINAL_LINES = [
  'run in a terminal:',
  'total-recall transcripts prune --older-than 90d',
  'total-recall transcripts forget --session <host>:<id> (or --project <key>, or --all)',
  'total-recall transcripts embed --rebuild',
  HINT,
];

const NO_RUN = { job: null, ending: null, isConfirmingOff: false, isOffFailed: false };

// The buttons of an archive that is on. A job takes its own two away; Turn off does not stop it.
const archiveButtons = ({ counts, uncounted, running }, { job, isConfirmingOff }) => {
  // With nothing stored, or nothing that can be read, there is only the archive to turn off.
  const canRun = job === null && (counts !== null || uncounted === 'upgrade');
  return [
    canRun ? { key: 'archive-backfill', label: 'Backfill' } : null,
    canRun && running !== true ? { key: 'archive-embed', label: 'Embed' } : null,
    { key: 'archive-off', label: isConfirmingOff ? 'Turn off (press again)' : 'Turn off' },
  ].filter((button) => button !== null);
};

const transcriptsSection = (archive, run, now) => {
  const { job, ending, isConfirmingOff, isOffFailed } = run;
  const isSupported = archive !== null && archive.supported;
  const isOn = isSupported && archive.enabled;
  let note = null;
  let lines = [UNKNOWN];
  if (archive !== null && !archive.supported) lines = ['not available with postgres storage'];
  if (isSupported) {
    note = archive.enabled ? 'on' : 'off';
    lines = archive.enabled ? onLines(archive, now) : offLines(archive);
    if (isOn && job === null && archive.running === true) lines.push('embedding is already running');
    if (job !== null) lines.push(progressText(job.kind, job.progress));
    if (isOn && job !== null) lines.push('Turn off does not stop it: the running job will finish');
    if (ending !== null) lines.push(plain(ending));
    if (isOn && isConfirmingOff) lines.push('what is stored is kept; press Turn off again');
  }
  // Chosen here, so it follows whichever read lands after the failure.
  if (isOffFailed) lines.push(turnOffFailedText(archive?.enabled));
  if (isOn) lines.push(...TERMINAL_LINES);
  const buttons = isOn ? archiveButtons(archive, run) : [];
  return { key: 'transcripts', title: 'TRANSCRIPTS', note, lines: present(lines), buttons };
};

const NOTICES = { unavailable: 'not available here', failed: 'could not read the sync state' };

/**
 * What the Sync view draws at `now`. `read` is null before the first read ends; `ending` is how the panel's
 * last sync ended, or null; `isSyncing` while one of its runs is out, `isSettingUp` while a setup run is,
 * also one a reset has taken from view. `setup` is the setup run out
 * (`running`) and what the last one said (`lines`), or null; `leaveConfirm` while Leave waits for its
 * second press; `typed` what was typed into the address field, or null. `archiveRun` is the panel's archive
 * upkeep: `job` ({ kind, progress }) while one runs, how the last `ending` reads and the Turn off flags.
 */
export function syncViewModel({
  read, ending, isSyncing, isSettingUp = false, now, setup = null, isDesktop = false, leaveConfirm = false, typed = null,
  archiveRun = NO_RUN,
}) {
  const notice = read === null ? 'reading…' : NOTICES[read.state] ?? null;
  if (notice !== null) return { notice, sections: [] };
  return {
    notice,
    sections: [
      gitSection(read.git, { ending, isSyncing, isSettingUp, now, setup, isDesktop, leaveConfirm, typed }),
      transcriptsSection(read.archive, archiveRun, now),
    ],
  };
}

/** The `sync` command that joins (`join`) or starts (`start`) with the address, or null for a blank one. */
export function setupArgv(kind, address) {
  const trimmed = address.trim();
  if (trimmed === '') return null;
  // The panel runs `sync now` itself after a join or start, so the command leaves out its first sync.
  const command = kind === 'start' ? ['sync', 'init', '--url', trimmed] : ['sync', 'join', trimmed];
  return [...command, '--no-sync'];
}

const linesOf = (text) => (text ?? '').split(/\r?\n/);

/**
 * How a setup run (`join`, `start` or `leave`) ended: whether it did what was asked, and the lines to
 * show. `result` is what the engine wrote, or null where the run did not finish.
 */
export function setupEnding(kind, result) {
  if (result === null) return { ok: false, lines: ['did not finish'] };
  const { exitCode, stdout, stderr } = result;
  const notes = [...linesOf(stdout), ...linesOf(stderr)].filter((line) => line.startsWith('note:'));
  const ok = exitCode === 0;
  let head;
  if (ok) {
    head = [DONE[kind], ...(kind === 'leave' ? [] : [KEEP_PRIVATE])];
  } else if (exitCode === 2) {
    // A usage error: its lines name the command, which the person did not type.
    head = ['that is not a repository address'];
  } else {
    const refusal = linesOf(stderr).find((line) => line.startsWith('refused: '));
    head = [refusal === undefined ? 'it failed' : refusal.slice('refused: '.length)];
  }
  return { ok, lines: [...head, ...notes].map(plain) };
}

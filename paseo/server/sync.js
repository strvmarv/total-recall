// The Sync tab: what is drawn of git sync, from the engine's read-only `panel` commands and the Claude Code
// panel's pure rules, and the `sync` commands it runs. The app side only draws what this gives it and sends
// presses back. A `sync` command upgrades the database when it opens it, so each follows the read-only check.

import { syncEndText } from '../shared/panel/logic.js';
import { answerArgv, needsConfirm, readReviewItem, readReviewList, refusalOf, reviewViewModel, rowKey } from '../shared/panel/review-logic.js';
import { HINT, readPanelSync, syncViewModel } from '../shared/panel/sync-logic.js';
import { storeOf } from './run-panel.js';
import { folderOf } from './store.js';

const SYNC_LIMIT = 600_000;
const ANSWER_LIMIT = 60_000;
const UNSURE = 'the answer may not have happened';
// What each kind of waiting item can be answered with.
const ANSWERS = {
  'new-pin': /^(approve|decline)$/,
  'pin-edit': /^(approve|decline)$/,
  conflict: /^(keep|swap:\d+)$/,
  'held-delete': /^(accept|restore)$/,
  'held-back': /^unblock$/,
};

// The panel's hint names Claude, and the person here may use another agent.
// Its commands also lack `total-recall`, and `sync` alone is a program of the system's.
const worded = (lines) => lines.map((line) => {
  if (line === HINT) return 'run it in a terminal';
  return lines.includes(HINT) && line.startsWith('sync ') ? `total-recall ${line}` : line;
});

/**
 * @param {{
 *   find: (options: { installDir: string }) => any,
 *   run: (options: { binary: string, args: string[], env: Record<string, string | undefined> }) => Promise<any>,
 *   exec: (options: { binary: string, args: string[], env: Record<string, string | undefined>, timeoutMs: number }) => Promise<{ exitCode: number | null, stderr: string }>,
 *   check: () => Promise<{ state: string, reason?: string }>,
 *   settings: () => Promise<{ installDir: string, dataDir: string }>,
 *   now: () => number, home: string | undefined, env: Record<string, string | undefined>,
 *   log: (line: string) => void,
 *   onChanged: () => void,
 * }} options
 */
export function createSync({ find, run, exec, check, settings, now, home, env, log, onChanged }) {
  let isRunning = false;
  let ending = null;
  let isAnswering = false;

  const target = async () => {
    const { installDir, dataDir } = await settings();
    const engine = find({ installDir: folderOf(installDir, home) });
    if (engine.state !== 'ready') return { state: 'missing' };
    const store = storeOf({ dataDir: folderOf(dataDir, home), env, home });
    return store.path ? { state: 'ready', binary: engine.binary, env: store.env } : { state: 'noFolder' };
  };

  // `args` without `--json`. Gives `ok` with the JSON the command printed, or why not.
  const read = async (args) => {
    const at = await target();
    if (at.state !== 'ready') return at;
    const answer = await run({ binary: at.binary, args: [...args, '--json'], env: at.env });
    if (answer.state === 'ok') return { state: 'ok', stdout: JSON.stringify(answer.value) };
    // the command and the reason alone: an argument may be a memory's id
    if (answer.state === 'failed') log(`panel ${args[1]} failed: ${answer.reason}`);
    return { state: answer.state };
  };

  // Where to run a command that writes, or why none may run.
  const writable = async () => {
    const checked = await check();
    if (checked.state !== 'ready') return { state: 'off', reason: checked.reason ?? 'failed' };
    const at = await target();
    return at.state === 'ready' ? at : { state: 'off', reason: at.state };
  };

  return {
    /** @returns {Promise<any>} the output of sync.now, which Paseo checks */
    async syncNow() {
      if (isRunning) return { state: 'running' };
      // before the first await: two presses start one run
      isRunning = true;
      ending = null;
      let isStarted = false;
      try {
        const at = await writable();
        if (at.state === 'off') return at;
        isStarted = true;
        // not awaited: a sync may outlast the app's wait for a call
        void exec({ binary: at.binary, args: ['sync', 'now'], env: at.env, timeoutMs: SYNC_LIMIT }).then((result) => {
          ending = syncEndText(result.exitCode === null ? null : result);
          isRunning = false;
          onChanged();
        });
        return { state: 'started' };
      } finally {
        if (!isStarted) isRunning = false;
      }
    },

    /**
     * @param {{ kind: string, id: string, action: string, hash: string | null }} input `hash` of what was shown
     * @returns {Promise<any>} the output of sync.answer, which Paseo checks
     */
    async answer({ kind, id, action, hash }) {
      const refused = (message) => ({ state: 'refused', message });
      if (id.startsWith('-')) return refused('cannot be answered: its id starts with -');
      if (!ANSWERS[kind]?.test(action)) return refused('that answer does not fit this item');
      if (isAnswering) return refused('another answer is running');
      isAnswering = true;
      try {
        const at = await writable();
        if (at.state === 'off') return at;
        const args = answerArgv(action, { id, hash });
        const ran = await exec({ binary: at.binary, args, env: at.env, timeoutMs: ANSWER_LIMIT });
        onChanged();
        if (ran.exitCode === 0) return { state: 'done' };
        if (ran.exitCode === null) log(`sync ${args[1]} did not end`);
        return refused(refusalOf(ran.stderr) ?? UNSURE);
      } finally {
        isAnswering = false;
      }
    },

    /** @returns {Promise<any>} the output of sync.view, which Paseo checks */
    async view() {
      const answer = await read(['panel', 'sync']);
      if (answer.state !== 'ok') return { state: answer.state };
      const found = readPanelSync(answer.stdout);
      // unreadable for a moment, as a locked database is: the app keeps what it showed
      if (found.state !== 'ready' || found.git === null) return { state: 'failed' };
      const [git] = syncViewModel({ read: found, ending: null, isSyncing: isRunning, now: now(), isDesktop: false }).sections;
      const isJoined = found.git.state === 'joined';
      return {
        state: 'ready',
        isJoined,
        note: git.note,
        lines: worded(git.lines),
        canSync: git.buttons.some((button) => button.key === 'sync-now'),
        isRunning,
        ending,
        waiting: isJoined ? found.git.waiting : null,
        blocked: isJoined ? found.git.blocked : null,
      };
    },

    /**
     * @param {{ waiting: number, held: number }} pages
     * @returns {Promise<any>} the output of sync.list, which Paseo checks
     */
    async list(pages) {
      const answer = await read(['panel', 'review']);
      if (answer.state !== 'ok') return { state: answer.state };
      const list = readReviewList(answer.stdout);
      if (list.state !== 'ready') return { state: 'failed' };
      const { sections } = reviewViewModel({ isJoined: true, list, open: null, pages });
      return {
        state: 'ready',
        sections: sections.map(({ key, title, rows, range, hasBack, hasMore }) => ({
          key, title, range, hasBack, hasMore,
          rows: rows.map((row) => {
            const colon = row.key.indexOf(':');
            return {
              key: row.key, kind: row.key.slice(0, colon), id: row.key.slice(colon + 1),
              label: row.label, preview: row.preview,
            };
          }),
        })),
      };
    },

    /**
     * @param {{ kind: string, id: string }} row
     * @returns {Promise<any>} the output of sync.item, which Paseo checks
     */
    async item({ kind, id }) {
      const answer = await read(['panel', 'review', 'show', id]);
      if (answer.state !== 'ok') return { state: answer.state };
      const item = readReviewItem(answer.stdout);
      if (item.state !== 'ready') return { state: 'failed' };
      const list = { state: 'ready', items: [{ kind, id }] };
      const key = rowKey({ kind, id });
      const detail = (confirming) => reviewViewModel({
        isJoined: true,
        list,
        open: { key, item, confirming, isWorking: false, isOtherOut: false, notice: null },
        pages: { waiting: 0, held: 0 },
      }).sections[0].rows[0].detail;
      const { lines, buttons } = detail(null);
      const hash = (kind === 'held-back' ? item.heldBack?.hash : item.reviews.find((one) => one.kind === kind)?.hash) ?? null;
      return {
        state: 'ready',
        lines: worded(lines),
        hash,
        buttons: buttons.map((button) => {
          if (!needsConfirm(button.key, kind)) return { ...button, confirm: null };
          const asked = detail(button.key);
          return { ...button, confirm: { label: asked.buttons[0].label, warning: asked.warning } };
        }),
      };
    },
  };
}

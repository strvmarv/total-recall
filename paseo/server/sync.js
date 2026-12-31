// The Sync tab: what is drawn of git sync, from the engine's read-only `panel` commands and the Claude Code
// panel's pure rules. The app side only draws what this gives it.

import { needsConfirm, readReviewItem, readReviewList, reviewViewModel, rowKey } from '../shared/panel/review-logic.js';
import { HINT, readPanelSync, syncViewModel } from '../shared/panel/sync-logic.js';
import { storeOf } from './run-panel.js';
import { folderOf } from './store.js';

// The panel's hint names Claude, and the person here may use another agent.
const worded = (lines) => lines.map((line) => (line === HINT ? 'run it in a terminal' : line));

/**
 * @param {{
 *   find: (options: { installDir: string }) => any,
 *   run: (options: { binary: string, args: string[], env: Record<string, string | undefined> }) => Promise<any>,
 *   settings: () => Promise<{ installDir: string, dataDir: string }>,
 *   now: () => number, home: string | undefined, env: Record<string, string | undefined>,
 *   log: (line: string) => void,
 * }} options
 */
export function createSync({ find, run, settings, now, home, env, log }) {
  let isRunning = false;
  let ending = null;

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

  return {
    /** @returns {Promise<any>} the output of sync.view, which Paseo checks */
    async view() {
      const answer = await read(['panel', 'sync']);
      if (answer.state !== 'ok') return { state: answer.state };
      const found = readPanelSync(answer.stdout);
      if (found.state !== 'ready') return { state: 'failed' };
      const [git] = syncViewModel({ read: found, ending: null, isSyncing: isRunning, now: now(), isDesktop: false }).sections;
      const isJoined = found.git?.state === 'joined';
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

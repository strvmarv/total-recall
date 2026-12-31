// The hand-over from a card to Paseo's New workspace screen: what was chosen, who has taken which part of it, and
// writing the prompt until it stays. A choice is short-lived, so that it cannot turn up in a later, unrelated one.

/** @typedef {{ prompt: string, project: { id: string } | null, branch: string | null }} Choice */

export function createStarter({ now, ttlMs = 60_000 }) {
  /** @type {(Choice & { at: number, toOpen: boolean, promptLeft: boolean, baseLeft: boolean }) | null} */
  let held = null;
  /** @type {'opening' | 'failed' | null} */
  let status = null;
  const listeners = new Set();

  const live = () => (held && now() - held.at <= ttlMs ? held : null);
  // while the screen is being opened, one still mounted for another project must not take anything
  const ready = () => (status === 'opening' ? null : live());
  const become = (next) => {
    status = next;
    for (const listener of [...listeners]) listener();
  };

  return {
    /** @param {Choice} choice */
    choose(choice) {
      held = { ...choice, at: now(), toOpen: choice.project !== null, promptLeft: true, baseLeft: choice.branch !== null };
      become(choice.project ? 'opening' : 'failed');
    },
    claimOpen() {
      const choice = live();
      if (!choice?.toOpen) return null;
      choice.toOpen = false;
      return choice.project;
    },
    opened: () => become(null),
    failed: () => become('failed'),
    status: () => (live() ? status : null),
    claimPrompt() {
      const choice = ready();
      if (!choice?.promptLeft) return null;
      choice.promptLeft = false;
      // the person opened it themselves
      if (status === 'failed') become(null);
      return choice.prompt;
    },
    /** For a prompt that was claimed and never written. */
    releasePrompt(prompt) {
      const choice = live();
      if (choice?.prompt === prompt) choice.promptLeft = true;
    },
    claimBase(projectId) {
      const choice = ready();
      if (!choice?.baseLeft || choice.project?.id !== projectId) return null;
      choice.baseLeft = false;
      return choice.branch;
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
  };
}

/**
 * Puts `prompt` into a message box, after what is there. A write made as the screen appears can be lost, so it waits,
 * looks, and writes again. Resolves to whether the text is there.
 * @param {{ read: () => string, write: (text: string) => void, sleep: (ms: number) => Promise<void>,
 *   isGone: () => boolean, prompt: string, delayMs?: number, attempts?: number }} options
 */
export async function fillPrompt({ read, write, sleep, isGone, prompt, delayMs = 500, attempts = 3 }) {
  const isThere = () => `\n${read()}\n`.includes(`\n${prompt}\n`);
  await sleep(delayMs);
  for (let i = 0; i < attempts; i++) {
    if (isGone()) return false;
    if (isThere()) return true;
    const kept = read();
    write(kept ? `${kept}\n${prompt}` : prompt);
    await sleep(delayMs);
  }
  return !isGone() && isThere();
}

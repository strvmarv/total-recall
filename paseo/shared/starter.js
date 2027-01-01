// The hand-over from a card to Paseo's New workspace screen: what was chosen, who has taken which part of it, and
// writing the prompt until it stays. A choice is short-lived, so that it cannot turn up in a later, unrelated one.

/** @typedef {{ prompt: string, project: { id: string } | null, branch: string | null }} Choice */

/**
 * The state alone, apart from the code that works on it: the hosts of one app share it, so that a card of one host is
 * opened by another's sidebar view, which is the one Paseo shows.
 */
export function newShared() {
  return {
    /** @type {(Choice & { at: number, toOpen: boolean, promptLeft: boolean, baseLeft: boolean }) | null} */
    held: null,
    /** @type {'opening' | 'failed' | null} */
    status: null,
    listeners: new Set(),
  };
}

export function createStarter({ now, ttlMs = 60_000, shared = newShared() }) {
  const live = () => (shared.held && now() - shared.held.at <= ttlMs ? shared.held : null);
  // while the screen is being opened, one still mounted for another project must not take anything
  const ready = () => (shared.status === 'opening' ? null : live());
  const become = (next) => {
    shared.status = next;
    for (const listener of [...shared.listeners]) listener();
  };

  return {
    /** @param {Choice} choice */
    choose(choice) {
      shared.held = { ...choice, at: now(), toOpen: choice.project !== null, promptLeft: true, baseLeft: choice.branch !== null };
      become(choice.project ? 'opening' : 'failed');
      return shared.held;
    },
    /** Whether no later choice has replaced what `choose` returned. */
    isLatest: (held) => shared.held === held,
    claimOpen() {
      const choice = live();
      if (!choice?.toOpen) return null;
      choice.toOpen = false;
      return choice.project;
    },
    opened: () => become(null),
    failed: () => become('failed'),
    status: () => (live() ? shared.status : null),
    claimPrompt() {
      const choice = ready();
      if (!choice?.promptLeft) return null;
      choice.promptLeft = false;
      // the person opened it themselves
      if (shared.status === 'failed') become(null);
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
      shared.listeners.add(listener);
      return () => void shared.listeners.delete(listener);
    },
  };
}

/**
 * A press on a card. The sidebar view is selected before the choice is made: Paseo changes the sidebar in order, so a
 * relay already on show queues its switch back behind the selection, not ahead of it.
 * @param {{ starter: ReturnType<typeof createStarter>, choice: Choice, select: () => Promise<void>, back: () => void,
 *   later: (act: () => void, ms: number) => void, openWithin?: number }} options
 */
export function begin({ starter, choice, select, back, later, openWithin = 3000 }) {
  if (!choice.project) return starter.choose(choice);
  void select().catch(() => starter.failed());
  const held = starter.choose(choice);
  later(() => {
    if (!starter.isLatest(held) || starter.status() !== 'opening') return;
    starter.failed();
    back();
  }, openWithin);
}

/**
 * What the sidebar view does while it is on show. It never stays: with nothing to open it switches back at once.
 * @param {{ starter: ReturnType<typeof createStarter>, openProject: (project: { id: string }) => void, back: () => void }} options
 * @returns {() => void} ends it
 */
export function relay({ starter, openProject, back }) {
  const open = () => {
    const project = starter.claimOpen();
    if (!project) return false;
    try {
      openProject(project);
      starter.opened();
    } catch {
      starter.failed();
    }
    back();
    return true;
  };
  if (!open()) back();
  // it may still be on show at the next press
  return starter.subscribe(open);
}

/**
 * Puts `prompt` into a message box, after what is there. A write made as the screen appears can be lost, so it waits,
 * looks, and writes again. Resolves to whether the text is there.
 * @param {{ read: () => string, write: (text: string) => void, sleep: (ms: number) => Promise<void>,
 *   isGone: () => boolean, prompt: string, delayMs?: number, attempts?: number }} options
 */
export async function fillPrompt({ read, write, sleep, isGone, prompt, delayMs = 500, attempts = 3 }) {
  // Before a write, only as whole lines: a longer link holds a shorter one. After one, anywhere: the person may be
  // typing beside it.
  let hasWritten = false;
  const isThere = () => (hasWritten ? read().includes(prompt) : `\n${read()}\n`.includes(`\n${prompt}\n`));
  await sleep(delayMs);
  for (let i = 0; i < attempts; i++) {
    if (isGone()) return false;
    if (isThere()) return true;
    const kept = read();
    write(kept ? `${kept}\n${prompt}` : prompt);
    hasWritten = true;
    await sleep(delayMs);
  }
  return !isGone() && isThere();
}

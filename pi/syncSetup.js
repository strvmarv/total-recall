// pi/syncSetup.js — the /sync-setup slash command for the pi extension.
//
// Like /develop (see develop.js): the skill is not a pi manifest skill, so the extension registers
// the command itself. It implements no behaviour: it sends the model a message that names
// skills/sync-setup/SKILL.md and carries the arguments verbatim at the end.

/** The user message the command sends. Blank arguments add nothing. */
export function syncSetupText(args, skillPath) {
  const raw = String(args ?? '');
  const head = `Run the sync-setup skill: read ${skillPath} and follow it.`;
  if (raw.trim() === '') return head;
  // The argument text is the last thing in the message, so nothing inside it can end it early.
  return `${head}\nThe argument text is everything after this line, to the end of the message, verbatim:\n${raw}`;
}

/**
 * Register `/sync-setup`. `deps.hookable(ctx)` is the rule of `/develop`: when it is false the
 * command only shows a notice.
 */
export function registerSyncSetup(pi, { hookable, skillPath }) {
  try {
    pi.registerCommand('sync-setup', {
      description: 'sync-setup: set up, join, check or turn off git sync of memories between machines',
      async handler(args, ctx) {
        if (!hookable(ctx)) {
          ctx.ui.notify('sync-setup is not active in this session', 'warning');
          return;
        }
        pi.sendUserMessage(syncSetupText(args, skillPath), ctx.isIdle() ? undefined : { deliverAs: 'followUp' });
      },
    });
  } catch {
    // The command is a convenience.
  }
}

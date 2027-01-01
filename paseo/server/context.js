// An agent's context use, as Paseo's own handle gives it.

/** @returns {() => Promise<{ used: number, max: number } | null>} null when either figure is not known */
export function contextReader(agent) {
  return async () => {
    await agent.refresh();
    const { contextWindowUsedTokens: used, contextWindowMaxTokens: max } = agent.lastUsage ?? {};
    return typeof used === 'number' && typeof max === 'number' ? { used, max } : null;
  };
}

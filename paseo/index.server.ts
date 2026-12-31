import type { PluginServerContext } from "@getpaseo/plugin/server";
import { homedir } from "node:os";
import { findEngine } from "./server/engine.js";
import { homeOf, runPanel } from "./server/run-panel.js";
import { watchSession } from "./server/session-watch.js";
import { createStore } from "./server/store.js";
import { createWork, runCommand } from "./server/work.js";
import { memoryGet, memoryPins, sessionWatch, storeStatus, workLists } from "./shared/contracts";
import { storeSettings } from "./shared/settings";

export default function contribute(server: PluginServerContext) {
  const settings = server.registerSettings(storeSettings);
  const home = homeOf(homedir);
  const { env, platform, arch } = process;
  const store = createStore({
    find: ({ installDir }) => findEngine({ installDir, env, platform, arch, home }),
    run: runPanel,
    settings: async () => {
      const read = await settings.read();
      return read.status === "ready" ? read.values : { installDir: "", dataDir: "" };
    },
    now: Date.now,
    home,
    env,
    log: (line) => console.error(line),
  });

  const work = createWork({ run: runCommand({ home, env }) });

  // None of these names a permission, so only the host's owner may call them.
  server.handle(storeStatus, ({ projectDir }) => store.status(projectDir));
  server.handle(memoryPins, () => store.pins());
  server.handle(memoryGet, ({ id }) => store.entry(id));
  server.handle(workLists, async ({ projectDir, mine }) => {
    const read = await settings.read();
    const on = read.status === "ready" ? read.values : { issues: true, pullRequests: true };
    return work.lists({ projectDir, mine, issues: on.issues, pulls: on.pullRequests });
  });
  server.handle(sessionWatch, ({ agentId }, { paseo, push, signal }) => {
    const agent = paseo.agents.ref(agentId);
    return watchSession({
      timeline: agent.timeline,
      readContext: async () => {
        await agent.refresh();
        const { contextWindowUsedTokens: used, contextWindowMaxTokens: max } = agent.lastUsage ?? {};
        return typeof used === "number" && typeof max === "number" ? { used, max } : null;
      },
      // a push that is refused means the subscriber has gone, which `signal` tells as well
      push: (event) => void push(event).catch(() => {}),
      signal,
    });
  });
  return () => {};
}

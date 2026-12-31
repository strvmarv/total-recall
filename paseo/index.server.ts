import type { PluginServerContext } from "@getpaseo/plugin/server";
import { homedir } from "node:os";
import { createActions } from "./server/actions.js";
import { contextReader } from "./server/context.js";
import { findEngine } from "./server/engine.js";
import { homeOf, runEngine, runPanel } from "./server/run-panel.js";
import { watchSession } from "./server/session-watch.js";
import { createStore } from "./server/store.js";
import { createSync } from "./server/sync.js";
import { createWork, runCommand } from "./server/work.js";
import { memoryChange, memoryCheck, memoryDuplicates, memoryGet, memoryPins, memorySearch, sessionWatch, storeStatus, syncAnswer, syncItem, syncList, syncNow, syncView, workLists } from "./shared/contracts";
import { storeSettings } from "./shared/settings";

export default function contribute(server: PluginServerContext) {
  const settings = server.registerSettings(storeSettings);
  const home = homeOf(homedir);
  const { env, platform, arch } = process;
  const engine = {
    find: ({ installDir }: { installDir: string }) => findEngine({ installDir, env, platform, arch, home }),
    run: runPanel,
    settings: async () => {
      const read = await settings.read();
      return read.status === "ready" ? read.values : { installDir: "", dataDir: "" };
    },
    now: Date.now,
    home,
    env,
    log: (line: string) => console.error(line),
  };
  const store = createStore(engine);
  const actions = createActions(engine);
  const sync = createSync({ ...engine, exec: runEngine, check: actions.check, onChanged: store.forget });

  const work = createWork({ run: runCommand({ home, env }) });

  // None of these names a permission, so only the host's owner may call them.
  server.handle(storeStatus, ({ projectDir }) => store.status(projectDir));
  server.handle(memoryPins, () => store.pins());
  server.handle(memoryGet, ({ id }) => store.entry(id));
  server.handle(memoryCheck, () => actions.check());
  server.handle(memorySearch, (input) => actions.search(input));
  server.handle(memoryChange, (input) => actions.change(input));
  server.handle(memoryDuplicates, () => actions.duplicates());
  server.handle(syncView, () => sync.view());
  server.handle(syncList, (input) => sync.list(input));
  server.handle(syncItem, (input) => sync.item(input));
  server.handle(syncNow, () => sync.syncNow());
  server.handle(syncAnswer, (input) => sync.answer(input));
  server.handle(workLists, async ({ projectDir, mine }) => {
    const read = await settings.read();
    const on = read.status === "ready" ? read.values : { issues: true, pullRequests: true };
    return work.lists({ projectDir, mine, issues: on.issues, pulls: on.pullRequests });
  });
  server.handle(sessionWatch, ({ agentId, context }, { paseo, push, signal }) => {
    const agent = paseo.agents.ref(agentId);
    return watchSession({
      timeline: agent.timeline,
      readContext: context === false ? undefined : contextReader(agent),
      // a push that is refused means the subscriber has gone, which `signal` tells as well
      push: (event) => void push(event).catch(() => {}),
      signal,
    });
  });
  return () => {};
}

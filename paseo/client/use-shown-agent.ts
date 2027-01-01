import { useAgent, useAgents, useWorkspaceLayout } from "@getpaseo/plugin/client";
import { useMemo } from "react";
import { agentToShow } from "../shared/view.js";

export type ShownAgent = { id: string; title: string | null; cwd: string };

/** The agent the panel follows. `lastAgentId` is the one it showed before, kept while a file or terminal has focus. */
export function useShownAgent(workspaceId: string, lastAgentId: string | null): ShownAgent | null {
  const focusedAgentId = useWorkspaceLayout(workspaceId, ({ tabs, focusedTabId }) => {
    const focused = tabs.find((one) => one.id === focusedTabId);
    const agentId = focused?.panelId === "paseo/agent" ? focused.params.agentId : null;
    return typeof agentId === "string" ? agentId : null;
  });
  const query = useMemo(
    () => ({
      where: (one: { workspaceId: string; background: boolean }) => one.workspaceId === workspaceId && !one.background,
      orderBy: ["lastActivityAt", "desc"] as const,
    }),
    [workspaceId],
  );
  const agentIds = useAgents(query).map((one) => one.id);
  const id = agentToShow({ focusedAgentId, lastAgentId, agentIds });
  return useAgent(id ?? "", ({ id, title, cwd }) => ({ id, title, cwd }));
}

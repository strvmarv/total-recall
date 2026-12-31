import { type PluginComposerPillItemProps, useSubscription } from "@getpaseo/plugin/client";
import { ComposerPill } from "@getpaseo/plugin/client/ui";
import { useState } from "react";
import { type Session, sessionWatch } from "../shared/contracts";
import { pillLabel } from "../shared/view.js";

/** Above an agent's composer: its tasks, and the way into the panel. Context is left out, as Paseo shows it. */
export function createPill(open: (workspaceId: string) => void) {
  return function TotalRecallPill({ workspaceId, agentId }: PluginComposerPillItemProps) {
    const [session, setSession] = useState<Session | null>(null);
    useSubscription(sessionWatch, { agentId }, (event) => setSession(event.type === "session" ? event.session : null));
    return (
      <ComposerPill
        icon="Brain"
        label={pillLabel(session?.tasks)}
        title="Open total-recall"
        onPress={() => open(workspaceId)}
      />
    );
  };
}

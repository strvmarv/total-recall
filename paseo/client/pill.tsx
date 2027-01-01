import { type PluginComposerPillItemProps, useSubscription } from "@getpaseo/plugin/client";
import { ComposerPill } from "@getpaseo/plugin/client/ui";
import { useState } from "react";
import { type Session, sessionWatch } from "../shared/contracts";
import { pillOf } from "../shared/view.js";

/** Above an agent's composer: its tasks, and the way into the panel. Context is left out, as Paseo shows it. */
export function createPill(open: (workspaceId: string) => void) {
  return function TotalRecallPill({ workspaceId, agentId }: PluginComposerPillItemProps) {
    const [session, setSession] = useState<Session | null>(null);
    const subscription = useSubscription(sessionWatch, { agentId, context: false }, (event) =>
      setSession(event.type === "session" ? event.session : null),
    );
    const error = subscription.status === "error" ? subscription.error : null;
    const label = pillOf({ status: subscription.status, error, session });
    if (label === null) return null;
    return (
      <ComposerPill
        icon="Brain"
        label={label}
        title="Open total-recall"
        onPress={() => open(workspaceId)}
      />
    );
  };
}

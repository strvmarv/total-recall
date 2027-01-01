import { type PluginWorkspacePanelProps, useRpc, useSubscription, useTabState } from "@getpaseo/plugin/client";
import { ScrollView } from "@getpaseo/plugin/client/ui";
import { useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useState } from "react";
import { Text, View } from "react-native";
import { z } from "zod";
import { type Session, sessionWatch, storeStatus } from "../shared/contracts";
import { isDenied } from "../shared/view.js";
import { Agent } from "./agent";
import { Memory, useWhenRaised } from "./memory";
import { type Drafting, NO_DRAFTS } from "./memory-actions";
import { type Look, Segments, useStyles } from "./parts";
import type { Starting } from "./start-work";
import { type ShownAgent, useShownAgent } from "./use-shown-agent";
import { Sync } from "./sync";
import { type WorkAsk, Work } from "./work";

const STATUS_EVERY = 5 * 60_000;
const CLOCK_EVERY = 60_000;

const VIEWS = ["Agent", "Work", "Memory", "Sync"] as const;
type ViewName = (typeof VIEWS)[number];
// a tab saved by an earlier version names a view that is gone
const tabState = z.object({ view: z.enum(VIEWS).catch("Agent"), agentId: z.string().nullable() });
const FIRST_STATE: z.infer<typeof tabState> = { view: "Agent", agentId: null };

/** `openSettings` belongs to the client context, which a component is not given. */
export function createPanel(openSettings: () => void, starting: Starting) {
  return function TotalRecallPanel({ theme, layout, workspaceId, tab }: PluginWorkspacePanelProps) {
    const [state, setState] = useTabState(tab, tabState, FIRST_STATE);
    const agent = useShownAgent(workspaceId, state.agentId);
    const agentId = agent?.id ?? null;
    // above the body, which is drawn anew for each agent
    const [work, setWork] = useState<WorkAsk>({ mine: false, filter: "" });
    const [drafts, setDrafts] = useState(NO_DRAFTS);
    useEffect(() => {
      if (agentId && agentId !== state.agentId) setState({ ...state, agentId });
    }, [agentId, state, setState]);
    return (
      <Body
        key={agentId ?? "none"}
        theme={theme}
        layout={layout}
        agent={agent}
        workspaceId={workspaceId}
        work={work}
        setWork={setWork}
        drafts={drafts}
        setDrafts={setDrafts}
        view={state.view}
        setView={(view) => setState({ ...state, view })}
        openSettings={openSettings}
        starting={starting}
      />
    );
  };
}

/** Keyed by agent, so that a switch starts empty and lets the old subscription go. */
function Body({ theme, layout, agent, workspaceId, work, setWork, drafts, setDrafts, view, setView, openSettings, starting }: Look & Drafting & {
  agent: ShownAgent | null;
  workspaceId: string;
  work: WorkAsk;
  setWork(work: WorkAsk): void;
  view: ViewName;
  setView(view: ViewName): void;
  openSettings(): void;
  starting: Starting;
}) {
  const styles = useStyles({ theme, layout });
  const now = useNow();
  const [session, setSession] = useState<Session | null>(null);
  const [isFailed, setIsFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const onSession = useCallback((next: Session | null) => {
    setSession(next);
    setIsFailed(next === null);
  }, []);
  const retry = () => {
    onSession(null);
    setIsFailed(false);
    setAttempt((count) => count + 1);
  };

  const projectDir = agent?.cwd ?? null;
  const readStatus = useRpc(storeStatus);
  const status = useQuery({
    queryKey: ["store.status", projectDir],
    queryFn: () => readStatus({ projectDir }),
    staleTime: 0,
    refetchInterval: STATUS_EVERY,
    retry: false,
  });
  const { refetch } = status;
  useWhenRaised(session?.turnEnds, refetch);

  if (isDenied(status.error)) {
    return (
      <View style={[styles.root, styles.body]}>
        <Text style={styles.muted}>only this host's owner can see total-recall here</Text>
      </View>
    );
  }

  const store = status.data ?? (status.isError ? { engine: "failed" as const, status: null } : null);
  const shown = agent ? { session, isFailed, retry } : null;
  return (
    <View style={styles.root}>
      {agent ? <SessionFeed key={attempt} agentId={agent.id} onSession={onSession} /> : null}
      <ScrollView style={styles.grow} contentContainerStyle={styles.body}>
        {agent ? <Text numberOfLines={1} style={styles.title}>{agent.title ?? "Untitled agent"}</Text> : null}
        <Segments styles={styles} items={VIEWS} value={view} onChange={setView} />
        {view === "Agent" ? (
          <Agent
            styles={styles}
            theme={theme}
            store={store}
            agent={shown}
            now={now}
            onRetryStore={() => void refetch()}
            openSettings={openSettings}
            openSync={() => setView("Sync")}
          />
        ) : view === "Sync" ? (
          <Sync styles={styles} theme={theme} turnEnds={session?.turnEnds} />
        ) : view === "Work" ? (
          <Work
            styles={styles}
            theme={theme}
            workspaceId={workspaceId}
            now={now}
            ask={work}
            setAsk={setWork}
            starting={starting}
          />
        ) : (
          <Memory
            styles={styles}
            theme={theme}
            storage={session?.server?.storage ?? store?.status?.storage ?? null}
            agent={shown}
            projectDir={projectDir}
            sync={store?.status?.sync}
            hasStatus={Boolean(store?.status)}
            drafts={drafts}
            setDrafts={setDrafts}
          />
        )}
      </ScrollView>
    </View>
  );
}

/** Draws nothing. Apart, so that a new key subscribes again. Passes null when the history cannot be read. */
function SessionFeed({ agentId, onSession }: { agentId: string; onSession(session: Session | null): void }) {
  const { status } = useSubscription(sessionWatch, { agentId }, (event) =>
    onSession(event.type === "session" ? event.session : null),
  );
  const hasEnded = status === "error" || status === "closed";
  useEffect(() => {
    if (hasEnded) onSession(null);
  }, [hasEnded, onSession]);
  return null;
}

/** The time, for the ages on show. */
function useNow() {
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), CLOCK_EVERY);
    return () => clearInterval(timer);
  }, []);
  return now;
}

import {
  type PluginClientContext,
  type PluginSidebarViewProps,
  useComposer,
  useNewWorkspace,
} from "@getpaseo/plugin/client";
import { useEffect, useRef } from "react";
import { Pressable, Text } from "react-native";
import { createStarter, fillPrompt } from "../shared/starter.js";

const RELAY = "start-work";
const OPEN_WITHIN = 3000;
const SETTLE = 500;

export type Starting = {
  start(choice: Parameters<ReturnType<typeof createStarter>["choose"]>[0]): void;
  status(): "opening" | "failed" | null;
  subscribe(listener: () => void): () => void;
};

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/**
 * Only a sidebar view may open a project's New workspace screen, so a card switches the sidebar to one of ours, which
 * opens it and switches back. Items on that screen then write the prompt and preset the base.
 */
export function addStartWork(client: PluginClientContext): Starting {
  const starter = createStarter({ now: Date.now });
  const back = () => void client.sidebarView.selectDefault().catch(() => {});

  function Relay({ theme, navigation }: PluginSidebarViewProps) {
    useEffect(() => {
      const open = () => {
        const project = starter.claimOpen();
        if (!project) return;
        try {
          navigation.openProject(project as Parameters<typeof navigation.openProject>[0]);
          starter.opened();
        } catch {
          starter.failed();
        }
        back();
      };
      open();
      // the sidebar may be on this view already
      return starter.subscribe(open);
    }, [navigation]);
    return (
      <Pressable accessibilityRole="button" style={{ padding: 12 }} onPress={back}>
        <Text style={{ color: theme.colors.foreground }}>Back to projects</Text>
      </Pressable>
    );
  }

  function Fill() {
    const composer = useComposer();
    const latest = useRef(composer);
    latest.current = composer;
    const isNew = composer.context === "new-workspace";
    useEffect(() => {
      if (!isNew) return;
      let isGone = false;
      let unwritten: string | null = null;
      const fill = () => {
        const prompt = starter.claimPrompt();
        if (prompt === null) return;
        unwritten = prompt;
        void fillPrompt({
          prompt,
          read: () => latest.current.prompt,
          write: (text) => {
            unwritten = null;
            latest.current.setPrompt(text);
          },
          sleep,
          isGone: () => isGone,
        });
      };
      const stop = starter.subscribe(fill);
      fill();
      return () => {
        isGone = true;
        stop();
        if (unwritten !== null) starter.releasePrompt(unwritten);
      };
    }, [isNew]);
    return null;
  }

  function Base() {
    const workspace = useNewWorkspace();
    const latest = useRef(workspace);
    latest.current = workspace;
    const projectId = workspace.project?.id ?? null;
    // a base set before the project's default is known would be replaced by it
    const isKnown = workspace.baseRef !== null;
    useEffect(() => {
      if (projectId === null || !isKnown) return;
      let timer: ReturnType<typeof setTimeout> | undefined;
      const preset = () => {
        clearTimeout(timer);
        timer = setTimeout(() => {
          const name = starter.claimBase(projectId);
          // the person can still pick the base by hand
          if (name !== null) void latest.current.setBaseRef({ type: "branch", name }).catch(() => {});
        }, SETTLE);
      };
      const stop = starter.subscribe(preset);
      preset();
      return () => {
        clearTimeout(timer);
        stop();
      };
    }, [projectId, isKnown]);
    return null;
  }

  client.addSidebarView({ id: RELAY, title: "total-recall: start work", Component: Relay });
  client.addComposerItem({ id: "start-work", Component: Fill });
  client.addNewWorkspaceItem({ id: "start-work-base", Component: Base });

  return {
    start(choice) {
      starter.choose(choice);
      if (!choice.project) return;
      client.sidebarView.select(RELAY).catch(() => starter.failed());
      setTimeout(() => {
        if (starter.status() === "opening") starter.failed();
      }, OPEN_WITHIN);
    },
    status: starter.status,
    subscribe: starter.subscribe,
  };
}

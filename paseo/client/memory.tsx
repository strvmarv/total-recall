import { useRpc } from "@getpaseo/plugin/client";
import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { Pressable, Text, View } from "react-native";
import { type Row, memoryGet, memoryPins } from "../shared/contracts";
import { entryNotice, pinsNotice } from "../shared/view.js";
import { type SessionState, Unread, sinceText } from "./overview";
import { Notice, Section, type Styles } from "./parts";

type OpenRow = { openKey: string | null; setOpenKey(key: string | null): void };

export function Memory({ styles, storage, agent }: { styles: Styles; storage: string | null; agent: SessionState | null }) {
  const [openKey, setOpenKey] = useState<string | null>(null);
  const open = { openKey, setOpenKey };
  const session = agent?.session;
  return (
    <>
      {agent && (agent.isFailed || !session) ? (
        <Section styles={styles} title="THIS AGENT">
          {agent.isFailed ? <Unread styles={styles} agent={agent} /> : <Text style={styles.muted}>reading…</Text>}
        </Section>
      ) : null}
      {session && !agent?.isFailed ? (
        <>
          <Listed styles={styles} title="RECALLED BY THIS AGENT" list={session.recalled} since={session.since} open={open} />
          <Listed styles={styles} title="STORED BY THIS AGENT" list={session.stored} since={session.since} open={open} />
        </>
      ) : null}
      <Pinned styles={styles} storage={storage} revision={session?.pinsRevision} open={open} />
    </>
  );
}

function Listed({ styles, title, list, since, open }: {
  styles: Styles;
  title: string;
  list: { rows: Row[]; older: number };
  since: number | null;
  open: OpenRow;
}) {
  return (
    <Section styles={styles} title={title} note={sinceText(since)}>
      {list.rows.length === 0 ? <Text style={styles.muted}>nothing yet</Text> : null}
      <Rows styles={styles} name={title} rows={list.rows} open={open} />
      {list.older > 0 ? <Text style={styles.muted}>+{list.older} older</Text> : null}
    </Section>
  );
}

function Pinned({ styles, storage, revision, open }: {
  styles: Styles;
  storage: string | null;
  revision: number | undefined;
  open: OpenRow;
}) {
  const read = useRpc(memoryPins);
  const pins = useQuery({
    queryKey: ["memory.pins"],
    queryFn: async () => {
      const answer = await read({});
      // thrown, so that the list read before stays as `data`
      if (answer.state === "failed" || answer.state === "unavailable") throw new Error(answer.state);
      return answer;
    },
    staleTime: 0,
    retry: false,
  });
  const { refetch } = pins;
  useWhenRaised(revision, refetch);

  const answer = pins.isError ? { state: pins.error.message } : pins.data;
  const notice = pinsNotice(answer, storage);
  const isHidden = notice !== null && !pins.isError;
  const list = !isHidden && pins.data?.state === "ready" && pinsNotice(pins.data, storage) === null ? pins.data : null;
  const canRetry = pins.isError && pinsNotice({ state: "failed" }, storage) === notice;
  return (
    <Section styles={styles} title="PINNED" note={list ? countText(list.rows.length, list.total) : null}>
      {pins.isPending ? <Text style={styles.muted}>reading…</Text> : null}
      {notice ? <Notice styles={styles} text={notice} onRetry={canRetry ? () => void refetch() : undefined} /> : null}
      {list ? <Rows styles={styles} name="PINNED" rows={list.rows} open={open} /> : null}
    </Section>
  );
}

function countText(shown: number, total: number) {
  return shown < total ? `${shown} of ${total}` : String(total);
}

/** Runs `act` when a counter goes up, not when it is first known: the first read has just been made then. */
export function useWhenRaised(count: number | undefined, act: () => unknown) {
  const before = useRef(count);
  useEffect(() => {
    if (count === undefined) return;
    if (before.current !== undefined && count > before.current) void act();
    before.current = count;
  }, [count, act]);
}

function Rows({ styles, name, rows, open }: { styles: Styles; name: string; rows: Row[]; open: OpenRow }) {
  return rows.map((row) => {
    const key = `${name}/${row.id}`;
    const isOpen = open.openKey === key;
    return (
      <View key={key} style={[styles.row, isOpen && styles.rowOpen]}>
        <Pressable
          accessibilityRole="button"
          accessibilityLabel={row.preview}
          accessibilityState={{ expanded: isOpen }}
          onPress={() => open.setOpenKey(isOpen ? null : key)}
          style={styles.line}
        >
          <Text style={styles.muted}>{isOpen ? "▾" : "▸"}</Text>
          <Text numberOfLines={1} style={[styles.text, styles.grow]}>{row.preview}</Text>
        </Pressable>
        {isOpen ? (
          <View style={styles.entry}>
            {row.isRemote ? (
              <Text style={styles.muted}>kept on the remote knowledge base</Text>
            ) : (
              <Entry styles={styles} id={row.id} />
            )}
          </View>
        ) : null}
      </View>
    );
  });
}

function Entry({ styles, id }: { styles: Styles; id: string }) {
  const read = useRpc(memoryGet);
  const entry = useQuery({ queryKey: ["memory.get", id], queryFn: () => read({ id }), staleTime: 0, retry: false });
  if (entry.isPending) return <Text style={styles.muted}>reading…</Text>;
  const answer = entry.isError ? { state: "unreadable" as const } : entry.data;
  if (answer.state !== "shown") {
    const onRetry = answer.state === "unreadable" ? () => void entry.refetch() : undefined;
    return <Notice styles={styles} text={entryNotice(answer) ?? ""} onRetry={onRetry} />;
  }
  return (
    <>
      <Text style={styles.muted}>{[answer.type, answer.project].filter(Boolean).join(" · ")}</Text>
      <Text selectable style={styles.text}>{answer.text}</Text>
    </>
  );
}

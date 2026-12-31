import { useRpc } from "@getpaseo/plugin/client";
import { useQuery } from "@tanstack/react-query";
import { Fragment, useEffect, useRef, useState } from "react";
import { Pressable, Text, View } from "react-native";
import { type Found, type Row, memoryGet } from "../shared/contracts";
import { groupsAfter, offText, shownRow } from "../shared/actions.js";
import { entryNotice, pinsNotice } from "../shared/view.js";
import { type SessionState, Unread, sinceText } from "./agent";
import { type Acts, AddMemory, CardActions, type Drafting, EditMemory, useActs, usePins, useSeen } from "./memory-actions";
import { Duplicates, useDuplicates } from "./memory-duplicates";
import { type Search, SearchBox, useSearch } from "./memory-search";
import { Card, Heading, type Look, Notice, type Styles } from "./parts";

type OpenRow = {
  openKey: string | null;
  setOpenKey(key: string | null): void;
  acts: Acts;
  /** The only actions offered in this list; all of them when absent. */
  offered?: readonly string[];
};

export function Memory({ styles, theme, storage, agent, projectDir, sync, hasStatus, drafts, setDrafts }: Drafting & {
  styles: Styles;
  theme: Look["theme"];
  storage: string | null;
  agent: SessionState | null;
  projectDir: string | null;
  sync: unknown;
  hasStatus: boolean;
}) {
  const [openKey, setOpenKey] = useState<string | null>(null);
  const acts = useActs({ storage, sync, hasStatus, drafts, setDrafts });
  const search = useSearch();
  const duplicates = useDuplicates();
  const open = { openKey, setOpenKey, acts };
  const session = agent?.session;
  return (
    <>
      {acts.off ? <Notice styles={styles} text={acts.off} onRetry={acts.retry} /> : null}
      {acts.isReady ? <SearchBox styles={styles} theme={theme} search={search} /> : null}
      <AddMemory styles={styles} theme={theme} acts={acts} projectDir={projectDir} drafts={drafts} setDrafts={setDrafts} />
      <EditMemory styles={styles} theme={theme} acts={acts} />
      {acts.isReady ? (
        <>
          <Duplicates styles={styles} theme={theme} duplicates={duplicates} />
          {duplicates.groups === null ? null : groupsAfter(duplicates.groups, acts.changes).map((group, index) => (
            <Fragment key={group[0]!.id}>
              <Text style={styles.muted}>group {index + 1}</Text>
              <Rows styles={styles} theme={theme} name={`DUPLICATE ${group[0]!.id}`} rows={group} open={{ ...open, offered: ["forget"] }} />
            </Fragment>
          ))}
        </>
      ) : null}
      {acts.isReady && search.query !== "" ? (
        <Results styles={styles} theme={theme} search={search} open={open} />
      ) : (
        <>
          {agent && (agent.isFailed || !session) ? (
            <Card styles={styles} theme={theme} icon="Brain" title="This agent">
              {agent.isFailed ? <Unread styles={styles} agent={agent} /> : <Text style={styles.muted}>reading…</Text>}
            </Card>
          ) : null}
          {session && !agent?.isFailed ? (
            <>
              <Listed styles={styles} theme={theme} icon="Search" title="RECALLED BY THIS AGENT" list={session.recalled} since={session.since} open={open} />
              <Listed styles={styles} theme={theme} icon="Plus" title="STORED BY THIS AGENT" list={session.stored} since={session.since} open={open} />
            </>
          ) : null}
          <Pinned styles={styles} theme={theme} storage={storage} revision={session?.pinsRevision} open={open} />
        </>
      )}
    </>
  );
}

function Results({ styles, theme, search, open }: {
  styles: Styles;
  theme: Look["theme"];
  search: Search;
  open: OpenRow;
}) {
  const { data, isPending, isError, refetch } = search.found;
  const retry = () => void refetch();
  const rows = data?.state === "ready" ? data.rows : null;
  useSeen(rows ?? undefined, search.found.dataUpdatedAt);
  return (
    <>
      <Heading styles={styles} theme={theme} icon="Search" title="FOUND" />
      {isPending ? <Text style={styles.muted}>searching…</Text> : null}
      {isError ? <Notice styles={styles} text="could not search" onRetry={retry} /> : null}
      {data?.state === "off" ? <Notice styles={styles} text={offText(data.reason)} onRetry={retry} /> : null}
      {rows?.length === 0 ? <Text style={styles.muted}>nothing found</Text> : null}
      {rows ? <Rows styles={styles} theme={theme} name="FOUND" rows={rows} open={open} /> : null}
    </>
  );
}

function Listed({ styles, theme, icon, title, list, since, open }: {
  styles: Styles;
  theme: Look["theme"];
  icon: string;
  title: string;
  list: { rows: Row[]; older: number };
  since: number | null;
  open: OpenRow;
}) {
  return (
    <>
      <Heading styles={styles} theme={theme} icon={icon} title={title} note={sinceText(since)} />
      {list.rows.length === 0 ? <Text style={styles.muted}>nothing yet</Text> : null}
      <Rows styles={styles} theme={theme} name={title} rows={list.rows} open={open} />
      {list.older > 0 ? <Text style={styles.muted}>+{list.older} older</Text> : null}
    </>
  );
}

function Pinned({ styles, theme, storage, revision, open }: {
  styles: Styles;
  theme: Look["theme"];
  storage: string | null;
  revision: number | undefined;
  open: OpenRow;
}) {
  const pins = usePins();
  const { refetch } = pins;
  useWhenRaised(revision, refetch);

  const answer = pins.isError ? { state: pins.error.message } : pins.data;
  const notice = pinsNotice(answer, storage);
  const isHidden = notice !== null && !pins.isError;
  const list = !isHidden && pins.data?.state === "ready" && pinsNotice(pins.data, storage) === null ? pins.data : null;
  const canRetry = pins.isError && pinsNotice({ state: "failed" }, storage) === notice;
  return (
    <>
      <Heading styles={styles} theme={theme} icon="Pin" title="PINNED" note={list ? countText(list.rows.length, list.total) : null} />
      {pins.isPending ? <Text style={styles.muted}>reading…</Text> : null}
      {notice ? <Notice styles={styles} text={notice} onRetry={canRetry ? () => void refetch() : undefined} /> : null}
      {list ? <Rows styles={styles} theme={theme} name="PINNED" rows={list.rows} open={open} /> : null}
    </>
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

function Rows({ styles, theme, name, rows, open }: {
  styles: Styles;
  theme: Look["theme"];
  name: string;
  rows: Row[];
  open: OpenRow;
}) {
  const { changes } = open.acts;
  return rows.filter((row) => !changes.gone.includes(row.id)).map((one) => {
    const row: Row & Partial<Found> = shownRow(one, changes);
    const key = `${name}/${row.id}`;
    const isOpen = open.openKey === key;
    return (
      <Card key={key} styles={styles} theme={theme} tone={isOpen ? "accent" : undefined}>
        {/* the header alone takes the press, so that the open text can be selected */}
        <Pressable
          accessibilityRole="button"
          accessibilityLabel={row.preview}
          accessibilityState={{ expanded: isOpen }}
          onPress={() => open.setOpenKey(isOpen ? null : key)}
          style={(state) => [styles.cardHead, (state as { hovered?: boolean }).hovered ? styles.cardHovered : null]}
        >
          <View style={styles.line}>
            <Text style={styles.muted}>{isOpen ? "▾" : "▸"}</Text>
            <Text numberOfLines={isOpen ? 1 : 2} style={[styles.text, styles.grow]}>{row.preview}</Text>
          </View>
        </Pressable>
        {isOpen ? (
          <View style={styles.entry}>
            {row.isRemote ? (
              <Text selectable style={styles.text}>{row.text ?? "kept on the remote knowledge base"}</Text>
            ) : (
              <Entry styles={styles} theme={theme} id={row.id} acts={open.acts} offered={open.offered} />
            )}
          </View>
        ) : null}
      </Card>
    );
  });
}

function Entry({ styles, theme, id, acts, offered }: {
  styles: Styles;
  theme: Look["theme"];
  id: string;
  acts: Acts;
  offered?: readonly string[];
}) {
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
      <CardActions styles={styles} theme={theme} acts={acts} id={id} type={answer.type} text={answer.text} only={offered} isReading={entry.isFetching} />
    </>
  );
}

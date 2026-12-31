import { useRpc } from "@getpaseo/plugin/client";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { Pressable, Text, View } from "react-native";
import {
  type ItemButton, type WaitingRow, memoryCheck, syncAnswer, syncItem, syncList, syncNow, syncView,
} from "../shared/contracts";
import { createConfirm } from "../shared/actions.js";
import { lastGood, syncNotice, syncOffText } from "../shared/sync.js";
import { useWhenRaised } from "./memory";
import { Button, Card, Heading, type Look, Notice, type Styles } from "./parts";

const EVERY = 60_000;
const EVERY_WHILE_RUNNING = 3_000;
const UNSURE = "the answer may not have happened";

// what a sync or an answer can change
const CHANGED = ["sync.view", "sync.list", "sync.item", "store.status", "memory.pins", "memory.get", "memory.search"];

type Notices = Record<string, string>;
type Answer = (row: WaitingRow, action: string, hash: string | null) => void;

function useChanged() {
  const client = useQueryClient();
  // one function for the tab's life, so that an effect may hold it
  return useRef(() => {
    for (const key of CHANGED) void client.invalidateQueries({ queryKey: [key] });
  }).current;
}

export function Sync({ styles, theme, turnEnds }: {
  styles: Styles;
  theme: Look["theme"];
  turnEnds: number | undefined;
}) {
  const client = useQueryClient();
  const changed = useChanged();
  const readView = useRpc(syncView);
  const readList = useRpc(syncList);
  const readCheck = useRpc(memoryCheck);
  const start = useRpc(syncNow);
  const send = useRpc(syncAnswer);

  const view = useQuery({
    queryKey: ["sync.view"],
    queryFn: async () => {
      const answer = await readView({});
      // thrown, so that what was read before stays as `data`
      if (answer.state === "failed") throw new Error(answer.state);
      return answer;
    },
    refetchInterval: (query) =>
      query.state.data?.state === "ready" && query.state.data.isRunning ? EVERY_WHILE_RUNNING : EVERY,
    staleTime: 0,
    retry: false,
  });
  const check = useQuery({ queryKey: ["memory.check"], queryFn: () => readCheck({}), staleTime: 0, retry: false });
  const { refetch } = view;
  useWhenRaised(turnEnds, refetch);

  const state = view.data?.state === "ready" ? view.data : null;
  const isRunning = state?.isRunning ?? false;
  const wasRunning = useRef(isRunning);
  useEffect(() => {
    if (wasRunning.current && !isRunning) changed();
    wasRunning.current = isRunning;
  }, [isRunning, changed]);

  const [pages, setPages] = useState({ waiting: 0, held: 0 });
  const list = useQuery({
    // read anew when what waits changes
    queryKey: ["sync.list", pages.waiting, pages.held, state?.waiting, state?.blocked],
    queryFn: async () => {
      const answer = await readList(pages);
      if (answer.state !== "ready") throw new Error(answer.state);
      return answer;
    },
    enabled: state?.isJoined ?? false,
    staleTime: 0,
    retry: false,
  });

  const keepList = useRef(lastGood()).current;
  const listed = keepList(list.data);

  // kept in the query cache, so that a refusal outlives a switch of views
  const notices = useQuery({
    queryKey: ["sync.notices"],
    queryFn: () => ({}) as Notices,
    initialData: {} as Notices,
    staleTime: Infinity,
    gcTime: Infinity,
  }).data;
  const note = (key: string, message: string | null) =>
    client.setQueryData(["sync.notices"], (held: Notices = {}) => {
      const { [key]: _, ...others } = held;
      return message === null ? others : { ...others, [key]: message };
    });

  const [openKey, setOpenKey] = useState<string | null>(null);
  const [answering, setAnswering] = useState<string | null>(null);
  const isAnswering = useRef(false);

  const off = check.data?.state === "off" ? check.data.reason : check.isError && !check.data ? "failed" : null;
  const isReady = check.data?.state === "ready";

  const runSync = async () => {
    note("sync", null);
    try {
      const answer = await start({});
      if (answer.state === "off") {
        note("sync", syncOffText(answer.reason));
        void check.refetch();
      }
    } catch {
      note("sync", "the sync may not have started");
    }
    void refetch();
  };

  const answer: Answer = async (row, action, hash) => {
    if (isAnswering.current) return;
    isAnswering.current = true;
    setAnswering(row.key);
    note(row.key, null);
    try {
      const said = await send({ kind: row.kind, id: row.id, action, hash });
      if (said.state === "done") setOpenKey((open) => (open === row.key ? null : open));
      else {
        note(row.key, said.state === "refused" ? said.message : syncOffText(said.reason));
        if (said.state === "off") void check.refetch();
      }
    } catch {
      note(row.key, UNSURE);
    } finally {
      isAnswering.current = false;
      setAnswering(null);
      changed();
    }
  };

  if (!view.data) {
    return view.isError
      ? <Notice styles={styles} text={syncNotice("failed")} onRetry={() => void refetch()} />
      : <Text style={styles.muted}>reading…</Text>;
  }
  if (!state) return <Notice styles={styles} text={syncNotice(view.data.state)} onRetry={() => void refetch()} />;

  const unlisted = list.isError ? list.error.message : null;
  return (
    <>
      <Card styles={styles} theme={theme} icon="RefreshCw" title="Git sync" note={state.note}>
        {state.lines.map((line, index) => <Text key={index} selectable style={styles.text}>{line}</Text>)}
        {state.canSync && isReady ? <Button styles={styles} label="Sync now" onPress={() => void runSync()} /> : null}
        {state.ending ? <Text style={styles.muted}>{state.ending}</Text> : null}
        {notices.sync ? <Text style={styles.warning}>{notices.sync}</Text> : null}
        {off ? <Notice styles={styles} text={syncOffText(off)} onRetry={() => void check.refetch()} /> : null}
      </Card>
      {state.isJoined && unlisted ? (
        <Notice
          styles={styles}
          text={unlisted === "tooOld" ? syncNotice(unlisted) : "could not read what is waiting"}
          onRetry={() => void list.refetch()}
        />
      ) : null}
      {(state.isJoined ? listed?.sections ?? [] : []).map((section) => (
        <View key={section.key} style={styles.section}>
          <Heading styles={styles} theme={theme} icon={section.key === "held" ? "Lock" : "Inbox"} title={section.title} />
          {section.rows.map((row) => (
            <Waiting
              key={row.key}
              styles={styles}
              theme={theme}
              row={row}
              isOpen={openKey === row.key}
              onToggle={() => setOpenKey(openKey === row.key ? null : row.key)}
              answering={answering}
              canAnswer={isReady}
              notice={notices[row.key] ?? null}
              answer={answer}
            />
          ))}
          {section.range ? (
            <View style={styles.line}>
              <Text style={[styles.muted, styles.grow]}>{section.range}</Text>
              {section.hasBack ? (
                <Button styles={styles} label="Back" onPress={() => setPages({ ...pages, [section.key]: pages[section.key] - 1 })} />
              ) : null}
              {section.hasMore ? (
                <Button styles={styles} label="More" onPress={() => setPages({ ...pages, [section.key]: pages[section.key] + 1 })} />
              ) : null}
            </View>
          ) : null}
        </View>
      ))}
    </>
  );
}

type RowProps = {
  styles: Styles;
  row: WaitingRow;
  answering: string | null;
  canAnswer: boolean;
  notice: string | null;
  answer: Answer;
};

function Waiting({ theme, isOpen, onToggle, ...props }: RowProps & {
  theme: Look["theme"];
  isOpen: boolean;
  onToggle(): void;
}) {
  const { styles, row } = props;
  return (
    <Card styles={styles} theme={theme} tone={isOpen ? "accent" : undefined}>
      {/* the header alone takes the press, so that the open text can be selected */}
      <Pressable
        accessibilityRole="button"
        accessibilityLabel={`${row.label} ${row.preview ?? ""}`}
        accessibilityState={{ expanded: isOpen }}
        onPress={onToggle}
        style={(state) => [styles.cardHead, (state as { hovered?: boolean }).hovered ? styles.cardHovered : null]}
      >
        <View style={styles.line}>
          <Text style={styles.muted}>{isOpen ? "▾" : "▸"}</Text>
          <Text style={styles.doing}>{row.label}</Text>
          <Text numberOfLines={1} style={[styles.muted, styles.grow]}>{row.preview}</Text>
        </View>
      </Pressable>
      {isOpen ? <Item {...props} /> : null}
    </Card>
  );
}

function Item({ styles, row, answering, canAnswer, notice, answer }: RowProps) {
  const read = useRpc(syncItem);
  const item = useQuery({
    queryKey: ["sync.item", row.key],
    queryFn: async () => {
      const found = await read({ kind: row.kind, id: row.id });
      if (found.state !== "ready") throw new Error(found.state);
      return found;
    },
    staleTime: 0,
    // never a text read earlier, with the hash that went with it
    gcTime: 0,
    retry: false,
  });
  return (
    <View style={styles.entry}>
      {item.isPending ? <Text style={styles.muted}>reading…</Text> : null}
      {item.isError ? <Notice styles={styles} text="could not read this item" onRetry={() => void item.refetch()} /> : null}
      {item.data?.lines.map((line, index) => <Text key={index} selectable style={styles.text}>{line}</Text>)}
      {answering === row.key ? <Text style={styles.muted}>working…</Text> : null}
      {answering !== null && answering !== row.key ? <Text style={styles.muted}>another answer is running</Text> : null}
      {notice ? <Text style={styles.warning}>{notice}</Text> : null}
      {item.data && canAnswer && answering === null ? (
        <Buttons
          // a press asked about another text is not carried over to this one
          key={item.data.hash}
          styles={styles}
          buttons={item.data.buttons}
          isReading={item.isFetching || item.isError}
          onAnswer={(action) => answer(row, action, item.data!.hash)}
        />
      ) : null}
    </View>
  );
}

function Buttons({ styles, buttons, isReading, onAnswer }: {
  styles: Styles;
  buttons: ItemButton[];
  isReading: boolean;
  onAnswer(action: string): void;
}) {
  const [armed, setArmed] = useState<string | null>(null);
  const confirm = useRef(createConfirm()).current;
  const asked = buttons.find((button) => button.key === armed);
  if (asked?.confirm) {
    return (
      <>
        <Text style={styles.warning}>{asked.confirm.warning}</Text>
        <Button
          styles={styles}
          label={asked.confirm.label}
          isDisabled={isReading}
          onPress={() => {
            if (confirm.press(Date.now())) onAnswer(asked.key);
          }}
        />
      </>
    );
  }
  return (
    <View style={styles.wrap}>
      {buttons.map((button) => (
        <Button
          key={button.key}
          styles={styles}
          label={button.label}
          isDisabled={isReading}
          onPress={() => {
            if (!button.confirm) return onAnswer(button.key);
            confirm.reset();
            confirm.press(Date.now());
            setArmed(button.key);
          }}
        />
      ))}
    </View>
  );
}

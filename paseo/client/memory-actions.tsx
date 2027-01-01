import { useRpc } from "@getpaseo/plugin/client";
import { Modal, TextInput } from "@getpaseo/plugin/client/ui";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { type Dispatch, type SetStateAction, useEffect, useRef, useState } from "react";
import { Pressable, Text, View } from "react-native";
import { type Change, memoryChange, memoryCheck, memoryPins } from "../shared/contracts";
import { NO_CHANGES, actionsFor, applyChange, canPin, createConfirm, offReason, offText, pinState, seenAgain } from "../shared/actions.js";
import { confirmLabel, isFallbackStore } from "../shared/panel/now-logic.js";
import { Button, type Look, Segments, type Styles } from "./parts";

export function usePins() {
  const read = useRpc(memoryPins);
  return useQuery({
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
}

export type Acts = ReturnType<typeof useActs>;

type Changes = { gone: string[]; goneAt: Record<string, number>; edited: Record<string, { from: string[]; to: string }> };
/** The memory being edited: the text it had, and what has been typed. */
type Editing = { id: string; before: string; draft: string; message: string | null };

const PLACES = ["This project", "Everywhere"] as const;

/** What has been typed and not yet saved. Held by the panel, so that a switch of agents keeps it. */
export type Drafts = {
  add: { text: string; place: (typeof PLACES)[number]; pin: boolean };
  editing: Editing | null;
};
export const NO_DRAFTS: Drafts = { add: { text: "", place: "This project", pin: false }, editing: null };
export type Drafting = { drafts: Drafts; setDrafts: Dispatch<SetStateAction<Drafts>> };

/** A forgotten memory that a later read names is shown again. */
export function useSeen(rows: { id: string }[] | undefined, readAt: number) {
  const client = useQueryClient();
  useEffect(() => {
    if (!rows) return;
    client.setQueryData(["memory.changes"], (held: Changes | undefined) =>
      held ? (seenAgain(held, rows.map((row) => row.id), readAt) as Changes) : held);
  }, [client, rows, readAt]);
}

/** What may be done on this tab, and doing it: one change at a time. */
export function useActs({ storage, sync, hasStatus, drafts, setDrafts }: Drafting & {
  storage: string | null;
  sync: unknown;
  hasStatus: boolean;
}) {
  const client = useQueryClient();
  const readCheck = useRpc(memoryCheck);
  const check = useQuery({ queryKey: ["memory.check"], queryFn: () => readCheck({}), staleTime: 0, retry: false });
  const send = useRpc(memoryChange);
  const pins = usePins();
  // kept in the query cache, so that it outlives a switch of views
  const changes = useQuery({
    queryKey: ["memory.changes"],
    queryFn: () => NO_CHANGES as Changes,
    initialData: NO_CHANGES as Changes,
    staleTime: Infinity,
    gcTime: Infinity,
  }).data;
  const busy = useRef(false);
  const [isBusy, setIsBusy] = useState(false);
  // not in the card, which goes when its entry is read again
  const editing = drafts.editing;
  const setEditing = (next: Editing | null) => setDrafts((held) => ({ ...held, editing: next }));
  useSeen(pins.data?.state === "ready" ? pins.data.rows : undefined, pins.dataUpdatedAt);

  const reason = offReason({ isFallback: isFallbackStore(storage), data: check.data, isError: check.isError });
  const pinned = pins.data?.state === "ready" ? pins.data : null;

  return {
    off: reason === null ? null : offText(reason),
    retry: reason === "failed" || reason === "locked" || reason === "slow" ? () => void check.refetch() : undefined,
    isReady: reason === null && check.data?.state === "ready",
    pinMaxChars: check.data?.state === "ready" ? check.data.pinMaxChars : 0,
    isBusy,
    changes,
    editing,
    setEditing,
    isPinned: (id: string) => pinState(pinned, id),
    forgetLabel: confirmLabel({ hasStatus, storage, sync: sync as never }),
    /** Null when done, else what to say. */
    async run(change: Change, before?: string): Promise<string | null> {
      if (busy.current) return "another change is under way";
      busy.current = true;
      setIsBusy(true);
      try {
        const answer = await send(change);
        if (answer.state === "off") {
          void check.refetch();
          return offText(answer.reason);
        }
        if (answer.state === "notDone") return answer.message;
        if (change.do !== "add") {
          client.setQueryData(["memory.changes"], (held: Changes) => applyChange(held, change, before, Date.now()));
        }
        return null;
      } catch {
        return "it may not have happened";
      } finally {
        // read again whatever came of it: a change cut off may have been made
        void client.invalidateQueries({ queryKey: ["memory.pins"] });
        void client.invalidateQueries({ queryKey: ["memory.get"] });
        void client.invalidateQueries({ queryKey: ["memory.search"] });
        busy.current = false;
        setIsBusy(false);
      }
    },
  };
}

/** The buttons of an open memory whose whole text is shown. */
export function CardActions({ styles, theme, acts, id, type, text, only, isReading }: {
  styles: Styles;
  theme: Look["theme"];
  acts: Acts;
  id: string;
  type: "memory" | "knowledge";
  text: string;
  only?: readonly string[];
  /** The text is being read again, so it may be the old one. */
  isReading: boolean;
}) {
  const [message, setMessage] = useState<string | null>(null);
  const [isArmed, setIsArmed] = useState(false);
  const confirm = useRef(createConfirm()).current;
  const offered = actionsFor({
    isShown: true,
    isRemote: false,
    type,
    isPinned: acts.isPinned(id),
    isOff: !acts.isReady,
    isBusy: false,
  }).filter((one) => !only || only.includes(one));
  const run = async (change: Change) => {
    setMessage(null);
    setMessage(await acts.run(change));
  };
  const disarm = () => {
    confirm.reset();
    setIsArmed(false);
  };
  const forget = () => {
    if (!confirm.press(Date.now())) return setIsArmed(true);
    setIsArmed(false);
    void run({ do: "forget", id });
  };
  if (offered.length === 0) return null;
  return (
    <>
      <View style={styles.wrap}>
        {offered.map((one) => (
          <Button
            key={one}
            styles={styles}
            isDisabled={acts.isBusy || isReading}
            label={one === "edit" ? "Edit" : one === "pin" ? "Pin" : one === "unpin" ? "Unpin" : isArmed ? acts.forgetLabel : "Forget"}
            onPress={() => {
              if (one === "forget") return forget();
              disarm();
              if (one === "edit") {
                setMessage(null);
                acts.setEditing({ id, before: text, draft: text, message: null });
              } else void run({ do: one, id });
            }}
          />
        ))}
      </View>
      {message ? <Text style={styles.warning}>{message}</Text> : null}
    </>
  );
}

/** Always drawn, so that nothing typed is lost with the card or the tab's buttons. */
export function EditMemory({ styles, theme, acts }: { styles: Styles; theme: Look["theme"]; acts: Acts }) {
  const { editing, setEditing } = acts;
  const save = async () => {
    if (!editing) return;
    if (editing.draft === editing.before) return setEditing(null);
    setEditing({ ...editing, message: null });
    const said = await acts.run({ do: "edit", id: editing.id, text: editing.draft }, editing.before);
    setEditing(said === null ? null : { ...editing, message: said });
  };
  return (
    <Modal title="Edit memory" open={editing !== null} onOpenChange={(isOpen) => (isOpen ? null : setEditing(null))}>
      <Modal.Content>
        <TextInput
          multiline
          editable={!acts.isBusy}
          accessibilityLabel="Memory text"
          value={editing?.draft ?? ""}
          onChangeText={(draft) => editing && setEditing({ ...editing, draft })}
          placeholderTextColor={theme.colors.foregroundMuted}
          style={[styles.input, styles.area]}
        />
        {editing?.message ? <Text style={styles.warning}>{editing.message}</Text> : null}
        <Button styles={styles} label="Save" isDisabled={acts.isBusy || !editing?.draft.trim()} onPress={() => void save()} />
      </Modal.Content>
    </Modal>
  );
}

export function AddMemory({ styles, theme, acts, projectDir, drafts, setDrafts }: Drafting & {
  styles: Styles;
  theme: Look["theme"];
  acts: Acts;
  projectDir: string | null;
}) {
  const [isOpen, setIsOpen] = useState(false);
  // kept until added, so that a closed modal or a failure loses nothing typed
  const { text, place, pin } = drafts.add;
  const change = (next: Partial<Drafts["add"]>) => setDrafts((held) => ({ ...held, add: { ...held.add, ...next } }));
  const [message, setMessage] = useState<string | null>(null);
  const isPinnable = canPin(text, acts.pinMaxChars);
  const add = async () => {
    setMessage(null);
    const said = await acts.run({
      do: "add",
      text,
      projectDir: place === "This project" ? projectDir : null,
      pin: pin && isPinnable,
    });
    setMessage(said);
    if (said !== null) return;
    change({ text: "", pin: false });
    setIsOpen(false);
  };
  return (
    <>
      {/* the form stays drawn while actions are off, so that nothing typed is lost */}
      {acts.isReady ? <Button styles={styles} label="Add" onPress={() => setIsOpen(true)} /> : null}
      <Modal title="Add memory" open={isOpen} onOpenChange={setIsOpen}>
        <Modal.Content>
          <TextInput
            multiline
            editable={!acts.isBusy}
            accessibilityLabel="Memory text"
            value={text}
            onChangeText={(next) => change({ text: next })}
            placeholder="What should be remembered"
            placeholderTextColor={theme.colors.foregroundMuted}
            style={[styles.input, styles.area]}
          />
          {projectDir ? <Segments styles={styles} items={PLACES} value={place} onChange={(value) => change({ place: value })} /> : (
            <Text style={styles.muted}>Everywhere: no agent's project is shown</Text>
          )}
          <Pressable
            accessibilityRole="checkbox"
            accessibilityState={{ checked: pin && isPinnable, disabled: !isPinnable }}
            disabled={!isPinnable}
            onPress={() => change({ pin: !pin })}
          >
            <Text style={isPinnable ? styles.text : styles.muted}>
              {isPinnable ? `${pin ? "☑" : "☐"} Pin` : `too long to pin (the limit is ${acts.pinMaxChars} characters)`}
            </Text>
          </Pressable>
          {message ? <Text style={styles.warning}>{message}</Text> : null}
          <Button styles={styles} label="Add memory" isDisabled={!acts.isReady || acts.isBusy || !text.trim()} onPress={() => void add()} />
        </Modal.Content>
      </Modal>
    </>
  );
}

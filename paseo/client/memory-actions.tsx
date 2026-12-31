import { useRpc } from "@getpaseo/plugin/client";
import { Modal, TextInput } from "@getpaseo/plugin/client/ui";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { Pressable, Text, View } from "react-native";
import { type Change, memoryChange, memoryCheck, memoryPins } from "../shared/contracts";
import { NO_CHANGES, actionsFor, applyChange, canPin, createConfirm, offText } from "../shared/actions.js";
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

/** What may be done on this tab, and doing it: one change at a time. */
export function useActs({ storage, sync, hasStatus }: { storage: string | null; sync: unknown; hasStatus: boolean }) {
  const client = useQueryClient();
  const readCheck = useRpc(memoryCheck);
  const check = useQuery({ queryKey: ["memory.check"], queryFn: () => readCheck({}), staleTime: 0, retry: false });
  const send = useRpc(memoryChange);
  const pins = usePins();
  // kept in the query cache, so that it outlives a switch of views
  const changes = useQuery({
    queryKey: ["memory.changes"],
    queryFn: () => NO_CHANGES as { gone: string[]; edited: Record<string, string> },
    initialData: NO_CHANGES as { gone: string[]; edited: Record<string, string> },
    staleTime: Infinity,
    gcTime: Infinity,
  }).data;
  const busy = useRef(false);
  const [isBusy, setIsBusy] = useState(false);

  const reason = isFallbackStore(storage)
    ? "fallback"
    : check.data?.state === "off"
      ? check.data.reason
      : check.isError ? "failed" : null;
  const pinned = pins.data?.state === "ready" ? new Set(pins.data.rows.map((row) => row.id)) : null;

  return {
    off: reason === null ? null : offText(reason),
    retry: reason === "failed" || reason === "locked" ? () => void check.refetch() : undefined,
    isReady: reason === null && check.data?.state === "ready",
    pinMaxChars: check.data?.state === "ready" ? check.data.pinMaxChars : 0,
    isBusy,
    changes,
    isPinned: (id: string) => (pinned ? pinned.has(id) : null),
    forgetLabel: confirmLabel({ hasStatus, storage, sync: sync as never }),
    /** Null when done, else what to say. */
    async run(change: Change): Promise<string | null> {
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
          client.setQueryData(["memory.changes"], (before: typeof changes) => applyChange(before, change));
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
export function CardActions({ styles, theme, acts, id, type, text, only }: {
  styles: Styles;
  theme: Look["theme"];
  acts: Acts;
  id: string;
  type: "memory" | "knowledge";
  text: string;
  only?: readonly string[];
}) {
  const [message, setMessage] = useState<string | null>(null);
  const [draft, setDraft] = useState<string | null>(null);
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
    const said = await acts.run(change);
    setMessage(said);
    return said === null;
  };
  const save = async () => {
    if (draft === null) return;
    if (draft === text || (await run({ do: "edit", id, text: draft }))) setDraft(null);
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
            isDisabled={acts.isBusy}
            label={one === "edit" ? "Edit" : one === "pin" ? "Pin" : one === "unpin" ? "Unpin" : isArmed ? acts.forgetLabel : "Forget"}
            onPress={() => {
              if (one === "forget") return forget();
              setIsArmed(false);
              if (one === "edit") {
                setMessage(null);
                setDraft(text);
              } else void run({ do: one, id });
            }}
          />
        ))}
      </View>
      {message && draft === null ? <Text style={styles.warning}>{message}</Text> : null}
      <Modal title="Edit memory" open={draft !== null} onOpenChange={(isOpen) => (isOpen ? null : setDraft(null))}>
        <Modal.Content>
          <TextInput
            multiline
            accessibilityLabel="Memory text"
            value={draft ?? ""}
            onChangeText={setDraft}
            placeholderTextColor={theme.colors.foregroundMuted}
            style={[styles.input, styles.area]}
          />
          {message ? <Text style={styles.warning}>{message}</Text> : null}
          <Button styles={styles} label="Save" isDisabled={acts.isBusy || !draft?.trim()} onPress={() => void save()} />
        </Modal.Content>
      </Modal>
    </>
  );
}

const PLACES = ["This project", "Everywhere"] as const;

export function AddMemory({ styles, theme, acts, projectDir }: {
  styles: Styles;
  theme: Look["theme"];
  acts: Acts;
  projectDir: string | null;
}) {
  const [isOpen, setIsOpen] = useState(false);
  // kept until added, so that a closed modal or a failure loses nothing typed
  const [text, setText] = useState("");
  const [place, setPlace] = useState<(typeof PLACES)[number]>("This project");
  const [pin, setPin] = useState(false);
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
    setText("");
    setPin(false);
    setIsOpen(false);
  };
  return (
    <>
      <Button styles={styles} label="Add" onPress={() => setIsOpen(true)} />
      <Modal title="Add memory" open={isOpen} onOpenChange={setIsOpen}>
        <Modal.Content>
          <TextInput
            multiline
            accessibilityLabel="Memory text"
            value={text}
            onChangeText={setText}
            placeholder="What should be remembered"
            placeholderTextColor={theme.colors.foregroundMuted}
            style={[styles.input, styles.area]}
          />
          {projectDir ? <Segments styles={styles} items={PLACES} value={place} onChange={(value) => setPlace(value)} /> : (
            <Text style={styles.muted}>Everywhere: no agent's project is shown</Text>
          )}
          <Pressable
            accessibilityRole="checkbox"
            accessibilityState={{ checked: pin && isPinnable, disabled: !isPinnable }}
            disabled={!isPinnable}
            onPress={() => setPin(!pin)}
          >
            <Text style={isPinnable ? styles.text : styles.muted}>
              {isPinnable ? `${pin ? "☑" : "☐"} Pin` : `too long to pin (the limit is ${acts.pinMaxChars} characters)`}
            </Text>
          </Pressable>
          {message ? <Text style={styles.warning}>{message}</Text> : null}
          <Button styles={styles} label="Add memory" isDisabled={acts.isBusy || !text.trim()} onPress={() => void add()} />
        </Modal.Content>
      </Modal>
    </>
  );
}

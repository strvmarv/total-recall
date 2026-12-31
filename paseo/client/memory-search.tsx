import { useRpc } from "@getpaseo/plugin/client";
import { TextInput } from "@getpaseo/plugin/client/ui";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { memorySearch } from "../shared/contracts";
import { type Look, Segments, type Styles } from "./parts";

const KINDS = ["Memories", "Knowledge"] as const;

/** The search box and, once something was entered, what it found. `null` results: show the lists. */
export function useSearch() {
  const read = useRpc(memorySearch);
  const [typed, setTyped] = useState("");
  const [query, setQuery] = useState("");
  const [kind, setKind] = useState<(typeof KINDS)[number]>("Memories");
  const found = useQuery({
    queryKey: ["memory.search", kind, query],
    queryFn: () => read({ kind: kind === "Memories" ? "memory" : "knowledge", query }),
    enabled: query !== "",
    staleTime: 0,
    retry: false,
  });
  return {
    typed,
    kind,
    setKind,
    query,
    found,
    type(text: string) {
      setTyped(text);
      if (text === "") setQuery("");
    },
    enter() {
      const wanted = typed.trim();
      // entered again: searched again
      if (wanted === query && wanted !== "") void found.refetch();
      else setQuery(wanted);
    },
  };
}

export type Search = ReturnType<typeof useSearch>;

export function SearchBox({ styles, theme, search }: { styles: Styles; theme: Look["theme"]; search: Search }) {
  return (
    <>
      <TextInput
        accessibilityLabel="Search memory"
        placeholder="Search memory"
        placeholderTextColor={theme.colors.foregroundMuted}
        value={search.typed}
        onChangeText={search.type}
        onSubmitEditing={search.enter}
        returnKeyType="search"
        autoCapitalize="none"
        style={styles.input}
      />
      {search.typed !== "" ? (
        <Segments styles={styles} items={KINDS} value={search.kind} onChange={(value) => search.setKind(value)} />
      ) : null}
    </>
  );
}

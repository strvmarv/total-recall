import { useRpc } from "@getpaseo/plugin/client";
import { useQuery } from "@tanstack/react-query";
import { Text } from "react-native";
import { memoryDuplicates } from "../shared/contracts";
import { offText } from "../shared/actions.js";
import { Button, type Look, Notice, type Styles } from "./parts";

/** A scan runs on a press alone: it takes a while, and may send texts to a remote embedder. */
export function useDuplicates() {
  const read = useRpc(memoryDuplicates);
  const found = useQuery({
    queryKey: ["memory.duplicates"],
    queryFn: () => read({}),
    enabled: false,
    staleTime: Infinity,
    retry: false,
  });
  return {
    found,
    groups: found.data?.state === "ready" ? found.data.groups : null,
    scan: () => void found.refetch(),
  };
}

export function Duplicates({ styles, theme, duplicates }: {
  styles: Styles;
  theme: Look["theme"];
  duplicates: ReturnType<typeof useDuplicates>;
}) {
  const { data, isFetching, isError } = duplicates.found;
  return (
    <>
      <Button styles={styles} label="Find duplicates" isDisabled={isFetching} onPress={duplicates.scan} />
      {isFetching ? <Text style={styles.muted}>checking…</Text> : null}
      {isError ? <Notice styles={styles} text="could not check for duplicates" /> : null}
      {data?.state === "off" ? <Notice styles={styles} text={offText(data.reason)} /> : null}
      {data?.state === "ready" ? (
        <Text style={styles.muted}>
          checked {data.scanned} of {data.scannable} hot and warm memories
          {data.groups.length === 0 ? " · no near-duplicates found" : ""}
        </Text>
      ) : null}
    </>
  );
}

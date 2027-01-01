import { openExternalUrl, useProjects, useRpc, useSettings, useWorkspace } from "@getpaseo/plugin/client";
import { ExternalLink, Icon, TextInput } from "@getpaseo/plugin/client/ui";
import { useQuery } from "@tanstack/react-query";
import { useSyncExternalStore } from "react";
import { Pressable, Text, View } from "react-native";
import { type WorkList, type WorkRow, workLists } from "../shared/contracts";
import { storeSettings } from "../shared/settings";
import { knownProject, workNotice } from "../shared/view.js";
import { DEFAULT_TEMPLATES, ageText, fillTemplate, filterRows } from "../shared/work.js";
import { Button, Heading, type Look, Notice, Segments, type Styles } from "./parts";
import type { Starting } from "./start-work";

const EVERY = 5 * 60_000;
const WHOSE = ["All", "Mine"] as const;
const ALL_PROJECTS = {};

export type WorkAsk = { mine: boolean; filter: string };

/** Mounted only while its tab is on show, so that nothing is read otherwise. */
export function Work({ styles, theme, workspaceId, now, ask, setAsk, starting }: {
  styles: Styles;
  theme: Look["theme"];
  workspaceId: string;
  now: number;
  ask: WorkAsk;
  setAsk(ask: WorkAsk): void;
  starting: Starting;
}) {
  const directory = useWorkspace(workspaceId, (workspace) => workspace.directory);
  const project = useWorkspace(workspaceId, (workspace) => workspace.project);
  const projects = useProjects(ALL_PROJECTS);
  const settings = useSettings(storeSettings);
  const startStatus = useSyncExternalStore(starting.subscribe, starting.status);
  const onStart = (row: WorkRow) => {
    const values = settings.status === "ready" ? settings.values : null;
    const own = row.kind === "pull" ? values?.pullTemplate : values?.issueTemplate;
    const prompt = fillTemplate(own || DEFAULT_TEMPLATES[row.kind], row);
    starting.start({ prompt, project: knownProject(project, projects), branch: row.branch });
  };
  const read = useRpc(workLists);
  const lists = useQuery({
    // by folder, so that another repository's rows are never shown
    queryKey: ["work.lists", directory, ask.mine],
    queryFn: async () => {
      const answer = await read({ projectDir: directory ?? "", mine: ask.mine });
      // thrown, so that the lists read before stay as `data`
      if (answer.state === "failed") throw new Error(answer.state);
      return answer;
    },
    enabled: directory !== null,
    staleTime: EVERY,
    gcTime: 30 * 60_000,
    refetchInterval: EVERY,
    refetchOnWindowFocus: false,
    retry: false,
  });
  const notice = workNotice(lists.isError ? { state: "failed" } : lists.data);
  const data = lists.data?.state === "ready" ? lists.data : null;
  const shown = { styles, theme, now, filter: ask.filter, onStart };
  return (
    <>
      <TextInput
        accessibilityLabel="Filter"
        placeholder="Filter"
        placeholderTextColor={theme.colors.foregroundMuted}
        value={ask.filter}
        onChangeText={(filter) => setAsk({ ...ask, filter })}
        style={styles.input}
      />
      <View style={styles.line}>
        <View style={styles.grow}>
          <Segments
            styles={styles}
            items={WHOSE}
            value={ask.mine ? "Mine" : "All"}
            onChange={(whose) => setAsk({ ...ask, mine: whose === "Mine" })}
          />
        </View>
        <Button styles={styles} label={lists.isFetching ? "reading…" : "Refresh"} onPress={() => void lists.refetch()} />
      </View>
      {lists.isPending ? <Text style={styles.muted}>reading…</Text> : null}
      {startStatus === "failed" ? (
        <Notice styles={styles} text="Press New workspace: the prompt will be filled in there" />
      ) : null}
      {notice ? <Notice styles={styles} text={notice} /> : null}
      {data?.pulls ? <Listed {...shown} icon="GitPullRequest" title="PULL REQUESTS" list={data.pulls} /> : null}
      {data?.issues ? <Listed {...shown} icon="CircleDot" title="ISSUES" list={data.issues} /> : null}
    </>
  );
}

type Shown = {
  styles: Styles;
  theme: Look["theme"];
  now: number;
  onStart(row: WorkRow): void;
};

function Listed({ icon, title, list, filter, ...shown }: Shown & {
  icon: string;
  title: string;
  list: NonNullable<WorkList>;
  filter: string;
}) {
  const { styles, theme } = shown;
  const rows: WorkRow[] = filterRows(list.rows, filter);
  return (
    <>
      <Heading styles={styles} theme={theme} icon={icon} title={title} />
      {rows.length === 0 ? (
        <Text style={styles.muted}>{list.rows.length === 0 ? "nothing open" : "nothing matches"}</Text>
      ) : null}
      {rows.map((row) => <Item key={row.number} row={row} {...shown} />)}
      {list.more ? (
        <ExternalLink href={list.more.href} accessibilityLabel={`More on GitHub: ${title.toLowerCase()}`}>
          <Text style={{ color: theme.colors.accent }}>
            {list.more.count === null ? "more on GitHub" : `+${list.more.count} more on GitHub`}
          </Text>
        </ExternalLink>
      ) : null}
    </>
  );
}

function Item({ row, styles, theme, now, onStart }: Shown & { row: WorkRow }) {
  const about = [`#${row.number}`, ageText(row.updatedAt, now), row.person, row.state].filter(Boolean).join(" · ");
  return (
    <View style={styles.card}>
      {/* side by side, so that neither press area is inside the other */}
      <View style={styles.top}>
        <Pressable
          accessibilityRole="button"
          accessibilityLabel={`Start work on #${row.number} ${row.title}`}
          onPress={() => onStart(row)}
          style={(state) => [styles.cardPress, (state as { hovered?: boolean }).hovered ? styles.cardHovered : null]}
        >
          <Text numberOfLines={2} style={styles.text}>{row.title}</Text>
          <Text style={styles.muted}>{about}</Text>
        </Pressable>
        <Pressable
          accessibilityRole="link"
          accessibilityLabel={`Open #${row.number} on GitHub`}
          hitSlop={10}
          onPress={() => void openExternalUrl(row.url).catch(() => {})}
        >
          <Icon name="ExternalLink" size={14} color={theme.colors.foregroundMuted} />
        </Pressable>
      </View>
    </View>
  );
}

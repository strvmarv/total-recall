import { ExternalLink, Icon } from "@getpaseo/plugin/client/ui";
import { Text, View } from "react-native";
import type { Session } from "../shared/contracts";
import { overviewModel } from "../shared/view.js";
import { Bar, Button, Card, Chip, type Look, Notice, Stat, type Styles } from "./parts";

const INSTALL_PAGE = "https://github.com/strvmarv/total-recall/blob/main/INSTALL.md";

const TASK_ICONS = { completed: "CircleCheck", in_progress: "CircleDot", pending: "Circle" } as const;
const CONTEXT_TONES = { accent: "accent", warning: "statusWarning", danger: "statusDanger" } as const;

export type SessionState = { session: Session | null; isFailed: boolean; retry(): void };

/** `store` is null while it is first read. */
export function Agent({ styles, theme, store, agent, now, onRetryStore, openSettings, openSync }: {
  styles: Styles;
  theme: Look["theme"];
  store: { engine: string } | null;
  agent: SessionState | null;
  now: number;
  onRetryStore(): void;
  openSettings(): void;
  openSync(): void;
}) {
  const model = overviewModel({ store, session: agent?.session ?? null, now });
  const { colors } = theme;
  const card = { styles, theme };
  const tokens = model.memory?.tokens ?? [];
  const taskColors = { completed: colors.statusSuccess, in_progress: colors.accent, pending: colors.foregroundMuted };
  return (
    <>
      <View style={styles.wrap}>
        {model.chips.map((chip) => (
          <Chip key={chip.text} styles={styles} theme={theme} text={chip.text} tone={chip.tone} onPress={chip.view ? openSync : undefined} />
        ))}
      </View>
      {store?.engine === "missing" ? (
        <>
          <ExternalLink href={INSTALL_PAGE} accessibilityLabel="How to install total-recall">
            <Text style={{ color: colors.accent }}>How to install total-recall</Text>
          </ExternalLink>
          <Button styles={styles} label="Set the install folder" onPress={openSettings} />
        </>
      ) : null}
      {store?.engine === "noFolder" ? <Button styles={styles} label="Set the data folder" onPress={openSettings} /> : null}
      {store?.engine === "failed" ? <Button styles={styles} label="Try again" onPress={onRetryStore} /> : null}

      {model.attention.length > 0 ? (
        <Card {...card} icon="TriangleAlert" title="Needs attention" note={String(model.attention.length)} tone="statusWarning">
          {model.attention.map(({ text, detail }) => (
            <View key={text}>
              <Text style={styles.warning}>{text}</Text>
              {detail ? <Text style={styles.muted}>{detail}</Text> : null}
            </View>
          ))}
        </Card>
      ) : null}

      {model.context ? (
        <Card {...card} icon="Gauge" title="Context" note={model.context.of}>
          <Text style={styles.figure}>{model.context.percent}%</Text>
          <Bar styles={styles} percent={model.context.percent} color={colors[CONTEXT_TONES[model.context.tone]]} />
        </Card>
      ) : null}

      {model.tasks ? (
        <Card {...card} icon="ListChecks" title="Tasks" note={`${model.tasks.done} of ${model.tasks.total}`}>
          <Bar styles={styles} percent={model.tasks.percent} color={colors.statusSuccess} />
          {model.tasks.rows.map((task) => (
            <View key={task.id} accessible accessibilityLabel={`${task.subject}, ${task.status.replace("_", " ")}`} style={styles.line}>
              <Icon name={TASK_ICONS[task.status]} size={15} color={taskColors[task.status]} />
              <Text style={[task.status === "completed" ? styles.done : task.status === "in_progress" ? styles.doing : styles.text, styles.grow]}>
                {task.subject}
              </Text>
            </View>
          ))}
        </Card>
      ) : null}

      {agent ? (
        <Card {...card} icon="Brain" title="Memory this agent" note={sinceText(model.session?.since)}>
          <AgentFigures styles={styles} agent={agent} counts={model.session} />
        </Card>
      ) : null}

      {model.memory ? (
        <Card {...card} icon="Database" title="Store" note={model.memory.pins}>
          {model.memory.tiers ? <Text style={styles.text}>{model.memory.tiers}</Text> : null}
          {tokens.map(({ label, text }) => (
            <View key={label} style={styles.line}>
              <Text style={[styles.muted, styles.grow]}>tokens {label}</Text>
              <Text style={styles.text}>{text}</Text>
            </View>
          ))}
        </Card>
      ) : null}

      <View>
        {[...model.foot, model.checked].filter(Boolean).map((line) => (
          <Text key={line} selectable style={styles.muted}>{line}</Text>
        ))}
      </View>
    </>
  );
}

function AgentFigures({ styles, agent, counts }: {
  styles: Styles;
  agent: SessionState;
  counts: { searches: number; used: number; stored: number } | null;
}) {
  if (agent.isFailed) return <Unread styles={styles} agent={agent} />;
  if (!counts) return <Text style={styles.muted}>reading…</Text>;
  return (
    <View style={styles.line}>
      <Stat styles={styles} value={counts.searches} label="searches" />
      <Stat styles={styles} value={counts.used} label="used" />
      <Stat styles={styles} value={counts.stored} label="stored" />
    </View>
  );
}

export function Unread({ styles, agent }: { styles: Styles; agent: SessionState }) {
  return <Notice styles={styles} text="this agent's history could not be read" onRetry={agent.retry} />;
}

/** A long history is read back only so far, and the figures then start there. */
export function sinceText(since: number | null | undefined) {
  return since ? `since ${new Date(since).toLocaleString()}` : null;
}

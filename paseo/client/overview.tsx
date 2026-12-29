import { ExternalLink } from "@getpaseo/plugin/client/ui";
import { Text, View } from "react-native";
import type { Session } from "../shared/contracts";
import { overviewModel } from "../shared/view.js";
import { type Look, Notice, Section, type Styles, Button } from "./parts";

const INSTALL_PAGE = "https://github.com/strvmarv/total-recall/blob/main/INSTALL.md";

export type SessionState = { session: Session | null; isFailed: boolean; retry(): void };

/** `store` is null while it is first read. */
export function Overview({ styles, theme, store, agent, now, onRetryStore, openSettings }: {
  styles: Styles;
  theme: Look["theme"];
  store: { engine: string } | null;
  agent: SessionState | null;
  now: number;
  onRetryStore(): void;
  openSettings(): void;
}) {
  const model = overviewModel({ store, session: agent?.session ?? null, now });
  const { colors } = theme;
  const dot = !store ? colors.foregroundMuted : model.checked ? colors.statusSuccess : colors.statusWarning;
  return (
    <>
      <View style={styles.section}>
        <View style={styles.line}>
          <View style={[styles.dot, { backgroundColor: dot }]} />
          <Text style={[styles.text, styles.grow]}>{model.statusLine}</Text>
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
      </View>

      {model.attention.length > 0 ? (
        <Section styles={styles} title="NEEDS ATTENTION" note={String(model.attention.length)}>
          {model.attention.map(({ text, detail }) => (
            <View key={text}>
              <Text style={styles.warning}>{text}</Text>
              {detail ? <Text style={styles.muted}>{detail}</Text> : null}
            </View>
          ))}
        </Section>
      ) : null}

      {agent ? (
        <Section styles={styles} title="THIS AGENT" note={sinceText(model.session?.since)}>
          <AgentFigures styles={styles} agent={agent} counts={model.session} />
        </Section>
      ) : null}

      {model.memory ? (
        <Section styles={styles} title="MEMORY" note={model.memory.pins}>
          {model.memory.tiers ? <Text style={styles.text}>{model.memory.tiers}</Text> : null}
          {model.memory.tokens.map(({ label, text }) => (
            <View key={label} style={styles.line}>
              <Text style={[styles.muted, styles.grow]}>tokens {label}</Text>
              <Text style={styles.text}>{text}</Text>
            </View>
          ))}
        </Section>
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
    <Text style={styles.text}>
      searches {counts.searches} · used {counts.used} · stored {counts.stored}
    </Text>
  );
}

export function Unread({ styles, agent }: { styles: Styles; agent: SessionState }) {
  return <Notice styles={styles} text="this agent's history could not be read" onRetry={agent.retry} />;
}

/** A long history is read back only so far, and the figures then start there. */
export function sinceText(since: number | null | undefined) {
  return since ? `since ${new Date(since).toLocaleString()}` : null;
}

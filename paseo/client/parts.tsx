import type { PluginHostProps } from "@getpaseo/plugin/client";
import { Icon } from "@getpaseo/plugin/client/ui";
import { type ReactNode, useMemo } from "react";
import { Pressable, StyleSheet, Text, View } from "react-native";

export type Look = Pick<PluginHostProps, "theme" | "layout">;

export function useStyles({ theme, layout }: Look) {
  return useMemo(() => {
    const { colors, fontSize } = theme;
    const base = fontSize?.base ?? 14;
    const small = fontSize?.sm ?? 12;
    // a phone's rows need more height to be hit with a finger
    const reach = layout.compact ? 10 : 6;
    return StyleSheet.create({
      root: { flex: 1, minHeight: 0, backgroundColor: colors.surface0 },
      body: { padding: layout.compact ? 16 : 12, gap: 10 },
      section: { gap: 4 },
      line: { flexDirection: "row", alignItems: "center", gap: 8 },
      title: { color: colors.foreground, fontSize: base, fontWeight: "600" },
      heading: { flex: 1, color: colors.foregroundMuted, fontSize: small, fontWeight: "600", letterSpacing: 0.5 },
      text: { color: colors.foreground, fontSize: base },
      grow: { flex: 1 },
      muted: { color: colors.foregroundMuted, fontSize: small },
      warning: { color: colors.statusWarning, fontSize: base },
      dot: { width: 8, height: 8, borderRadius: 4 },
      row: { paddingVertical: reach, paddingHorizontal: 8, borderRadius: 6 },
      rowOpen: { backgroundColor: colors.surface1 },
      entry: { paddingTop: 6, gap: 6 },
      wrap: { flexDirection: "row", flexWrap: "wrap", gap: 8 },
      segments: { flexDirection: "row", gap: 2, padding: 3, borderRadius: 9, backgroundColor: colors.surface1 },
      segment: { flex: 1, alignItems: "center", paddingVertical: reach, borderRadius: 7 },
      segmentOn: { backgroundColor: colors.surface2 },
      card: { backgroundColor: colors.surface1, borderColor: colors.border, borderWidth: 1, borderRadius: 10, padding: 12, gap: 8 },
      cardHovered: { backgroundColor: colors.surface2 },
      // reaches the card's edges, so that a closed card can be pressed anywhere
      cardHead: { margin: -12, padding: 12, borderRadius: 9 },
      cardTitle: { flex: 1, color: colors.foreground, fontSize: base, fontWeight: "600" },
      chip: {
        flexDirection: "row", alignItems: "center", gap: 5, flexShrink: 1,
        borderRadius: 999, borderWidth: 1, borderColor: colors.border, paddingHorizontal: 8, paddingVertical: 2,
      },
      chipText: { color: colors.foreground, fontSize: small, flexShrink: 1 },
      chipDot: { width: 6, height: 6, borderRadius: 3 },
      track: { height: 6, borderRadius: 3, overflow: "hidden", backgroundColor: colors.surface2 },
      stat: { flex: 1, alignItems: "center", padding: 8, borderRadius: 8, backgroundColor: colors.surface2 },
      statValue: { color: colors.foreground, fontSize: base + 4, fontWeight: "700" },
      figure: { color: colors.foreground, fontSize: base * 2, fontWeight: "700" },
      done: { color: colors.foregroundMuted, fontSize: base },
      doing: { color: colors.foreground, fontSize: base, fontWeight: "600" },
      input: {
        color: colors.foreground, fontSize: base, borderWidth: 1, borderColor: colors.border, borderRadius: 6,
        paddingVertical: reach, paddingHorizontal: 10,
      },
      // the card's press area, up to the icon beside it
      cardPress: { flex: 1, margin: -12, marginRight: 0, padding: 12, borderRadius: 9, gap: 4 },
      top: { flexDirection: "row", alignItems: "flex-start", gap: 8 },
      buttonOff: { opacity: 0.4 },
      area: { minHeight: 120, textAlignVertical: "top" },
      button: {
        alignSelf: "flex-start",
        paddingVertical: reach,
        paddingHorizontal: 10,
        borderRadius: 6,
        borderWidth: 1,
        borderColor: colors.border,
      },
    });
  }, [theme, layout.compact]);
}
export type Styles = ReturnType<typeof useStyles>;

type Colors = Look["theme"]["colors"];

export function Card({ styles, theme, icon, title, note, tone, children }: {
  styles: Styles;
  theme: Look["theme"];
  icon?: string;
  title?: string;
  note?: string | null;
  /** Colours the border. */
  tone?: keyof Colors;
  children: ReactNode;
}) {
  const edge = tone ? { borderColor: theme.colors[tone] } : null;
  return (
    <View style={[styles.card, edge]}>
      {title ? (
        <View style={styles.line}>
          {icon ? <Icon name={icon} size={14} color={theme.colors.foregroundMuted} /> : null}
          <Text accessibilityRole="header" style={styles.cardTitle}>{title}</Text>
          {note ? <Text style={styles.muted}>{note}</Text> : null}
        </View>
      ) : null}
      {children}
    </View>
  );
}

/** A heading over a group of cards. */
export function Heading({ styles, theme, icon, title, note }: {
  styles: Styles;
  theme: Look["theme"];
  icon: string;
  title: string;
  note?: string | null;
}) {
  return (
    <View style={styles.line}>
      <Icon name={icon} size={14} color={theme.colors.foregroundMuted} />
      <Text accessibilityRole="header" style={styles.heading}>{title}</Text>
      {note ? <Text style={styles.muted}>{note}</Text> : null}
    </View>
  );
}

const CHIP_TONES = { success: "statusSuccess", warning: "statusWarning" } as const;

export function Chip({ styles, theme, text, tone, onPress }: {
  styles: Styles;
  theme: Look["theme"];
  text: string;
  tone: keyof typeof CHIP_TONES | null;
  onPress?: () => void;
}) {
  const color = tone ? theme.colors[CHIP_TONES[tone]] : null;
  const chip = (
    <View style={[styles.chip, color ? { borderColor: color } : null]}>
      {color ? <View style={[styles.chipDot, { backgroundColor: color }]} /> : null}
      <Text style={styles.chipText}>{text}</Text>
    </View>
  );
  if (!onPress) return chip;
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={text} onPress={onPress} style={{ flexShrink: 1 }}>
      {chip}
    </Pressable>
  );
}

export function Bar({ styles, percent, color }: { styles: Styles; percent: number; color: string }) {
  return (
    <View accessibilityRole="progressbar" accessibilityValue={{ min: 0, max: 100, now: percent }} style={styles.track}>
      <View style={{ width: `${percent}%`, height: 6, backgroundColor: color }} />
    </View>
  );
}

export function Stat({ styles, value, label }: { styles: Styles; value: number; label: string }) {
  return (
    <View style={styles.stat}>
      <Text style={styles.statValue}>{value}</Text>
      <Text style={styles.muted}>{label}</Text>
    </View>
  );
}

export function Segments<Name extends string>({ styles, items, value, onChange }: {
  styles: Styles;
  items: readonly Name[];
  value: Name;
  onChange(value: Name): void;
}) {
  return (
    <View accessibilityRole="tablist" style={styles.segments}>
      {items.map((one) => (
        <Pressable
          key={one}
          accessibilityRole="tab"
          accessibilityLabel={one}
          accessibilityState={{ selected: one === value }}
          onPress={() => onChange(one)}
          style={[styles.segment, one === value && styles.segmentOn]}
        >
          <Text style={one === value ? styles.doing : styles.done}>{one}</Text>
        </Pressable>
      ))}
    </View>
  );
}

export function Button({ styles, label, onPress, isDisabled }: {
  styles: Styles;
  label: string;
  onPress(): void;
  isDisabled?: boolean;
}) {
  return (
    <Pressable
      accessibilityRole="button"
      accessibilityLabel={label}
      accessibilityState={{ disabled: isDisabled }}
      disabled={isDisabled}
      onPress={onPress}
      style={[styles.button, isDisabled ? styles.buttonOff : null]}
    >
      <Text style={styles.text}>{label}</Text>
    </Pressable>
  );
}

/** One line in place of what could not be shown, with `Try again` where trying again can help. */
export function Notice({ styles, text, onRetry }: { styles: Styles; text: string; onRetry?: () => void }) {
  return (
    <View style={styles.section}>
      <Text style={styles.muted}>{text}</Text>
      {onRetry ? <Button styles={styles} label="Try again" onPress={onRetry} /> : null}
    </View>
  );
}

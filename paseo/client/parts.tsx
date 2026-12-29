import type { PluginHostProps } from "@getpaseo/plugin/client";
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
      body: { padding: layout.compact ? 16 : 12, gap: 16 },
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
      tabs: { flexDirection: "row", gap: 4 },
      tab: { paddingVertical: reach, paddingHorizontal: 10, borderRadius: 6 },
      tabOn: { backgroundColor: colors.surface2 },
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

export function Section({ styles, title, note, children }: {
  styles: Styles;
  title: string;
  note?: string | null;
  children: ReactNode;
}) {
  return (
    <View style={styles.section}>
      <View style={styles.line}>
        <Text accessibilityRole="header" style={styles.heading}>{title}</Text>
        {note ? <Text style={styles.muted}>{note}</Text> : null}
      </View>
      {children}
    </View>
  );
}

export function Button({ styles, label, onPress }: { styles: Styles; label: string; onPress(): void }) {
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={label} onPress={onPress} style={styles.button}>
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

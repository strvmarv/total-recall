import type { PluginWorkspacePanelProps } from "@getpaseo/plugin/client";
import { View } from "react-native";

export function TotalRecallPanel({ theme }: PluginWorkspacePanelProps) {
  return <View style={{ flex: 1, backgroundColor: theme.colors.surface0 }} />;
}

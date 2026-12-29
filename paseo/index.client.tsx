import type { PluginClientContext } from "@getpaseo/plugin/client";
import { TotalRecallPanel } from "./client/panel";

export default function contribute(client: PluginClientContext) {
  client.addWorkspacePanel({
    id: "total-recall",
    title: "total-recall",
    icon: "Brain",
    locations: ["explorer", "workspace"],
    minWidth: 280,
    Component: TotalRecallPanel,
  });
  client.addCommandCenterItem({
    id: "open",
    title: "Open total-recall panel",
    icon: "Brain",
    context: "workspace",
    onSelect({ workspaceLayout }) {
      workspaceLayout.open({ panelId: "total-recall" }, { placement: { type: "explorer" } });
      workspaceLayout.explorer.show();
    },
  });
  return () => {};
}

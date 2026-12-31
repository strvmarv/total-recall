import type { PluginClientContext } from "@getpaseo/plugin/client";
import { createPanel } from "./client/panel";
import { createPill } from "./client/pill";
import { SettingsScreen } from "./client/settings-screen";
import { addStartWork } from "./client/start-work";

const SETTINGS_SCREEN = "store";

export default function contribute(client: PluginClientContext) {
  const starting = addStartWork(client);
  client.addWorkspacePanel({
    id: "total-recall",
    title: "total-recall",
    icon: "Brain",
    locations: ["explorer", "workspace"],
    minWidth: 280,
    Component: createPanel(() => client.openSettings(SETTINGS_SCREEN), starting),
  });
  client.addComposerPillItem({
    id: "total-recall",
    title: "total-recall",
    Component: createPill((workspaceId) => {
      const layout = client.workspaceLayout(workspaceId);
      layout.open({ panelId: "total-recall" }, { placement: { type: "explorer" } });
      layout.explorer.show();
    }),
  });
  client.addSettingsScreen({ id: SETTINGS_SCREEN, title: "total-recall", icon: "Brain", Component: SettingsScreen });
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

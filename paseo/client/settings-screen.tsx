import { type PluginSurfaceProps, useSettings } from "@getpaseo/plugin/client";
import { SettingsAction, SettingsCard, SettingsInput, SettingsSection } from "@getpaseo/plugin/client/ui";
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { Text } from "react-native";
import { storeSettings } from "../shared/settings";

const HINT = "Leave empty to use what the agents use";

type Values = { installDir: string; dataDir: string };

export function SettingsScreen({ theme }: PluginSurfaceProps) {
  const settings = useSettings(storeSettings);
  const queries = useQueryClient();
  const [edited, setEdited] = useState<Partial<Values>>({});
  if (settings.status === "loading") return <Text style={{ color: theme.colors.foregroundMuted }}>reading…</Text>;
  if (settings.status !== "ready") {
    return (
      <SettingsSection title="Store">
        <SettingsCard>
          <SettingsAction
            label="The settings could not be read"
            hint={settings.error}
            actionLabel={settings.status === "invalid" ? "Reset" : "Try again"}
            onPress={() => void (settings.status === "invalid" ? settings.reset() : settings.reload())}
          />
        </SettingsCard>
      </SettingsSection>
    );
  }

  const { values, revision, saving, saveError } = settings;
  const next = { ...values, ...edited };
  const isChanged = next.installDir !== values.installDir || next.dataDir !== values.dataDir;
  const save = async () => {
    // an open panel reads again, from the engine and store now named
    if (await settings.save({ ...next, installDir: next.installDir.trim(), dataDir: next.dataDir.trim() }, revision)) {
      setEdited({});
      await queries.invalidateQueries();
    }
  };
  return (
    <SettingsSection title="Store">
      <SettingsCard>
        <SettingsInput
          label="Install folder"
          hint={HINT}
          initialValue={values.installDir}
          disabled={saving}
          onChangeText={(installDir) => setEdited((before) => ({ ...before, installDir }))}
        />
        <SettingsInput
          label="Data folder"
          hint={HINT}
          initialValue={values.dataDir}
          disabled={saving}
          onChangeText={(dataDir) => setEdited((before) => ({ ...before, dataDir }))}
        />
        <SettingsAction
          label="Save both folders"
          error={saveError}
          actionLabel="Save"
          disabled={saving || !isChanged}
          onPress={() => void save()}
        />
      </SettingsCard>
    </SettingsSection>
  );
}

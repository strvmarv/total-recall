import { type PluginSurfaceProps, useSettings } from "@getpaseo/plugin/client";
import { SettingsAction, SettingsCard, SettingsInput, SettingsSection, SettingsSwitch } from "@getpaseo/plugin/client/ui";
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { Text } from "react-native";
import { storeSettings } from "../shared/settings";
import { DEFAULT_TEMPLATES } from "../shared/work.js";

const HINT = "Leave empty to use what the agents use";

type Values = {
  installDir: string;
  dataDir: string;
  issues: boolean;
  pullRequests: boolean;
  issueTemplate: string;
  pullTemplate: string;
};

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
  const isChanged = (Object.keys(next) as (keyof Values)[]).some((name) => next[name] !== values[name]);
  const set = <Name extends keyof Values>(name: Name, value: Values[Name]) =>
    setEdited((before) => ({ ...before, [name]: value }));
  const save = async () => {
    // an open panel reads again, from the engine and store now named
    const trimmed = {
      ...next,
      installDir: next.installDir.trim(),
      dataDir: next.dataDir.trim(),
      issueTemplate: next.issueTemplate.trim(),
      pullTemplate: next.pullTemplate.trim(),
    };
    if (await settings.save(trimmed, revision)) {
      setEdited({});
      await queries.invalidateQueries();
    }
  };
  return (
    <>
      <SettingsSection title="Store">
        <SettingsCard>
          <SettingsInput
            label="Install folder"
            hint={HINT}
            initialValue={values.installDir}
            disabled={saving}
            onChangeText={(text) => set("installDir", text)}
          />
          <SettingsInput
            label="Data folder"
            hint={HINT}
            initialValue={values.dataDir}
            disabled={saving}
            onChangeText={(text) => set("dataDir", text)}
          />
        </SettingsCard>
      </SettingsSection>
      <SettingsSection title="Work">
        <SettingsCard>
          <SettingsSwitch
            label="List pull requests"
            hint="Read from github.com with your gh"
            value={next.pullRequests}
            disabled={saving}
            onValueChange={(on) => set("pullRequests", on)}
          />
          <SettingsSwitch
            label="List issues"
            hint="Read from github.com with your gh"
            value={next.issues}
            disabled={saving}
            onValueChange={(on) => set("issues", on)}
          />
          <SettingsInput
            label="Prompt for an issue"
            hint={`Empty means: ${DEFAULT_TEMPLATES.issue}. {title} is also understood.`}
            initialValue={values.issueTemplate}
            disabled={saving}
            onChangeText={(text) => set("issueTemplate", text)}
          />
          <SettingsInput
            label="Prompt for a pull request"
            hint={`Empty means: ${DEFAULT_TEMPLATES.pull}. {title} is also understood.`}
            initialValue={values.pullTemplate}
            disabled={saving}
            onChangeText={(text) => set("pullTemplate", text)}
          />
          <SettingsAction
            label="Save the settings"
            error={saveError}
            actionLabel="Save"
            disabled={saving || !isChanged}
            onPress={() => void save()}
          />
        </SettingsCard>
      </SettingsSection>
    </>
  );
}

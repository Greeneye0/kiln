// Settings > Mods & profiles: updating mods by themselves (off), and the second switch for mods a server and its
// players need in the same version.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useDistribution } from "../api/hooks";
import { useT } from "../i18n";
import { SettingRow } from "../pages/settings/parts";
import { Toggle } from "../ui";
import * as api from "./api";
import { setChoice } from "./flows";

export const useAutomaticSettings = () => {
  const direct = useDistribution() === "direct";
  return useQuery({ queryKey: ["mod_updates_settings"], queryFn: api.settings, enabled: direct, retry: false });
};

export function AutoUpdateRows() {
  const t = useT();
  const qc = useQueryClient();
  const q = useAutomaticSettings();
  const choices = q.data?.choices;
  // with choices that cannot be saved (a newer launcher wrote them), the switches say why and do nothing
  const trouble = q.data?.trouble === "newer" ? t("modInstall.settings.newer") : q.data?.trouble === "unreadable" ? t("modInstall.settings.unreadable") : null;
  if (!q.data) return null;
  return (
    <>
      <SettingRow id="autoUpdates" htmlFor="st-auto-updates" hint={trouble ?? undefined}
        control={<Toggle id="st-auto-updates" checked={choices?.automatic === true} disabled={q.data.trouble === "newer"}
          onChange={(on) => void setChoice(qc, { what: "automatic", on })} />} />
      {choices?.automatic && (
        <SettingRow id="autoShared" htmlFor="st-auto-shared"
          control={<Toggle id="st-auto-shared" checked={choices.sharedToo} disabled={q.data.trouble === "newer"}
            onChange={(on) => void setChoice(qc, { what: "sharedToo", on })} />} />
      )}
    </>
  );
}

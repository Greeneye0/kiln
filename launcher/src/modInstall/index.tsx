// Installing mod updates: everything the rest of the launcher takes from here. A build without the self-update (Nexus
// Mods) is built with ./off.tsx in this file's place (vite.config.ts) and without the `modInstall` words.
import type { QueryClient } from "@tanstack/react-query";
import type { GameId } from "../api/commands";
import { t } from "../i18n";
import type { Distribution } from "../api/commands";
import { runAutomatic, applyWaitingBeforePlay } from "./flows";

export { DeckAutoUpdateRows, deckHasPage, DeckModUpdate, deckPageActions, deckRowBadge, deckRowWords, DeckUpdateButtons, DeckUpdateList, useAskedPage } from "./DeckUpdates";
export { ModUpdateHost } from "./Host";
export { historyItems, UpdateAll, UpdateNews } from "./ListStrip";
export { BackAfterFailure, DetailsUpdate, RowUpdate, rowButton, rowSays } from "./RowUpdate";
export { AutoUpdateRows, useAutomaticSettings } from "./Settings";
export { rentedTaken, rentedWrote, ServerRowUpdate, ServerUpdates, useRentedHandOver, useServerModInstall } from "./Server";
/** The Deck's daily check: that UI had none before mods could be updated in it. */
export { ModUpdatesWatcher as DeckUpdatesWatcher } from "../shell/modUpdates";
export { useModInstall, type ModInstall, type RowMod } from "./useModInstall";

/** Play's first step (shell/play.ts): what waited for the game goes in. */
export const beforePlay = (gameId: GameId, qc?: QueryClient) => applyWaitingBeforePlay(gameId, qc);

/** After the daily check (shell/modUpdates.tsx). */
export const afterDailyCheck = (qc: QueryClient, gameId: GameId) => runAutomatic(qc, gameId);

/** Under "3 mods have an update" after a check (shell/modUpdates.tsx). */
export const foundDetail = () => t("modInstall.toast.found");

/** Under the field that says where a mod is published (shell/modUpdates.tsx). */
export const whereHint = (dist: Distribution | null) => t(dist === "direct" ? "modInstall.whereHint" : "shell.modUpdates.whereHint");

/** The long help of "Check for mod updates once a day" (pages/settings/searchIndex.ts). `nexus`: Nexus Mods is one of
 *  the places a check reads. */
export const dailyCheckHelp = (dist: Distribution | null, nexus: boolean) =>
  t(dist === "direct" ? "modInstall.settings.checkMore" : nexus ? "settings.launcher.dailyUpdatesHint" : "settings.launcher.dailyUpdatesHintNoNexus");

/** The settings page's search entries for the rows of [`AutoUpdateRows`]. */
export function settingsItems(dist: Distribution | null): { id: string; label: string; hint: string; words: string[] }[] {
  if (dist !== "direct") return [];
  return [
    { id: "autoUpdates", label: t("modInstall.settings.automatic"), hint: t("modInstall.settings.automaticHint"), words: ["update", "automatic"] },
    { id: "autoShared", label: t("modInstall.settings.shared"), hint: t("modInstall.settings.sharedHint"), words: ["update", "server"] },
  ];
}

// ./index.tsx for a build that installs no mod updates (Nexus Mods): the same names, doing nothing, or saying what such
// a build can do. vite.config.ts puts this file in its place; the type check holds the two to the same shape.
import { t } from "../i18n";
import type * as On from "./index";

export const ModUpdateHost: typeof On.ModUpdateHost = () => null;
export const DeckAutoUpdateRows: typeof On.DeckAutoUpdateRows = () => null;
export const DeckModUpdate: typeof On.DeckModUpdate = () => null;
export const DeckUpdateButtons: typeof On.DeckUpdateButtons = () => null;
export const DeckUpdateList: typeof On.DeckUpdateList = () => <></>;
export const DeckUpdatesWatcher: typeof On.DeckUpdatesWatcher = () => null;
export const useAskedPage: typeof On.useAskedPage = () => {};
export const deckPageActions: typeof On.deckPageActions = () => [];
export const deckHasPage: typeof On.deckHasPage = () => false;
export const deckRowWords: typeof On.deckRowWords = () => [];
export const deckRowBadge: typeof On.deckRowBadge = () => null;
export const UpdateAll: typeof On.UpdateAll = () => null;
export const UpdateNews: typeof On.UpdateNews = () => null;
export const historyItems: typeof On.historyItems = () => [];
export const DetailsUpdate: typeof On.DetailsUpdate = () => null;
export const BackAfterFailure: typeof On.BackAfterFailure = () => null;
export const RowUpdate: typeof On.RowUpdate = () => <></>;
export const rowSays: typeof On.rowSays = () => false;
export const rowButton: typeof On.rowButton = () => false;
export const AutoUpdateRows: typeof On.AutoUpdateRows = () => null;
export const useAutomaticSettings: () => { data?: { choices: { automatic: boolean; servers?: string[] } } } = () => ({ data: undefined });
export const useModInstall: typeof On.useModInstall = () => null;
export const useServerModInstall: typeof On.useServerModInstall = () => null;
export const ServerUpdates: typeof On.ServerUpdates = () => null;
export const ServerRowUpdate: typeof On.ServerRowUpdate = ({ fallback }) => <>{fallback}</>;
export const useRentedHandOver: typeof On.useRentedHandOver = () => ({ ready: undefined, back: undefined });
export const rentedTaken: typeof On.rentedTaken = () => {};
export const rentedWrote: typeof On.rentedWrote = async () => {};
export const beforePlay: typeof On.beforePlay = async () => {};
export const afterDailyCheck: typeof On.afterDailyCheck = async () => {};
export const foundDetail: typeof On.foundDetail = () => t("shell.modUpdates.foundDetail");
export const settingsItems: typeof On.settingsItems = () => [];
export const whereHint: typeof On.whereHint = () => t("shell.modUpdates.whereHint");
export const dailyCheckHelp: typeof On.dailyCheckHelp = (_dist, nexus) =>
  t(nexus ? "settings.launcher.dailyUpdatesHint" : "settings.launcher.dailyUpdatesHintNoNexus");
export type { ModInstall, RowMod } from "./index";

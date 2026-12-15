// One opt-in offer per user operation. Nothing here runs when a profile is read, refreshed or launched.
import type { QueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import { qk } from "../api/hooks";
import { greeneyeText } from "./mods";
import { t } from "../i18n";
import { toast } from "../ui";
import { runRuntimeChange } from "./runtimeChange";

type Item = Pick<api.LibraryRef, "kind" | "id"> & { name?: string };

export function greeneyeBatch(items: Item[]) {
  const names = new Map<string, string>();
  for (const item of items) if (item.kind === "greeneye") names.set(item.id, item.name && item.name !== item.id ? `${item.name} (${item.id})` : item.id);
  return [...names.values()];
}

export function greeneyeOffer(status: api.GameStatus, names: string[]) {
  const { greeneye, greeneyeCanApply, receipt, repairBlocked } = status.runtime;
  if (!greeneye || !receipt || !names.length) return null;
  const action = greeneye === "off" ? t("companions.install") : t("companions.repair");
  const waiting = status.running || status.steamUpdating;
  const canApply = greeneye !== "unverified" && greeneyeCanApply === true && !waiting && !repairBlocked;
  const checkRuntime = greeneye !== "unverified" && greeneyeCanApply !== true && !waiting && !repairBlocked ? t("companions.unverified") : "";
  const detail = [t("companions.affected", { mods: names.join(", ") }), greeneyeText(greeneye),
    greeneye === "missing" ? t("companions.quarantine") : "", waiting ? t("companions.wait") : repairBlocked || checkRuntime].filter(Boolean).join(" ");
  return { issue: greeneye, version: receipt.runtime.version, detail, action, canApply };
}

export async function offerGreeneye(qc: QueryClient, game: api.GameInstall, items: Item[]) {
  const names = greeneyeBatch(items);
  if (!names.length) return;
  try {
    const status = await api.gameStatus(game.id);
    qc.setQueryData(qk.gameStatus(game.id), status);
    const offer = greeneyeOffer(status, names);
    if (!offer) return;
    const { issue, version, detail, action, canApply } = offer;
    const apply = () => void runRuntimeChange(qc, game, action, version, t("companions.done"),
      () => api.runtimeInstall(game.id, version, { greeneye: issue }));
    toast.info(canApply ? action : greeneyeText(issue), detail, { ms: 0,
      actions: canApply ? [{ label: action, onClick: apply }, { label: t("common.cancel"), onClick: () => {} }] : [] });
  } catch (e) { toast.error(e, t("companions.unverified")); }
}

export function offerAdded(qc: QueryClient, game: api.GameInstall, report: api.AddReport) {
  const items = report.profileId ? [...report.added, ...report.already] : [...report.import.imported, ...report.import.existing];
  void offerGreeneye(qc, game, items);
}

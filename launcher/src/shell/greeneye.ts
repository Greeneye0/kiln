// One opt-in offer per user operation. Nothing here runs when a profile is read, refreshed or launched.
import type { QueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import { acceptStatus, qk } from "../api/hooks";
import { greeneyeText } from "./mods";
import { GREENEYE_DLL, GREENEYE_PART } from "./parts";
import { t } from "../i18n";
import { toast } from "../ui";
import { runRuntimeChange } from "./runtimeChange";

type Item = Pick<api.LibraryRef, "kind" | "id"> & { name?: string };

export interface RuntimeGreeneyeAction {
  issue: Exclude<api.GreeneyeIssue, "unverified">;
  version: string;
  action: string;
  detail: string;
  disabled: boolean;
  reason?: string;
}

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

/** Narrow confirmed GreenEye activation/repair route for RuntimePage when backend evidence permits it:
 *  changes only kiln-greeneye.dll and the greeneye part choice, leaving other runtime parts, configs and settings alone. */
export function runtimeGreeneyeAction(
  st: api.InstallState | undefined,
  opts: { running?: boolean; steamUpdating?: boolean; busy?: boolean; hasBundle?: boolean } = {},
): RuntimeGreeneyeAction | null {
  if (!st?.installed || !st.receipt) return null;
  if (st.proxy?.kind === "shroudforge" || st.repairBlocked) return null;
  const issue = st.greeneye;
  if (!issue || issue === "unverified" || st.greeneyeCanApply !== true) return null;
  if (opts.hasBundle === false) return null;
  if ((st.modified ?? []).some((p) => p.toLowerCase() !== GREENEYE_DLL)) return null;
  const action = issue === "off" ? t("companions.install") : t("companions.repair");
  const waiting = !!opts.running || !!opts.steamUpdating;
  const disabled = waiting || !!opts.busy;
  const reason = opts.running ? t("runtime.running")
    : opts.steamUpdating ? t("runtime.updating")
    : opts.busy ? t("shell.runtimeChange.alreadyRunning")
    : undefined;
  const sentence = (s: string) => /[.!?。！？]$/.test(s) ? s : `${s}.`;
  const waitDetail = opts.running ? t("runtime.runningText")
    : opts.steamUpdating ? t("runtime.updatingText")
    : opts.busy ? sentence(t("shell.runtimeChange.alreadyRunning"))
    : "";
  const detail = [
    sentence(greeneyeText(issue)),
    issue === "missing" ? t("companions.quarantine") : "",
    t("companions.runtimeNarrowHint"),
    waitDetail,
  ].filter(Boolean).join(" ");
  return { issue, version: st.receipt.runtime.version, action, detail, disabled, reason };
}

export function applyRuntimeGreeneye(
  qc: QueryClient,
  game: api.GameInstall,
  act: Pick<RuntimeGreeneyeAction, "issue" | "version" | "action">,
) {
  return runRuntimeChange(
    qc,
    game,
    act.action,
    act.version,
    t("companions.done"),
    () => api.runtimeInstall(game.id, act.version, { greeneye: act.issue }),
    undefined,
    { narrowPart: GREENEYE_PART },
  );
}

export async function offerGreeneye(qc: QueryClient, game: api.GameInstall, items: Item[]) {
  const names = greeneyeBatch(items);
  if (!names.length) return;
  try {
    const key = qk.gameStatus(game.id);
    const seen = qc.getQueryState(key)?.dataUpdateCount;
    const status = await api.gameStatus(game.id);
    // a status that arrived during this read stays
    if (qc.getQueryState(key)?.dataUpdateCount === seen) acceptStatus(qc, key, status);
    const offer = greeneyeOffer(status, names);
    if (!offer) return;
    const { issue, version, detail, action, canApply } = offer;
    const apply = () => {
      if (issue === "unverified") return;
      void applyRuntimeGreeneye(qc, game, { issue, version, action });
    };
    toast.info(canApply ? action : greeneyeText(issue), detail, { ms: 0,
      actions: canApply ? [{ label: action, onClick: apply }, { label: t("common.cancel"), onClick: () => {} }] : [] });
  } catch (e) { toast.error(e, t("companions.unverified")); }
}

export function offerAdded(qc: QueryClient, game: api.GameInstall, report: api.AddReport) {
  const items = report.profileId ? [...report.added, ...report.already] : [...report.import.imported, ...report.import.existing];
  void offerGreeneye(qc, game, items);
}

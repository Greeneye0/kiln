// A runtime change (install, update, rollback, uninstall) as one task, shared by Runtime and Play's Install Kiln: the
// change is kept per game (useRuntimeChanges), so its outcome outlives the page and Play shows a failure; a finished
// install puts its receipt into the cached status at once (re-hashing for a fresh status takes a while).
import type { QueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import type { GameInstall, InstallReceipt, InstallState, RuntimeBundle } from "../api/commands";
import { invalidateGame, qk, useRuntimeChanges, type RuntimeChange } from "../api/hooks";
import { installNote, runTask, toast, useToasts } from "../ui";
import { notifyInstall } from "./notices";
import { blockedLine } from "./RuntimeFailure";
import { asHalfInstalled, halfInstalled } from "./runtimeFiles";
import { GREENEYE_DLL, GREENEYE_PART, partsWithout } from "./parts";
import { confirmRollbackVoxelSafety } from "./sfiWarnings";
import { compareKilnVersions } from "./voxelGuard";
import { t } from "../i18n";

/** `a` is older than `b`. runtime_list sorts newest first (the version, its build date, then when the bundle was
 *  built), so the list decides; a version not in it compares by version and build date. Never by the git id: two
 *  builds of one day differ only in when they were built. */
export function isOlder(a: string, b: string, list: RuntimeBundle[]): boolean {
  const i = list.findIndex((x) => x.version === a), j = list.findIndex((x) => x.version === b);
  if (i >= 0 && j >= 0) return i > j;
  const order = compareKilnVersions(a, b);
  if (order != null && order !== 0) return order < 0;
  const key = (v: string) => { const [base, build = ""] = v.split("+"); return { n: base.split("-")[0].split(".").map(Number), date: build.split(".")[0] }; };
  const [x, y] = [key(a), key(b)];
  for (let k = 0; k < 3; k++) if ((x.n[k] ?? 0) !== (y.n[k] ?? 0)) return (x.n[k] ?? 0) < (y.n[k] ?? 0);
  return x.date < y.date;
}

/** Runs `start` (a TaskId command) as the game's runtime change. True when it finished; false when it failed (the
 *  error is toasted and kept in useRuntimeChanges). `lead`: a line before the done toast's own (why it ran).
 *  `opts.narrowPart`: when only one part (GreenEye support) changed, preserve unrelated missingParts/upgradeAvailable
 *  until the backend status refresh completes. */
export async function runRuntimeChange(qc: QueryClient, game: GameInstall, what: string, version: string | null, label: string,
  start: () => Promise<string>, lead?: string, opts?: { narrowPart?: string }): Promise<boolean> {
  const { put } = useRuntimeChanges.getState();
  const gid = game.id;
  if (useRuntimeChanges.getState().last[gid]?.state === "running") {
    toast.info(t("shell.runtimeChange.alreadyRunning"));
    return false;
  }
  // an earlier try that left the game half installed: a try that does not go through leaves it so
  const earlier = useRuntimeChanges.getState().last[gid];
  const wasHalf = earlier?.state === "failed" && halfInstalled(earlier.error);
  const base: RuntimeChange = { what, version, taskId: null, state: "running", error: null, at: Date.now() };
  put(gid, base);
  let ok = false;
  try {
    // the error toast is said here: a file Windows refused (an antivirus, inbox 92) has plain words as its title
    const detail = (x: api.InstallResult | api.UninstallResult | null) => [lead, installNote(x)].filter(Boolean).join(" ") || undefined;
    const r = await runTask<api.InstallResult | api.UninstallResult | null>(async () => { const id = await start(); put(gid, { ...base, taskId: id }); return id; }, { done: label, detail, quiet: true });
    notifyInstall(r);
    put(gid, { ...(useRuntimeChanges.getState().last[gid] ?? base), state: "done" });
    if (r && "runtime" in r) {
      // an install leaves no default part out unless the player turned it off: nothing is missing after it. No offer
      // until the fresh status names one: the backend decides it (a release build offers only the Kiln it ships, never a
      // newer test build's left in the Library; src-tauri state.rs runtime_policy), and the newest bundle here made Play's
      // Update game banner offer that one for a moment (0.2.0-dev.31.12)
      const hasGreeneye = r.runtime.components.includes(GREENEYE_PART) || r.files.some((f) => f.path.toLowerCase() === GREENEYE_DLL);
      const turnedOffGreeneye = !hasGreeneye && (r.runtime.deselected?.includes(GREENEYE_PART) ?? false);
      const narrow = opts?.narrowPart;
      const fix = (s: InstallState | undefined): InstallState | undefined => s && {
        ...s, installed: true, receipt: r,
        greeneye: hasGreeneye ? undefined : turnedOffGreeneye ? "off" : s.greeneye === "off" ? "off" : undefined,
        greeneyeCanApply: hasGreeneye ? undefined : s.greeneye === "off" ? s.greeneyeCanApply : undefined,
        modified: narrow === GREENEYE_PART ? (s.modified ?? []).filter((f) => f.toLowerCase() !== GREENEYE_DLL) : [],
        missingFiles: narrow === GREENEYE_PART ? (s.missingFiles ?? []).filter((f) => f.toLowerCase() !== GREENEYE_DLL) : [],
        repairBlocked: narrow ? s.repairBlocked : undefined,
        upgradeAvailable: narrow ? s.upgradeAvailable : null,
        missingParts: narrow ? (s.missingParts ?? []).filter((p) => p !== narrow) : [],
      };
      qc.setQueryData<InstallState>(qk.runtimeStatus(gid), fix);
      qc.setQueryData<api.GameStatus>(qk.gameStatus(gid), (s) => s && { ...s, runtime: fix(s.runtime)! });
    }
    ok = true;
  } catch (e) {
    const got = api.toKilnError(e);
    const err = wasHalf ? asHalfInstalled(got) : got;
    // the player's Cancel is no failure to show: the game is as it was. Half installed, that stays said (Play refuses)
    if (err.code === "canceled" && wasHalf) put(gid, earlier!);
    else if (err.code === "canceled" && halfInstalled(err)) put(gid, { ...base, state: "failed", error: err });
    else if (err.code === "canceled") useRuntimeChanges.getState().clear(gid);
    else {
      toast.error(err, blockedLine(err, game.platform) ?? undefined);
      put(gid, { ...(useRuntimeChanges.getState().last[gid] ?? base), state: "failed", error: err });
    }
  }
  invalidateGame(qc, gid);
  // the launcher's own runtime may have been downloaded for it, or a part of it
  qc.invalidateQueries({ queryKey: qk.runtimeList });
  qc.invalidateQueries({ queryKey: ["engine_status", gid] });
  qc.invalidateQueries({ queryKey: ["doctor_scan", gid] });
  return ok;
}

/** A refused Play whose proxy was replaced by EMF or UAL, or whose Kiln an install left half installed: keep the reason,
 *  with a shortcut to Runtime's Repair. */
export function notifyRuntimeRepair(e: unknown, open: () => void): boolean {
  const k = api.toKilnError(e);
  if (k.code === "refused" && halfInstalled(k)) {
    useToasts.getState().push({ kind: "err", title: t("shell.play.halfInstalled"), actions: [{ label: t("runtime.repair"), onClick: open }] });
    return true;
  }
  const d = k.detail as { ualOverProxy?: unknown; emfOverProxy?: unknown; repairBlocked?: unknown } | null | undefined;
  if (k.code !== "refused" || (d?.ualOverProxy !== true && d?.emfOverProxy !== true) || d?.repairBlocked === true) return false;
  useToasts.getState().push({ kind: "err", title: d?.emfOverProxy === true ? t("shell.notices.emfLoaderReplacedKiln") : k.message, actions: [{ label: t("runtime.repair"), onClick: open }] });
  return true;
}

/** Install (or update to, roll back to, or change parts of) `b` in the game, as Runtime's buttons do. */
export async function installBundle(qc: QueryClient, game: GameInstall, b: RuntimeBundle, bundles: RuntimeBundle[], current: string | null, opts: api.InstallOptions = {}, whatOverride?: string) {
  if (game.kind === "client" && current !== b.version && !(await confirmRollbackVoxelSafety(game.id, b.version))) return false;
  const back = !!current && b.version !== current && isOlder(b.version, current, bundles);
  const what = whatOverride ?? (!current ? t("shell.runtimeChange.installOf", { version: b.version }) : back ? t("shell.runtimeChange.rollbackTo", { version: b.version }) : t("shell.runtimeChange.updateTo", { version: b.version }));
  return runRuntimeChange(qc, game, what, b.version, t("shell.play.kilnInstalled", { version: b.version }),
    () => (back && opts.components == null && !opts.switchFromShroudforge
      ? api.runtimeRollback(game.id, b.version) : api.runtimeInstall(game.id, b.version, opts)));
}

/** Update game: `version` (the launcher's newer Kiln, or a switch back's) into the game through the ordinary install. No
 *  explicit parts: the backend keeps the game's parts and adds the ones that are new or became defaults, unless the
 *  player turned them off (passing the receipt's list froze it and skipped new parts). A DLL Windows refused (an
 *  antivirus, inbox 92) is said in its plain words. The one path of the update notice's Update game, its install by
 *  itself after an update (`lead`: why it ran) and (0.2.0-dev.31.12) Play's Update game banner. */
export async function updateGame(qc: QueryClient, game: GameInstall, version: string, lead?: string) {
  if (game.kind === "client" && !(await confirmRollbackVoxelSafety(game.id, version))) return false;
  return runRuntimeChange(qc, game, t("shell.runtimeChange.updateTo", { version }), version, t("shell.play.kilnInstalled", { version }),
    () => api.runtimeInstall(game.id, version, {}), lead);
}

/** "Install without <part>" (GreenEye support, when an antivirus blocks or removes kiln-greeneye.dll): `b` again with the
 *  parts the game would get less that one, as an explicit choice the backend keeps (runtime.deselected), so later
 *  updates leave it out too. */
export function installWithout(qc: QueryClient, game: GameInstall, b: RuntimeBundle, bundles: RuntimeBundle[], receipt: InstallReceipt | null, part: string) {
  return installBundle(qc, game, b, bundles, receipt?.runtime.version ?? null, { components: partsWithout(b, game.kind, receipt, part), without: [part] });
}

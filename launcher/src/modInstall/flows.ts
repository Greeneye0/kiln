// What the buttons do. A click on Update plans that mod and goes on by itself unless something needs an answer
// (`needsAnswer`), and only then a window opens. Everything that changes a profile reads it again afterwards.
import type { QueryClient } from "@tanstack/react-query";
import { create } from "zustand";
import * as commands from "../api/commands";
import type { GameId, KilnError, ProfileId } from "../api/commands";
import { qk } from "../api/hooks";
import { t } from "../i18n";
import { runTask, toast } from "../ui";
import * as api from "./api";
import { keyOf, type Outcome, type Plan, type Ready, type Switched, type UndoPreview, type UpdateResult } from "./api";

/** The profile on screen. `flush` saves what the list still holds back, before anything reads the profile. */
export interface Target { gameId: GameId; profile: ProfileId; flush: () => Promise<boolean> }

export type Win =
  /** `mods` null: Update all. `plan` or `result` given: the window starts there. */
  | { kind: "update"; at: Target; mods: string[] | null; plan?: Plan; result?: UpdateResult }
  /** A mod that needs a newer Kiln. */
  | { kind: "kiln"; at: Target; blocked: api.Blocked }
  | { kind: "undo"; at: Target; history: number; preview: UndoPreview }
  | { kind: "history"; at: Target };

interface Store {
  win: Win | null;
  /** Counts the windows opened: each one starts with its own state. */
  seq: number;
  /** `<profile>/<kind>/<id>`: what its row is doing. */
  busy: Record<string, "checking" | "updating">;
  show: (win: Win | null) => void;
  mark: (profile: ProfileId, keys: string[], state: "checking" | "updating" | null) => void;
}

export const useModInstallStore = create<Store>((set) => ({
  win: null,
  seq: 0,
  busy: {},
  show: (win) => set((s) => ({ win, seq: s.seq + 1 })),
  mark: (profile, keys, state) => set((s) => {
    const busy = { ...s.busy };
    for (const k of keys) if (state) busy[`${profile}/${k}`] = state; else delete busy[`${profile}/${k}`];
    return { busy };
  }),
}));
const store = () => useModInstallStore.getState();
export const openWindow = (win: Win) => store().show(win);
export const closeWindow = () => store().show(null);

export const ROWS_KEY = "mod_updates_rows";

/** After anything that changed a profile, the Library or the choices. */
export function refresh(qc: QueryClient, profile?: ProfileId) {
  const keys: (readonly unknown[])[] = [[ROWS_KEY], ["mod_updates_history"], ["library_list"], qk.profiles, ["profile_resolve"], ["found_scan"], ["cook_plan"], ["mod_updates_settings"]];
  if (profile) keys.push(qk.profile(profile));
  else keys.push(["profile_get"]);
  return Promise.all(keys.map((queryKey) => qc.invalidateQueries({ queryKey })));
}

/** Something only the player can decide: another mod changes too, Kiln can't tell whether it fits, a server and its
 *  players need the same version, the profile belongs to a server, or the mod's data is too big to copy. */
export function needsAnswer(plan: Plan, key: string): boolean {
  const group = plan.groups.find((g) => g.mods.some((m) => keyOf(m) === key));
  return !group || plan.groups.length > 1 || group.mods.length > 1 || plan.serverBound
    || group.mods.some((m) => m.fit !== "compatible" || m.sharedWithServer || m.dataTooBig);
}

const notesOf = (s: Switched) => [...s.notes, ...s.notActivated].join(" ");

/** The message after updates went in, with Undo. */
function sayUpdated(qc: QueryClient, at: Target, done: Switched[], keepsNone = false) {
  const mods = done.flatMap((s) => s.mods);
  if (!mods.length) return;
  const title = mods.length === 1 ? t("modInstall.toast.updatedOne", { name: mods[0].name, version: mods[0].to.version })
    : t("modInstall.toast.updatedMany", { count: mods.length });
  const last = done.filter((s) => s.history > 0);
  // one update can be taken back from here; several are listed in "What changed", each with its own Undo
  const actions = keepsNone || !last.length ? undefined
    : last.length === 1 ? [{ label: t("common.undo"), onClick: () => void goBack(qc, at, last[0].history) }]
      : [{ label: t("modInstall.history.open"), onClick: () => openWindow({ kind: "history", at }) }];
  toast.ok(title, done.map(notesOf).filter(Boolean).join(" ") || undefined, { actions });
}

/** "Ready. It goes in when you close the game.", with Cancel. */
function sayWaiting(qc: QueryClient, waiting: Ready[]) {
  for (const r of waiting)
    toast.info(t("modInstall.waiting"), r.mods.map((m) => `${m.name} ${m.to.version}`).join(", "),
      { actions: [{ label: t("common.cancel"), onClick: () => void cancelWaiting(qc, r.profile, r.group) }] });
}

/** Says how an update ended: messages when everything went in or waits, else the window with what did not. */
export function sayResult(qc: QueryClient, at: Target, result: UpdateResult, keepsNone: boolean, plan?: Plan) {
  if (result.asks.length || result.outcomes.some((o) => o.state === "failed")) {
    openWindow({ kind: "update", at, mods: null, plan, result });
    return;
  }
  sayUpdated(qc, at, result.outcomes.filter((o): o is Extract<Outcome, { state: "updated" }> => o.state === "updated"), keepsNone);
  sayWaiting(qc, result.outcomes.filter((o): o is Extract<Outcome, { state: "waiting" }> => o.state === "waiting"));
}

/** Downloads and switches the plan's groups. Null: it was canceled or could not start (said). */
export async function runPlan(qc: QueryClient, at: Target, plan: Plan, groups: string[] | null): Promise<UpdateResult | null> {
  const keys = plan.groups.filter((g) => !groups || groups.includes(g.id)).flatMap((g) => g.mods.map(keyOf));
  store().mark(at.profile, keys, "updating");
  try {
    return await runTask<UpdateResult>(() => api.update(at.gameId, plan, groups), { failed: t("modInstall.failedTitle") });
  } catch {
    return null;
  } finally {
    await refresh(qc, at.profile).catch(() => {});
    store().mark(at.profile, keys, null);
  }
}

/** The Update button of one mod. */
export async function updateOne(qc: QueryClient, at: Target, key: string) {
  if (store().busy[`${at.profile}/${key}`]) return;
  store().mark(at.profile, [key], "checking");
  let plan: Plan;
  try {
    if (!(await at.flush())) return;
    plan = await api.plan(at.gameId, at.profile, [key], []);
  } catch (e) {
    toast.error(e, t("modInstall.failedTitle"));
    return;
  } finally {
    store().mark(at.profile, [key], null);
  }
  if (needsAnswer(plan, key)) {
    openWindow({ kind: "update", at, mods: [key], plan });
    return;
  }
  const result = await runPlan(qc, at, plan, null);
  if (result) sayResult(qc, at, result, plan.keepsNone, plan);
}

export async function cancelWaiting(qc: QueryClient, profile: ProfileId, group: string) {
  try {
    if (await api.cancel(profile, group)) toast.info(t("modInstall.toast.canceled"));
    else toast.info(t("modInstall.toast.notWaiting"));
  } catch (e) {
    toast.error(e, t("modInstall.failedTitle"));
  }
  await refresh(qc, profile).catch(() => {});
}

/** Undo: at once when nothing needs an answer, else the window asks about the mods' data. */
export async function goBack(qc: QueryClient, at: Target, history: number) {
  try {
    if (!(await at.flush())) return;
    const preview = await api.undoPreview(history);
    if (!preview.possible || preview.mods.some((m) => m.data === "changed" || m.data === "noCopy")) {
      openWindow({ kind: "undo", at, history, preview });
      return;
    }
  } catch (e) {
    toast.error(e, t("modInstall.undo.failed"));
    return;
  }
  await undoNow(qc, at, history, []);
}

/** -> true when it went back (an error is said). */
export async function undoNow(qc: QueryClient, at: Target, history: number, dataFromBefore: string[]): Promise<boolean> {
  try {
    const done = await api.undo(at.gameId, history, dataFromBefore);
    const one = done.mods.length === 1 ? done.mods[0] : null;
    const title = !one ? t("modInstall.toast.wentBackMany") : one.version ? t("modInstall.toast.wentBack", { name: one.name, version: one.version })
      : t("modInstall.toast.removed", { name: one.name });
    toast.ok(title, [...done.notes, ...done.notActivated].join(" ") || undefined);
    await refresh(qc, at.profile);
    return true;
  } catch (e) {
    toast.error(e, t("modInstall.undo.failed"));
    await refresh(qc, at.profile).catch(() => {});
    return false;
  }
}

/** "Manage it myself" and back. */
export async function manage(qc: QueryClient, profile: ProfileId, mod: { kind: api.Offer["kind"]; id: string }, on: boolean) {
  try {
    await api.manage(profile, mod.kind, mod.id, on);
  } catch (e) {
    toast.error(e, t("modInstall.failedTitle"));
  }
  await refresh(qc, profile).catch(() => {});
}

export async function setChoice(qc: QueryClient, change: api.Change) {
  try {
    await api.set(change);
  } catch (e) {
    toast.error(e, t("modInstall.settings.notSaved"));
  }
  await refresh(qc).catch(() => {});
}

/** What waited for the game went in (or could not): after it closed, or at Play. */
export function sayApplied(qc: QueryClient, outcomes: Outcome[]) {
  for (const o of outcomes) {
    if (o.state === "updated")
      toast.ok(t("modInstall.toast.afterClose", { names: o.mods.map((m) => `${m.name} ${m.to.version}`).join(", ") }), notesOf(o) || undefined);
    else if (o.state === "failed") toast.error({ ...o.error } satisfies KilnError, t("modInstall.toast.notApplied", { names: o.names.join(", ") }));
  }
  if (outcomes.some((o) => o.state !== "waiting")) void refresh(qc);
}

/** Play's first step: what waited goes in before the game reads its mods. Never stops the start. */
export async function applyWaitingBeforePlay(gameId: GameId, qc?: QueryClient): Promise<void> {
  try {
    const outcomes = await api.applyQueued(gameId);
    if (qc) sayApplied(qc, outcomes);
  } catch (e) {
    // "unsupported": this build installs no updates (the Nexus Mods build)
    if ((e as KilnError).code !== "unsupported") toast.error(e, t("modInstall.toast.notAppliedAll"));
  }
}

/** After the daily check: the mods set to Automatic that may go in by themselves. Play cancels it. */
export async function runAutomatic(qc: QueryClient, gameId: GameId) {
  try {
    const profile = await commands.profileActive(gameId).then((a) => a?.profileId ?? null).catch(() => null);
    if (!profile) return;
    const report = await runTask<api.AutoReport>(() => api.automatic(gameId, profile), { quiet: true });
    if (report.updated.length) await refresh(qc, profile);
  } catch { /* canceled by Play, or said by the list: the rows show what waits and why */ }
}

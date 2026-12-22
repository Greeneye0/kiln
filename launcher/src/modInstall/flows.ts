// What the buttons do. A click on Update plans that mod and goes on by itself unless something needs an answer
// (`needsAnswer`), and only then a window opens. Everything that changes a profile reads it again afterwards.
import type { QueryClient } from "@tanstack/react-query";
import { create } from "zustand";
import * as commands from "../api/commands";
import type { GameId, KilnError, ProfileId, TaskId } from "../api/commands";
import { qk } from "../api/hooks";
import { t } from "../i18n";
import { sk } from "../pages/servers/serverApi";
import { checkModUpdates } from "../shell/modUpdates";
import { runTask, toast, undoAction } from "../ui";
import * as api from "./api";
import { keyOf, serverOf, type Outcome, type Plan, type Ready, type ServerPreview, type Switched, type UndoPreview, type UpdateResult } from "./api";
import { handOver, sayStaged, serverGoBack } from "./onServer";
import { serverError } from "./words";

/** The profile on screen. `flush` saves what the list still holds back, before anything reads the profile (false: that
 *  failed, and was said). */
export interface Target { gameId: GameId; profile: ProfileId; flush: () => Promise<boolean> }

/** How updates ended. `blocked`: mods whose second try found that they cannot be updated now. */
export type Ended = UpdateResult & { blocked?: api.Blocked[] };

export type Win =
  /** `mods` null: Update all. `plan` or `result` given: the window starts there. */
  | { kind: "update"; at: Target; mods: string[] | null; plan?: Plan; result?: Ended }
  /** A mod that needs a newer Kiln. */
  | { kind: "kiln"; at: Target; blocked: api.Blocked }
  | { kind: "undo"; at: Target; history: number; preview: UndoPreview }
  /** Going back on a server whose settings changed since, or with more mods than the one it was asked for. */
  | { kind: "server-back"; at: Target; history: number; preview: ServerPreview }
  | { kind: "history"; at: Target };

/** An Update all that is going on: its window shows it, and may be closed meanwhile. */
export interface Work { at: Target; plan: Plan; task: TaskId | null; canceling: boolean }

interface Store {
  win: Win | null;
  /** Counts the windows opened: each one starts with its own state. */
  seq: number;
  /** `<profile>/<kind>/<id>`: what its row is doing. */
  busy: Record<string, "checking" | "updating">;
  work: Work | null;
  /** The mod whose page a window on the Deck asked for (DeckUpdates.tsx useAskedPage). */
  page: string | null;
  show: (win: Win | null) => void;
  /** Changes the result in the open window `seq`. False: that window is closed. */
  patch: (seq: number, change: (was: Ended) => Ended) => boolean;
  mark: (profile: ProfileId, keys: string[], state: "checking" | "updating" | null) => void;
}

export const useModInstallStore = create<Store>((set, get) => ({
  win: null,
  seq: 0,
  busy: {},
  work: null,
  page: null,
  show: (win) => set((s) => ({ win, seq: s.seq + 1 })),
  patch: (seq, change) => {
    const { win, seq: now } = get();
    if (now !== seq || win?.kind !== "update" || !win.result) return false;
    set({ win: { ...win, result: change(win.result) } });
    return true;
  },
  mark: (profile, keys, state) => set((s) => {
    const busy = { ...s.busy };
    for (const k of keys) if (state) busy[`${profile}/${k}`] = state; else delete busy[`${profile}/${k}`];
    return { busy };
  }),
}));
const store = () => useModInstallStore.getState();
export const openWindow = (win: Win) => store().show(win);
export const closeWindow = () => store().show(null);
/** From a window to a mod's page (the Deck). */
export const askPage = (mod: string) => { closeWindow(); useModInstallStore.setState({ page: mod }); };

/** The Deck's bar shows a message's title alone, and not for long: what the player has to read opens as a dialog there
 *  (`ms: 0`), and a message with nothing more to say has no buttons to keep it up. */
const onDeck = () => !!document.querySelector("[data-deck-root]");

export const ROWS_KEY = "mod_updates_rows";

/** After anything that changed a profile, the Library or the choices. */
export function refresh(qc: QueryClient, profile?: ProfileId) {
  const keys: (readonly unknown[])[] = [[ROWS_KEY], ["mod_updates_history"], ["library_list"], qk.profiles, ["profile_resolve"], ["found_scan"], ["cook_plan"], ["mod_updates_settings"]];
  const server = profile ? serverOf(profile) : null;
  if (server) keys.push(sk.mods(server));
  else if (profile) keys.push(qk.profile(profile));
  else keys.push(["profile_get"]);
  return Promise.all(keys.map((queryKey) => qc.invalidateQueries({ queryKey })));
}

/** Something the player has to know or decide first: another mod changes too, Kiln can't tell whether it fits, a server
 *  and its players need the same version, the profile belongs to a server, the mod's data is too big to copy, or there
 *  will be no way back. */
export function needsAnswer(plan: Plan, key: string): boolean {
  const group = plan.groups.find((g) => g.mods.some((m) => keyOf(m) === key));
  return !group || plan.groups.length > 1 || group.mods.length > 1 || plan.serverBound || plan.keepsNone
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
    : last.length === 1 ? [undoAction(() => void goBack(qc, at, last[0].history))]
      : [{ label: t("modInstall.history.open"), onClick: () => openWindow({ kind: "history", at }) }];
  const notes = done.map(notesOf).filter(Boolean).join(" ") || undefined;
  toast.ok(title, notes, onDeck() ? (notes ? { actions, ms: 0 } : {}) : { actions });
}

/** "Ready. It goes in when you close the game.", with Cancel. */
function sayWaiting(qc: QueryClient, waiting: Ready[]) {
  for (const r of waiting) {
    const names = r.mods.map((m) => `${m.name} ${m.to.version}`).join(", ");
    // (there the mod's page and its row have the Cancel)
    if (onDeck()) toast.info(`${names} · ${t("modInstall.waiting")}`);
    else toast.info(t("modInstall.waiting"), names,
      { actions: [{ label: t("common.cancel"), onClick: () => void cancelWaiting(qc, r.profile, r.group) }] });
  }
}

/** How many mods did not go in. */
export const notUpdated = (outcomes: Outcome[]) => outcomes.reduce((n, o) => n + (o.state === "failed" ? o.names.length : 0), 0);

/** Says how an update ended: messages when everything went in or waits, else the window with what did not (on the Deck
 *  also when there is more to say about one that went in, such as a game it could not be switched on in). It never
 *  takes the place of a window the player has open: a message leads to it then. */
export function sayResult(qc: QueryClient, at: Target, result: UpdateResult, keepsNone: boolean, plan?: Plan) {
  const server = serverOf(at.profile);
  // (a rented server: what was downloaded goes to its page, which plans the write)
  if (server && result.handOver?.length) handOver(server, result.handOver);
  const bad = result.asks.length > 0 || result.outcomes.some((o) => o.state === "failed");
  if (bad || (onDeck() && result.outcomes.some((o) => o.state === "updated" && notesOf(o)))) {
    const show = () => openWindow({ kind: "update", at, mods: null, plan, result });
    // (on the Deck the list of updates and a mod's page are dialogs too: how an update started there ended opens over
    // them. `data-mi-under` names the one mod a dialog is about, or nothing for the list of all of them)
    const mods = [...result.outcomes.flatMap((o) => (o.state === "failed" ? o.mods : o.mods.map(keyOf))), ...result.asks.flatMap((a) => a.mods.map(keyOf))];
    const inAWindow = [...document.querySelectorAll('[role="dialog"][aria-modal="true"]')].some((d) => {
      const under = d.querySelector<HTMLElement>("[data-mi-under]")?.dataset.miUnder;
      return under === undefined || (under !== "" && !mods.includes(under));
    });
    if (!inAWindow) { show(); return; }
    if (bad) {
      const failed = notUpdated(result.outcomes);
      toast.info(failed ? t("modInstall.result.failed", { count: failed }) : t("modInstall.toast.needsAnswer"), undefined,
        { ms: 0, actions: [{ label: t("modInstall.toast.show"), onClick: show }] });
      return;
    }
  }
  const done = result.outcomes.filter((o): o is Extract<Outcome, { state: "updated" }> => o.state === "updated");
  if (result.live === "staged") sayStaged(qc, at, done);
  else sayUpdated(qc, at, done, keepsNone);
  sayWaiting(qc, result.outcomes.filter((o): o is Extract<Outcome, { state: "waiting" }> => o.state === "waiting"));
}

/** Downloads and switches the plan's groups. "failed": it could not start or broke off as a whole (said). `started`: its
 *  task, which can be canceled. */
export async function runPlan(qc: QueryClient, at: Target, plan: Plan, groups: string[] | null, started?: (task: TaskId) => void)
  : Promise<UpdateResult | "canceled" | "failed"> {
  const keys = plan.groups.filter((g) => !groups || groups.includes(g.id)).flatMap((g) => g.mods.map(keyOf));
  store().mark(at.profile, keys, "updating");
  try {
    return await runTask<UpdateResult>(async () => {
      const task = await api.update(at.gameId, plan, groups);
      started?.(task);
      return task;
    }, { quiet: true });
  } catch (e) {
    if ((e as KilnError | undefined)?.code === "canceled") return "canceled";
    toast.error(serverError(t, e), t("modInstall.failedTitle"));
    return "failed";
  } finally {
    await refresh(qc, at.profile).catch(() => {});
    store().mark(at.profile, keys, null);
  }
}

const sayCanceled = () => toast.info(t("modInstall.window.canceled"));

/** The Update button of one mod. */
export async function updateOne(qc: QueryClient, at: Target, key: string) {
  if (store().busy[`${at.profile}/${key}`]) return;
  store().mark(at.profile, [key], "checking");
  let plan: Plan;
  try {
    if (!(await at.flush())) return;
    plan = await api.plan(at.gameId, at.profile, [key], []);
  } catch (e) {
    toast.error(serverError(t, e), t("modInstall.failedTitle"));
    return;
  } finally {
    store().mark(at.profile, [key], null);
  }
  if (needsAnswer(plan, key)) {
    openWindow({ kind: "update", at, mods: [key], plan });
    return;
  }
  await updateNow(qc, at, plan, null);
}

/** One mod's update, answered: its row says what happens, and a message how it ended. */
export async function updateNow(qc: QueryClient, at: Target, plan: Plan, groups: string[] | null) {
  const result = await runPlan(qc, at, plan, groups);
  if (result === "canceled") sayCanceled();
  else if (result !== "failed") sayResult(qc, at, result, plan.keepsNone, plan);
}

/** Update all: its window shows the work until it is closed, and how it ended; a closed one is told in messages. */
export async function updateMany(qc: QueryClient, at: Target, plan: Plan, groups: string[]) {
  if (store().work) return;
  useModInstallStore.setState({ work: { at, plan, task: null, canceling: false } });
  const result = await runPlan(qc, at, plan, groups, (task) => {
    const { work } = store();
    useModInstallStore.setState({ work: work && { ...work, task } });
    // (canceled before the task had a name)
    if (work?.canceling) void commands.taskCancel(task).catch(() => {});
  });
  useModInstallStore.setState({ work: null });
  const { win } = store();
  const open = win?.kind === "update" && !win.mods && !win.result && win.at.profile === at.profile;
  if (result === "canceled") sayCanceled();
  else if (result !== "failed") {
    // (a rented server's page takes over with its own plan: the window makes room for it)
    const handed = !!result.handOver?.length && !result.outcomes.some((o) => o.state === "failed");
    if (open && !handed) {
      if (result.handOver?.length) handOver(serverOf(at.profile)!, result.handOver);
      openWindow({ kind: "update", at, mods: null, plan, result });
    } else {
      if (open) closeWindow();
      sayResult(qc, at, result, plan.keepsNone, plan);
    }
  }
}

/** Cancel while Update all works: what did not go in yet stays as it is. */
export function cancelWork() {
  const { work } = store();
  if (!work || work.canceling) return;
  useModInstallStore.setState({ work: { ...work, canceling: true } });
  if (work.task) void commands.taskCancel(work.task).catch((e) => toast.error(e));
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

/** Undo: at once when nothing needs an answer, else the window asks about the mods' data. `list`: asked for from one
 *  mod, so the window also says which others go back with it. -> true when it went back at once. */
export async function goBack(qc: QueryClient, at: Target, history: number, list = false): Promise<boolean> {
  if (serverOf(at.profile)) return serverGoBack(qc, at, history, list);
  try {
    if (!(await at.flush())) return false;
    const preview = await api.undoPreview(history);
    const others = list && preview.mods.length + preview.leaves.length > 1;
    if (!preview.possible || others || preview.mods.some((m) => m.data === "changed" || m.data === "noCopy")) {
      openWindow({ kind: "undo", at, history, preview });
      return false;
    }
  } catch (e) {
    toast.error(e, t("modInstall.undo.failed"));
    return false;
  }
  return undoNow(qc, at, history, []);
}

/** -> true when it went back (an error is said). */
export async function undoNow(qc: QueryClient, at: Target, history: number, dataFromBefore: string[]): Promise<boolean> {
  try {
    const done = await api.undo(at.gameId, history, dataFromBefore);
    const one = done.mods.length === 1 ? done.mods[0] : null;
    const title = !one ? t("modInstall.toast.wentBackMany") : one.version ? t("modInstall.toast.wentBack", { name: one.name, version: one.version })
      : t("modInstall.toast.removed", { name: one.name });
    const notes = [...done.notes, ...done.notActivated].join(" ") || undefined;
    toast.ok(title, notes, notes && onDeck() ? { ms: 0 } : undefined);
    await refresh(qc, at.profile).catch(() => {});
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

/** What waited for the game went in (or could not): after it closed, at the launcher's start, or at Play. Nobody clicked
 *  for it just now, and the player may still be on the way back from the game: it is one message, and it stays. */
export function sayApplied(qc: QueryClient, outcomes: Outcome[]) {
  // (`history` 0: the profile had it already, so it was told before)
  const done = outcomes.filter((o): o is Extract<Outcome, { state: "updated" }> => o.state === "updated" && o.history > 0);
  if (done.length)
    toast.ok(t("modInstall.toast.afterClose", { names: done.flatMap((o) => o.mods.map((m) => `${m.name} ${m.to.version}`)).join(", ") }),
      done.map(notesOf).filter(Boolean).join(" ") || undefined, { ms: 0 });
  for (const o of outcomes)
    if (o.state === "failed") toast.error({ ...o.error } satisfies KilnError, t("modInstall.toast.notApplied", { names: o.names.join(", ") }));
  if (outcomes.some((o) => o.state !== "waiting")) void refresh(qc);
}

/** What happened without a click: said when the launcher opens and whenever there is something new. */
export async function sayNews(qc: QueryClient) {
  const news = await api.news();
  for (const line of news.notes) toast.info(t("modInstall.toast.atStart"), line, { ms: 0 });
  sayApplied(qc, news.applied);
}

/** Play's first step: what waited goes in before the game reads its mods. Never stops the start. */
export async function applyWaitingBeforePlay(gameId: GameId, qc?: QueryClient): Promise<void> {
  try {
    const outcomes = await api.applyQueued(gameId);
    if (qc) sayApplied(qc, outcomes);
  } catch (e) {
    toast.error(e, t("modInstall.toast.notAppliedAll"));
  }
}

/** The desktop's address that opens a mod's details, beside the main list. */
export const detailsOf = (key: string) => `/?inspect=${encodeURIComponent(key)}`;

/** The player's yes to the new place a mod's update source names; the check then asks there. */
export async function acceptSource(qc: QueryClient, kind: api.Blocked["kind"], id: string) {
  try {
    await checkModUpdates(qc, { source: { action: "confirm", kind, id } });
    toast.ok(t("shell.modUpdates.sourceAccepted"));
  } catch (e) { toast.error(e); }
}

/** After the daily check: the mods set to Automatic that may go in by themselves. Play cancels it. */
export async function runAutomatic(qc: QueryClient, gameId: GameId) {
  try {
    const profile = await commands.profileActive(gameId).then((a) => a?.profileId ?? null).catch(() => null);
    // (also without a profile: the servers on this PC that update by themselves)
    const report = await runTask<api.AutoReport>(() => api.automatic(gameId, profile ?? ""), { quiet: true });
    const servers = report.servers ?? [];
    // (one message, however many servers; the Deck's bar draws only a title, so there the names are in it)
    const opts = onDeck() ? { ms: 8000 } : undefined;
    if (servers.length === 1) toast.info(t("modInstall.server.autoUpdated", { server: servers[0].name, count: servers[0].count }), undefined, opts);
    else if (servers.length) {
      const said = t("modInstall.server.autoUpdatedMany", { count: servers.length });
      const names = servers.map((s) => s.name).join(", ");
      if (onDeck()) toast.info(`${said} ${names}`, undefined, opts);
      else toast.info(said, names);
    }
    for (const s of servers) await refresh(qc, api.serverProfile(s.id));
    if (report.updated.length && profile) await refresh(qc, profile);
    else await qc.invalidateQueries({ queryKey: [ROWS_KEY] }); // why each one waits
  } catch { /* canceled by Play, or said by the list: the rows show what waits and why */ }
}

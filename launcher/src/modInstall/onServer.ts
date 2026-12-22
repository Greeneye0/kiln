// What the update flows do on a server that they don't on a profile: what is said when it waits for a restart, the ways
// back, and what a rented server's own page has to write. The server stands where a profile does (`@server.<id>`), so
// the window, the row's button and the words stay the profile's. Kiln never starts, stops or restarts a server here.
import type { QueryClient } from "@tanstack/react-query";
import { create } from "zustand";
import type { ServerId } from "../api/commands";
import { t } from "../i18n";
import { toast } from "../ui";
import * as api from "./api";
import { serverOf, type Ready, type ServerEntry, type Switched } from "./api";
import { closeWindow, openWindow, refresh, type Target } from "./flows";
import { serverError } from "./words";

/** A rented server is written through its own page's plan: what waits for that page, by server. */
export interface HandBack { history: number; backup: string }
export const useServerHandOver = create<{ ready: Record<ServerId, Ready[]>; back: Record<ServerId, HandBack> }>(() => ({ ready: {}, back: {} }));

export const handOver = (server: ServerId, ready: Ready[]) => useServerHandOver.setState((s) => ({ ready: { ...s.ready, [server]: ready } }));

/** The page took it over (it plans now, or the player said no). */
export function handTaken(server: ServerId, what: "ready" | "back") {
  useServerHandOver.setState((s) => {
    const next = { ...s[what] };
    delete next[server];
    return { [what]: next };
  });
}

/** Mods with the version they get; one that goes away has none. */
export const namesOf = (mods: { name: string; to: { version: string }; removed?: boolean }[]) =>
  mods.map((m) => (m.removed ? m.name : `${m.name} ${m.to.version}`)).join(", ");

/** It is on a running server and goes live at its next restart: said, with the way to take it back before that. */
export function sayStaged(qc: QueryClient, at: Target, done: Switched[]) {
  const mods = done.flatMap((s) => s.mods);
  if (!mods.length) return;
  const last = done.filter((s) => s.history > 0);
  const actions = last.length === 1 ? [{ label: t("modInstall.server.takeBack"), onClick: () => void takeBack(qc, at, last[0].history) }]
    : [{ label: t("modInstall.history.open"), onClick: () => openWindow({ kind: "history", at }) }];
  toast.ok(t("modInstall.server.live"), namesOf(mods), { actions });
}

/** Takes back what still waits for a start. -> whether. */
export async function takeBack(qc: QueryClient, at: Target, history: number): Promise<boolean> {
  const server = serverOf(at.profile);
  if (!server) return false;
  let done = false;
  try {
    await api.serverBack(at.gameId, server, history, null);
    toast.info(t("modInstall.server.takenBack"));
    done = true;
  } catch (e) {
    toast.error(serverError(t, e), t("modInstall.undo.failed"));
  }
  await refresh(qc, at.profile).catch(() => {});
  return done;
}

/** Undo and Go back on a server: what still waits is taken back; else the server goes back to the versions it had, and
 *  the player is asked about the settings only when those from before say something else. `list`: asked for from one
 *  mod, so the window also says which others go back with it. -> true when it went back at once. */
export async function serverGoBack(qc: QueryClient, at: Target, history: number, list: boolean): Promise<boolean> {
  const server = serverOf(at.profile);
  if (!server) return false;
  try {
    const entry = (await api.history(at.profile)).find((e) => e.id === history)?.server;
    if (entry?.state === "waiting") return takeBack(qc, at, history);
    if (entry?.how === "rented") {
      // (its own page puts the backup back, as a plan the player reads first)
      if (entry.backup) {
        closeWindow();
        useServerHandOver.setState((s) => ({ back: { ...s.back, [server]: { history, backup: entry.backup! } } }));
      } else toast.info(t("modInstall.undo.no"));
      return false;
    }
    const preview = await api.serverPreview(at.gameId, server, history);
    if (preview.settingsDiffer || (list && preview.entry.mods.length > 1)) {
      openWindow({ kind: "server-back", at, history, preview });
      return false;
    }
  } catch (e) {
    toast.error(serverError(t, e), t("modInstall.undo.failed"));
    return false;
  }
  return serverGoBackNow(qc, at, history, "keep");
}

/** Goes back, with today's settings or those from before. -> true when it did (an error is said). */
export async function serverGoBackNow(qc: QueryClient, at: Target, history: number, settings: "keep" | "before"): Promise<boolean> {
  const server = serverOf(at.profile);
  if (!server) return false;
  let entry: ServerEntry;
  try {
    entry = await api.serverBack(at.gameId, server, history, settings);
  } catch (e) {
    toast.error(serverError(t, e), t("modInstall.undo.failed"));
    await refresh(qc, at.profile).catch(() => {});
    return false;
  }
  // (a running server goes back at its next restart; a stopped one has the earlier files now)
  if (entry.how === "staged" && entry.state === "waiting") toast.ok(t("modInstall.server.backAtRestart", { names: namesOf(entry.mods) }));
  // (the update had only added mods: they are gone again)
  else if (entry.mods.every((m) => m.removed)) toast.ok(t("modInstall.toast.removed", { name: namesOf(entry.mods) }));
  else {
    const one = entry.mods.length === 1 ? entry.mods[0] : null;
    toast.ok(one ? t("modInstall.toast.wentBack", { name: one.name, version: one.to.version }) : t("modInstall.toast.wentBackMany"));
  }
  await refresh(qc, at.profile).catch(() => {});
  return true;
}

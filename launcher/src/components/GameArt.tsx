// Game art: the save editor's art, the items of Kiln mods, the admin map's relief and the 3D character's art, all made
// from the user's own game (app_assets_import(kind, null), kiln_manage::gameart) without any button. <GameArtAuto/> (the
// shell) checks the status every 15 s and when the window gets focus, and runs the work in the background when:
// the art is missing, the installed game's build changed, or the mods changed (active profile, library, kiln/mods,
// the game's kiln/state/content-definitions.json). While it runs: the header's task tray (with its cancel). Nothing
// starts while a client game starts or runs (shell/gameActive.ts), and a character extraction running then is
// canceled (it keeps the old art; it starts again after the game). Errors: a toast (once per state),
// <data>/logs/launcher.log and, for the character art, `useArtFailed` (the 3D view's stand-in says it and offers to try
// again). Docs: docs/kiln/launcher/gameart.md.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useSyncExternalStore } from "react";
import * as api from "../api/commands";
import type { AssetsStatus, KilnError, Task } from "../api/commands";
import { usePoll } from "../api/hooks";
import { t } from "../i18n";
import { isGameActive, useGameActive } from "../shell/gameActive";
import { runTask, toast, useTasks } from "../ui";

export const ASSETS_KEY = ["app_assets_status"] as const;
export type ArtKind = "editor" | "admin" | "character";
/** The order the kinds are made in when several need it (one at a time). */
export const ART_KINDS: readonly ArtKind[] = ["editor", "admin", "character"];
/** The backend's task titles (commands/app.rs extract_editor_task / extract_map_task / extract_character_task). Compared
 *  with the task feed's titles: not translated here (matches both ongoing and legacy titles). */
const TITLES: Record<ArtKind, readonly string[]> = {
  editor: ["Preparing game art", "Prepare game art"],
  admin: ["Extracting map art", "Extract map art"],
  character: ["Preparing character art", "Prepare character art"],
};
const FAILED_TEXT: Record<ArtKind, string> = { editor: "gameArt.editorFailed", admin: "gameArt.mapFailed", character: "gameArt.characterFailed" };
const RETRY_MS = 10 * 60 * 1000;

// ---- the last failed start of each kind, until a newer start or newer art (the character view's "failed" line) ----
const artFailed = new Map<ArtKind, string>();
const failListeners = new Set<() => void>();
const failSnapshot = { v: 0 };
/** Notes (sig) or clears (null) a failed start of `kind`. */
export function noteArtFailed(kind: ArtKind, sig: string | null) {
  if ((artFailed.get(kind) ?? null) === sig) return;
  if (sig) artFailed.set(kind, sig); else artFailed.delete(kind);
  failSnapshot.v++;
  failListeners.forEach((f) => f());
}
/** Whether the last start of `kind` failed (and nothing newer came since). */
export function useArtFailed(kind: ArtKind): boolean {
  useSyncExternalStore((f) => { failListeners.add(f); return () => failListeners.delete(f); }, () => failSnapshot.v);
  return artFailed.has(kind);
}

/** Starts making `kind`'s art now (a button: the character view's "Prepare it now"); resolves with the new status.
 *  Refused while a client game runs. A failure is noted for `useArtFailed` and rethrown. */
export function startArt(kind: ArtKind, sig = "manual"): Promise<AssetsStatus> {
  if (isGameActive()) return Promise.reject({ code: "game_running", message: t("gameArt.gameRunning") } as KilnError);
  noteArtFailed(kind, null);
  return runTask<AssetsStatus>(() => api.appAssetsImport(kind, null), { quiet: true }).catch((e: KilnError) => {
    if (e?.code !== "steam_updating" && e?.code !== "canceled" && e?.code !== "game_running") noteArtFailed(kind, sig);
    throw e;
  });
}

export function useAssetsStatus() {
  return useQuery({ queryKey: ASSETS_KEY, queryFn: api.appAssetsStatus, staleTime: 30_000, refetchInterval: usePoll(60_000) });
}

const running = (task?: Task) => !!task && (task.state === "running" || task.state === "queued");

/** The running task of `kind` (from the task feed; the status names it too). */
export function useExtractTask(st?: AssetsStatus, kind: ArtKind = "editor"): Task | undefined {
  return useTasks((s) => {
    const tid = st?.[kind]?.task;
    const byId = tid ? s.tasks[tid] : undefined;
    if (running(byId)) return byId;
    for (const id of s.order) {
      const task = s.tasks[id];
      if (running(task) && task.kind === "app_assets_import" && TITLES[kind].includes(task.title)) return task;
    }
    return undefined;
  });
}

/** What needs doing for `kind`, as a state signature (null: nothing). */
export function artWork(st: AssetsStatus, kind: ArtKind): string | null {
  if (kind === "editor") {
    const e = st.editor;
    if (e.task) return null;
    const art = !!e.canExtract && (!(e.source || e.present) || e.current === false);
    const mods = !!e.modded && !e.modded.current;
    return art || mods ? `editor|${e.gameId ?? ""}@${e.gameBuild ?? ""}|${e.modded?.version ?? ""}|${(e.modded?.mods ?? []).join(",")}` : null;
  }
  if (kind === "character") {
    // missing, or made from another game build (the stale archive backup rule is kiln_manage's: `current`)
    const c = st.character;
    if (!c || c.task || !c.canExtract) return null;
    return !c.present || c.current === false ? `character|${c.gameBuild ?? ""}|${c.build ?? ""}` : null;
  }
  const a = st.admin;
  if (a.task || !a.canExtract) return null;
  return !a.map || a.current === false ? `admin|${a.gameBuild ?? ""}` : null;
}

/** Whether <GameArtAuto/> runs here: the desktop app, or the browser mock when a test asks for it
 *  (localStorage `kiln.mock.gameArtAuto` "1", dev builds only). */
const autoHere = () => api.isTauri() || (import.meta.env.DEV && typeof localStorage !== "undefined" && localStorage.getItem("kiln.mock.gameArtAuto") === "1");

/** Mount once (the shell does): runs the game-art work on its own; the task shows in the header's task tray. `only`:
 *  those kinds alone (the Deck's save editor makes the editor's and the character's art, never the admin map's). */
export function GameArtAuto({ only }: { only?: ArtKind | readonly ArtKind[] } = {}) {
  const qc = useQueryClient();
  const { data: st } = useAssetsStatus();
  const editorTask = useExtractTask(st, "editor");
  const adminTask = useExtractTask(st, "admin");
  const characterTask = useExtractTask(st, "character");
  const game = useGameActive();
  const busy = useRef(false);
  // signature -> when it failed (no retry of the same state for 10 min; a new game build or mod set retries at once)
  const failed = useRef(new Map<string, number>());
  const kinds = only == null ? ART_KINDS : typeof only === "string" ? [only] : only;
  const kindsKey = kinds.join(",");
  // the game starting: the character art (the big one) stops; canceled keeps the old art and starts again later
  useEffect(() => {
    if (game && characterTask && autoHere()) void api.taskCancel(characterTask.id).catch(() => {});
  }, [game, characterTask]);
  // newer character art clears an old failure
  const charSig = st?.character ? `${st.character.present}|${st.character.extracted ?? ""}` : "";
  useEffect(() => { if (st?.character?.present && st.character.current !== false) noteArtFailed("character", null); }, [charSig, st?.character]);
  useEffect(() => {
    if (!st || !autoHere() || busy.current || editorTask || adminTask || characterTask || game || isGameActive()) return;
    const kind = kinds.find((k) => artWork(st, k)) ?? null;
    if (!kind) return;
    const sig = artWork(st, kind)!;
    const at = failed.current.get(sig);
    if (at && Date.now() - at < RETRY_MS) return;
    busy.current = true;
    if (kind === "character") noteArtFailed("character", null);
    runTask<AssetsStatus>(() => api.appAssetsImport(kind, null), { quiet: true })
      .catch((e: KilnError) => {
        // try again at the next check
        if (e?.code === "steam_updating" || e?.code === "canceled" || e?.code === "game_running") return;
        failed.current.set(sig, Date.now());
        if (kind === "character") noteArtFailed("character", sig);
        toast.error(e, t(FAILED_TEXT[kind]));
      })
      .finally(() => {
        busy.current = false;
        qc.invalidateQueries({ queryKey: ASSETS_KEY });
      });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [st, editorTask, adminTask, characterTask, game, qc, kindsKey]);
  return null;
}

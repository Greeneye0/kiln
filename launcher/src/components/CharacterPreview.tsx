// The look editor's 3D character in the launcher (dev33 char3d lane 5): `useCharacterPreview()` registers the character
// view (editor/kiln/char3d, three.js loaded on its first mount) as LookViewport.jsx's renderer while a look editor or a
// profile's look shows, and keeps its status store fed: when it may draw and what the stand-in figure says otherwise
// (char3d/preview-state.js: the game running, no WebGL, no character art yet, being made, outdated, a Mac without a
// client ...), with the sentence's button (make the art now, try again, cancel, Settings). The art is the launcher's
// character Game art (components/GameArt.tsx makes it on its own; `kiln-asset` `character/`); its index is the one
// look-parts.js loaded already. Mounted by editor/kiln/Appearance.jsx (the save editor's Appearance, the Deck's, a
// server profile's look and its summary).
import { useQueryClient } from "@tanstack/react-query";
import { useEffect } from "react";
import { useInRouterContext, useLocation, useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import type { KilnError } from "../api/commands";
import { useAppInfo } from "../api/hooks";
import { t } from "../i18n";
// @ts-ignore The editor's JavaScript.
import { artSource, fetchBounded, registerCharacterView } from "../editor/kiln/char3d/index.js";
// @ts-ignore The editor's JavaScript.
import { previewState } from "../editor/kiln/char3d/preview-state.js";
// @ts-ignore The editor's JavaScript.
import { lookData, lookDataUrl, resetLookData } from "../editor/kiln/look-parts.js";
import { useGameActive } from "../shell/gameActive";
import { toast } from "../ui";
import { ASSETS_KEY, startArt, useArtFailed, useAssetsStatus, useExtractTask } from "./GameArt";

export interface PreviewStatus {
  state: string;
  draw: boolean;
  line: string | null;
  action: string | null;
  progress: number | null;
}

// ---- the status store LookViewport.jsx reads (the renderer's `status`) ----
let current: PreviewStatus = previewState({}) as PreviewStatus;
const subs = new Set<() => void>();
let actor: ((action: string) => void) | null = null;
const same = (a: PreviewStatus, b: PreviewStatus) =>
  a.state === b.state && a.draw === b.draw && a.line === b.line && a.action === b.action && a.progress === b.progress;
export const previewStatus = {
  subscribe(f: () => void) { subs.add(f); return () => { subs.delete(f); }; },
  get: () => current,
  act: (action: string) => actor?.(action),
};
function setStatus(next: PreviewStatus) {
  if (same(current, next)) return;
  current = next;
  subs.forEach((f) => f());
}

// ---- one registration while any look editor shows ----
let users = 0;
let unregister: (() => void) | null = null;
function hold() {
  if (users++ === 0) {
    unregister = registerCharacterView({
      // the index look-parts.js loaded; every file it names asked past the webview's cache once the art or the mods
      // changed (new art keeps the old file names), as look-parts.js asks for the index itself
      art: artSource({ index: () => lookData().index?.raw, fetchBytes: (url: string, max?: number) => fetchBounded(lookDataUrl(url), max) }),
      status: previewStatus,
      // the launcher's own software mode never gets here (no WebGL: the 'software' state); a GPU-mode window on a
      // software GL (llvmpipe) is found by the view's probe and draws the 8-bit pictures
      software: "probe",
    }, { fallback: true });
  }
  return () => {
    if (--users === 0) { unregister?.(); unregister = null; }
  };
}

// new character art: the next view reads it again (art.js does the same for the save editor, with the mods' looks)
let charKey: string | null = null;

/** Mount where a LookViewport shows (Appearance.jsx). */
export function useCharacterPreview() {
  const qc = useQueryClient();
  const { data: st, isError: statusFailed } = useAssetsStatus();
  const task = useExtractTask(st, "character");
  const failed = useArtFailed("character");
  const game = useGameActive();
  const info = useAppInfo().data;
  const routed = useInRouterContext();
  // the router hooks only where there is a router (constant for a mounted component)
  const navigate = routed ? useNavigate() : null; // eslint-disable-line react-hooks/rules-of-hooks
  const path = routed ? useLocation().pathname : ""; // eslint-disable-line react-hooks/rules-of-hooks
  const deck = path.startsWith("/deck");
  useEffect(hold, []);
  const art = st?.character;
  const next: PreviewStatus = previewState({
    platform: info?.platform ?? null,
    gameActive: game,
    noWebgl: !!info?.noWebgl,
    software: info?.render?.mode === "software",
    art,
    task: task ? { progress: task.progress ?? null } : null,
    failed,
    statusFailed,
  });
  // a button only where it can be done here: the Deck has no Settings > Advanced
  const can = (a: string | null) => (a === "games" ? !!navigate : a === "render" ? !!navigate && !deck : true);
  const status = can(next.action) ? next : { ...next, action: null };
  useEffect(() => { setStatus(status); });
  useEffect(() => {
    actor = (a) => {
      if (a === "prepare" || a === "update" || a === "retry") {
        startArt("character")
          // canceled, or the game started meanwhile (the view says so itself; the art is made after the game)
          .catch((e: KilnError) => { if (e?.code !== "canceled" && e?.code !== "game_running") toast.error(e, t("gameArt.characterFailed")); })
          .finally(() => { void qc.invalidateQueries({ queryKey: ASSETS_KEY }); });
      } else if (a === "cancel") {
        if (task) void api.taskCancel(task.id).catch((e: KilnError) => toast.error(e));
      } else if (a === "games") {
        navigate?.(deck ? "/deck/settings" : "/settings#games");
      } else if (a === "render") {
        navigate?.("/settings#drawing");
      } else if (a === "refresh") {
        void qc.invalidateQueries({ queryKey: ASSETS_KEY });
      }
    };
  });
  const key = art ? `${art.present}|${art.extracted ?? ""}|${art.build ?? ""}` : null;
  useEffect(() => {
    if (key === null) return;
    if (charKey !== null && charKey !== key) resetLookData();
    charKey = key;
  }, [key]);
}

/** For tests: the status the view reads now. */
export const previewStatusNow = () => current;

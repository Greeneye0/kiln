// The launcher's two looks: Hearth Dusk (the 0.2.0-dev.33.12 refresh, matching frostdev.io/kiln) and Classic Hearth.
// LauncherSettings.newLook is the player's own choice: true Hearth Dusk, false Classic (kept, so a later release that
// changes the default never undoes it), absent: never chose, NEW_LOOK_DEFAULT. localStorage mirrors it as "1" / "0" /
// absent so the first paint of a start already shows the right look (main.tsx syncInitialLook), with no Classic flash.
// URL override `?look=new` / `?look=classic` takes precedence for quick testing (a preview: nothing is saved).
// Hearth Dusk never draws WebGL: its hearth is CSS/SVG ("Animated hearth", `hearthMotion`), the WebGL fire is Classic's
// own (`animatedFire`). That keeps KR-PQ84's attack surface out of every Hearth Dusk install.
import { useLayoutEffect, useSyncExternalStore } from "react";
import type { QueryClient } from "@tanstack/react-query";
import type { LauncherSettings } from "../api/commands";
import { useAppInfo, useSettings } from "../api/hooks";
import { saveSettings } from "../deck/mode";

/** The look of an install whose player never chose one (Settings > General > Look). A release decision. */
export const NEW_LOOK_DEFAULT = true;

const STORE_KEY = "kiln.newLook";

/** `?look=` (a preview): true Hearth Dusk, false Classic, null none. */
export function queryLook(): boolean | null {
  if (typeof location === "undefined") return null;
  const v = new URLSearchParams(location.search).get("look")?.toLowerCase();
  if (v === "new" || v === "1" || v === "true") return true;
  if (v === "classic" || v === "0" || v === "false") return false;
  return null;
}

// A preview can end without the persisted value changing. Subscribe to the
// URL as well as the settings cache so the shell and all its pages switch together.
function subscribePreview(refresh: () => void) {
  window.addEventListener("popstate", refresh);
  window.addEventListener("kiln-look-change", refresh);
  return () => {
    window.removeEventListener("popstate", refresh);
    window.removeEventListener("kiln-look-change", refresh);
  };
}

/** The player's own choice in a settings file: true, false, or null (never chose; null and odd values alike). */
export function lookChoice(s: Pick<LauncherSettings, "newLook"> | null | undefined): boolean | null {
  return typeof s?.newLook === "boolean" ? s.newLook : null;
}

/** The look a choice means: Hearth Dusk for true, Classic for false, the release default for none. */
export function lookOf(choice: boolean | null): boolean {
  return choice ?? NEW_LOOK_DEFAULT;
}

/** "Animated hearth" (Hearth Dusk): on unless the player turned it off. */
export function hearthMotionOf(s: Pick<LauncherSettings, "hearthMotion"> | null | undefined): boolean {
  return s?.hearthMotion !== false;
}

/** The first-paint mirror's value: "1" / "0" / null (absent, never chose). */
export function mirrorValue(choice: boolean | null): "1" | "0" | null {
  return choice === null ? null : choice ? "1" : "0";
}

/** The mirror as a choice ("1", "0", absent or anything else: none). */
export function parseMirror(v: string | null | undefined): boolean | null {
  return v === "1" ? true : v === "0" ? false : null;
}

function storedChoice(): boolean | null {
  try {
    return parseMirror(localStorage.getItem(STORE_KEY));
  } catch {
    return null;
  }
}

function writeMirror(choice: boolean | null): void {
  try {
    const v = mirrorValue(choice);
    if (v === null) localStorage.removeItem(STORE_KEY);
    else localStorage.setItem(STORE_KEY, v);
  } catch {
    // private mode
  }
}

/** The look before settings load: the URL preview, else the mirror of the last saved choice, else the default. */
export function storedNewLook(): boolean {
  const q = queryLook();
  if (q !== null) return q;
  return lookOf(storedChoice());
}

export function applyLookAttribute(on: boolean): void {
  if (typeof document === "undefined") return;
  if (on) document.documentElement.dataset.look = "new";
  else delete document.documentElement.dataset.look;
}

/** `data-hearth-motion="off"` on the root: Hearth Dusk's hearth stands still (newLook.css). */
export function applyHearthMotionAttribute(on: boolean): void {
  if (typeof document === "undefined") return;
  if (on) delete document.documentElement.dataset.hearthMotion;
  else document.documentElement.dataset.hearthMotion = "off";
}

/** Run once before React mounts so the first paint uses the persisted look without flashing. */
export function syncInitialLook(): boolean {
  const on = storedNewLook();
  applyLookAttribute(on);
  return on;
}

/** Whether Hearth Dusk is active right now (the preview, else the saved choice, else the default). */
export function useNewLook(): boolean {
  const s = useSettings();
  const q = useSyncExternalStore(subscribePreview, queryLook, queryLook);
  const choice = s.data ? lookChoice(s.data) : null;
  const on = q !== null ? q : s.data ? lookOf(choice) : storedNewLook();
  const motion = hearthMotionOf(s.data);
  // (33.12 R5) before the paint: as a passive effect a swap painted the new look's pages once under the old look's root
  // styles and then restyled and repainted the whole window again when the attribute landed (two full repaints, slow
  // where WebKit draws on the CPU: Classic -> Hearth Dusk with WEBKIT_DISABLE_DMABUF_RENDERER=1). The Classic fire's
  // own teardown already runs before the paint (Stage's layout cleanup), so the swap is one restyle, one paint.
  useLayoutEffect(() => {
    applyLookAttribute(on);
    applyHearthMotionAttribute(motion);
    if (q === null && s.data) writeMirror(choice);
  }, [on, q, s.data, choice, motion]);
  return on;
}

/** The player never chose a look and has not answered the welcome card: Play shows "Kiln has a new look." once. A
 *  preview (`?look=`) never shows it. */
export function useNewLookIntro(): boolean {
  const s = useSettings();
  const q = useSyncExternalStore(subscribePreview, queryLook, queryLook);
  const on = useNewLook();
  return on && q === null && !!s.data && lookChoice(s.data) === null && s.data.newLookIntroSeen !== true;
}

/** Whether the WebGL fire background runs: Classic only (on unless animatedFire === false or noWebgl). Hearth Dusk
 *  never draws WebGL; its hearth is CSS ("Animated hearth"). */
export function useFireEnabled(newLook: boolean): boolean {
  const info = useAppInfo();
  const s = useSettings();
  if (newLook || !info.isFetched || !s.isFetched || info.data?.noWebgl) return false;
  return s.data?.animatedFire !== false;
}

function endPreview() {
  if (queryLook() === null) return;
  const url = new URL(location.href);
  url.searchParams.delete("look");
  history.replaceState(history.state, "", url);
  window.dispatchEvent(new Event("kiln-look-change"));
}

/** Saves the player's look (the picker, the welcome card, Tools' "Classic look", the palette): written as an explicit
 *  choice either way, so Classic stays Classic across releases. The welcome card counts as answered. */
export async function setNewLook(qc: QueryClient, on: boolean): Promise<unknown> {
  // A deliberate choice ends the URL preview. Keep the current hash route
  // and any other development options. useNewLook mirrors the saved value.
  const saved = await saveSettings(qc, () => ({ newLook: on, newLookIntroSeen: true }));
  if (saved) endPreview();
  return saved;
}

/** "Keep it" on the welcome card: answered, the look stays the release default (no choice is written). */
export function dismissNewLookIntro(qc: QueryClient): Promise<unknown> {
  return saveSettings(qc, () => ({ newLookIntroSeen: true }));
}

/** "Animated hearth" (Hearth Dusk). */
export function setHearthMotion(qc: QueryClient, on: boolean): Promise<unknown> {
  return saveSettings(qc, () => ({ hearthMotion: on }));
}

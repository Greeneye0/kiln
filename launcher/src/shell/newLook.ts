// Opt-in modern editorial redesign ("Try the new look", matching frostdev.io/kiln).
// Persisted in LauncherSettings (`newLook`, `newLookWebgl`) and mirrored in localStorage so startup paints the chosen
// look immediately with zero flash. URL override `?look=new` / `?look=classic` takes precedence for quick testing.
import { useEffect, useSyncExternalStore } from "react";
import type { QueryClient } from "@tanstack/react-query";
import { useAppInfo, useSettings } from "../api/hooks";
import { saveSettings } from "../deck/mode";

const STORE_KEY = "kiln.newLook";

function queryLook(): boolean | null {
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

export function storedNewLook(): boolean {
  const q = queryLook();
  if (q !== null) return q;
  try {
    return localStorage.getItem(STORE_KEY) === "1";
  } catch {
    return false;
  }
}

export function applyLookAttribute(on: boolean): void {
  if (typeof document === "undefined") return;
  if (on) document.documentElement.dataset.look = "new";
  else delete document.documentElement.dataset.look;
}

/** Run once before React mounts so the first paint uses the persisted look without flashing. */
export function syncInitialLook(): boolean {
  const on = storedNewLook();
  applyLookAttribute(on);
  return on;
}

/** Whether the opt-in modern frostdev.io/kiln look is active right now. */
export function useNewLook(): boolean {
  const s = useSettings();
  const q = useSyncExternalStore(subscribePreview, queryLook, queryLook);
  const on = q !== null ? q : s.isFetched ? s.data?.newLook === true : storedNewLook();
  useEffect(() => {
    applyLookAttribute(on);
    if (q === null && s.isFetched) {
      try {
        if (on) localStorage.setItem(STORE_KEY, "1");
        else localStorage.removeItem(STORE_KEY);
      } catch {
        // private mode
      }
    }
  }, [on, q, s.isFetched]);
  return on;
}

/** Whether the WebGL fire background should run:
 *  - Classic look: on by default unless animatedFire === false or noWebgl.
 *  - New look: OFF by default unless the player explicitly opts in via newLookWebgl === true (and !noWebgl). */
export function useFireEnabled(newLook: boolean): boolean {
  const info = useAppInfo();
  const s = useSettings();
  if (!info.isFetched || !s.isFetched || info.data?.noWebgl) return false;
  return newLook ? s.data?.newLookWebgl === true : s.data?.animatedFire !== false;
}

/** Persists the "Try the new look" choice to settings.json and localStorage immediately. */
export async function setNewLook(qc: QueryClient, on: boolean): Promise<unknown> {
  // A deliberate choice ends the URL preview. Keep the current hash route
  // and any other development options. useNewLook mirrors the saved value.
  const saved = await saveSettings(qc, () => ({ newLook: on }));
  if (saved && queryLook() !== null) {
    const url = new URL(location.href);
    url.searchParams.delete("look");
    history.replaceState(history.state, "", url);
    window.dispatchEvent(new Event("kiln-look-change"));
  }
  return saved;
}

/** Persists the optional WebGL fire opt-in for the new look. */
export function setNewLookWebgl(qc: QueryClient, on: boolean): Promise<unknown> {
  return saveSettings(qc, () => ({ newLookWebgl: on }));
}

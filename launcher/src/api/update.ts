// The launcher's self-update state for the UI: one store fed by `update_status` and `kiln://update`
// (useUpdateFeed, mounted once by the shell's UpdateTray), plus which notices this session already opened.
import { useEffect } from "react";
import { create } from "zustand";
import * as api from "./commands";
import type { UpdateStatus } from "./commands";
import { useDistribution } from "./hooks";

interface UpdateStore {
  status: UpdateStatus | null;
  /** The notice under the header is open. */
  open: boolean;
  /** How the open notice was opened: "auto" (new status / tray / check) or "manual" (header button / user interaction). */
  openMode: "auto" | "manual";
  /** Automatic notices already shown this session, including successes announced by the strip. */
  shown: string[];
  setStatus: (s: UpdateStatus) => void;
  announceSuccess: (to: string, source: "strip" | "fallback") => void;
  setOpen: (open: boolean, mode?: "auto" | "manual") => void;
}

/** The notice opens by itself for something new: an update found, an update ready (it says when the launcher restarts
 *  by itself, or why it waits; a channel switch has its own dialog). Success waits for the strip's layout. */
function autoKey(s: UpdateStatus): string | null {
  if (s.phase === "available" && s.available) return `available:${s.available.version}`;
  if (s.phase === "ready" && s.ready && !s.switching) return `ready:${s.ready.version}`;
  return null;
}

const ANNOUNCED_KEY = "kiln.update.announced";

function sessionStore(): Storage | null {
  try { return typeof sessionStorage === "undefined" ? null : sessionStorage; } catch { return null; }
}

/** Success announcements already shown during this run of the launcher (sessionStorage: survives a webview reload,
 *  resets on a fresh launcher start). Only `updated:<to>` keys are stored so offers and ready notices keep their
 *  existing reload behavior. */
export function loadAnnouncedSuccess(store: Pick<Storage, "getItem"> | null): string[] {
  try {
    const raw = store?.getItem(ANNOUNCED_KEY);
    if (!raw) return [];
    const parsed: unknown = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    const seen = new Set<string>();
    const out: string[] = [];
    for (const item of parsed) {
      if (typeof item === "string" && item.startsWith("updated:") && !seen.has(item)) {
        seen.add(item);
        out.push(item);
      }
    }
    return out;
  } catch {
    return [];
  }
}

export function saveAnnouncedSuccess(store: Pick<Storage, "setItem"> | null, shown: readonly string[]): void {
  try {
    store?.setItem(ANNOUNCED_KEY, JSON.stringify(shown.filter((k) => k.startsWith("updated:"))));
  } catch {
    // ignore storage errors in restricted contexts
  }
}

export const useUpdateStore = create<UpdateStore>((set, get) => ({
  status: null,
  open: false,
  openMode: "auto",
  shown: loadAnnouncedSuccess(sessionStore()),
  setStatus: (s) => {
    const cur = get();
    if (s.justUpdated) {
      // Never render the previous ready card as a success dialog, even for one frame.
      set(cur.status?.justUpdated?.to === s.justUpdated.to ? { status: s } : { status: s, open: false, openMode: "auto" });
      return;
    }
    const key = autoKey(s);
    if (key && !cur.shown.includes(key)) {
      set({ status: s, open: true, openMode: "auto", shown: [...cur.shown, key] });
    } else if (cur.status?.justUpdated) {
      set({ status: s, open: false, openMode: "auto" });
    } else if (cur.open && s.phase === "downloading") {
      // User started the update from the open notice: keep it manual if a failed download returns to "available".
      set({ status: s, openMode: "manual" });
    } else {
      set({ status: s });
    }
  },
  announceSuccess: (to, source) => {
    const cur = get();
    if (cur.status?.justUpdated?.to !== to) return;
    const key = `updated:${to}`;
    // A late strip can replace an automatic fallback, never details opened by the user.
    if (cur.shown.includes(key)) {
      if (source === "strip" && cur.open && cur.openMode === "auto") set({ open: false, openMode: "auto" });
      return;
    }
    const nextShown = [...cur.shown, key];
    saveAnnouncedSuccess(sessionStore(), nextShown);
    const manualOpen = cur.open && cur.openMode === "manual";
    set({ shown: nextShown, open: manualOpen || source === "fallback", openMode: manualOpen ? "manual" : "auto" });
  },
  setOpen: (open, mode = "manual") => set({ open, openMode: open ? mode : "auto" }),
}));

/** Mount once: the first status, then every `kiln://update`. */
export function useUpdateFeed() {
  const dist = useDistribution();
  useEffect(() => {
    if (dist !== "direct") return;
    let off: (() => void) | undefined;
    let live = true;
    api.onKilnEvent("kiln://update", (s) => useUpdateStore.getState().setStatus(s)).then((f) => (live ? (off = f) : f()));
    api.updateStatus().then((s) => live && useUpdateStore.getState().setStatus(s)).catch(() => {});
    return () => { live = false; off?.(); };
  }, [dist]);
}

export const useUpdate = () => useUpdateStore((s) => s.status);

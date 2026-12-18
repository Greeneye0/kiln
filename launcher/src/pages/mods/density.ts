// How tall the main mod list's rows are in Hearth Dusk (R16, 33.12): "comfortable" (two lines: the name, then the
// version and where it runs, about 75 px) or "compact" (one 48 px line, the version inline, long names cut with an
// ellipsis). A player who never picked gets compact in a short window (under 720 px high) and comfortable otherwise;
// a pick is kept in this browser profile (a UI preference, like the More menu's own choices), never in settings.json.
import { useSyncExternalStore } from "react";

export type Density = "comfortable" | "compact";
export const DENSITY_KEY = "kiln.modDensity";
/** Below this window height a player who never picked gets compact rows. */
export const COMPACT_BELOW = 720;
/** What the virtual list guesses a row's height to be before it is measured. */
export const ROW_ESTIMATE: Record<Density, number> = { comfortable: 75, compact: 48 };

/** The density shown: the player's pick, else compact in a short window. */
export function densityFor(choice: Density | null, height: number): Density {
  return choice ?? (height < COMPACT_BELOW ? "compact" : "comfortable");
}

export function storedDensity(): Density | null {
  try {
    const v = localStorage.getItem(DENSITY_KEY);
    return v === "compact" || v === "comfortable" ? v : null;
  } catch {
    return null;
  }
}

const subs = new Set<() => void>();

/** Keeps the pick (null: back to following the window's height). */
export function setDensity(choice: Density | null): void {
  try {
    if (choice) localStorage.setItem(DENSITY_KEY, choice);
    else localStorage.removeItem(DENSITY_KEY);
  } catch {
    // private mode: the pick lasts until the page reloads
  }
  subs.forEach((f) => f());
}

const SHORT = `(max-height: ${COMPACT_BELOW - 0.02}px)`;
const short = () => typeof window !== "undefined" && !!window.matchMedia?.(SHORT).matches;

function subscribe(changed: () => void): () => void {
  subs.add(changed);
  const q = typeof window !== "undefined" ? window.matchMedia?.(SHORT) : undefined;
  q?.addEventListener?.("change", changed);
  window.addEventListener("storage", changed);
  return () => {
    subs.delete(changed);
    q?.removeEventListener?.("change", changed);
    window.removeEventListener("storage", changed);
  };
}

const snapshot = () => `${storedDensity() ?? ""}|${short() ? 1 : 0}`;

/** The density shown now and the player's own pick (null: none, the window decides). */
export function useDensity(): { density: Density; choice: Density | null } {
  const snap = useSyncExternalStore(subscribe, snapshot, () => "|0");
  const [c, s] = snap.split("|");
  const choice = c === "compact" || c === "comfortable" ? c : null;
  return { choice, density: densityFor(choice, s === "1" ? 0 : Number.POSITIVE_INFINITY) };
}

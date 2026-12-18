// The Command Palette's Recent group (33.12 plan §2.6): the last five command ids run from it, newest first, in this
// browser profile. Ids only (e.g. "page:logs", "mod:kiln:ledger"), never titles, paths or what was typed.
export const RECENT_KEY = "kiln.palette.recent";
const RECENT_MAX = 5;

export function readRecent(): string[] {
  try {
    const v: unknown = JSON.parse(localStorage.getItem(RECENT_KEY) ?? "[]");
    return Array.isArray(v) ? v.filter((x): x is string => typeof x === "string").slice(0, RECENT_MAX) : [];
  } catch {
    return [];
  }
}

export function pushRecent(id: string): string[] {
  const next = [id, ...readRecent().filter((x) => x !== id)].slice(0, RECENT_MAX);
  try { localStorage.setItem(RECENT_KEY, JSON.stringify(next)); } catch { /* storage full or off: Recent stays as it was */ }
  return next;
}

export function clearRecent() {
  try { localStorage.removeItem(RECENT_KEY); } catch { /* nothing to clear */ }
}


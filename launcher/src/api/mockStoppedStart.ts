// Mock state-file boundary. Rust stopped_start::read is authoritative; these fixtures let browser tests script
// malformed and stale evidence without manufacturing a notice directly.
import type { StopCause, StoppedStart } from "./commands";
export type StopScript = "roster" | "boot-mod" | "content" | "unknown" | "garbled" | "stale" | "quit";
const MOCK_NAMES: Record<string, string> = { "new-items": "New Items", "big-stacks": "Big Stacks" };
export function mockStoppedFile(kind: StopScript, pid: number, at: number): string {
  if (kind === "garbled") return "{";
  if (kind === "quit") return "{}";
  return JSON.stringify({ format: kind === "unknown" ? 99 : 1, pid: kind === "stale" ? pid - 1 : pid,
    utc: new Date(kind === "stale" ? at - 60_000 : at).toISOString(),
    kind: kind === "boot-mod" || kind === "content" ? kind : "roster", mods: ["new-items", "big-stacks"],
    reason: kind === "boot-mod" ? "boot mod(s) new-items (required)"
      : kind === "content" ? "kiln.assets refused the built GameKnowledgeResource" : "The roster holds at most 128 NPCs.",
    causes: kind === "boot-mod" ? [{ modId: "new-items", message: "tiny must be a multiple of 8 between 8 and 128. Got 10." }] : [],
    advice: kind === "content" ? "Remove or update these mods, then start again. If it still stops, send kiln/logs/kiln.log to the mods' authors or to Kiln."
      : kind === "boot-mod" ? "Correct that setting or switch the mod off before starting again."
      : "Switch one of these mods off before starting again.",
    exitCode: kind === "boot-mod" ? 19201 : kind === "content" ? 19203 : 19202 });
}
export function readMockStop(text: string, pid: number, began: number, ended: number): StoppedStart | null {
  if (new TextEncoder().encode(text).length > 256 * 1024) return null;
  try {
    const v = JSON.parse(text);
    const time = Date.parse(v.utc);
    if (v.format !== 1 || v.pid !== pid || !Number.isFinite(time) || time < began || time > ended
      || !["roster", "boot-mod", "content"].includes(v.kind) || typeof v.reason !== "string" || !v.reason.trim()
      || typeof v.advice !== "string" || !Array.isArray(v.mods) || !v.mods.every((m: unknown) => typeof m === "string")) return null;
    const rawCauses: unknown[] = Array.isArray(v.causes) ? v.causes : [];
    const causes: StopCause[] = rawCauses.flatMap((c) => {
      if (!c || typeof c !== "object" || typeof (c as { message?: unknown }).message !== "string") return [];
      const modId = typeof (c as { modId?: unknown }).modId === "string" ? (c as { modId: string }).modId : undefined;
      const name = typeof (c as { name?: unknown }).name === "string" ? (c as { name: string }).name : (modId ? (MOCK_NAMES[modId] ?? modId) : undefined);
      return [{ ...(modId ? { modId } : {}), ...(name ? { name } : {}), message: (c as { message: string }).message }];
    });
    return { kind: v.kind, pid: v.pid, utc: v.utc, reason: v.reason, advice: v.advice, mods: v.mods,
      names: v.mods.map((id: string) => MOCK_NAMES[id] ?? id), exitCode: v.exitCode,
      ...(causes.length ? { causes } : {}) };
  } catch { return null; }
}

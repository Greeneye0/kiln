// Drag and drop onto a server's Mods page (Genshi, 0.2.0-dev.31.31): the words and choices of the Add mods dialog
// from the backend's plan (kiln_manage::server::add, `server_mods_plan`), and where a drop lands. Pure, for the unit
// tests (unit/server-dragdrop.test.tsx); the page and the dialog are ServerModsDrop.tsx.
import type { DroppedPack, LibraryRef, PackSkip, PackSkipped, ServerAddItem, ServerAddPlan, ServerInstance, ServerLiveApply } from "../../api/commands";

/** A server with no folder on this computer (reached over SSH): the launcher can't place files there. */
export function isRemote(srv: Pick<ServerInstance, "kind"> & { runner?: string } | undefined): boolean {
  return !!srv && (srv.kind === "remote" || srv.runner === "remote");
}

/** Is a drop at `p` (the window's physical pixels, as Tauri gives it) inside `r` (CSS pixels)? */
export function dropInside(r: { left: number; right: number; top: number; bottom: number } | undefined, p: { x: number; y: number } | undefined, dpr = 1): boolean {
  if (!r || !p) return false;
  const x = p.x / dpr, y = p.y / dpr;
  return x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
}

/** What goes in (new mods and updates), what is there already, what can't go on this server. */
export function planGroups(plan: Pick<ServerAddPlan, "items"> | undefined) {
  const items = plan?.items ?? [];
  return {
    install: items.filter((i) => i.action === "new" || i.action === "update"),
    same: items.filter((i) => i.action === "same"),
    refused: items.filter((i) => i.action === "refused"),
  };
}

/** The entries the install sends: new mods and updates (what is there already needs nothing). */
export function installEntries(plan: Pick<ServerAddPlan, "items"> | undefined): LibraryRef[] {
  return planGroups(plan).install.map((i) => i.entry);
}

/** How a running server takes the drop as a whole: "stop" when one of the mods can't change while it runs, else
 *  "restart" when one loads at the next start, else "hot" when Kiln loads them now; null when stopped or nothing goes
 *  in. */
export function liveNeed(plan: Pick<ServerAddPlan, "items" | "running"> | undefined): ServerLiveApply | null {
  if (!plan?.running) return null;
  const live = planGroups(plan).install.map((i) => i.live ?? null);
  if (live.includes("stop")) return "stop";
  if (live.includes("restart")) return "restart";
  if (live.includes("hot")) return "hot";
  return null;
}

/** The mods that must wait for a stopped server (named in the dialog's banner). */
export function needStop(plan: Pick<ServerAddPlan, "items"> | undefined): ServerAddItem[] {
  return planGroups(plan).install.filter((i) => i.live === "stop");
}

export interface ProfileOffer {
  item: ServerAddItem;
  entry: LibraryRef;
  /** "instead": a client-only mod refused for the server; "also": a server mod players need too. */
  why: "instead" | "also";
}

/** What the dialog offers for the player's own profile: a client-only mod instead of the server, and a mod players need
 *  (`clients: "mod"`) as well, with the copy of the drop a game takes. One offer per mod. */
export function profileOffers(plan: Pick<ServerAddPlan, "items"> | undefined): ProfileOffer[] {
  const out: ProfileOffer[] = [];
  for (const item of plan?.items ?? []) {
    const entry = item.profileEntry;
    if (!entry || out.some((o) => o.entry.kind === entry.kind && o.entry.id === entry.id)) continue;
    if (item.action === "refused" && item.clientOnly) out.push({ item, entry, why: "instead" });
    else if (item.action !== "refused" && item.clients === "mod") out.push({ item, entry, why: "also" });
  }
  return out;
}

/** The offers ticked when the dialog opens: players need the mod to join, so "also" starts on; a client-only mod was
 *  dropped on the server, so "instead" waits for the player. */
export const offerDefault = (o: ProfileOffer) => o.why === "also";

/** (dev.32.3) The order the dialog lists a dropped pack's skipped mods in: client-side mods first (players install these
 *  with the pack), then what can't go on a server, what the file lacks, what the pack has off. */
export const PACK_SKIP_ORDER: PackSkip[] = ["client", "refused", "absent", "off"];

/** (dev.32.3) One dropped modpack with its skipped mods, grouped by why (empty groups left out). */
export function packSections(plan: Pick<ServerAddPlan, "packs" | "packSkipped"> | undefined): { pack: DroppedPack; groups: { why: PackSkip; mods: PackSkipped[] }[]; count: number }[] {
  const skipped = uniquePackSkips(plan?.packSkipped ?? []);
  const shown = new Set<string>();
  return (plan?.packs ?? []).map((pack) => {
    const mine = shown.has(pack.name) ? [] : skipped.filter((s) => s.pack === pack.name);
    shown.add(pack.name);
    const groups = PACK_SKIP_ORDER.map((why) => ({ why, mods: mine.filter((s) => s.why === why) })).filter((g) => g.mods.length > 0);
    return { pack, groups, count: mine.length };
  });
}

/** `kdh1:…` key of an entry, for the dialog's choices. */
export const entryKey = (r: LibraryRef) => `${r.kind}:${r.id}:${r.hash}`;

/** One part of a drop, pack or add that was left out of the server, with the reason. */
export interface LeftOutPart {
  key: string;
  name: string;
  reason: string | null;
  source: "refused" | "skipped" | "pack";
  pack?: string;
  packWhy?: PackSkip;
}

function uniquePackSkips(skips: PackSkipped[]) {
  return [...new Map(skips.map((s) => [JSON.stringify([s.pack, entryKey(s.entry), s.why, s.reason]), s])).values()];
}

/** Every part of a drop plan that will not go on the server: refused items, skipped files and skipped pack parts. */
export function leftOutOf(plan: Pick<ServerAddPlan, "items" | "skipped" | "packSkipped"> | undefined): LeftOutPart[] {
  if (!plan) return [];
  const out: LeftOutPart[] = [];
  for (const i of plan.items ?? []) {
    if (i.action === "refused") {
      out.push({ key: entryKey(i.entry), name: i.name, reason: i.reason ?? null, source: "refused" });
    }
  }
  for (const s of plan.skipped ?? []) {
    const name = s.path.split(/[\\/]/).pop() || s.path;
    out.push({ key: `skip:${s.path}`, name, reason: s.reason || null, source: "skipped" });
  }
  for (const s of uniquePackSkips(plan.packSkipped ?? [])) {
    out.push({ key: `pack:${s.pack}:${entryKey(s.entry)}`, name: s.name, reason: s.reason ?? null, source: "pack", pack: s.pack, packWhy: s.why });
  }
  return [...new Map(out.map((part) => {
    const key = JSON.stringify([part.key, part.packWhy, part.reason]);
    return [key, { ...part, key }] as const;
  })).values()];
}

// Where the admin map's "Find & filter" data and icons come from, and the URLs an icon is tried at (0.2.0-dev.33.18).
// No Leaflet here: the unit tests (unit/admin-map-finder.test.ts) run it without a map.
//   - The data (find.json, chests.json, ore.json, pts.bin): the map art's own `map/data/` first (a local copy: the
//     Kiln Launcher's $KILN_ADMIN_EXTRAS, a Kilnwarden owner's copy), else the host's AdminHost.mapFinderRoot (Kiln's
//     asset API, https://assets.kiln.nexus/v1/map-finder/<build>/). A redirect there (`latest`, or a build the API has
//     no pack for) is followed once and the concrete build it lands on is kept, so the rest is fetched without one.
//   - The icons: the names find.json gives (`p-creature-wolf.webp`), tried first where the data came from: the art's
//     `map/i/`, or the host's AdminHost.mapFinderIconsRoot (the asset API's map-finder-icons, pinned the same way).
//     The chests' pins: the game art's `g-icon_chest-<type>.webp` (extract_map), then `p-chest-<type>.webp`.
//   - An icon that none of its URLs answers is drawn as the entry's dot or a neutral pin (engine.ts ImgMarker,
//     MapView.tsx MapIcon): a marker is never invisible. A URL that failed is not asked again for DEAD_MS anywhere on
//     the page (deadIcon): a panel row that mounts again, the search's results at each key, the map's markers.
import { isRemoteRoot } from "../pick/icons";
import type { FindData, FindEntry } from "./engine";

/** Where the finder's data came from and where its icons are looked for. */
export interface FindSource {
  /** base URL of find.json, chests.json, ore.json and pts.bin (ends in "/") */
  data: string;
  /** the data came from the host's mapFinderRoot (Kiln's asset API), not the map art */
  remote: boolean;
  /** icon bases in the order an icon is tried (each ends in "/") */
  icons: string[];
}

/** The pin drawn for a map icon none of whose URLs answered, where its entry has no colour of its own. */
export const NEUTRAL_PIN = "#d8c9a6";

/** A fetch to the host's asset API: no cookies, no referrer (the API never learns the page's address). */
export const REMOTE_INIT: RequestInit = { credentials: "omit", referrerPolicy: "no-referrer" };

const ICON_NAME = /^(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9_.-]{0,199}$/;
/** An icon's file name as the data gives it, or null where it cannot be one (a path, `..`, markup). */
export const iconName = (name: unknown): string | null => (typeof name === "string" && ICON_NAME.test(name) ? name : null);

/** A host's base URL ending in "/", or null where it gave none. */
export const rootOf = (url: string | null | undefined): string | null => (url ? (url.endsWith("/") ? url : `${url}/`) : null);

/** How long an icon URL that failed is left alone (no art, no network, a name the API lacks). */
export const DEAD_MS = 5 * 60_000;
const dead = new Map<string, number>();
/** An icon URL that did not load: the page asks it again only after DEAD_MS (or forgetDeadIcons). */
export function deadIcon(url: string, now = Date.now()): void {
  dead.set(url, now);
}
/** The URLs of these not known to fail, in order. */
export function liveIconUrls(urls: readonly string[], now = Date.now()): string[] {
  return urls.filter((u) => {
    const at = dead.get(u);
    if (at === undefined) return true;
    if (now - at < DEAD_MS) return false;
    dead.delete(u);
    return true;
  });
}
/** "Try again": every icon URL may be asked once more. */
export function forgetDeadIcons(): void {
  dead.clear();
}

/** An icon's URLs under these bases, in order (none for a name that cannot be a file name). */
export function iconUrls(bases: readonly string[], name: unknown): string[] {
  const n = iconName(name);
  return n ? [...new Set(bases.map((b) => b + n))] : [];
}

/** A finder entry's icon URLs (find.json's `img`), where the data came from first. */
export const finderIconUrls = (src: FindSource | null | undefined, name: unknown): string[] => (src ? iconUrls(src.icons, name) : []);

const CHEST_TYPE: Record<number, string> = { 1: "gold", 2: "silver", 3: "wood" };
/** A chest's pin by its type (1 gold, 2 silver, 3 wood, else wood): the game art's own icon (extract_map's
 *  `g-icon_chest-*`), then the finder's `p-chest-*` where its icons are. */
export function chestIconUrls(mapRoot: string, src: FindSource | null | undefined, type: number): string[] {
  const t = CHEST_TYPE[type] ?? "wood";
  return [...new Set([`${mapRoot}i/g-icon_chest-${t}.webp`, ...finderIconUrls(src, `p-chest-${t}.webp`)])];
}

/** Whether a URL is fetched from another site (an asset API): such images are asked for with CORS, so drawing them
 *  on the map's canvas leaves it readable. */
export const isRemoteUrl = (url: string): boolean => isRemoteRoot(url);

/** The base a response came from: its URL after redirects without `tail`, where it stayed on the same site; else
 *  the base asked for. */
export function pinnedBase(asked: string, finalUrl: string | null | undefined, tail: string): string {
  if (!finalUrl || !finalUrl.endsWith(`/${tail}`)) return asked;
  try {
    const here = typeof location === "undefined" ? "http://localhost/" : location.href;
    if (new URL(finalUrl, here).origin !== new URL(asked, here).origin) return asked;
  } catch {
    return asked;
  }
  return finalUrl.slice(0, -tail.length);
}

const SECTIONS = ["spawns", "gather", "ore", "chests"] as const;
const isObj = (v: unknown): v is Record<string, unknown> => typeof v === "object" && v !== null && !Array.isArray(v);
const HEX_COLOR = /^#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$/;

/** find.json as the panel reads it: the four sections and the drops, each an object (a missing one empty); entries
 *  without a name or count, and drops without a list, are left out; a colour that is not `#hex` is dropped (it is
 *  drawn on the canvas and set as a CSS background: never a `url(…)`). Null for something else. */
export function shapeFind(doc: unknown): FindData | null {
  if (!isObj(doc) || !SECTIONS.some((s) => isObj(doc[s]))) return null;
  const out = { spawns: {}, gather: {}, ore: {}, chests: {}, drops: {} } as FindData;
  for (const s of SECTIONS) {
    const sec = doc[s];
    if (!isObj(sec)) continue;
    for (const [slug, e] of Object.entries(sec)) {
      if (!isObj(e) || typeof e.n !== "string" || typeof e.c !== "number") continue;
      const entry = { ...e } as unknown as FindEntry;
      if (entry.color !== undefined && !(typeof entry.color === "string" && HEX_COLOR.test(entry.color))) delete entry.color;
      out[s][slug] = entry;
    }
  }
  if (isObj(doc.drops)) for (const [item, d] of Object.entries(doc.drops)) if (isObj(d) && Array.isArray(d.by)) out.drops[item] = { by: d.by.filter((b): b is string => typeof b === "string"), img: typeof d.img === "string" ? d.img : undefined };
  return out;
}

/** The first icon name in the data (the one the icons' base is pinned with). */
function firstIcon(F: FindData): string | null {
  for (const s of SECTIONS) for (const e of Object.values(F[s])) { const n = iconName(e.img); if (n) return n; }
  return null;
}

const isJson = (r: Response) => (r.headers.get("content-type") ?? "").includes("json");

/** How long the asset API may take for find.json (215 KB) and for the icons' HEAD before the page stops waiting: a
 *  connection that hangs (a captive portal, a stalled proxy) must not leave the Find tab on "Loading…". */
export const FIND_TIMEOUT_MS = 30_000;
export const PROBE_TIMEOUT_MS = 10_000;

/** `work` with a fetch that gives up after `ms` (an abort; the body read inside `work` counts too). */
async function timed<T>(ms: number, work: (signal: AbortSignal) => Promise<T>): Promise<T> {
  const ac = new AbortController();
  const t = setTimeout(() => ac.abort(), ms);
  try {
    return await work(ac.signal);
  } finally {
    clearTimeout(t);
  }
}

/** Why the finder has no data: `missing` (no local copy and the host gives no asset API) or `unreachable` (the host's
 *  asset API did not answer with finder data: offline, down, a timeout). */
export type FindProblem = "missing" | "unreachable";
export class FindError extends Error {
  readonly problem: FindProblem;
  constructor(problem: FindProblem, message: string) {
    super(message);
    this.problem = problem;
  }
}

/** The finder's data and where it came from: the map art's `data/find.json`, else the host's (mapFinderRoot, with
 *  its icons at mapFinderIconsRoot). Rejects with a FindError saying what was missing where neither has it. */
export async function loadFindData(mapRoot: string, host: { data?: string | null; icons?: string | null }, get: typeof fetch = fetch,
  wait: { find: number; probe: number } = { find: FIND_TIMEOUT_MS, probe: PROBE_TIMEOUT_MS }): Promise<{ F: FindData; src: FindSource }> {
  const localIcons = `${mapRoot}i/`;
  const remoteData = rootOf(host.data), remoteIcons = rootOf(host.icons);
  const local = await get(`${mapRoot}data/find.json`).catch(() => null);
  if (local?.ok && isJson(local)) {
    const F = shapeFind(await local.json().catch(() => null));
    if (F) return { F, src: { data: `${mapRoot}data/`, remote: false, icons: remoteIcons ? [localIcons, remoteIcons] : [localIcons] } };
  }
  if (!remoteData) throw new FindError("missing", `data/find.json: ${local ? local.status : "no answer"}`);
  const { F, url } = await timed(wait.find, async (signal) => {
    const r = await get(`${remoteData}find.json`, { ...REMOTE_INIT, signal }).catch((e: Error) => { throw new FindError("unreachable", `find.json: ${e.name === "AbortError" ? "timed out" : e.message}`); });
    if (!r.ok || !isJson(r)) throw new FindError("unreachable", `find.json: ${r.status}`);
    const F = shapeFind(await r.json().catch(() => null));
    if (!F) throw new FindError("unreachable", "find.json: not finder data");
    return { F, url: r.url };
  });
  let icons = remoteIcons;
  const probe = icons && firstIcon(F);
  if (icons && probe) {
    const asked = icons;
    const h = await timed(wait.probe, (signal) => get(`${asked}${probe}`, { ...REMOTE_INIT, method: "HEAD", signal })).catch(() => null);
    if (h?.ok) icons = pinnedBase(icons, h.url, probe);
  }
  return { F, src: { data: pinnedBase(remoteData, url, "find.json"), remote: true, icons: icons ? [icons, localIcons] : [localIcons] } };
}

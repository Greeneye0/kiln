// Where the admin map's own art comes from (0.2.0-dev.33.18): the relief (gpu/), the tiles, the marker icons (i/g-*),
// the markers and their texts (game/). No Leaflet here: the unit tests (unit/admin-map-art.test.ts) run it without a map.
//   - The host's own copy first, always (assetsRoot() + "map/": the Kiln Launcher's Game art made from the user's
//     installed game, a Kilnwarden owner's copy of it). Local art always wins.
//   - Else, where the host makes no map art itself (its art state says `canExtract: false`: Kilnwarden, a launcher
//     without the game), the host's AdminHost.mapArtRoot: Kiln's asset API at the server's game build
//     (https://assets.kiln.nexus/v1/map-art/<build>/, the same layout). One HEAD finds it; a redirect there (`latest`,
//     or a build the API has no art for, which goes to its latest) is followed once and the concrete build it lands on
//     is kept, so every file after is asked at its immutable URL (no redirect per tile; the browser keeps them a year).
//     Where the host named a build and the API had another, the page says so in one short line (`wanted`).
//   - The API not answering (offline, a timeout, the API failing) is not "no hosted art": the page says so in one short
//     line with "Retry" (as the Find tab does), and asks again only when told to.
//   - A host that waits for its own art (the launcher with the game: "Preparing map art…") never downloads it.
//   - The game's fonts are never downloaded: the map's labels use the pages' own fonts where the art has none.
import { create } from "zustand";
import { REMOTE_INIT, pinnedBase, rootOf } from "./finder";

/** The file the page probes for the map art (it is in every complete copy, local or hosted). */
export const ART_PROBE = "gpu/d/0_0.webp";
/** How long the asset API may take to answer the probe before the page goes on without it. */
export const ART_PROBE_TIMEOUT_MS = 10_000;
/** How long one hosted JSON file (markers.json 330 KB, a language 130 KB) may take: a connection that hangs after the
 *  probe must not leave the Markers tab empty for ever. */
export const ART_JSON_TIMEOUT_MS = 30_000;
/** How long one hosted relief file (base.bin 2 MB, a detail tile 190 KB) may take before the relief gives up and the
 *  tiles stay: a guard against a connection that hangs, not a speed limit. */
export const ART_FILE_TIMEOUT_MS = 120_000;

/** Where the map's art is read from. */
export interface MapArtSource {
  /** base URL of gpu/, tiles/, i/ and game/ (ends in "/") */
  root: string;
  /** hosted (the host's mapArtRoot, Kiln's asset API), not the host's own copy */
  remote: boolean;
  /** the game build of the hosted art (the API's Kiln-Asset-Build, else the build in its URL); null for a local copy */
  build: string | null;
  /** the game build the host asked for, where the API had none and gave another (its latest); else null */
  wanted: string | null;
}

/** What the page found: its art, `false` (none: a plain background), or `"unreachable"` (the host's asset API did not
 *  answer: offline, a timeout, a server error; a plain background with "Retry"). */
export type MapArtFound = MapArtSource | false | "unreachable";

const BUILD = /^[0-9]{1,12}$/;

/** The build a hosted root names as its last segment (`…/map-art/1326332/`), or null (`latest`, a root of another
 *  shape). */
export function buildOfRoot(root: string | null | undefined): string | null {
  const m = root ? /\/([0-9]{1,12})\/$/.exec(root) : null;
  return m ? m[1]! : null;
}

const isImage = (r: Response | null | undefined): r is Response => !!r?.ok && (r.headers.get("content-type") ?? "").startsWith("image");

/** Two sources are the same where they read the same files: the page keeps its map (and the view) for an equal one. */
export const sameArt = (a: MapArtSource | false | null, b: MapArtSource | false | null): boolean =>
  a === b || (!!a && !!b && a.root === b.root && a.remote === b.remote && a.build === b.build && a.wanted === b.wanted);

/** A fetch's options for a hosted file: no cookies, no referrer, and given up after `ms` (where the browser can). */
export function hostedInit(ms: number): RequestInit {
  const timeout = (AbortSignal as { timeout?: (ms: number) => AbortSignal }).timeout;
  return typeof timeout === "function" ? { ...REMOTE_INIT, signal: timeout.call(AbortSignal, ms) } : { ...REMOTE_INIT };
}

/** The map art the page reads: the host's own copy at `localRoot`, else (where the host makes none itself) the hosted
 *  art at `hostedRoot`, else false (a plain background: players, zones, altars and Find & filter still work), or
 *  "unreachable" where the hosted art did not answer at all (no response, `timeoutMs`, a 5xx or 429; a 404 or an
 *  answer that is not a picture is "none here": false). `canMake`: the host makes the art itself (the launcher with the
 *  game), so the page waits for it instead. */
export async function findMapArt(localRoot: string, hostedRoot: string | null | undefined, canMake: boolean, get: typeof fetch = fetch,
  timeoutMs = ART_PROBE_TIMEOUT_MS): Promise<MapArtFound> {
  const local = await get(`${localRoot}${ART_PROBE}`, { method: "HEAD" }).catch(() => null);
  if (isImage(local)) return { root: localRoot, remote: false, build: null, wanted: null };
  const hosted = rootOf(hostedRoot);
  if (canMake || !hosted) return false;
  const ac = new AbortController();
  const timer = setTimeout(() => ac.abort(), timeoutMs);
  let r: Response | null;
  try {
    // no cookies, no referrer: the API never learns the page's address
    r = await get(`${hosted}${ART_PROBE}`, { ...REMOTE_INIT, method: "HEAD", signal: ac.signal }).catch(() => null);
  } finally {
    clearTimeout(timer);
  }
  if (!r || r.status >= 500 || r.status === 429) return "unreachable";
  if (!isImage(r)) return false;
  const root = pinnedBase(hosted, r.url, ART_PROBE);
  const header = r.headers.get("Kiln-Asset-Build");
  const served = header && BUILD.test(header) ? header : buildOfRoot(root);
  const asked = buildOfRoot(hosted);
  return { root, remote: true, build: served, wanted: asked && served && asked !== served ? asked : null };
}

/** The art the open Map page draws: null while no Map page is open or its art is not known yet, false for none (a
 *  plain background, also while the asset API does not answer), else its source (`remote`: Kiln's asset API). */
export const mapArtShown = create<{ src: MapArtSource | false | null }>(() => ({ src: null }));
/** The Map page says what it draws (MapView). */
export const setMapArtShown = (src: MapArtSource | false | null): void => mapArtShown.setState({ src });
/** A hook for a host's own notices: the art the open Map page draws (see `mapArtShown`). Kilnwarden hides its "This
 *  server has no map art yet" notice once this is the hosted art (`remote: true`). Since 0.2.0-dev.33.18. */
export const useMapArtShown = (): MapArtSource | false | null => mapArtShown((s) => s.src);

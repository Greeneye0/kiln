// MapView: the admin map: a Leaflet map built on the Enshrouded Interactive Map (MIT, Nicolas Ferreira;
// licenses/Enshrouded-Interactive-Map-LICENSE.txt) with the side panel (markers, find & filter, live), the search box, the context menus and the live overlays: players
// from the state pushes, waypoints and graves (launcher history; graves are a layer of their own, switched on or off per
// server and cleared with "Clear graves", 0.2.0-dev.33.17), protection zones (zones_list, editable from the map
// with zones_add / zones_remove: "New zone here…" with a radius handle to drag; on Kilnwarden a box too, with a handle
// on each side and corner, 0.2.0-dev.32.3), Flame Altars and their build zones
// (altars_list, 0.2.0-dev.31.32), enemies near players, routes; teleports to any spot, the signed-in user's own player
// first where the host says who that is (AdminHost.useSelfSteamId). Assets: assetsRoot() + "map/" (../catalog.ts); the
// Find tab's data and icons where that has none: the host's asset API (AdminHost.mapFinderRoot / mapFinderIconsRoot,
// 0.2.0-dev.33.18, ./finder.ts), also without map art. An icon that does not load shows its entry's dot (MapIcon). Where
// the host has no map art and makes none itself, the art (relief, tiles, marker icons, markers) is its hosted copy at
// the server's game build (AdminHost.mapArtRoot, 0.2.0-dev.33.18, ./artSource.ts); its own copy always wins.
import { useQueryClient } from "@tanstack/react-query";
import { startTransition, useCallback, useEffect, useMemo, useRef, useState, type ImgHTMLAttributes, type MutableRefObject, type PointerEvent as ReactPointerEvent, type ReactNode } from "react";
import { useNavigate } from "react-router-dom";
import { create } from "zustand";
import { adminHost, callAdmin, useAdminCall, useAdminQuery, useAdminState, useHasOp, type AdminPlayer, type AdminPos } from "../../api/admin";
import { formatLocale, rich, t as tr, useT } from "../../i18n";
import { assetsRoot, prettyTemplate } from "../catalog";
import { playerName, useServerId } from "../common";
import { clearGraves, deleteWaypoint, gravesShown, saveWaypoint, setGravesShown, shownGraves, useHistory, type Grave } from "../history";
import type { EnemiesResult, Zone } from "../types";
import { Banner, Button, TextInput, confirm, toastError, toastOk, agoS } from "../ui";
import { ACTIONS, actionLabel, DEFAULT_DENY, presetFields, useMapFocus, useMapZoneEdit, useZoneDraft, zoneArgs, zoneBoxOf, zoneLook, zoneSizeText, zoneSummary, type ZoneForm, type ZoneKind, type ZoneLook, type ZoneRow } from "../zones";
import { Choice } from "../pick/controls";
import type { PickedSpot } from "../pick/spot";
import type { Place } from "../api/creatures-admin";
import { useProtectFeatures, type Base, type Team } from "../api/protect-admin";
import { hostHasFeature, useHostOp } from "../catalog";
import { SAFE_FX_NEW, ZoneKindTiles, useZoneEffects } from "../pages/zones/ZoneKinds";
import { BoxEditor, ZoneShapeTiles, useZoneShapes, type ZoneShapeName } from "../pages/zones/ZoneShape";
import { boxFromRadius, boxText, okSize, type BoxSize, type Plan } from "./zonebox";
import { altarGroups, altarShapes, altarsCount, altarsHidden, altarsNote, baseOverlay, type AltarGroup, type AltarShape, type AltarsResult, type MapBox } from "./altars";
import { Height, KIND_COLOR, MapEngine, ZONE_COLOR, markerSetKey, posTxt, withLevel, type FindData, type Finder, type FinderKind, type Look, type MarkerData, type MenuTarget, type Route, type Spot } from "./engine";
import { SIZE_SCALE, loadReadability, saveReadability, type MapFont, type MapReadability, type MapSize } from "./readability";
import { CHEST_LV_MAX, CHEST_LV_MIN, CHEST_LV_STEP, chestLvFromRatio, countMarkers, isChestLvNarrowed, normalizeChestLv, pickChestLvThumb, resetChestLv, setChestLvMax, setChestLvMin, type MarkerFilterCounts } from "./filters";
import { hostSpotEntries } from "./hostSpot";
import { findMapArt, sameArt, setMapArtShown, type MapArtSource } from "./artSource";
import { FindError, NEUTRAL_PIN, deadIcon, finderIconUrls, forgetDeadIcons, iconUrls, isRemoteUrl, liveIconUrls, rootOf, type FindProblem, type FindSource } from "./finder";
import "./map.css";

/** The map art's base URL (read when used: the host may set it after this module loaded). */
export const mapRoot = () => `${assetsRoot()}map/`;
/** A marker icon of the map art at `root` (the page's art: its own copy or the hosted one): its URLs (one). */
const artIcon = (root: string, name: string | null | undefined) => iconUrls([`${root}i/`], name);

/** A map icon in the side panel and the search: the first of its URLs that loads; where none does (no map art, a name
 *  neither the art nor the asset API has) or there is none, the entry's dot (its colour, else a neutral pin). Never a
 *  broken picture. An icon of the asset API (hosted map art, the finder's icons) goes without cookies or a referrer, as
 *  the map's own pictures do (engine.ts img). */
function MapIcon({ urls, color, ...img }: { urls: readonly string[]; color?: string | null } & Omit<ImgHTMLAttributes<HTMLImageElement>, "src">) {
  // a URL that failed anywhere on the page (another row, the map, an earlier mount of this one) is not asked again
  // for a while (finder.ts deadIcon): rows that mount again and the search's results at each key ask nothing twice
  const [, failed] = useState(0);
  const url = liveIconUrls(urls)[0];
  if (!url) return <i className="ka-dot" style={{ background: color ?? NEUTRAL_PIN }} data-icon-fallback="" />;
  return <img {...img} src={url} alt="" referrerPolicy="no-referrer" crossOrigin={isRemoteUrl(url) ? "anonymous" : undefined} onError={() => { deadIcon(url); failed((n) => n + 1); }} />;
}
const STORE = "kiln.admin.map.v1";

/** The zone being made or resized on the map: the circle the engine draws (with its radius handle) and the radius the
 *  open form shows, kept in step whichever of the two changes it; `look`: the colour of the kind picked for it
 *  (Kilnwarden's presets: a PvP zone's ember, a safe zone's green; none: the draft's own yellow). Kilnwarden's box
 *  (`shape: "box"`, 0.2.0-dev.32.3): its `size` and centre `pos`, which its handles and the form's chips both change
 *  (the radius is kept for a switch back to a sphere). */
interface ZoneDraft { pos: Spot; radius: number; look?: ZoneLook | null; shape?: ZoneShapeName; size?: BoxSize | null }
const useZoneDraftShape = create<{ d: ZoneDraft | null; set: (d: ZoneDraft | null) => void }>((set) => ({ d: null, set: (d) => set({ d }) }));
const setDraftRadius = (radius: number) => { const d = useZoneDraftShape.getState().d; if (d && d.radius !== radius) useZoneDraftShape.getState().set({ ...d, radius }); };
/** A box's handle dragged on the map: the box's new centre and floor sides (its height stays). */
const setDraftBox = (p: Plan) => {
  const d = useZoneDraftShape.getState().d;
  if (!d?.size) return;
  useZoneDraftShape.getState().set({ ...d, pos: { ...d.pos, x: p.cx, z: p.cz }, size: { ...d.size, x: p.sx, z: p.sz } });
};
/** The form's chips or height changed the box (its centre stays). */
const setDraftSize = (size: BoxSize) => { const d = useZoneDraftShape.getState().d; if (d) useZoneDraftShape.getState().set({ ...d, size }); };
/** Sphere or box: a box starts around the sphere (2r each way) or as it was before the switch; the radius is kept. */
const setDraftShape = (shape: ZoneShapeName) => {
  const d = useZoneDraftShape.getState().d;
  if (!d || (d.shape ?? "sphere") === shape) return;
  useZoneDraftShape.getState().set({ ...d, shape, size: d.size ?? boxFromRadius(d.radius) });
};
const setDraftLook = (look: ZoneLook | null) => { const d = useZoneDraftShape.getState().d; if (d && (d.look ?? null) !== look) useZoneDraftShape.getState().set({ ...d, look }); };
const noSelf = (): string | null => null;

interface MapUi {
  vis: Record<string, boolean> | null;
  names: boolean;
  hideFound: boolean;
  found: number[];
  finders: Finder[];
  view: { x: number; z: number; zoom: number } | null;
  tab: "layers" | "find" | "live";
  side: boolean;
  look: Look;
  chestLv: [number, number];
  surfaceOnly: boolean;
  enemies: boolean;
  /** the Flame Altar layer (altars_list) */
  altars: boolean;
  route: Route | null;
  follow: number | null;
  open: Record<string, boolean>;
  /** Marker text language (a game language code; null: the system language's best match). */
  lang: string | null;
  /** The marker set `found` belongs to (engine.markerSetKey): found marks are point indices. */
  foundKey: string | null;
}
const DEF: MapUi = {
  vis: null, names: true, hideFound: false, found: [], finders: [], view: null, tab: "live", side: true,
  look: { spacing: 8, fog: true, flame: 5, animate: true }, chestLv: [5, 50], surfaceOnly: false, enemies: false, altars: true, route: null, follow: null, open: {},
  lang: null, foundKey: null,
};
// `chestLv` intentionally persists in localStorage across reloads and admin-page navigation so deliberate level bands
// are preserved, paired with normalizeChestLv validation and an always-visible on-map filter pill + one-click Reset.
const loadUi = (): MapUi => {
  try {
    const raw = JSON.parse(localStorage.getItem(STORE) ?? "{}") as Partial<MapUi>;
    return { ...DEF, ...raw, chestLv: normalizeChestLv(raw.chestLv) };
  } catch {
    return { ...DEF, chestLv: resetChestLv() };
  }
};

// forgiving match (the Interactive Map's match.js): accents ignored, words in any order, close forms
const norm = (s: string) => (s || "").normalize("NFD").replace(/[̀-ͯ]/g, "").toLowerCase();
const words = (s: string) => norm(s).split(/[^a-z0-9]+/).filter(Boolean);
const pre = (a: string, b: string) => { let i = 0; while (i < a.length && i < b.length && a[i] === b[i]) i++; return i; };
const wordHit = (q: string, w: string) => w.startsWith(q) || (q.length >= 4 && pre(q, w) >= Math.max(4, Math.min(q.length, w.length) - 2));
function fmatch(q: string, ...texts: (string | undefined | null)[]) {
  const nq = norm(q).trim();
  if (!nq) return true;
  const qw = words(q);
  for (const t of texts) {
    if (!t) continue;
    if (norm(t).includes(nq)) return true;
    const tw = words(t);
    if (qw.every((a) => tw.some((w) => wordHit(a, w)))) return true;
  }
  return false;
}
// one formatter per language: Number#toLocaleString with a locale makes a new Intl.NumberFormat at each call, which was
// the costliest part of re-rendering the counts while the chest level slider moves
const numberFormats = new Map<string, Intl.NumberFormat>();
const fmtN = (n: number) => {
  const loc = formatLocale() ?? "en-US";
  let f = numberFormats.get(loc);
  if (!f) numberFormats.set(loc, (f = new Intl.NumberFormat(loc)));
  return f.format(Number(n));
};
const dist = (d: number) => (d >= 1000 ? tr("admin.map.km", { n: (d / 1000).toFixed(2) }) : tr("admin.map.metres", { n: Math.round(d) }));
/** The compass direction from a to b (N, NE, ... NW). */
function bearing(a: { x: number; z: number }, b: { x: number; z: number }): string {
  switch (Math.round((((Math.atan2(b.x - a.x, b.z - a.z) * 180) / Math.PI + 360) % 360) / 45) % 8) {
    case 0: return tr("admin.map.dir.n");
    case 1: return tr("admin.map.dir.ne");
    case 2: return tr("admin.map.dir.e");
    case 3: return tr("admin.map.dir.se");
    case 4: return tr("admin.map.dir.s");
    case 5: return tr("admin.map.dir.sw");
    case 6: return tr("admin.map.dir.w");
    default: return tr("admin.map.dir.nw");
  }
}
/** "{n:N0} spawn points" and the like: how many of a finder kind. */
function kindCount(kind: FinderKind, n: number): string {
  switch (kind) {
    case "spawns": return tr("admin.map.countSpawns", { n: fmtN(n) });
    case "gather": return tr("admin.map.countGather", { n: fmtN(n) });
    case "ore": return tr("admin.map.countOre", { n: fmtN(n) });
    default: return tr("admin.map.countChests", { n: fmtN(n) });
  }
}

/** Where a teleport goes, for the menu, the question and the toast. */
type Dest = { kind: "here" } | { kind: "to"; name: string } | { kind: "grave" };
const teleportItemText = (who: string, d: Dest) =>
  d.kind === "here" ? tr("admin.map.tpItemHere", { who }) : d.kind === "grave" ? tr("admin.map.tpItemGrave", { who }) : tr("admin.map.tpItemTo", { who, name: d.name });
const moveText = (who: string, d: Dest) =>
  d.kind === "here" ? tr("admin.map.moveHere", { who }) : d.kind === "grave" ? tr("admin.map.moveGrave", { who }) : tr("admin.map.moveTo", { who, name: d.name });
const moveAtText = (who: string, d: Dest, x: number, z: number, h: number) =>
  d.kind === "here" ? tr("admin.map.moveAtHere", { who, x, z, h }) : d.kind === "grave" ? tr("admin.map.moveAtGrave", { who, x, z, h }) : tr("admin.map.moveAtTo", { who, name: d.name, x, z, h });
const teleportedText = (who: string, d: Dest) =>
  d.kind === "here" ? tr("admin.map.teleportedHere", { who }) : d.kind === "grave" ? tr("admin.map.teleportedGrave", { who }) : tr("admin.map.teleportedTo", { who, name: d.name });

interface MenuItem {
  t: ReactNode;
  /** drawn before the text (a host's entry: AdminHost.mapSpotItems) */
  icon?: ReactNode;
  /** a host's entry's id (its button's data-host-item) */
  host?: string;
  tag?: string;
  fn?: () => void;
  /** the menu stays open (the entry opens a form or asks for a second click) */
  keep?: boolean;
  sep?: boolean;
  disabled?: boolean;
}
interface MenuState {
  title: string;
  /** the "This spot" menu (its ground height fills in later) */
  spot?: boolean;
  sub?: string;
  point: { x: number; y: number };
  items: MenuItem[];
  form?: ReactNode;
}

/** `pick`: the map is shown to choose a spot (pick/MapPick.tsx): every menu then starts with "Use this spot". */
export function MapView({ height, pick }: { height: number; pick?: (pos: PickedSpot) => void }) {
  const t = useT();
  const id = useServerId();
  const nav = useNavigate();
  const qc = useQueryClient();
  const st = useAdminState();
  const hist = useHistory(id);
  const players = useMemo(() => (st.state?.players ?? []).filter((p) => p.pos), [st.state]);
  // the Graves layer (per server, with the server's history): the graves since the last "Clear graves", drawn while on
  const graves = useMemo(() => shownGraves(hist), [hist.graves, hist.gravesClearedAt]); // eslint-disable-line react-hooks/exhaustive-deps
  const gravesOn = gravesShown(hist);
  const [ui, setUiState] = useState<MapUi>(loadUi);
  const [readability, setReadability] = useState(loadReadability);
  const readabilityRef = useRef(readability);
  readabilityRef.current = readability;
  const changeReadability = (value: MapReadability) => { setReadability(value); saveReadability(value); };
  const uiRef = useRef(ui);
  uiRef.current = ui;
  const setUi = useCallback((p: Partial<MapUi>) => setUiState((u) => ({ ...u, ...p })), []);
  // the map's view changes at every zoom step and pan: kept here and saved with the rest, never as page state (each
  // moveend re-rendered the whole page, its side panel and lists included)
  const viewRef = useRef(ui.view);
  const viewSave = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const saveUiNow = useCallback((value: MapUi) => {
    try { localStorage.setItem(STORE, JSON.stringify({ ...value, view: viewRef.current })); } catch { /* full */ }
  }, []);
  useEffect(() => {
    const timer = setTimeout(() => saveUiNow(ui), 200);
    return () => clearTimeout(timer);
  }, [ui, saveUiNow]);
  useEffect(() => {
    const flush = () => saveUiNow(uiRef.current);
    window.addEventListener("pagehide", flush);
    return () => {
      window.removeEventListener("pagehide", flush);
      clearTimeout(viewSave.current);
      flush();
    };
  }, [saveUiNow]);

  const box = useRef<HTMLDivElement>(null);
  const eng = useRef<MapEngine | null>(null);
  // the map art: the host's own copy, else its hosted copy (AdminHost.mapArtRoot, ./artSource.ts); false: none (a plain
  // background); null: not known yet. `assets`: whether there is art; `artRoot`: where it is read (the host's own root
  // while there is none)
  const [art, setArt] = useState<MapArtSource | false | null>(null);
  // the hosted art did not answer (offline, a timeout, the API failing): one short line with "Retry", which probes again
  // (nothing retries on its own)
  const [artOff, setArtOff] = useState(false);
  const [artTry, setArtTry] = useState(0);
  const assets = art === null ? null : art !== false;
  const artRoot = art ? art.root : mapRoot();
  // the launcher makes the map art from the game on its own (components/GameArt.tsx, the host's useArtStatus): probe
  // again when it has
  const artStatus = adminHost().useArtStatus();
  // a host's own words while there is no map art (Kilnwarden makes none); undefined: the launcher's
  const noArt = adminHost().useMapNoArt(artStatus);
  const probe = `${artStatus?.extracted ?? ""}|${artStatus?.map ?? ""}`;
  // the hosted art: only where the host makes none itself (its art state says canExtract: false, as Kilnwarden's always
  // does and the launcher's without the game); a host still making its own (the launcher with the game) is waited for.
  // Read at each render: a host that learns it later (Kilnwarden reads its owner's asset API setting after the sign-in)
  // is picked up then
  const hostedArt = rootOf(adminHost().mapArtRoot?.()) ?? "";
  const makesArt = artStatus?.canExtract !== false;
  const [D, setD] = useState<MarkerData | null>(null);
  const [F, setF] = useState<FindData | null>(null);
  // the finder's data (spawns, plants, ore, chest loot) is not extracted from the game yet: a local copy in the map art,
  // else the host's asset API (AdminHost.mapFinderRoot); with neither the Find tab says so, and where the API did not
  // answer (offline, a timeout) it says that, with "Try again"
  const [findMissing, setFindMissing] = useState<FindProblem | null>(null);
  const [findSrc, setFindSrc] = useState<FindSource | null>(null);
  const [findTry, setFindTry] = useState(0);
  // the host's roots, read at every render: a host that learns them later (Kilnwarden reads its owner's asset API
  // setting after the sign-in) is picked up then
  const finderHost = adminHost();
  const finderRoots = `${rootOf(finderHost.mapFinderRoot?.()) ?? ""}\n${rootOf(finderHost.mapFinderIconsRoot?.()) ?? ""}`;
  const [markerLang, setMarkerLang] = useState<string | null>(null);
  const [loading, setLoading] = useState("");
  const coordsSink = useRef<((c: Spot | null) => void) | null>(null);
  const [menu, setMenu] = useState<MenuState | null>(null);
  const [q, setQ] = useState("");
  const [findQ, setFindQ] = useState("");
  const [resultsOpen, setResultsOpen] = useState(false);
  const [enemies, setEnemies] = useState<{ entity: number; pos: AdminPos; name?: string; guid?: string }[]>([]);
  const [enemyErr, setEnemyErr] = useState("");
  const zoneDraft = useZoneDraftShape((s) => s.d);
  const setZoneDraft = useZoneDraftShape((s) => s.set);
  const zones = useAdminQuery<Zone[]>("zones_list", {}, { refetchInterval: 6000 });
  // Flame Altars: a Kiln older than 0.2.0-dev.31.32 has no altars_list (altarsNote says so); a host that lists only a
  // role's ops (Kilnwarden: moderators and up) leaves it out for the others, and the section goes (altarsHidden). Nothing
  // of an earlier answer stays once the session no longer lists it. Bases change seldom.
  const hasAltars = useHasOp("altars_list");
  const altarsQ = useAdminQuery<AltarsResult>("altars_list", {}, { refetchInterval: 15000, enabled: ui.altars });
  // Kilnwarden only (catalog.ts "protect"): each altar's base with its owner team's colour and protection (bases_list and teams_list)
  const hasBasesList = useHostOp("bases_list");
  const hasTeamsList = useHostOp("teams_list");  // (two hooks, both always called)
  const hasBases = hasBasesList && hasTeamsList;
  const basesQ = useAdminQuery<Base[]>("bases_list", {}, { refetchInterval: 15000, enabled: hasBases && ui.altars });
  const teamsQ = useAdminQuery<Team[]>("teams_list", {}, { refetchInterval: 15000, enabled: hasBases && ui.altars });
  const altars = useMemo(() => {
    const shapes = hasAltars ? altarShapes(altarsQ.data) : [];
    return hasBases ? baseOverlay(shapes, basesQ.data, teamsQ.data) : shapes;
  }, [altarsQ.data, hasAltars, hasBases, basesQ.data, teamsQ.data]);
  // Kilnwarden: the Live tab lists the altars by base; without base records they are one list, as before
  const altarsByBase = useMemo(() => altarGroups(altars, hasBases ? basesQ.data : null), [altars, hasBases, basesQ.data]);
  // Kilnwarden's zone presets and kinds (api/protect-admin.ts: the host asked for them and the server has the protection
  // ops): the zone form's tiles, each zone in its kind's colour and words, no radius to change on a base's zone
  const zoneKinds = useProtectFeatures();
  // Kilnwarden only (catalog.ts "creatures"): named places (places_list and places_set), saved from a spot's menu
  // the list where the session lists places_list (a moderator's), the spot menu's "Save place here" where it has places_set
  const hasPlaces = useHostOp("places_list");
  const canPlace = useHostOp("places_set");
  const placesQ = useAdminQuery<Place[]>("places_list", {}, { refetchInterval: 20000, enabled: hasPlaces });
  const placeSet = useAdminCall<Place[], { name: string; x: number; y: number; z: number }>("places_set", { invalidates: ["places_list"] });
  const protectOn = hostHasFeature("protect");
  const altarsRef = useRef<AltarShape[]>(altars);
  altarsRef.current = altars;
  const altarState = { ready: st.ready, hasOp: hasAltars, kiln: st.session?.kiln, error: altarsQ.error?.message };
  const altarLine = altarsNote(altarState);
  const altarsOff = altarsHidden(altarState);
  // the signed-in user's own player, where the host can tell (Kilnwarden: a linked Steam sign-in)
  const selfSid = (adminHost().useSelfSteamId ?? noSelf)();
  const hasZones = useHasOp("zones_add");
  const hasTp = useHasOp("teleport");
  const tp = useAdminCall("teleport");
  const tpp = useAdminCall("teleport_to_player");
  const putZones = (r: Zone[]) => qc.setQueriesData({ queryKey: ["admin", id, "zones_list"] }, r);
  const zoneAdd = useAdminCall<Zone[]>("zones_add", { onSuccess: putZones, onError: (e) => toastError(e), invalidates: ["gameplay_status"] });
  const zoneRemove = useAdminCall<Zone[]>("zones_remove", { onSuccess: putZones, onError: (e) => toastError(e), invalidates: ["gameplay_status"] });
  const closeMenu = useCallback(() => { setMenu(null); setZoneDraft(null); }, [setZoneDraft]);

  // ---------------------------------------------------------------- engine
  useEffect(() => {
    let alive = true;
    // the same source again (another probe, the host's root read anew) keeps the map as it is
    findMapArt(mapRoot(), hostedArt || null, makesArt).then(
      (a) => {
        if (!alive) return;
        const found = a === "unreachable" ? false : a;
        setArtOff(a === "unreachable");
        setArt((was) => (sameArt(was, found) ? was : found));
      },
      () => { if (alive) { setArtOff(false); setArt((was) => (was === false ? was : false)); } },
    );
    return () => { alive = false; };
  }, [probe, hostedArt, makesArt, artTry]);
  // what the page draws, for the host's own notices (useMapArtShown: Kilnwarden hides its "no map art" notice once the
  // hosted art is drawn); nothing once the page is gone
  useEffect(() => { setMapArtShown(art); }, [art]);
  useEffect(() => () => setMapArtShown(null), []);
  const retryArt = useCallback(() => { setArtOff(false); setArtTry((n) => n + 1); }, []);
  const menuRef = useRef<(mt: MenuTarget, p: { x: number; y: number }) => void>(() => undefined);
  useEffect(() => {
    if (art === null || !box.current) return;
    const e = new MapEngine(box.current, art ? art.root : mapRoot(), {
      menu: (mt, p) => menuRef.current(mt, p),
      closeMenu: () => { setMenu(null); useZoneDraftShape.getState().set(null); },
      draftRadius: setDraftRadius,
      draftBox: setDraftBox,
      coords: (c) => coordsSink.current?.(c),
      loading: setLoading,
      view: (v) => {
        viewRef.current = v;
        clearTimeout(viewSave.current);
        viewSave.current = setTimeout(() => saveUiNow(uiRef.current), 200);
      },
      stopFollow: () => { setUi({ follow: null }); },
      error: (m) => toastError({ message: m }),
    }, { look: uiRef.current.look, view: viewRef.current, relief: !!art, readability: readabilityRef.current, remote: !!art && art.remote, localRoot: mapRoot() });
    eng.current = e;
    const ro = new ResizeObserver(() => { e.map.invalidateSize(); e.game?.redraw(); });
    ro.observe(box.current);
    if (art) {
      e.loadMarkers(uiRef.current.lang).then((d) => {
        setD(d);
        setMarkerLang(e.lang ?? null);
        // categories the saved choice does not know yet (a new marker set) start at their default
        const u = uiRef.current;
        const vis = { ...(u.vis ?? {}) };
        for (const c of d.cats) if (!(c.id in vis)) vis[c.id] = c.on;
        const key = markerSetKey(d);
        const keepFound = u.foundKey === key || (u.foundKey == null && key === "copy");
        setUi({ vis, foundKey: key, ...(keepFound ? {} : { found: [] }) });
      }).catch((err) => toastError({ message: tr("admin.map.mapData", { message: (err as Error).message }) }));
    }
    return () => { ro.disconnect(); e.destroy(); eng.current = null; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [art]);
  // the finder with or without map art (a plain background): the art's copy, else the host's asset API; again when the
  // host's roots change or on "Try again" (after the engine's effect: eng.current is this map's)
  useEffect(() => {
    const e = eng.current;
    if (!e) return;
    let live = true;
    const [data, icons] = finderRoots.split("\n");
    // no data yet: "Loading…" while this one is on its way (not the last one's "missing")
    if (!e.F) setFindMissing(null);
    e.loadFind({ data: data || null, icons: icons || null }).then(
      (f) => { if (!live || eng.current !== e) return; setF(f); setFindSrc(e.findSrc); setFindMissing(null); },
      (err) => { if (live && eng.current === e && !e.F) setFindMissing(err instanceof FindError ? err.problem : "missing"); },
    );
    return () => { live = false; };
  }, [art, finderRoots, findTry]);
  const retryFind = useCallback(() => {
    forgetDeadIcons();
    eng.current?.forgetFailedImgs();
    setFindMissing(null);
    setFindTry((n) => n + 1);
  }, []);
  useEffect(() => { eng.current?.map.invalidateSize(); }, [height, ui.side]);
  const changeLang = useCallback((code: string) => {
    const e = eng.current;
    if (!e) return;
    e.setLang(code).then((ok) => {
      if (!ok) return toastError({ message: tr("admin.map.noMarkerTexts", { code }) });
      setUi({ lang: code });
      setMarkerLang(code);
      setD((d) => (d ? { ...d } : d));
    }, (err) => toastError({ message: tr("admin.map.markerTexts", { message: (err as Error).message }) }));
  }, [setUi]);
  useEffect(() => { if (D && ui.vis) eng.current?.applyMarkers(ui.vis, ui.names, ui.found, ui.hideFound, ui.chestLv); }, [D, ui.vis, ui.names, ui.found, ui.hideFound, ui.chestLv]);
  useEffect(() => { if (F) eng.current?.setFinders(ui.finders, ui.surfaceOnly, ui.chestLv); }, [F, ui.finders, ui.surfaceOnly, ui.chestLv]);
  useEffect(() => { eng.current?.setLook(ui.look); }, [ui.look]);
  useEffect(() => { eng.current?.setReadability(readability); }, [readability, art]);
  // the team colour on a player's dot is Kilnwarden's (catalog.ts "protect")
  useEffect(() => { eng.current?.setPlayers(protectOn ? players : players.map((p) => (p.team ? { ...p, team: undefined } : p))); }, [players, art, protectOn]);
  useEffect(() => { if (eng.current) eng.current.follow = ui.follow; }, [ui.follow, art]);
  useEffect(() => { eng.current?.setWaypoints(hist.waypoints); }, [hist.waypoints, art]);
  useEffect(() => { eng.current?.setGraves(gravesOn ? graves : []); }, [graves, gravesOn, art]);
  // a box zone (its own or a base's) is drawn as its box, in the Kiln Launcher too
  useEffect(() => { eng.current?.setZones((zones.data ?? []).map((z) => ({ ...z, box: zoneBoxOf(z as ZoneRow), ...(zoneKinds ? { look: zoneLook(z as ZoneRow) } : {}) }))); }, [zones.data, zoneKinds, art]);
  useEffect(() => { eng.current?.setDraft(zoneDraft); }, [zoneDraft, art]);
  useEffect(() => () => useZoneDraftShape.getState().set(null), []);
  useEffect(() => { eng.current?.setAltars(ui.altars && hasAltars ? altars : []); }, [altars, ui.altars, hasAltars, art]);
  useEffect(() => { eng.current?.setRoute(ui.route); }, [ui.route, art]);
  useEffect(() => { eng.current?.setEnemies(ui.enemies ? enemies.map((e) => ({ ...e, label: hist.enemyLabels[e.guid ?? ""] || prettyTemplate(e.name) })) : []); }, [enemies, ui.enemies, hist.enemyLabels, art]);

  // other pages open the map on a spot (zones, deaths; a base's Flame Altar: its pin flashes once it is drawn)
  const focus = useMapFocus();
  const [flashAltar, setFlashAltar] = useState<number | null>(null);
  useEffect(() => {
    if (focus.focus && eng.current) {
      eng.current.flyTo(focus.focus.x, focus.focus.z, focus.focus.zoom ?? 5.5);
      // an altar asked for (the Bases page) is shown: the Flame Altars come back on where this map had them off
      if (focus.focus.altar != null) { setFlashAltar(focus.focus.altar); if (!ui.altars) setUi({ altars: true }); }
      focus.set(null);
    }
  }, [focus, art]);
  // (this effect stands after the one that draws the altars: the pin is there when it runs; once, not at every reread)
  useEffect(() => {
    if (flashAltar == null || !eng.current || !altars.some((a) => a.entity === flashAltar)) return;
    eng.current.flashAltar(flashAltar);
    setFlashAltar(null);
  }, [flashAltar, altars, art]);

  // living creatures: NetworkEnemy entities within 80 m of each player, every 5 s while switched on
  const hasEnemies = useHasOp("enemies");
  useEffect(() => {
    if (!ui.enemies || !hasEnemies) return;
    let stop = false;
    const scan = async () => {
      const seen = new Map<number, { entity: number; pos: AdminPos; name?: string; guid?: string }>();
      let err = "";
      for (const p of players) {
        try {
          const r = await callAdmin<EnemiesResult>(id, "enemies", { near: { x: p.pos!.x, y: p.pos!.y, z: p.pos!.z }, radius: 80 });
          for (const e of r.near) if (e.pos) seen.set(e.entity, e);
        } catch (e) {
          err = (e as Error).message;
        }
      }
      if (!stop) { setEnemies([...seen.values()]); setEnemyErr(err); }
    };
    scan();
    const timer = setInterval(scan, 5000);
    return () => { stop = true; clearInterval(timer); };
  }, [ui.enemies, hasEnemies, players.length, id]); // eslint-disable-line react-hooks/exhaustive-deps

  // ---------------------------------------------------------------- actions
  const heightAt = async (pos: Spot, lift: number) => {
    if (pos.y != null) return pos.y;
    const h = await Height.exact(pos.x, pos.z);
    return h != null ? h + lift : null;
  };
  const teleport = async (p: AdminPlayer, target: Spot | { player: number }, dest: Dest) => {
    const who = playerName(p);
    if ("player" in target) {
      if (!(await confirm({ title: t("admin.map.teleportTitle", { who }), body: <p>{moveText(who, dest)}</p>, ok: t("admin.map.teleport") }))) return;
      return tpp.mutate({ entity: p.entity, target: target.player }, { onSuccess: () => toastOk(teleportedText(who, dest)), onError: (e) => toastError(e) });
    }
    const y = await heightAt(target, 3);
    if (y == null) return toastError({ message: t("admin.map.noHeightRelief") });
    const body = { x: +target.x.toFixed(2), y: +y.toFixed(2), z: +target.z.toFixed(2) };
    if (!(await confirm({ title: t("admin.map.teleportTitle", { who }), body: <p>{moveAtText(who, dest, Math.round(body.x), Math.round(body.z), Math.round(body.y))}</p>, ok: t("admin.map.teleport") }))) return;
    tp.mutate({ entity: p.entity, ...body, safe: true }, { onSuccess: () => toastOk(teleportedText(who, dest)), onError: (e) => toastError(e) });
  };
  const setRoute = (r: Route | null) => setUi({ route: r });
  const originItems = (to: Route["to"]): MenuItem[] => {
    const out: MenuItem[] = players.map((p) => ({ t: t("admin.map.routeFromHere", { from: playerName(p) }), fn: () => setRoute({ from: { kind: "player", entity: p.entity, name: p.name }, to }) }));
    const r = uiRef.current.route;
    if (r && r.from.kind === "point") out.push({ t: r.from.name ? t("admin.map.routeFromHere", { from: r.from.name }) : t("admin.map.routeFromMarked"), fn: () => setRoute({ from: r.from, to }) });
    out.push({ t: t("admin.map.measureFromHere"), fn: () => { setRoute({ from: { kind: "point", x: to.x, y: to.y ?? 0, z: to.z, name: to.name }, to }); toastOk(t("admin.map.startSet"), t("admin.map.startSetDetail")); } });
    return out;
  };
  // "Teleport me here" first when the host says which player the signed-in user is, then every other player
  const teleportItems = (target: Spot | { player: number }, dest: Dest, except?: number): MenuItem[] => {
    if (!hasTp) return [];
    const list = players.filter((p) => p.entity !== except);
    const me = selfSid ? list.find((p) => p.steamId === selfSid) : undefined;
    const mine: MenuItem[] = me ? [{ t: dest.kind === "here" ? t("admin.map.tpItemMe") : dest.kind === "to" ? t("admin.map.tpItemMeTo", { name: dest.name }) : teleportItemText(playerName(me), dest), fn: () => teleport(me, target, dest) }] : [];
    return [...mine, ...list.filter((p) => p !== me).map((p) => ({ t: teleportItemText(playerName(p), dest), fn: () => teleport(p, target, dest) }))];
  };

  const waypointForm = (pos: Spot, name0: string, point: { x: number; y: number }) => {
    setMenu({ title: t("admin.map.saveWaypoint"), sub: posTxt(pos), point, items: [], form: <WaypointForm initial={name0} onCancel={closeMenu} onSave={async (name) => {
      const y = await heightAt(pos, 1);
      if (y == null) return toastError({ message: t("admin.map.noHeight") });
      const err = saveWaypoint(id, name, { x: pos.x, y, z: pos.z });
      if (err) return toastError({ message: err });
      toastOk(t("admin.players.savedWaypoint", { name }));
      closeMenu();
    }} /> });
  };
  // "Clear graves": asks first (it cannot be undone); the waypoints and the rest of the history stay
  const askClearGraves = async () => {
    if (!(await confirm({ title: t("admin.map.clearGravesTitle"), body: <p>{t("admin.map.clearGravesBody", { count: graves.length })}</p>, ok: t("admin.map.clearGraves"), danger: true }))) return;
    clearGraves(id, !!st.state);
    toastOk(t("admin.map.gravesCleared"));
  };
  const placeForm = (pos: Spot, point: { x: number; y: number }) => {
    setMenu({ title: t("kwDeck.map.savePlace"), sub: posTxt(pos), point, items: [], form: <WaypointForm initial="" onCancel={closeMenu} onSave={async (name) => {
      // without the map's height data (no art) the spot's own height, else 0: a teleport to a place looks for the ground anyway
      const y = (await heightAt(pos, 1)) ?? pos.y ?? 0;
      placeSet.mutate({ name, x: pos.x, y, z: pos.z }, { onSuccess: () => { toastOk(t("kwDeck.map.placeSaved", { name })); closeMenu(); }, onError: (e) => toastError(e) });
    }} /> });
  };
  const zoneForm = (pos: Spot, point: { x: number; y: number }, name0 = "") => {
    setZoneDraft({ pos, radius: 30 });
    // `kw`: Kilnwarden's form, sent with its fields and the zone effects and shapes the server lists (`preset`: one of
    // its presets, which refuses nothing and has no owners); without it the form's own checkboxes, sent as the map
    // always sent them. A box is where its handles left it: its centre may have moved from the spot
    const save = async (f: Pick<ZoneForm, "name" | "radius" | "deny"> & Partial<ZoneForm>, kw?: { preset: boolean; effects: readonly string[]; shapes: readonly string[] }) => {
      const d = useZoneDraftShape.getState().d;
      const box = !!kw && d?.shape === "box" && d.size ? d : null;
      const at = box ? box.pos : pos;
      const y = await heightAt(at, 0);
      const r = zoneArgs({ owners: [], allowAdmins: true, ...f, x: String(at.x), y: String(y ?? 0), z: String(at.z), editing: false, ...(box ? { shape: "box" as const, size: box.size } : {}) }, !!kw, kw?.effects ?? [], kw?.shapes ?? []);
      if (r.error) return toastError({ message: r.error });
      zoneAdd.mutate(r.args!, { onSuccess: () => { toastOk(t("admin.zones.added", { name: f.name }), kw?.preset ? undefined : t("admin.map.zoneAddedDetail")); closeMenu(); } });
    };
    const more = async () => { const y = await heightAt(pos, 0); useZoneDraft.getState().set({ x: pos.x, y: y ?? 0, z: pos.z }); nav("../zones"); };
    setMenu({ title: t("admin.map.protectHere"), sub: posTxt(pos), point, items: [], form: zoneKinds
      ? <ZonePresetForm initial={name0} onRadius={setDraftRadius} onCancel={closeMenu} onSave={save} onMore={more} />
      : <ZoneMapForm initial={name0} onRadius={(r) => setZoneDraft({ pos, radius: r })} onCancel={closeMenu} onSave={(f) => save(f)} onMore={more} /> });
  };

  // choosing a spot for a form: the entry every menu starts with. A spot without a height of its own gets the ground's
  // from the map's height data; without that data it has none (null), and the form asks for it: never a made-up height
  const pickItems = (pos: Spot): MenuItem[] => (pick
    ? [{ t: t("admin.pick.spot.use"), fn: async () => { const y = (await heightAt(pos, 1)) ?? pos.y ?? null; pick({ x: +pos.x.toFixed(2), y: y === null ? null : +y.toFixed(2), z: +pos.z.toFixed(2) }); } }, { sep: true, t: "" }]
    : []);

  menuRef.current = (mt: MenuTarget, point) => {
    // another menu: a zone being drawn for the last one goes
    setZoneDraft(null);
    if (mt.kind === "spot") {
      const pos = mt.pos;
      const to = { ...pos, name: `${Math.round(pos.x)}, ${Math.round(pos.z)}` };
      const spotSub = (y: number | null | undefined) => (y != null ? t("admin.map.spotSubGround", { x: Math.round(pos.x), z: Math.round(pos.z), h: Math.round(y) }) : t("admin.map.posXZ", { x: Math.round(pos.x), z: Math.round(pos.z) }));
      // the host's own entries (AdminHost.mapSpotItems; not while the map is a spot chooser), asked again with the
      // ground's height once it is in: after the map's own entries for the spot, before its first line across
      const hostItems = (y: number | null | undefined): MenuItem[] => (pick ? [] : hostSpotEntries(adminHost().mapSpotItems, { ...pos, y }).map((e) => ({ t: e.label, icon: e.icon, host: e.id, fn: e.run })));
      const spotItems = (y: number | null | undefined): MenuItem[] => [
        ...pickItems(pos),
        { t: t("admin.map.saveWaypointHere"), keep: true, fn: () => waypointForm(pos, "", point) },
        ...(canPlace ? [{ t: t("kwDeck.map.savePlaceHere"), keep: true, fn: () => placeForm(pos, point) }] : []),
        ...(hasZones ? [{ t: t("admin.map.protectHereMenu"), keep: true, fn: () => zoneForm(pos, point) }] : []),
        ...teleportItems(pos, { kind: "here" }),
        ...hostItems(y),
        { sep: true, t: "" },
        ...originItems(to),
        { t: t("admin.map.copyCoords"), fn: () => navigator.clipboard?.writeText(`X ${pos.x} Z ${pos.z}${pos.y != null ? ` H ${Math.round(pos.y)}` : ""}`).then(() => toastOk(t("admin.map.coordsCopied"))) },
      ];
      setMenu({ title: t("admin.map.thisSpot"), spot: true, sub: spotSub(pos.y), point, items: spotItems(pos.y) });
      Height.exact(pos.x, pos.z).then((h) => { if (h != null) setMenu((m) => (m && m.spot && m.point === point ? { ...m, sub: spotSub(h), items: spotItems(h) } : m)); });
    } else if (mt.kind === "marker") {
      const pos = mt.pos;
      const items: MenuItem[] = [...pickItems(pos), ...originItems({ ...pos, name: mt.name }), { sep: true, t: "" }, { t: t("admin.map.saveWaypointHere"), keep: true, fn: () => waypointForm(pos, mt.name.slice(0, 40), point) },
        ...(hasZones ? [{ t: t("admin.map.protectHereMenu"), keep: true, fn: () => zoneForm(pos, point, mt.name.slice(0, 64)) }] : []), ...teleportItems(pos, { kind: "to", name: mt.name })];
      if (mt.idx != null) {
        const f = uiRef.current.found.includes(mt.idx);
        items.push({ sep: true, t: "" }, { t: f ? t("admin.map.unmarkFound") : t("admin.map.markFound"), fn: () => setUi({ found: f ? uiRef.current.found.filter((v) => v !== mt.idx) : [...uiRef.current.found, mt.idx!] }) });
      }
      setMenu({ title: mt.name, sub: `${mt.sub ? mt.sub + " · " : ""}${posTxt(pos)}`, point, items });
    } else if (mt.kind === "player") {
      const p = players.find((x) => x.entity === mt.entity);
      if (!p?.pos) return;
      const name = playerName(p);
      const others = players.filter((x) => x.entity !== mt.entity);
      setMenu({ title: name, sub: p.healthMax ? t("admin.map.playerSubHealth", { pos: posTxt(p.pos), health: Math.round(p.health ?? 0), max: Math.round(p.healthMax) }) : posTxt(p.pos), point, items: [
        ...pickItems(p.pos),
        { t: uiRef.current.follow === mt.entity ? t("admin.map.stopFollowing") : t("admin.map.followOnMap"), fn: () => setUi({ follow: uiRef.current.follow === mt.entity ? null : mt.entity }) },
        { t: t("admin.map.routeFromTo", { from: name }), keep: true, fn: () => { setRoute({ from: { kind: "player", entity: mt.entity, name }, to: uiRef.current.route?.to ?? { ...p.pos!, name } }); toastOk(t("admin.map.clickDestination")); } },
        ...others.map((o) => ({ t: t("admin.map.routeFromToName", { from: playerName(o), to: name }), fn: () => setRoute({ from: { kind: "player", entity: o.entity, name: o.name }, to: { ...p.pos!, name } }) })),
        { t: t("admin.map.saveWaypointAt", { name }), keep: true, fn: () => waypointForm(p.pos!, t("admin.players.spotName", { name }).slice(0, 40), point) },
        ...teleportItems({ player: mt.entity }, { kind: "to", name }, mt.entity),
        { sep: true, t: "" },
        { t: t("admin.map.openPlayers"), fn: () => nav("../players") },
      ] });
    } else if (mt.kind === "waypoint") {
      setMenu({ title: mt.name, sub: t("admin.map.waypointSub", { pos: posTxt(mt.pos) }), point, items: [
        ...pickItems(mt.pos),
        ...originItems({ ...mt.pos, name: mt.name }),
        ...teleportItems(mt.pos, { kind: "to", name: mt.name }),
        { sep: true, t: "" },
        { t: t("admin.map.deleteWaypoint"), fn: async () => { if (await confirm({ title: t("admin.map.deleteWaypointTitle"), body: <p>{mt.name}</p>, ok: t("common.delete"), danger: true })) deleteWaypoint(id, mt.name); } },
      ] });
    } else if (mt.kind === "grave") {
      const name = mt.name != null ? t("admin.map.graveOf", { name: mt.name }) : t("admin.map.graveSomeone");
      setMenu({ title: name, sub: `${agoS(mt.at)} · ${posTxt(mt.pos)}`, point, items: [
        ...pickItems(mt.pos),
        ...originItems({ ...mt.pos, name }),
        ...teleportItems({ ...mt.pos, y: mt.pos.y + 1 }, { kind: "grave" }),
        { t: t("admin.map.saveWaypointHere"), keep: true, fn: () => waypointForm(mt.pos, (mt.name != null ? t("admin.map.graveWaypoint", { name: mt.name }) : t("admin.map.graveWaypointNone")).slice(0, 40), point) },
      ] });
    } else if (mt.kind === "altar") {
      const a = altarsRef.current.find((x) => x.entity === mt.entity);
      if (!a) return;
      const pos = { x: a.x, z: a.z, y: a.y };
      setMenu({ title: a.title, sub: `${a.sub} · ${posTxt(pos)}`, point, items: [
        ...pickItems(pos),
        ...teleportItems({ ...pos, y: a.y + 1 }, { kind: "to", name: a.title }),
        ...(hasZones ? [{ t: t("admin.map.protectHereMenu"), keep: true, fn: () => zoneForm(pos, point, a.title.slice(0, 64)) }] : []),
        { sep: true, t: "" },
        ...originItems({ ...pos, name: a.title }),
        { t: t("admin.map.saveWaypointHere"), keep: true, fn: () => waypointForm(pos, a.title.slice(0, 40), point) },
      ] });
    } else if (mt.kind === "zone") {
      const z = (zones.data ?? []).find((x) => x.name === mt.name) as ZoneRow | undefined;
      if (!z) return;
      // Kilnwarden: what the zone is ("PvP zone", "Safe zone · heals · calm"), in its kind's colour while its radius is
      // changed; a zone that follows a base has no radius of its own to change. A box has a size per side instead
      // (Kilnwarden where the server takes boxes: "Change the size…"; nowhere else: Kiln.Admin refuses a radius on a box)
      const look = zoneKinds ? zoneLook(z) : null;
      const isBox = z.shape === "box" && !z.base;
      setMenu({ title: `⛉ ${z.name}`, sub: zoneKinds ? zoneSummary(z) : (isBox ? t("admin.map.zoneSubSize", { size: zoneSizeText(z), deny: z.deny.map((a) => actionLabel(a)).join(", ") }) : t("admin.map.zoneSub", { radius: Math.round(z.radius), deny: z.deny.map((a) => actionLabel(a)).join(", ") })), point, items: [
        ...pickItems(z.pos),
        // (only a box whose sides zones_list gives: a Kiln.Admin that lists no `size` takes no `shape` or `size` either)
        ...(isBox ? (zoneKinds && okSize(z.size) ? [{ t: t("admin.map.changeSize"), keep: true, fn: () => sizeEdit(z, point) }] : []) : zoneKinds && z.base ? [] : [{ t: t("admin.map.changeRadius"), keep: true, fn: () => {
          setZoneDraft({ pos: z.pos, radius: z.radius, look });
          setMenu({ title: t("admin.map.radiusOf", { name: z.name }), sub: posTxt(z.pos), point, items: [], form: <RadiusForm initial={z.radius} onRadius={(r) => setZoneDraft({ pos: z.pos, radius: r, look })} onCancel={closeMenu}
            onSave={(r) => zoneAdd.mutate({ name: z.name, x: z.pos.x, y: z.pos.y, z: z.pos.z, radius: r, deny: z.deny, owners: z.owners, allowAdmins: z.allowAdmins }, { onSuccess: () => { toastOk(t("admin.map.zoneRadiusSet", { name: z.name, radius: r })); closeMenu(); } })} /> });
        } }]),
        { t: t("admin.map.editOnZones"), fn: () => nav("../zones") },
        ...originItems({ ...z.pos, name: z.name }),
        { sep: true, t: "" },
        { t: t("admin.map.removeZone"), fn: async () => { if (await confirm({ title: t("admin.map.removeZoneTitle", { name: z.name }), body: <p>{t("admin.zones.removeBody")}</p>, ok: t("common.remove"), danger: true })) zoneRemove.mutate({ name: z.name }, { onSuccess: () => toastOk(t("admin.zones.removed", { name: z.name })) }); } },
      ] });
    }
  };

  /** A box zone's size changed on the map (Kilnwarden): its box with a handle on each side and corner, and the form's
   *  chips and height; Save sends the centre and the size only (Kiln.Admin keeps the rest). */
  const sizeEdit = (z: ZoneRow, point: { x: number; y: number }) => {
    // the box's own sides, never a guess (a box listed without them is on a Kiln.Admin that takes no size)
    if (!okSize(z.size)) return;
    const look = zoneLook(z);
    setZoneDraft({ pos: z.pos, radius: z.radius, look, shape: "box", size: { x: z.size.x, y: z.size.y, z: z.size.z } });
    setMenu({ title: t("admin.map.sizeOf", { name: z.name }), sub: posTxt(z.pos), point, items: [], form: <BoxSizeForm onCancel={closeMenu} onSave={() => {
      const d = useZoneDraftShape.getState().d;
      if (!d?.size || !okSize(d.size)) return;
      const size = { x: d.size.x, y: d.size.y, z: d.size.z };
      zoneAdd.mutate({ name: z.name, x: d.pos.x, y: z.pos.y, z: d.pos.z, shape: "box", size }, { onSuccess: () => { toastOk(t("admin.map.zoneSizeSet", { name: z.name, size: boxText(size) })); closeMenu(); } });
    }} /> });
  };
  // the Zones page's "Shape it on the map": that zone's box opens here once the zones are read
  const zoneEdit = useMapZoneEdit();
  useEffect(() => {
    if (!zoneEdit.name || !zones.data || !eng.current) return;
    const z = (zones.data as ZoneRow[]).find((x) => x.name === zoneEdit.name);
    zoneEdit.set(null);
    if (!z || !zoneKinds || z.shape !== "box" || z.base) return;
    eng.current.flyTo(z.pos.x, z.pos.z, 5);
    const el = box.current;
    sizeEdit(z, { x: Math.round((el?.clientWidth ?? 600) / 2), y: Math.round((el?.clientHeight ?? 400) / 3) });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [zoneEdit.name, zones.data, art, zoneKinds]);

  // ---------------------------------------------------------------- search
  const findEntry = (kind: FinderKind, slug: string) => (F?.[kind]?.[slug] ? { ...F[kind][slug], kind, slug } : null);
  const isOn = (kind: FinderKind, slug: string) => ui.finders.some((f) => f.kind === kind && f.slug === slug);
  const toggleFinder = (kind: FinderKind, slug: string) => setUi({ finders: isOn(kind, slug) ? ui.finders.filter((f) => !(f.kind === kind && f.slug === slug)) : [...ui.finders, { kind, slug }] });
  const addFinders = (list: [FinderKind, string][]) => setUi({ finders: [...ui.finders, ...list.filter(([k, s]) => !isOn(k, s)).map(([kind, slug]) => ({ kind, slug }))] });
  const results = useMemo(() => {
    const out: { sec: string; items: { t: string; s: string; urls?: string[]; color?: string; on?: boolean; act: () => void }[] }[] = [];
    const s = q.trim();
    if (s.length < 2) return out;
    const push = (sec: string, items: (typeof out)[number]["items"]) => { if (items.length) out.push({ sec, items }); };
    if (F && s.length >= 3)
      push(t("admin.map.secDropped"), Object.entries(F.drops).filter(([n]) => fmatch(s, n)).slice(0, 5).map(([n, d]) => ({
        urls: finderIconUrls(findSrc, d.img), t: n, s: t("admin.map.droppedBy", { list: `${d.by.slice(0, 4).map((b) => F.spawns[b]?.n ?? b).join(", ")}${d.by.length > 4 ? ` +${d.by.length - 4}` : ""}` }),
        act: () => { addFinders(d.by.filter((b) => F.spawns[b]).map((b) => ["spawns", b] as [FinderKind, string])); toastOk(t("admin.map.showingDrops", { count: d.by.length, item: n })); },
      })));
    if (F) {
      const hits: (ReturnType<typeof findEntry> & object)[] = [];
      for (const kind of ["spawns", "gather", "ore", "chests"] as FinderKind[]) for (const [slug, e] of Object.entries(F[kind])) if (fmatch(s, e.n)) hits.push({ ...e, kind, slug });
      hits.sort((a, b) => Number(!!b.boss) - Number(!!a.boss) || b.c - a.c);
      push(t("admin.map.secWhere"), hits.slice(0, 8).map((e) => ({ urls: finderIconUrls(findSrc, e.img), color: e.color || KIND_COLOR[e.kind], t: e.n, on: isOn(e.kind, e.slug),
        s: (() => { const what = `${e.kind === "chests" ? t("admin.map.chestsHold", { n: fmtN(e.c) }) : kindCount(e.kind, e.c)}${e.boss ? t("admin.map.bossTag") : ""}`; return isOn(e.kind, e.slug) ? t("admin.map.hitOn", { what }) : t("admin.map.hitOff", { what }); })(),
        act: () => toggleFinder(e.kind, e.slug) })));
    }
    const live: (typeof out)[number]["items"] = [];
    for (const p of players) if (fmatch(s, p.name)) live.push({ t: playerName(p), s: t("admin.map.playerSub", { pos: posTxt(p.pos!) }), color: "#7dff9b", act: () => eng.current?.flyTo(p.pos!.x, p.pos!.z, 5) });
    for (const w of hist.waypoints) if (fmatch(s, w.name)) live.push({ t: w.name, s: t("admin.map.waypointSub", { pos: posTxt(w.pos) }), urls: artIcon(artRoot, "g-mapmarker_waypoint.webp"), act: () => eng.current?.flyTo(w.pos.x, w.pos.z, 5) });
    for (const z of zones.data ?? []) if (fmatch(s, z.name)) live.push({ t: z.name, s: zoneKinds ? zoneSummary(z as ZoneRow) : ((z as ZoneRow).shape === "box" && !(z as ZoneRow).base ? t("admin.map.zoneSearchSubSize", { size: zoneSizeText(z as ZoneRow) }) : t("admin.map.zoneSearchSub", { radius: Math.round(z.radius) })), color: zoneKinds ? ZONE_COLOR[zoneLook(z as ZoneRow)] : "#ff8540", act: () => eng.current?.flyTo(z.pos.x, z.pos.z, 5) });
    if (ui.altars) for (const a of altars) if (fmatch(s, a.title)) live.push({ t: a.title, s: t("admin.map.altarSearchSub", { pos: posTxt(a) }), color: "#7cc6ff", act: () => eng.current?.flyTo(a.x, a.z, 5) });
    push(t("admin.map.secLive"), live.slice(0, 8));
    if (D) {
      push(t("admin.map.secPlaces"), D.labels.filter((l) => fmatch(s, l[0])).slice(0, 6).map((l) => ({ t: l[0], s: t("admin.map.placeSub", { pos: posTxt({ x: l[1], z: l[2] }) }), color: "#d8c9a6", act: () => eng.current?.flyTo(l[1], l[2], 5) })));
      const pts: (typeof out)[number]["items"] = [];
      for (let i = 0; i < D.points.length && pts.length < 10; i++) {
        const p = D.points[i], c = D.cats[p[0]];
        if (fmatch(s, p[4], c.label)) pts.push({ urls: artIcon(artRoot, p[7] || c.icon), t: p[4], s: `${withLevel(c.label, p[6])} · ${posTxt({ x: p[1], z: p[2] })}`,
          act: () => { if (!ui.vis?.[c.id]) setUi({ vis: { ...(ui.vis ?? {}), [c.id]: true } }); eng.current?.flyTo(p[1], p[2], 5.5); } });
      }
      push(t("admin.map.secMarkers"), pts);
    }
    return out;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [q, F, findSrc, D, artRoot, players, hist.waypoints, zones.data, zoneKinds, altars, ui.altars, ui.finders, ui.vis, t]);

  // ---------------------------------------------------------------- render
  const chestLv = useMemo(() => normalizeChestLv(ui.chestLv), [ui.chestLv]);
  const chestNarrowed = isChestLvNarrowed(chestLv);
  const counts = useMemo(() => countMarkers(D, ui.vis, ui.found, ui.hideFound, chestLv), [D, ui.vis, ui.found, ui.hideFound, chestLv]);
  const resetChestLevel = useCallback(() => setUi({ chestLv: resetChestLv() }), [setUi]);
  const route = ui.route;
  const ra = route ? (route.from.kind === "player" ? (() => { const p = players.find((x) => x.entity === (route.from as { entity: number }).entity); return p?.pos ? { ...p.pos, name: playerName(p) } : null; })() : route.from) : null;
  return (
    <div className={"ka-map-root" + (ui.side ? "" : " noside")} style={{ height }} onKeyDown={(e) => { if (e.key === "Escape") { closeMenu(); setResultsOpen(false); } }}>
      <aside className="ka-map-side">
        <div className="ka-map-search">
          <TextInput type="search" aria-label={t("admin.map.searchLabel")} placeholder={t("admin.map.searchPlaceholder")} value={q} autoComplete="off" spellCheck={false}
            onChange={(e) => { setQ(e.target.value); setResultsOpen(true); }} onFocus={() => setResultsOpen(true)}
            onKeyDown={(e) => { if (e.key === "Enter" && results[0]?.items[0]) { results[0].items[0].act(); setResultsOpen(false); } }} />
          {resultsOpen && q.trim().length >= 2 ? (
            <div className="ka-map-results" onMouseLeave={() => undefined}>
              {results.length ? results.map((r) => (
                <div key={r.sec}>
                  <h4>{r.sec}</h4>
                  {r.items.map((it, i) => (
                    <button key={i} type="button" className={it.on ? "on" : ""} onClick={() => { it.act(); setResultsOpen(false); }}>
                      <MapIcon urls={it.urls ?? []} color={it.color} />
                      <b>{it.t}</b><small>{it.s}</small>
                    </button>
                  ))}
                </div>
              )) : <p className="ka-map-muted">{t("admin.map.nothingMatches")}</p>}
            </div>
          ) : null}
        </div>
        <div className="ka-map-tabs" role="tablist">
          {([["layers", t("admin.map.tabMarkers")], ["find", t("admin.map.tabFind")], ["live", t("admin.map.tabLive")]] as const).map(([k, l]) => <button key={k} role="tab" className={ui.tab === k ? "on" : ""} onClick={() => setUi({ tab: k })}>{l}</button>)}
        </div>
        <div className="ka-map-panel" onClick={() => setResultsOpen(false)}>
          {ui.tab === "layers" ? <LayersPanel D={D} ui={ui} setUi={setUi} counts={counts} chestLv={chestLv} chestNarrowed={chestNarrowed} onResetChestLv={resetChestLevel} assets={assets} artRoot={artRoot} hosted={art ? art.remote : false} noArt={noArt?.markers ?? noArt?.title ?? undefined} canExtract={artStatus?.canExtract} lang={markerLang} onLang={changeLang} readability={readability} onReadability={changeReadability} /> : null}
          {ui.tab === "find" ? <FindPanel F={F} src={findSrc} missing={findMissing} onRetry={retryFind} ui={ui} chestLv={chestLv} chestNarrowed={chestNarrowed} onResetChestLv={resetChestLevel} findQ={findQ} setFindQ={setFindQ} toggle={toggleFinder} addAll={addFinders} dropsBy={eng.current?.dropsBy ?? {}} clear={() => setUi({ finders: [] })} setUi={setUi} /> : null}
          {ui.tab === "live" ? (
            <LivePanel artRoot={artRoot} players={players} connected={st.ready} reason={st.error?.message} waypoints={hist.waypoints}
              graves={graves} gravesOn={gravesOn} gravesCleared={hist.gravesClearedAt != null} onShowGraves={(on) => setGravesShown(id, on)} onClearGraves={() => void askClearGraves()} zones={zones.data ?? []} zoneKinds={zoneKinds} ui={ui} setUi={setUi}
              places={hasPlaces ? placesQ.data ?? [] : null} altars={altars} altarGroups={altarsByBase} showBox={(b) => eng.current?.fitBox(b)}
              altarCount={hasAltars && altarsQ.data ? altarsCount(altarsQ.data) : null} altarLine={altarLine} hideAltars={altarsOff}
              enemies={enemies.length} enemyErr={enemyErr} hasEnemies={hasEnemies} routeFrom={ra?.name ?? (route?.from.kind === "point" ? route.from.name : undefined)}
              go={(x, z) => eng.current?.flyTo(x, z, 5)} follow={(e) => { const n = ui.follow === e ? null : e; setUi({ follow: n }); const pos = n != null ? players.find((p) => p.entity === n)?.pos : null; if (pos) eng.current?.flyTo(pos.x, pos.z, 5); }} />
          ) : null}
        </div>
        <div className="ka-map-credit">{rich("admin.map.credit", { map: <b>{t("admin.map.creditMap")}</b> })}</div>
      </aside>
      <div className="ka-map-area">
        <div className="ka-map" ref={box} />
        {/* the hosted art is another game build's (the API has none for the server's yet): one short line (map.css puts
            it in the map's bottom-right corner) */}
        {art && art.wanted ? (
          <div className="ka-map-artnote" role="status" data-art-fallback={art.wanted} data-art-build={art.build ?? ""}>
            {t("admin.map.artFallback", { wanted: art.wanted, build: art.build ?? "?" })}
          </div>
        ) : null}
        {/* the hosted art did not answer: the same corner, with "Retry" (as the Find tab's line) */}
        {art === false && artOff ? (
          <div className="ka-map-artnote retry" role="status" data-art-problem="unreachable">
            {t("admin.map.artUnreachable")} <Button size="s" variant="ghost" onClick={retryArt}>{t("common.retry")}</Button>
          </div>
        ) : null}
        {/* map.css places it (above the route panel, in the map area's top column); its z-index stays inline: Kilnwarden
            hides this banner by `.ka-map-area > div[style*="z-index: 1001"]` (web/src/app.css) */}
        {assets === false && noArt?.title !== null ? (
          <div className="ka-map-noart" style={{ zIndex: 1001 }}>
            {noArt ? (
              <Banner tone="info" title={noArt.title}
                actions={noArt.action ? <Button size="s" loading={noArt.action.busy} onClick={noArt.action.onClick}>{noArt.action.label}</Button> : undefined}>
                {noArt.body}
              </Banner>
            ) : <Banner tone="info" title={artStatus?.canExtract === false ? t("admin.map.artNeedsClient") : t("admin.map.artPreparing")} />}
          </div>
        ) : null}
        <button className="ka-map-sidetoggle" title={t("admin.map.toggleSide")} onClick={() => setUi({ side: !ui.side })}>☰</button>
        {chestNarrowed || (ui.hideFound && counts.hiddenByFound > 0) ? (
          <div className="ka-map-filters" role="region" aria-label={t("admin.map.activeFiltersLabel")}>
            {chestNarrowed ? (
              <div className="ka-map-filter" data-map-filter="chest-level">
                <i className="ka-map-filter-dot" aria-hidden="true" />
                <span>
                  <b>
                    {chestLv[0] === chestLv[1]
                      ? t("admin.map.filterChestLevelSingle", { level: chestLv[0] })
                      : t("admin.map.filterChestLevelRange", { min: chestLv[0], max: chestLv[1] })}
                  </b>
                  {counts.hiddenByLevel > 0 ? <small> · {t("admin.map.filterHiddenCount", { n: fmtN(counts.hiddenByLevel) })}</small> : null}
                </span>
                <button type="button" className="ka-map-filter-btn" title={t("admin.map.resetChestLevelTip")} onClick={resetChestLevel}>
                  {t("common.reset")}
                </button>
              </div>
            ) : null}
            {ui.hideFound && counts.hiddenByFound > 0 ? (
              <div className="ka-map-filter" data-map-filter="hide-found">
                <i className="ka-map-filter-dot found" aria-hidden="true" />
                <span>{t("admin.map.filterFoundHidden", { count: counts.hiddenByFound })}</span>
                <button type="button" className="ka-map-filter-btn" title={t("admin.map.showFoundTip")} onClick={() => setUi({ hideFound: false })}>
                  {t("common.show")}
                </button>
              </div>
            ) : null}
          </div>
        ) : null}
        {route ? (
          <div className="ka-map-route">
            {ra ? (
              <>
                <span><b>{ra.name ?? t("admin.map.start")}</b> → <b>{route.to.name ?? t("admin.map.point")}</b></span>
                <span className="big">{dist(Math.hypot(route.to.x - ra.x, route.to.z - ra.z))}</span>
                <span>{bearing(ra, route.to)}</span>
                {route.to.y != null && ra.y != null ? (() => { const dy = route.to.y! - ra.y; return <span className={dy > 2 ? "up" : dy < -2 ? "down" : ""}>{dy > 2 ? "▲" : dy < -2 ? "▼" : "≈"} {t("admin.map.metres", { n: Math.abs(Math.round(dy)) })}</span>; })() : null}
              </>
            ) : <span>{t("admin.map.routeStartGone", { start: route.from.kind === "player" ? route.from.name ?? t("admin.map.player") : t("admin.map.point") })}</span>}
            <button className="ka-map-x" title={t("admin.map.clearRouteTip")} onClick={() => setRoute(null)}>✕</button>
          </div>
        ) : null}
        <div className="ka-map-zoom">
          <button title={t("admin.map.zoomIn")} onClick={() => eng.current?.map.zoomIn()}>+</button>
          <button title={t("admin.map.zoomOut")} onClick={() => eng.current?.map.zoomOut()}>−</button>
          <button title={t("admin.map.wholeWorld")} onClick={() => eng.current?.fit()}>⤢</button>
        </div>
        <MapCoords sink={coordsSink} />
        {loading ? <div className="ka-map-loading">{loading}</div> : null}
        {menu ? <MenuBox menu={menu} close={closeMenu} /> : null}
      </div>
    </div>
  );
}

/** The pointer's coordinates in the map's corner: state of its own, so a mouse move redraws this line and not the page. */
function MapCoords({ sink }: { sink: MutableRefObject<((c: Spot | null) => void) | null> }) {
  const [coords, setCoords] = useState<Spot | null>(null);
  useEffect(() => {
    sink.current = setCoords;
    return () => { sink.current = null; };
  }, [sink]);
  if (!coords) return null;
  return <div className="ka-map-coords"><span>X <b>{Math.round(coords.x)}</b></span><span>Z <b>{Math.round(coords.z)}</b></span>{coords.y != null ? <span>{rich("admin.map.heightReadout", { h: <b>≈{Math.round(coords.y)}</b> })}</span> : null}</div>;
}

function MenuBox({ menu, close }: { menu: MenuState; close: () => void }) {
  const ref = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState({ left: menu.point.x + 6, top: menu.point.y + 6 });
  useEffect(() => {
    const el = ref.current, host = el?.parentElement;
    if (!el || !host) return;
    const place = () => {
      const left = Math.max(8, Math.min(menu.point.x + 6, host.clientWidth - el.offsetWidth - 8)), top = Math.max(8, Math.min(menu.point.y + 6, host.clientHeight - el.offsetHeight - 8));
      setPos((p) => (p.left === left && p.top === top ? p : { left, top }));
    };
    place();
    // a form that grows after it opened (the zone form: a picked kind opens to its switches) stays inside the map
    const ro = new ResizeObserver(place);
    ro.observe(el);
    return () => ro.disconnect();
  }, [menu]);
  return (
    <div ref={ref} className="ka-map-menu" style={pos} onContextMenu={(e) => e.preventDefault()} role="menu">
      <div className="ka-map-mh"><b>{menu.title}</b>{menu.sub ? <small>{menu.sub}</small> : null}</div>
      {menu.items.map((it, i) => it.sep ? <hr key={i} /> : (
        <button key={i} role="menuitem" disabled={it.disabled} data-host-item={it.host} onClick={() => { if (!it.keep) close(); it.fn?.(); }}>
          {it.icon ? <span className="ka-map-mi-icon" aria-hidden>{it.icon}</span> : null}{it.t}{it.tag ? <span className="tag">{it.tag}</span> : null}
        </button>
      ))}
      {menu.form}
    </div>
  );
}

function WaypointForm({ initial, onSave, onCancel }: { initial: string; onSave: (name: string) => void; onCancel: () => void }) {
  const t = useT();
  const [name, setName] = useState(initial);
  return (
    <form className="ka-map-form" onSubmit={(e) => { e.preventDefault(); if (name.trim()) onSave(name.trim()); }} onKeyDown={(e) => { if (e.key === "Escape") onCancel(); e.stopPropagation(); }}>
      <div className="ka-inline"><TextInput autoFocus maxLength={40} placeholder={t("admin.map.namePlaceholder")} value={name} onChange={(e) => setName(e.target.value)} /><Button size="s" variant="primary" type="submit">{t("common.save")}</Button></div>
    </form>
  );
}

/** The radius field's text, in step with the draft's radius when the map's handle drags it (typing sets the draft). */
function useDraftRadiusText(initial: string): [string, (v: string) => void] {
  const dragged = useZoneDraftShape((s) => s.d?.radius);
  const [text, setText] = useState(initial);
  useEffect(() => { if (dragged != null && Number(text) !== dragged) setText(String(dragged)); }, [dragged]); // eslint-disable-line react-hooks/exhaustive-deps
  return [text, setText];
}

function ZoneMapForm({ initial, onSave, onCancel, onRadius, onMore }: { initial: string; onSave: (f: { name: string; radius: string; deny: string[] }) => void; onCancel: () => void; onRadius: (r: number) => void; onMore: () => void }) {
  const t = useT();
  const [name, setName] = useState(initial);
  const [radius, setRadius] = useDraftRadiusText("30");
  const [deny, setDeny] = useState<string[]>(DEFAULT_DENY);
  return (
    <form className="ka-map-form" onSubmit={(e) => { e.preventDefault(); onSave({ name, radius, deny }); }} onKeyDown={(e) => { if (e.key === "Escape") onCancel(); e.stopPropagation(); }}>
      <TextInput autoFocus maxLength={64} placeholder={t("admin.map.zoneNamePlaceholder")} value={name} onChange={(e) => setName(e.target.value)} />
      <div className="ka-inline"><span className="k-hint">{t("admin.zones.colRadius")}</span><TextInput inputMode="numeric" value={radius} onChange={(e) => { setRadius(e.target.value); const n = Number(e.target.value); if (n >= 1 && n <= 2000) onRadius(n); }} style={{ width: 80 }} /><span className="k-hint">{t("admin.map.metreUnit")}</span></div>
      <p className="k-hint ka-map-draghint">{t("admin.map.dragRadius")}</p>
      <div className="ka-flags">{ACTIONS.map((a) => <label key={a}><input type="checkbox" checked={deny.includes(a)} onChange={(e) => setDeny(e.target.checked ? [...deny, a] : deny.filter((x) => x !== a))} /> {actionLabel(a)}</label>)}</div>
      <div className="ka-inline"><Button size="s" variant="primary" type="submit">{t("admin.zones.addZone")}</Button><Button size="s" variant="ghost" onClick={onMore}>{t("admin.map.ownersMore")}</Button></div>
    </form>
  );
}

/** Kilnwarden's zone form on the map: the name, the shape (a sphere with its radius, or a box with its size: the map's
 *  handles, the chips and the height; 0.2.0-dev.32.3), then the kinds (pages/zones/ZoneKinds.tsx): the two presets,
 *  each sent as it is, and "Advanced…", the form's own checkboxes with "Owners…". The zone being drawn takes the picked
 *  preset's colour. */
function ZonePresetForm({ initial, onSave, onCancel, onRadius, onMore }: {
  initial: string; onSave: (f: Pick<ZoneForm, "name" | "radius" | "deny"> & Partial<ZoneForm>, kw?: { preset: boolean; effects: readonly string[]; shapes: readonly string[] }) => void; onCancel: () => void; onRadius: (r: number) => void; onMore: () => void;
}) {
  const t = useT();
  const [name, setName] = useState(initial);
  const [radius, setRadius] = useDraftRadiusText("30");
  const [kind, setKind] = useState<ZoneKind | null>(null);
  // a new zone: healing starts off, enemies kept off (SAFE_FX_NEW)
  const [fx, setFx] = useState(SAFE_FX_NEW);
  const [deny, setDeny] = useState<string[]>(DEFAULT_DENY);
  const effects = useZoneEffects();
  const shapes = useZoneShapes();
  const shape = useZoneDraftShape((s) => s.d?.shape ?? "sphere");
  const size = useZoneDraftShape((s) => s.d?.size ?? null);
  const box = shape === "box" && size ? size : null;
  useEffect(() => { setDraftLook(kind === "pvp" || kind === "safe" ? kind : null); }, [kind]);
  const kw = (preset: boolean) => ({ preset, effects: effects.list, shapes });
  const submit = () => {
    if (kind === "pvp" || kind === "safe") onSave({ name, radius, ...presetFields(kind, fx) }, kw(true));
    // (a sphere from the full form is sent as the map always sent it; a box needs the shape fields)
    else if (kind === "custom") onSave({ name, radius, deny }, box ? kw(false) : undefined);
  };
  return (
    <form className="ka-map-form ka-map-zoneform" onSubmit={(e) => { e.preventDefault(); submit(); }} onKeyDown={(e) => { if (e.key === "Escape") onCancel(); e.stopPropagation(); }}>
      <TextInput autoFocus maxLength={64} placeholder={t("admin.map.zoneNamePlaceholder")} value={name} onChange={(e) => setName(e.target.value)} />
      <ZoneShapeTiles value={shape} onChange={setDraftShape} boxes={shapes.includes("box")} />
      {box ? <BoxEditor size={box} onSize={setDraftSize} plan={false} /> : (
        <div className="ka-inline"><span className="k-hint">{t("admin.zones.colRadius")}</span><TextInput inputMode="numeric" value={radius} onChange={(e) => { setRadius(e.target.value); const n = Number(e.target.value); if (n >= 1 && n <= 2000) onRadius(n); }} style={{ width: 80 }} /><span className="k-hint">{t("admin.map.metreUnit")}</span></div>
      )}
      {/* (the handle takes the picked kind's colour: not "the yellow handle" here) */}
      <p className="k-hint ka-map-draghint">{box ? t("admin.map.dragBox") : t("admin.map.dragHandle")}</p>
      <ZoneKindTiles value={kind} onChange={setKind} fx={fx} onFx={setFx} effects={effects} last="link" />
      {kind === "custom" ? <div className="ka-flags ka-map-advanced">{ACTIONS.map((a) => <label key={a}><input type="checkbox" checked={deny.includes(a)} onChange={(e) => setDeny(e.target.checked ? [...deny, a] : deny.filter((x) => x !== a))} /> {actionLabel(a)}</label>)}</div> : null}
      {kind ? (
        <div className="ka-inline ka-map-zonego">
          <Button size="s" variant="primary" type="submit">{t("admin.zones.addZone")}</Button>
          {kind === "custom" ? <Button size="s" variant="ghost" onClick={onMore}>{t("admin.map.ownersMore")}</Button> : null}
        </div>
      ) : null}
    </form>
  );
}

/** A box zone's size on the map (Kilnwarden): the chips and the height for the box the map's handles also change. */
function BoxSizeForm({ onSave, onCancel }: { onSave: () => void; onCancel: () => void }) {
  const t = useT();
  const size = useZoneDraftShape((s) => s.d?.size ?? null);
  if (!size) return null;
  return (
    <form className="ka-map-form ka-map-zoneform" onSubmit={(e) => { e.preventDefault(); onSave(); }} onKeyDown={(e) => { if (e.key === "Escape") onCancel(); e.stopPropagation(); }}>
      <BoxEditor size={size} onSize={setDraftSize} plan={false} />
      <p className="k-hint ka-map-draghint">{t("admin.map.dragBox")}</p>
      <div className="ka-inline ka-map-zonego">
        <Button size="s" variant="primary" type="submit">{t("common.save")}</Button>
        <Button size="s" variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>
      </div>
    </form>
  );
}

function RadiusForm({ initial, onSave, onCancel, onRadius }: { initial: number; onSave: (r: number) => void; onCancel: () => void; onRadius: (r: number) => void }) {
  const t = useT();
  const [v, setV] = useDraftRadiusText(String(Math.round(initial)));
  const n = Number(v);
  return (
    <form className="ka-map-form" onSubmit={(e) => { e.preventDefault(); if (n >= 1 && n <= 2000) onSave(n); else toastError({ message: t("admin.zones.radiusRange") }); }} onKeyDown={(e) => { if (e.key === "Escape") onCancel(); e.stopPropagation(); }}>
      <input type="range" min={1} max={500} value={Math.min(500, n || 1)} onChange={(e) => { setV(e.target.value); onRadius(Number(e.target.value)); }} className="ka-dial" />
      <div className="ka-inline"><TextInput autoFocus inputMode="numeric" value={v} onChange={(e) => { setV(e.target.value); const x = Number(e.target.value); if (x >= 1 && x <= 2000) onRadius(x); }} style={{ width: 90 }} /><span className="k-hint">{t("admin.map.metreUnit")}</span><Button size="s" variant="primary" type="submit">{t("common.save")}</Button></div>
      <p className="k-hint ka-map-draghint">{t("admin.map.dragRadius")}</p>
    </form>
  );
}

/** Visual samples: local fonts and the map's built-in altar flame (even without art). Choice supplies arrow keys. Each
 *  step's accessible name is its visible word; the samples are hidden from assistive tech. */
function ReadabilityControls({ value, onChange }: { value: MapReadability; onChange: (value: MapReadability) => void }) {
  const t = useT();
  const sizes = ["s", "m", "l", "xl"] as const;
  return (
    <div className="ka-map-look ka-map-readability">
      <div>{t("admin.map.labelSize")}</div>
      <Choice aria-label={t("admin.map.labelSize")} value={value.labelSize} onChange={(v) => onChange({ ...value, labelSize: v as MapSize })}
        options={sizes.map((s) => ({ value: s, label: <span className="ka-map-size-sample"><span aria-hidden style={{ fontSize: 15 * SIZE_SCALE[s] }}>Aa</span><small>{t(`admin.map.size.${s}`)}</small></span> }))} />
      <div>{t("admin.map.iconSize")}</div>
      <Choice aria-label={t("admin.map.iconSize")} value={value.iconSize} onChange={(v) => onChange({ ...value, iconSize: v as MapSize })}
        options={sizes.map((s) => ({ value: s, label: <span className="ka-map-size-sample"><svg className="ka-map-icon-sample" viewBox="0 0 24 24" aria-hidden style={{ width: 20 * SIZE_SCALE[s], height: 20 * SIZE_SCALE[s] }}><path d="M12 2c1 4 6 6 6 12a6 6 0 0 1-12 0c0-3 2-5 3-7 1 2 2 3 3 3-1-3 0-6 0-8z" /></svg><small>{t(`admin.map.size.${s}`)}</small></span> }))} />
      <div>{t("admin.map.labelFont")}</div>
      <Choice aria-label={t("admin.map.labelFont")} value={value.font} onChange={(v) => onChange({ ...value, font: v as MapFont })}
        options={(["original", "sans", "system"] as const).map((font) => ({ value: font, label: <span className={`ka-map-font-${font}`}>{t(`admin.map.font.${font}`)}</span> }))} />
    </div>
  );
}

const CHEST_THUMB_R = 8;

/** Dual-thumb sliding chest-level range filter (`5..50`, integer steps). Two real `<input type="range">` controls supply
 *  keyboard navigation, screen-reader semantics, and focus rings; pointer events on the shared track slide either thumb
 *  smoothly, jump the nearer thumb on track click, and separate overlapped `[v, v]` thumbs in either drag direction. */
function ChestLevelSlider({
  chestLv,
  narrowed,
  onChange,
  onReset,
}: {
  chestLv: readonly [number, number];
  narrowed: boolean;
  onChange: (next: [number, number]) => void;
  onReset: () => void;
}) {
  const t = useT();
  const trackRef = useRef<HTMLDivElement>(null);
  const minRef = useRef<HTMLInputElement>(null);
  const maxRef = useRef<HTMLInputElement>(null);
  // while a thumb is dragged it follows the pointer from this component's own state; the map (filters, counts, the
  // markers and the finder's chests) gets the range at most once per frame, as a transition, so the drag never waits
  // for it
  const [draft, setDraft] = useState<[number, number] | null>(null);
  const shown = draft ?? chestLv;
  const lvRef = useRef(shown);
  lvRef.current = shown;
  const sent = useRef<{ frame: number; next: [number, number] | null }>({ frame: 0, next: null });
  const commit = useCallback((next: [number, number]) => {
    const q = sent.current;
    q.next = next;
    if (q.frame) return;
    q.frame = requestAnimationFrame(() => {
      q.frame = 0;
      const n = q.next;
      q.next = null;
      if (n) startTransition(() => onChange(n));
    });
  }, [onChange]);
  const flush = useCallback(() => {
    const q = sent.current;
    if (q.frame) cancelAnimationFrame(q.frame);
    q.frame = 0;
    const n = q.next;
    q.next = null;
    if (n) onChange(n);
  }, [onChange]);
  useEffect(() => () => { if (sent.current.frame) cancelAnimationFrame(sent.current.frame); }, []);
  const dragRef = useRef<{
    id: number;
    which: "min" | "max" | "either";
    startX: number;
    offsetPx: number;
  } | null>(null);
  const [dragging, setDragging] = useState<"min" | "max" | null>(null);

  const span = CHEST_LV_MAX - CHEST_LV_MIN;
  const a = (shown[0] - CHEST_LV_MIN) / span;
  const b = (shown[1] - CHEST_LV_MIN) / span;
  const readout = shown[0] === shown[1] ? String(shown[0]) : `${shown[0]}–${shown[1]}`;
  const minOnTop = shown[0] > CHEST_LV_MAX - 4;

  const lvAt = (clientX: number, offsetPx: number) => {
    const rect = trackRef.current?.getBoundingClientRect();
    if (!rect) return CHEST_LV_MIN;
    const usable = Math.max(1, rect.width - CHEST_THUMB_R * 2);
    return chestLvFromRatio((clientX - offsetPx - rect.left - CHEST_THUMB_R) / usable);
  };

  const applyThumb = (which: "min" | "max", targetLv: number) => {
    const cur = lvRef.current;
    const next = which === "min" ? setChestLvMin(cur, targetLv) : setChestLvMax(cur, targetLv);
    if (next[0] !== cur[0] || next[1] !== cur[1]) {
      lvRef.current = next;
      setDraft(next);
      commit(next);
    }
  };

  const focusThumb = (which: "min" | "max") => {
    (which === "min" ? minRef : maxRef).current?.focus({ preventScroll: true });
  };

  const onPointerDown = (e: ReactPointerEvent<HTMLDivElement>) => {
    if (e.pointerType === "mouse" && e.button !== 0) return;
    const rect = trackRef.current?.getBoundingClientRect();
    if (!rect) return;
    const [lo, hi] = lvRef.current;
    const usable = Math.max(1, rect.width - CHEST_THUMB_R * 2);
    const minX = rect.left + CHEST_THUMB_R + ((lo - CHEST_LV_MIN) / span) * usable;
    const maxX = rect.left + CHEST_THUMB_R + ((hi - CHEST_LV_MIN) / span) * usable;
    const dMin = Math.abs(e.clientX - minX);
    const dMax = Math.abs(e.clientX - maxX);

    e.preventDefault();
    e.currentTarget.setPointerCapture(e.pointerId);

    if (lo === hi && dMin <= 12) {
      dragRef.current = { id: e.pointerId, which: "either", startX: e.clientX, offsetPx: e.clientX - minX };
      return;
    }

    if (dMin <= 12 || dMax <= 12) {
      const which: "min" | "max" = dMin < dMax ? "min" : dMax < dMin ? "max" : pickChestLvThumb([lo, hi], lvAt(e.clientX, 0));
      const offsetPx = e.clientX - (which === "min" ? minX : maxX);
      dragRef.current = { id: e.pointerId, which, startX: e.clientX, offsetPx };
      setDragging(which);
      focusThumb(which);
      return;
    }

    const targetLv = lvAt(e.clientX, 0);
    const which = pickChestLvThumb([lo, hi], targetLv);
    dragRef.current = { id: e.pointerId, which, startX: e.clientX, offsetPx: 0 };
    setDragging(which);
    focusThumb(which);
    applyThumb(which, targetLv);
  };

  const onPointerMove = (e: ReactPointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current;
    if (!drag || drag.id !== e.pointerId) return;
    if (drag.which === "either") {
      if (Math.abs(e.clientX - drag.startX) < 2) return;
      const [lo, hi] = lvRef.current;
      const dir = e.clientX < drag.startX ? "min" : "max";
      const which: "min" | "max" = dir === "min" && lo <= CHEST_LV_MIN ? "max" : dir === "max" && hi >= CHEST_LV_MAX ? "min" : dir;
      drag.which = which;
      setDragging(which);
      focusThumb(which);
    }
    applyThumb(drag.which, lvAt(e.clientX, drag.offsetPx));
  };

  const endDrag = (e: ReactPointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current;
    if (!drag || drag.id !== e.pointerId) return;
    if (drag.which === "either") {
      focusThumb(lvRef.current[0] >= CHEST_LV_MAX ? "min" : "max");
    }
    dragRef.current = null;
    setDragging(null);
    // the last position reaches the map now, and the thumbs go back to showing what the map has
    flush();
    setDraft(null);
  };

  const minPos = `calc(${CHEST_THUMB_R}px + ${a} * (100% - ${CHEST_THUMB_R * 2}px))`;
  const maxPos = `calc(${CHEST_THUMB_R}px + ${b} * (100% - ${CHEST_THUMB_R * 2}px))`;
  const maxRight = `calc(${CHEST_THUMB_R}px + ${1 - b} * (100% - ${CHEST_THUMB_R * 2}px))`;

  return (
    <div className={"ka-map-lv" + (narrowed ? " active" : "")} role="group" aria-label={t("admin.map.chestLevel")}>
      <div className="ka-map-lv-head">
        <span>{t("admin.map.chestLevel")}</span>
        <b className="ka-map-lv-val" data-chest-lv-readout="">{readout}</b>
        {narrowed ? (
          <Button size="s" variant="ghost" onClick={onReset} title={t("admin.map.resetChestLevelTip")}>
            {t("common.reset")}
          </Button>
        ) : null}
      </div>
      <div
        ref={trackRef}
        className="ka-map-lv-slider"
        data-drag={dragging ?? undefined}
        onPointerDown={onPointerDown}
        onPointerMove={onPointerMove}
        onPointerUp={endDrag}
        onPointerCancel={endDrag}
        onLostPointerCapture={endDrag}
      >
        <div className="ka-map-lv-rail" aria-hidden="true">
          <div className="ka-map-lv-fill" style={{ left: minPos, right: maxRight }} />
        </div>
        <input
          ref={minRef}
          type="range"
          className="ka-map-lv-input min"
          aria-label={t("admin.map.chestLevelMin")}
          min={CHEST_LV_MIN}
          max={CHEST_LV_MAX}
          step={CHEST_LV_STEP}
          value={shown[0]}
          onChange={(e) => onChange(setChestLvMin(lvRef.current, +e.target.value))}
        />
        <input
          ref={maxRef}
          type="range"
          className="ka-map-lv-input max"
          aria-label={t("admin.map.chestLevelMax")}
          min={CHEST_LV_MIN}
          max={CHEST_LV_MAX}
          step={CHEST_LV_STEP}
          value={shown[1]}
          onChange={(e) => onChange(setChestLvMax(lvRef.current, +e.target.value))}
        />
        <i className={"ka-map-lv-thumb min" + (minOnTop ? " top" : "")} aria-hidden="true" style={{ left: minPos }} />
        <i className="ka-map-lv-thumb max" aria-hidden="true" style={{ left: maxPos }} />
      </div>
    </div>
  );
}

function LayersPanel({ D, ui, setUi, counts, chestLv, chestNarrowed, onResetChestLv, assets, artRoot, hosted, noArt, canExtract, lang, onLang, readability, onReadability }: {
  D: MarkerData | null; ui: MapUi; setUi: (p: Partial<MapUi>) => void;
  counts: MarkerFilterCounts; chestLv: readonly [number, number]; chestNarrowed: boolean; onResetChestLv: () => void;
  assets: boolean | null; noArt?: ReactNode; canExtract?: boolean; lang: string | null; onLang: (code: string) => void;
  /** where the map art is read (its icons); `hosted`: it is the host's hosted copy (AdminHost.mapArtRoot) */
  artRoot: string; hosted: boolean;
  readability: MapReadability; onReadability: (value: MapReadability) => void;
}) {
  const t = useT();
  // without map art: the host's line (AdminHost.useMapNoArt), else the launcher's (matching the banner's client check)
  if (assets === false) {
    const line = noArt ?? (canExtract === false ? t("admin.map.noMapDataNeedsClient") : t("admin.map.noMapData"));
    return <><p className="ka-map-muted">{line}</p><ReadabilityControls value={readability} onChange={onReadability} /></>;
  }
  if (!D || !ui.vis) return <p className="ka-map-muted">{t("admin.map.loadingMarkers")}</p>;
  const vis = ui.vis;
  const groups: { name: string; cats: { cat: MarkerData["cats"][number]; idx: number }[] }[] = [];
  D.cats.forEach((c, idx) => { let g = groups.find((x) => x.name === c.group); if (!g) groups.push((g = { name: c.group, cats: [] })); g.cats.push({ cat: c, idx }); });
  const look = (p: Partial<Look>) => setUi({ look: { ...ui.look, ...p } });
  return (
    <>
      <div className="ka-map-tools">
        <Button size="s" variant="secondary" onClick={() => setUi({ vis: Object.fromEntries(D.cats.map((c) => [c.id, true])) })}>{t("admin.map.showAll")}</Button>
        <Button size="s" variant="secondary" onClick={() => setUi({ vis: Object.fromEntries(D.cats.map((c) => [c.id, false])) })}>{t("admin.map.hideAll")}</Button>
        <label><input type="checkbox" checked={ui.names} onChange={(e) => setUi({ names: e.target.checked })} /> {t("admin.map.placeNames")}</label>
        <label><input type="checkbox" checked={ui.hideFound} onChange={(e) => setUi({ hideFound: e.target.checked })} /> {t("admin.map.hideFound")}</label>
        <ChestLevelSlider chestLv={chestLv} narrowed={chestNarrowed} onChange={(next) => setUi({ chestLv: next })} onReset={onResetChestLv} />
      </div>
      {groups.map((g) => {
        const isOpen = ui.open[g.name] ?? true;
        const on = g.cats.filter(({ cat }) => vis[cat.id]).length;
        return (
          <section key={g.name} className="ka-map-group">
            <h3><span onClick={() => { const v = g.cats.some(({ cat }) => !vis[cat.id]); setUi({ vis: { ...vis, ...Object.fromEntries(g.cats.map(({ cat }) => [cat.id, v])) } }); }} title={t("admin.map.toggleGroup")}>{g.name}</span>
              <small onClick={() => setUi({ open: { ...ui.open, [g.name]: !isOpen } })}>{on}/{g.cats.length} {isOpen ? "▾" : "▸"}</small></h3>
            {isOpen ? (
              <div className="ka-map-cats">
                {g.cats.map(({ cat: c, idx }) => {
                  const cc = counts.byCat[idx];
                  const filtered = !!cc?.filtered;
                  const countText = cc && filtered
                    ? t("admin.map.catCountFiltered", { shown: fmtN(cc.shown), total: fmtN(cc.total) })
                    : fmtN(cc ? cc.total : c.count);
                  const tipText = cc && filtered
                    ? t("admin.map.catCountFilteredTip", { label: c.label, shown: fmtN(cc.shown), total: fmtN(cc.total) })
                    : c.label;
                  return (
                    <button key={c.id} type="button" className={"ka-map-cat" + (vis[c.id] ? "" : " off")} title={tipText} onClick={() => setUi({ vis: { ...vis, [c.id]: !vis[c.id] } })}>
                      <MapIcon urls={artIcon(artRoot, c.icon)} /><span>{c.label}</span><small className={filtered ? "filtered" : undefined}>{countText}</small>
                    </button>
                  );
                })}
              </div>
            ) : null}
          </section>
        );
      })}
      <section className="ka-map-group ka-map-look">
        <h3><span>{t("admin.map.mapLook")}</span></h3>
        <ReadabilityControls value={readability} onChange={onReadability} />
        {/* a segmented choice, not in a <label>: a label would click its first segment */}
        <div className="ka-map-inline">{t("admin.map.contourEvery")} <Choice aria-label={t("admin.map.contourEvery")} value={String(ui.look.spacing)} onChange={(v) => look({ spacing: +v })}
          options={[4, 8, 16, 32].map((v) => ({ value: String(v), label: t("admin.map.metres", { n: v }) }))} /></div>
        <label><input type="checkbox" checked={ui.look.fog} onChange={(e) => look({ fog: e.target.checked })} /> {t("admin.map.shroudZones")}</label>
        <label><input type="checkbox" checked={ui.look.animate} onChange={(e) => look({ animate: e.target.checked })} /> {t("admin.map.animateShroud")}</label>
        <label title={t("admin.map.flameLevelTip")}>{t("admin.map.flameLevel")} <input type="range" min={1} max={12} step={1} value={ui.look.flame} onChange={(e) => look({ flame: +e.target.value })} /> <b>{ui.look.flame}</b></label>
        {D.langs && D.langs.length > 1 ? (
          <label title={t("admin.map.namesInTip")}>{t("admin.map.namesIn")} <select value={lang ?? D.lang ?? ""} onChange={(e) => onLang(e.target.value)}>{D.langs.map((l) => <option key={l.code} value={l.code}>{l.name}</option>)}</select></label>
        ) : null}
      </section>
      <p className="ka-map-muted">{t("admin.map.markersOn", { shown: fmtN(counts.shown), total: fmtN(counts.total), found: fmtN(ui.found.length) })}</p>
      {counts.hiddenTotal > 0 ? <p className="ka-map-muted ka-map-hidden-note" data-markers-hidden={counts.hiddenTotal}>{t("admin.map.markersHiddenNote", { count: counts.hiddenTotal })}</p> : null}
      <p className="ka-map-muted" data-marker-source={D.source ?? "copy"} data-art-source={hosted ? "api" : "local"}>{hosted && D.source === "game"
        ? t("admin.map.sourceApiBuild", { build: D.build ?? "?" })
        : D.source === "game" ? (D.build ? t("admin.map.sourceGameBuild", { build: D.build }) : t("admin.map.sourceGame")) : t("admin.map.sourceCopy")}</p>
    </>
  );
}

function FindPanel({ F, src, missing, onRetry, ui, chestLv, chestNarrowed, onResetChestLv, findQ, setFindQ, toggle, addAll, dropsBy, clear, setUi }: {
  F: FindData | null; src: FindSource | null; missing?: FindProblem | null; onRetry: () => void; ui: MapUi;
  chestLv: readonly [number, number]; chestNarrowed: boolean; onResetChestLv: () => void;
  findQ: string; setFindQ: (s: string) => void; toggle: (k: FinderKind, s: string) => void; addAll: (l: [FinderKind, string][]) => void;
  dropsBy: Record<string, string[]>; clear: () => void; setUi: (p: Partial<MapUi>) => void;
}) {
  const t = useT();
  if (!F) {
    if (missing === "unreachable")
      return <p className="ka-map-muted" data-find-problem="unreachable">{t("admin.map.finderUnreachable")} <Button size="s" variant="ghost" onClick={onRetry}>{t("common.retry")}</Button></p>;
    return <p className="ka-map-muted" data-find-problem={missing ?? undefined}>{missing ? t("admin.map.finderMissing") : t("admin.map.loading")}</p>;
  }
  const isOn = (k: FinderKind, s: string) => ui.finders.some((f) => f.kind === k && f.slug === s);
  const mine = ui.finders.map((f) => (F[f.kind]?.[f.slug] ? { ...F[f.kind][f.slug], kind: f.kind, slug: f.slug } : null)).filter(Boolean) as (FindData["spawns"][string] & { kind: FinderKind; slug: string })[];
  const q = findQ.trim();
  const pick = (kind: FinderKind) => Object.entries(F[kind]).map(([slug, e]) => ({ ...e, kind, slug })).filter((e) => q.length < 2 || fmatch(q, e.n));
  const abc = (a: { n: string }, b: { n: string }) => a.n.localeCompare(b.n);
  const groups: { id: string; label: string; img?: string; list: ReturnType<typeof pick>; all?: boolean; extra?: ReactNode; more?: number }[] = [];
  if (q.length >= 3)
    for (const [item, d] of Object.entries(F.drops)) {
      if (!fmatch(q, item)) continue;
      const by = d.by.map((s) => (F.spawns[s] ? { ...F.spawns[s], kind: "spawns" as FinderKind, slug: s } : null)).filter(Boolean) as ReturnType<typeof pick>;
      groups.push({ id: `drop:${item}`, label: t("admin.map.itemDroppedBy", { item }), img: d.img, list: by, all: true });
      if (groups.length > 4) break;
    }
  const sp = pick("spawns");
  const ore = pick("ore").sort((a, b) => Number(a.more) - Number(b.more) || (a.order ?? 0) - (b.order ?? 0));
  if (ore.length) groups.push({ id: "ore", label: t("admin.map.oreGroup"), list: ore, extra: <label className="ka-map-inline"><input type="checkbox" checked={ui.surfaceOnly} onChange={(e) => setUi({ surfaceOnly: e.target.checked })} /> {t("admin.map.surfaceOnly")}</label> });
  const bo = sp.filter((e) => e.boss).sort(abc), cr = sp.filter((e) => !e.boss).sort(abc);
  if (bo.length) groups.push({ id: "bosses", label: t("admin.map.bosses"), list: bo });
  if (cr.length) groups.push({ id: "creatures", label: t("admin.map.creatures"), list: cr });
  const byG: Record<string, ReturnType<typeof pick>> = {};
  for (const e of pick("gather").sort(abc)) (byG[e.g ?? "Other"] ??= []).push(e);
  for (const [g, list] of Object.entries(byG).sort()) groups.push({ id: `g:${g}`, label: g === "Other" ? t("admin.map.otherGroup") : g, list });
  const ch = pick("chests").sort((a, b) => b.c - a.c);
  const cap = q.length < 2 ? 150 : 80;
  if (ch.length) groups.push({ id: "chests", label: t("admin.map.inChests"), list: ch.slice(0, cap), more: ch.length > cap ? ch.length : 0 });
  const qOpen = q.length >= 2;
  return (
    <>
      <section className="ka-map-mine">
        <h3><span>{t("admin.map.myFilter")}</span>{mine.length ? <Button size="s" variant="ghost" onClick={clear} style={{ marginLeft: "auto" }}>{t("admin.map.clear")}</Button> : null}</h3>
        {mine.length ? mine.map((e) => (
          <div key={`${e.kind}:${e.slug}`} className="ka-map-mrow">
            <span><MapIcon urls={finderIconUrls(src, e.img)} color={e.color ?? KIND_COLOR[e.kind]} />{e.n}</span>
            <small>{kindCount(e.kind, e.c)}</small><button className="ka-map-x" title={t("common.remove")} onClick={() => toggle(e.kind, e.slug)}>✕</button>
          </div>
        )) : <p className="ka-map-muted">{t("admin.map.filterEmpty")}</p>}
        {chestNarrowed && mine.some((e) => e.kind === "chests") ? (
          <p className="ka-map-muted ka-map-lv-note">
            <span>{t("admin.map.finderChestLevelNote", { range: chestLv[0] === chestLv[1] ? String(chestLv[0]) : `${chestLv[0]}–${chestLv[1]}` })}</span>
            <Button size="s" variant="ghost" onClick={onResetChestLv} title={t("admin.map.resetChestLevelTip")}>{t("common.reset")}</Button>
          </p>
        ) : null}
      </section>
      <TextInput type="search" aria-label={t("admin.map.filterLabel")} placeholder={t("admin.map.filterPlaceholder")} value={findQ} onChange={(e) => setFindQ(e.target.value)} />
      {groups.map((g) => {
        const isOpenG = qOpen || g.id.startsWith("drop:") || ui.open[`f:${g.id}`];
        const onN = g.list.filter((e) => isOn(e.kind, e.slug)).length;
        return (
          <section key={g.id} className="ka-map-group">
            <h3><span onClick={() => setUi({ open: { ...ui.open, [`f:${g.id}`]: !ui.open[`f:${g.id}`] } })}>{g.img ? <MapIcon urls={finderIconUrls(src, g.img)} style={{ width: 20, height: 20 }} /> : null}{g.label}</span>
              {g.all ? <Button size="s" variant="ghost" onClick={() => addAll(g.list.map((x) => [x.kind, x.slug]))}>{t("admin.map.showAll")}</Button> : null}
              <small onClick={() => setUi({ open: { ...ui.open, [`f:${g.id}`]: !ui.open[`f:${g.id}`] } })}>{onN ? t("admin.map.nOn", { n: onN }) : ""}{fmtN(g.list.length)} {isOpenG ? "▾" : "▸"}</small></h3>
            {isOpenG ? (
              <>
                {g.extra}
                <div className="ka-map-cats">
                  {g.list.map((e) => (
                    <button key={`${e.kind}:${e.slug}`} type="button" className={"ka-map-cat" + (isOn(e.kind, e.slug) ? "" : " off")} onClick={() => toggle(e.kind, e.slug)}
                      title={e.kind === "spawns" && dropsBy[e.slug] ? `${e.n}\n${t("admin.map.drops", { list: dropsBy[e.slug].join(", ") })}` : e.n}>
                      <MapIcon urls={finderIconUrls(src, e.img)} color={e.color ?? KIND_COLOR[e.kind]} loading="lazy" />
                      <span>{e.n}</span><small>{fmtN(e.c)}</small>
                    </button>
                  ))}
                </div>
                {g.more ? <p className="ka-map-muted">{t("admin.map.moreItems", { n: fmtN(g.more) })}</p> : null}
              </>
            ) : null}
          </section>
        );
      })}
      <p className="ka-map-muted" data-find-source={src?.remote ? "api" : "art"}>{src?.remote ? t("admin.map.findSourceApi") : t("admin.map.findSourceArt")}</p>
    </>
  );
}

function LivePanel({ artRoot, players, connected, reason, waypoints, graves, gravesOn, gravesCleared, onShowGraves, onClearGraves, zones, zoneKinds, places, altars, altarGroups: groups, showBox, altarCount, altarLine, hideAltars, ui, setUi, enemies, enemyErr, hasEnemies, routeFrom, go, follow }: {
  /** where the map art is read (the waypoint's icon) */
  artRoot: string;
  players: AdminPlayer[]; connected: boolean; reason?: string; waypoints: { name: string; pos: AdminPos }[];
  /** the graves since the last clear; `gravesOn`: the Graves layer is drawn; `gravesCleared`: they were cleared once */
  graves: Grave[]; gravesOn: boolean; gravesCleared: boolean; onShowGraves: (on: boolean) => void; onClearGraves: () => void;
  zones: Zone[]; zoneKinds: boolean; places: Place[] | null; altars: AltarShape[]; altarGroups: AltarGroup[]; showBox: (box: MapBox) => void; altarCount: string | null; altarLine: string | null; hideAltars: boolean; ui: MapUi; setUi: (p: Partial<MapUi>) => void; enemies: number; enemyErr: string; hasEnemies: boolean; routeFrom?: string;
  go: (x: number, z: number) => void; follow: (e: number) => void;
}) {
  const t = useT();
  // `under`: the row stands under its base's name (Kilnwarden's groups), so it says only which altar of the base it is
  const altarRow = (a: AltarShape, under?: string | null) => (
    <div key={a.entity} className="ka-map-lrow"><i className={"ka-key-altar" + (a.abandoned ? " off" : "")} />
      <b>{under === undefined ? a.title : a.name && a.name !== under ? a.name : a.base && a.base.of > 1 ? t("admin.bases.altarN", { n: a.base.index, of: a.base.of }) : t("admin.map.altar")}</b><small>{a.sub}</small>
      <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => go(a.x, a.z)}>{t("common.show")}</Button></span></div>
  );
  // Kilnwarden (base records): the altars by base, each base with "Show base"; else one list, as it was
  const byBase = groups.some((g) => g.key !== null);
  return (
    <>
      <p className={"ka-map-status" + (connected ? " on" : "")}>{connected ? t("admin.map.liveConnected", { n: players.length }) : reason ?? t("admin.map.liveNotConnected")}</p>
      <section className="ka-map-group">
        <h3><span>{t("admin.pages.players")}</span><small>{players.length}</small></h3>
        {players.length ? players.map((p) => (
          <div key={p.entity} className="ka-map-lrow">
            <i className="ka-dot" style={{ background: hostHasFeature("protect") && p.team?.color && /^#[0-9a-fA-F]{6}$/.test(p.team.color) ? p.team.color : "#7dff9b" }} title={hostHasFeature("protect") ? p.team?.name : undefined} /><b>{playerName(p)}</b>
            <small className="k-mono">{t("admin.map.playerRowPos", { x: Math.round(p.pos!.x), z: Math.round(p.pos!.z), h: Math.round(p.pos!.y) })}</small>
            <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => go(p.pos!.x, p.pos!.z)}>{t("common.show")}</Button>
              <Button size="s" variant={ui.follow === p.entity ? "secondary" : "ghost"} onClick={() => follow(p.entity)}>{ui.follow === p.entity ? t("admin.map.following") : t("admin.map.follow")}</Button></span>
          </div>
        )) : <p className="ka-map-muted">{t("admin.players.nobody")}</p>}
      </section>
      <section className="ka-map-group">
        <h3><span>{t("admin.zones.title")}</span><small>{zones.length}</small></h3>
        {zones.length ? zones.map((z) => (
          <div key={z.name} className="ka-map-lrow"><i className="ka-dot" style={{ background: zoneKinds ? ZONE_COLOR[zoneLook(z as ZoneRow)] : "#ff8540" }} /><b>{z.name}</b><small>{zoneKinds ? zoneSummary({ ...(z as ZoneRow), deny: [] }) : zoneSizeText(z as ZoneRow)}</small>
            <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => go(z.pos.x, z.pos.z)}>{t("common.show")}</Button></span></div>
        )) : <p className="ka-map-muted">{t("admin.map.zonesEmpty")}</p>}
      </section>
      {hideAltars ? null : <section className="ka-map-group" data-testid="map-altars">
        <h3><span>{t("admin.map.altars")}</span><small>{ui.altars ? altars.length : t("admin.map.off")}</small></h3>
        <label className="ka-map-inline"><input type="checkbox" checked={ui.altars} onChange={(e) => setUi({ altars: e.target.checked })} /> {t("admin.map.showAltars")}</label>
        {altarLine ? <p className="ka-map-muted ka-map-warn" data-testid="map-altars-note">{altarLine}</p> : null}
        {ui.altars && !altarLine && altarCount != null ? (
          <>
            <div className="ka-map-legend">
              <span><i className="ka-key-altar" />{t("admin.map.altarsLegendAltar")}</span>
              <span><i className="ka-key-zone" />{t("admin.map.altarsLegendZone")}</span>
              <span><i className="ka-key-zone off" />{t("admin.map.altarsLegendAbandoned")}</span>
            </div>
            <p className="ka-map-muted">{altarCount}</p>
            {!altars.length ? <p className="ka-map-muted">{t("admin.map.altarsEmpty")}</p> : !byBase ? altars.map((a) => altarRow(a)) : groups.map((g) => (
              <div key={g.key ?? ""} className="ka-map-base" data-testid={g.key ? `map-base-${g.key}` : "map-base-none"}>
                <div className="ka-map-basehead">
                  <b>{g.key ? g.name ?? t("admin.bases.unnamed") : t("admin.map.altarsOther")}</b>
                  <small>{t("admin.bases.altarsCount", { count: g.altars.length })}</small>
                  {g.box ? <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => showBox(g.box!)}>{t("admin.map.showBase")}</Button></span> : null}
                </div>
                {g.altars.map((a) => altarRow(a, g.key ? g.name : undefined))}
              </div>
            ))}
          </>
        ) : null}
      </section>}
      {places ? <section className="ka-map-group" data-testid="map-places">
        <h3><span>{t("kwDeck.map.places")}</span><small>{places.length}</small></h3>
        {places.length ? places.map((pl) => (
          <div key={pl.name} className="ka-map-lrow"><i className="ka-dot" style={{ background: "#e9a91c" }} /><b>{pl.name}</b><small className="k-mono">{Math.round(pl.pos.x)}, {Math.round(pl.pos.z)}</small>
            <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => go(pl.pos.x, pl.pos.z)}>{t("common.show")}</Button></span></div>
        )) : <p className="ka-map-muted">{t("kwDeck.map.placesEmpty")}</p>}
      </section> : null}
      <section className="ka-map-group">
        <h3><span>{t("admin.map.waypoints")}</span><small>{waypoints.length}</small></h3>
        {waypoints.length ? waypoints.map((w) => (
          <div key={w.name} className="ka-map-lrow"><MapIcon urls={artIcon(artRoot, "g-mapmarker_waypoint.webp")} color="#f9c74f" /><b>{w.name}</b><small className="k-mono">{Math.round(w.pos.x)}, {Math.round(w.pos.z)}</small>
            <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => go(w.pos.x, w.pos.z)}>{t("common.show")}</Button></span></div>
        )) : <p className="ka-map-muted">{t("admin.map.waypointsEmpty")}</p>}
      </section>
      <section className="ka-map-group" data-testid="map-graves">
        <h3><span>{t("admin.map.graves")}</span><small>{gravesOn ? graves.length : t("admin.map.off")}</small></h3>
        <label className="ka-map-inline"><input type="checkbox" checked={gravesOn} onChange={(e) => onShowGraves(e.target.checked)} /> {t("admin.map.showGraves")}</label>
        {gravesOn ? (graves.length ? [...graves].reverse().slice(0, 12).map((g) => (
          <div key={g.key} className="ka-map-lrow"><i className="ka-dot" style={{ background: "#b9a7d6" }} /><b>{g.name ?? t("admin.map.aPlayer")}</b><small>{agoS(g.at)}</small>
            <span className="ka-map-btns"><Button size="s" variant="ghost" onClick={() => go(g.pos.x, g.pos.z)}>{t("common.show")}</Button></span></div>
        )) : <p className="ka-map-muted">{gravesCleared ? t("admin.map.gravesClearedNone") : t("admin.map.noDeaths")}</p>) : null}
        {graves.length ? <Button size="s" onClick={onClearGraves}>{t("admin.map.clearGraves")}</Button> : null}
      </section>
      <section className="ka-map-group">
        <h3><span>{t("admin.map.livingEnemies")}</span><small>{ui.enemies ? enemies : t("admin.map.off")}</small></h3>
        <label className="ka-map-inline"><input type="checkbox" disabled={!hasEnemies} checked={ui.enemies} onChange={(e) => setUi({ enemies: e.target.checked })} /> {t("admin.map.showEnemies")}</label>
        {ui.enemies && enemyErr ? <p className="ka-map-muted ka-map-warn">{enemyErr}</p> : null}
      </section>
      <section className="ka-map-group">
        <h3><span>{t("admin.map.route")}</span></h3>
        {ui.route ? <><p>{routeFrom ?? t("admin.map.start")} → {ui.route.to.name ?? t("admin.map.point")}</p><Button size="s" onClick={() => setUi({ route: null })}>{t("admin.map.clearRoute")}</Button></>
          : <p className="ka-map-muted">{t("admin.map.routeEmpty")}</p>}
      </section>
    </>
  );
}

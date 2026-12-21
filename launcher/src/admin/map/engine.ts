// The admin map's Leaflet side, built on the Enshrouded Interactive Map by Nicolas Ferreira (MIT;
// licenses/Enshrouded-Interactive-Map-LICENSE.txt): the base tiles and the WebGL relief, marker
// categories and place names, the item/creature finder, and the live overlays (players gliding between pushes,
// waypoints, graves (a layer of their own, which the page can switch off), protection zones (circles, boxes as boxes) and a zone's draft (a sphere with its radius handle, or
// a box with a handle on each side and corner, and one to move it), Flame Altars and their build zones,
// enemies near players, a route line). The React page (AdminMapPage) owns the
// side panel and the menus; the engine calls back with what was clicked. Every icon marker draws something: an icon
// none of whose URLs answers is drawn as its entry's dot or a neutral pin (0.2.0-dev.33.18; ./finder.ts says where the
// finder's data and icons come from: the map art, else the host's asset API). The map art itself (relief, tiles, marker
// icons, markers) is the host's own copy, else its hosted copy (0.2.0-dev.33.18, ./artSource.ts): the same layout under
// another root, read without cookies or referrer (the tiles too: asked with CORS, which the API allows), its raster tiles
// only until the relief is drawn, each file given up after a while (a connection that hangs).
import L from "leaflet";
import "leaflet/dist/leaflet.css";
import type { AdminPlayer, AdminPos } from "../../api/admin";
import { formatLocale, t as tr } from "../../i18n";
import { teamColor } from "../api/protect-admin";
import type { ZoneLook } from "../zones";
import { draggedRadius, type AltarShape, type MapBox } from "./altars";
import { dragGrip, gripAt, planBox, type Grip, type Plan } from "./zonebox";
import { GameMapLayer, Height, WORLD } from "./gamemap";
import { DEFAULT_READABILITY, SIZE_SCALE, markerRadius, type MapReadability, type MapSize } from "./readability";
import { DEFAULT_CHEST_LV, levelOutside, normalizeChestLv } from "./filters";
import { ART_FILE_TIMEOUT_MS, ART_JSON_TIMEOUT_MS, hostedInit } from "./artSource";
import { NEUTRAL_PIN, REMOTE_INIT, chestIconUrls, deadIcon, finderIconUrls, iconUrls, isRemoteUrl, liveIconUrls, loadFindData, type FindSource } from "./finder";

const NATIVE = 5;
export { WORLD, Height, teamColor };

export interface MarkerCat {
  id: string;
  group: string;
  label: string;
  icon: string;
  on: boolean;
  count: number;
}
/** [catIndex, x, z, y, name, description, level, itemIcon] */
export type MarkerPoint = [number, number, number, number, string, string, number, string];
export interface MarkerData {
  world?: unknown;
  cats: MarkerCat[];
  points: MarkerPoint[];
  /** [name, x, z, tier] */
  labels: [string, number, number, number][];
  /** "game": extracted from the installed client (`game/markers.json`, kiln_manage::gameart::map::markers);
   * absent: a local copy (`data/markers.json`, the fallback). */
  source?: "game";
  /** The game data build the markers came from ("1287369"). */
  build?: string;
  /** The language of the texts in this file, and every language `game/lang/<code>.json` has. */
  lang?: string;
  langs?: { code: string; name: string }[];
}
/** `game/lang/<code>.json`: the texts of one language, index-aligned with markers.json. */
interface MarkerTexts {
  cats: string[];
  points: string[];
  labels: string[];
}
/** The marker language to show: the saved choice, else the system language's best match, else the file's own. */
export function pickLang(D: MarkerData, saved: string | null | undefined): string | undefined {
  const codes = (D.langs ?? []).map((l) => l.code);
  if (saved && codes.includes(saved)) return saved;
  const sys = typeof navigator !== "undefined" ? [...(navigator.languages ?? []), navigator.language].filter(Boolean) : [];
  for (const want of sys) {
    const exact = codes.find((c) => c.toLowerCase() === want.toLowerCase());
    if (exact) return exact;
    const base = want.split("-")[0].toLowerCase();
    const same = codes.find((c) => c.split("-")[0].toLowerCase() === base);
    if (same) return same;
  }
  return D.lang;
}
/** Identifies a marker set (the found marks are point indices, so they belong to one set). */
export const markerSetKey = (D: MarkerData) => (D.source === "game" ? `game:${D.build ?? ""}` : "copy");
export interface FindEntry {
  n: string;
  c: number;
  img?: string;
  o?: [number, number];
  boss?: boolean;
  g?: string;
  color?: string;
  order?: number;
  more?: boolean;
}
export interface FindData {
  spawns: Record<string, FindEntry>;
  gather: Record<string, FindEntry>;
  ore: Record<string, FindEntry>;
  chests: Record<string, FindEntry>;
  drops: Record<string, { by: string[]; img?: string }>;
}
export type FinderKind = "spawns" | "gather" | "ore" | "chests";
export interface Finder {
  kind: FinderKind;
  slug: string;
}
export interface Look {
  spacing: number;
  fog: boolean;
  flame: number;
  animate: boolean;
}
export interface Route {
  from: { kind: "player"; entity: number; name?: string } | ({ kind: "point"; name?: string } & AdminPos);
  to: { x: number; z: number; y?: number | null; name?: string };
}
export interface ZoneShape {
  name: string;
  pos: AdminPos;
  radius: number;
  active?: boolean;
  /** a box zone's floor (a box of its own or a base's: zones_list's min and max): drawn as that box; absent or null: the
   *  circle pos + radius */
  box?: MapBox | null;
  /** Kilnwarden: the zone's kind, drawn in its colour with its mark (a PvP zone's ember, a safe zone's green, any
   *  other protection zone's blue); absent: the one look every zone had (the Kiln Launcher's) */
  look?: ZoneLook;
}
/** The zone kinds' colours on the map, in its lists and for a zone being drawn. */
export const ZONE_COLOR: Record<ZoneLook, string> = { pvp: "#ff7f3c", safe: "#7fd99a", plain: "#8cbbe3" };
/** A zone kind's mark before its name on the map: crossed swords, a shield with a tick, a shield. */
const ZONE_MARK: Record<ZoneLook, string> = {
  pvp: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 4l11 11M20 4L9 15M6.5 13.5l4 4M17.5 13.5l-4 4M5 19l2.5-2.5M19 19l-2.5-2.5" /></svg>',
  safe: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 3l7 2.8v5.4c0 4.4-2.9 7.9-7 9.8-4.1-1.9-7-5.4-7-9.8V5.8z" /><path d="M9 11.8l2.2 2.2 3.9-4.2" /></svg>',
  plain: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 3l7 2.8v5.4c0 4.4-2.9 7.9-7 9.8-4.1-1.9-7-5.4-7-9.8V5.8z" /></svg>',
};
export interface Spot {
  x: number;
  z: number;
  y?: number | null;
}

export type MenuTarget =
  | { kind: "spot"; pos: Spot }
  | { kind: "marker"; pos: Spot; name: string; sub: string; idx?: number }
  | { kind: "player"; entity: number }
  | { kind: "waypoint"; name: string; pos: AdminPos }
  | { kind: "grave"; key: string; name: string | null; pos: AdminPos; at: number }
  | { kind: "zone"; name: string }
  | { kind: "altar"; entity: number };

export interface EngineCallbacks {
  menu: (t: MenuTarget, point: { x: number; y: number }) => void;
  closeMenu: () => void;
  coords: (p: Spot | null) => void;
  loading: (text: string) => void;
  view: (v: { x: number; z: number; zoom: number }) => void;
  stopFollow: () => void;
  error: (message: string) => void;
  /** a zone draft's radius handle was dragged to this radius (whole metres) */
  draftRadius?: (radius: number) => void;
  /** a box draft's handle was dragged: its new centre and floor sides (whole metres; Alt: tenths) */
  draftBox?: (plan: Plan) => void;
}

/** A zone being drawn: a sphere (pos, radius) or, with `shape: "box"` and `size`, a box around pos (size x east-west, z
 *  north-south, full lengths). */
export interface ZoneDraftShape { pos: Spot; radius: number; look?: ZoneLook | null; shape?: "sphere" | "box"; size?: { x: number; z: number } | null }
const BOX_GRIPS: readonly Grip[] = ["e", "w", "n", "s", "ne", "nw", "se", "sw", "move"];

/** A zone being drawn, before it has a kind. */
const DRAFT_COLOR = "#f9c74f";
export const KIND_COLOR: Record<FinderKind, string> = { spawns: "#e0533a", gather: "#f2c14e", ore: "#5fd3c4", chests: "#f2c14e" };
/** A chest's dot where its pin does not load (1 gold, 2 silver, 3 wood). */
const CHEST_COLOR: Record<number, string> = { 1: "#f2c14e", 2: "#c9d1d9", 3: "#b07a45" };
/** A chest type's name (1 gold, 2 silver, 3 wood; anything else "Chest"). */
export function chestName(type: number): string {
  switch (type) {
    case 1: return tr("admin.map.chestGold");
    case 2: return tr("admin.map.chestSilver");
    case 3: return tr("admin.map.chestWood");
    default: return tr("admin.map.chest");
  }
}
const esc = (v: unknown) => String(v ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]!);
export const posTxt = (p: { x: number; z: number; y?: number | null }) =>
  p.y != null ? tr("admin.map.posXZH", { x: Math.round(p.x), z: Math.round(p.z), h: Math.round(p.y) }) : tr("admin.map.posXZ", { x: Math.round(p.x), z: Math.round(p.z) });
/** "{label} · level {level}" when there is a level, else the label. */
export const withLevel = (label: string, level?: number | string | null) => (level ? tr("admin.map.withLevel", { label, level }) : label);
const tip = (title: string, sub = "", extra = "") => `<b>${esc(title)}</b>${sub ? `<span>${sub}</span>` : ""}${extra}`;

/** A player's dot and name label. The health bar's width (--hp) is set through the CSSOM once Leaflet has built the
 *  icon: a style="..." in the icon's HTML is an inline style attribute, which a strict Content-Security-Policy refuses
 *  (Kilnwarden's style-src 'self'); element.style is not subject to it. */
class PlayerIcon extends L.DivIcon {
  private readonly hp: string | null;
  private readonly team: string | null;
  constructor(options: L.DivIconOptions, hp: string | null, team: string | null = null) {
    super(options);
    this.hp = hp;
    this.team = team;
  }
  override createIcon(oldIcon?: HTMLElement): HTMLElement {
    const div = super.createIcon(oldIcon);
    if (this.hp != null) div.querySelector("em")?.style.setProperty("--hp", this.hp);
    // the player's team colour (Kilnwarden's teams): the dot and its ring (map.css .ka-player[data-team])
    if (this.team != null) { div.style.setProperty("--tc", this.team); div.dataset.team = "1"; }
    return div;
  }
}

// ------------------------------------------------------------------ canvas icon markers
/** An icon and the URLs it is tried at, in order (the next on an error); `failed`: none answered. */
type Img = HTMLImageElement & { waiting: Set<L.Layer & { redraw: () => void; _map?: L.Map }>; urls: string[]; at: number; failed: boolean };
interface ImgMarkerOptions extends L.CircleMarkerOptions {
  img?: Img | null;
  /** the colour drawn where the icon does not load (the entry's dot; absent: a neutral pin) */
  fallback?: string | null;
  scale?: number;
  size?: () => MapSize;
  ring?: string | null;
  item?: boolean;
  /** a plain coloured dot instead of an icon */
  dot?: string | null;
  opacity?: number;
}
// Leaflet's private renderer fields
type Internal = { _radius: number; _point: L.Point; _renderer: { _ctx: CanvasRenderingContext2D | null; _drawing?: boolean }; _map: L.Map; options: ImgMarkerOptions; redraw: () => void; _empty: () => boolean };

/** A marker's look (icon, its ring, its drop shadow) drawn once per icon and size into a small canvas: each frame then
 *  copies it with one unscaled drawImage. Drawing every marker with a canvas shadow (a blur per marker per frame) was
 *  most of the time a zoom or a filter change took. Sizes come from markerRadius at 0.25 zoom steps, so the cache stays
 *  small; the oldest sprites go first past SPRITE_MAX. */
type Sprite = { canvas: HTMLCanvasElement; half: number; scale: number };
const SPRITES = new Map<string, Sprite>();
const SPRITE_MAX = 500;
const imgIds = new WeakMap<object, number>();
let nextImgId = 1;
function sprite(im: Img, s: number, ring: string | null, item: boolean): Sprite {
  let id = imgIds.get(im);
  if (!id) imgIds.set(im, (id = nextImgId++));
  // Leaflet's canvas is twice the size on any screen with more than one pixel per CSS pixel (its Browser.retina)
  const m = L.Browser.retina ? 2 : 1;
  const key = `${id}|${Math.round(s * 4)}|${ring ?? ""}|${item ? 1 : 0}|${m}`;
  const hit = SPRITES.get(key);
  if (hit) return hit;
  // room for the ring's stroke and the shadows: a canvas blur fades out by 1.5 × shadowBlur bitmap pixels (the ring's
  // glow 6, the icon's shadow 4 plus its 1 px offset), whatever the scale; less room is less to copy per marker
  const half = Math.ceil((item || ring ? s * 0.55 + 1.1 : s / 2) + Math.ceil((ring ? 9 : 7) / m) + 1);
  const c = document.createElement("canvas");
  c.width = c.height = half * 2 * m;
  const ctx = c.getContext("2d")!;
  ctx.scale(m, m);
  ctx.translate(half, half);
  // the same strokes, blur and offsets the markers were drawn with one by one (a shadow's blur and offset are in the
  // bitmap's pixels whatever the transform, as on Leaflet's own scaled canvas)
  if (item || ring) {
    ctx.beginPath();
    ctx.arc(0, 0, s * 0.55, 0, Math.PI * 2);
    ctx.fillStyle = "#0e0d0ccc";
    ctx.fill();
    ctx.lineWidth = ring ? 2.2 : 1.5;
    ctx.strokeStyle = ring || "#c9a24a";
    if (ring) { ctx.shadowColor = ring; ctx.shadowBlur = 6; }
    ctx.stroke();
    ctx.shadowBlur = 0;
  }
  ctx.shadowColor = "#000c";
  ctx.shadowBlur = 4;
  ctx.shadowOffsetY = 1;
  const k = item || ring ? 0.82 : 1;
  ctx.drawImage(im, -(s * k) / 2, -(s * k) / 2, s * k, s * k);
  const out = { canvas: c, half, scale: m };
  SPRITES.set(key, out);
  if (SPRITES.size > SPRITE_MAX) SPRITES.delete(SPRITES.keys().next().value!);
  return out;
}
const ImgMarker = L.CircleMarker.extend({
  options: { scale: 1, stroke: false, fill: false, ring: null, item: false, opacity: 1, dot: null },
  _project(this: Internal) {
    this._radius = markerRadius(this._map.getZoom(), this.options.scale ?? 1, this.options.size?.() ?? "m");
    (L.CircleMarker.prototype as unknown as { _project: () => void })._project.call(this);
  },
  _clickTolerance(this: Internal) {
    const base = (L.CircleMarker.prototype as unknown as { _clickTolerance: () => number })._clickTolerance.call(this);
    // Item/ore rings are drawn at 0.55 × diameter, beyond the icon's half-diameter. At a chosen icon size, include that
    // in both Leaflet's hit disk and redraw bounds (the ring's stroke is covered by the renderer's existing tolerance).
    // Medium, the default, keeps the shipped radius + tolerance exactly.
    const sized = (this.options.size?.() ?? "m") !== "m";
    return base + (sized && (this.options.item || this.options.ring) ? this._radius * 0.1 : 0);
  },
  _updatePath(this: Internal) {
    // as Leaflet's own circles (Canvas._updateCircle): draw only inside the renderer's redraw, and only what is in view.
    // Without this every marker drew itself again each time it was projected or added (zoom, a filter change) on top of
    // the redraw that follows, and markers outside the view were drawn too
    const r = this._renderer;
    if (!r._drawing || this._empty()) return;
    const o = this.options, p = this._point, ctx = r._ctx, s = this._radius * 2;
    if (!ctx) return;
    const im = o.img;
    if (!im || im.failed) {
      ctx.save();
      ctx.globalAlpha = o.opacity ?? 1;
      // no icon, or none of its URLs answered (no art, a name the art does not have): the entry's dot, else a neutral
      // pin; never nothing
      ctx.beginPath();
      ctx.arc(p.x, p.y, Math.max(4, s * 0.22), 0, Math.PI * 2);
      ctx.fillStyle = o.dot ?? o.fallback ?? NEUTRAL_PIN;
      ctx.fill();
      ctx.lineWidth = 1.2;
      ctx.strokeStyle = "#0b0b0b";
      ctx.stroke();
      ctx.restore();
      return;
    }
    if (!im.complete || !im.naturalWidth) {
      im.waiting.add(this as never);
      return;
    }
    const sp = sprite(im, s, o.ring ?? null, !!o.item);
    // on whole bitmap pixels: a 1:1 copy, no resampling
    const m = sp.scale, w = sp.canvas.width / m;
    ctx.globalAlpha = o.opacity ?? 1;
    ctx.drawImage(sp.canvas, Math.round((p.x - sp.half) * m) / m, Math.round((p.y - sp.half) * m) / m, w, w);
    ctx.globalAlpha = 1;
  },
}) as unknown as new (ll: L.LatLngExpression, o: ImgMarkerOptions) => L.CircleMarker & { options: ImgMarkerOptions; redraw: () => void };

/** Leaflet's canvas renderer, but a view change that keeps the canvas's size clears it instead of setting its width and
 *  height again. Leaflet sets them at every zoomend, moveend and viewreset (three times per zoom step), and each time
 *  the browser makes the whole bitmap anew: twice the map's size plus padding, four times that on a high-DPI screen. */
type CanvasInternal = {
  _map: L.Map & { _animatingZoom?: boolean }; _bounds: L.Bounds; _container: HTMLCanvasElement; _ctx: CanvasRenderingContext2D;
  fire: (type: string) => void;
};
const MarkerCanvas = L.Canvas.extend({
  _update(this: CanvasInternal) {
    if (this._map._animatingZoom && this._bounds) return;
    (L.Renderer.prototype as unknown as { _update: () => void })._update.call(this);
    const b = this._bounds, c = this._container, size = b.getSize(), m = L.Browser.retina ? 2 : 1, ctx = this._ctx;
    const min = b.min!;
    L.DomUtil.setPosition(c, min);
    if (c.width !== m * size.x || c.height !== m * size.y) {
      c.width = m * size.x;
      c.height = m * size.y;
      c.style.width = `${size.x}px`;
      c.style.height = `${size.y}px`;
    } else {
      ctx.setTransform(1, 0, 0, 1, 0, 0);
      ctx.clearRect(0, 0, c.width, c.height);
    }
    // as Leaflet: scaled on a high-DPI screen, then moved so paths keep their coordinates where the canvas moved
    ctx.setTransform(m, 0, 0, m, 0, 0);
    ctx.translate(-min.x, -min.y);
    this.fire("update");
  },
}) as unknown as new (o: L.RendererOptions) => L.Canvas;

interface PlayerMk {
  mk: L.Marker;
  from: AdminPos;
  to: AdminPos;
  cur: AdminPos;
  t0: number;
  key: string;
  p: AdminPlayer;
}

export class MapEngine {
  map: L.Map;
  /** where the map art is read (gpu/, tiles/, i/, game/): the host's own copy, or the hosted one (artSource.ts) */
  root: string;
  /** the host's own map art root: its local copies of the finder's data and of the markers live there even when the art
   *  is hosted */
  localRoot: string;
  /** the art is hosted (the host's mapArtRoot): fetched without cookies or referrer */
  remote: boolean;
  private tiles: L.TileLayer;
  cb: EngineCallbacks;
  game: GameMapLayer | null = null;
  D: MarkerData | null = null;
  F: FindData | null = null;
  /** where the finder's data came from and where its icons are looked for (loadFind) */
  findSrc: FindSource | null = null;
  /** the latest loadFind (an earlier one still on its way changes nothing) */
  private findGen = 0;
  /** the waypoints on the map, and whether a rebuild waits for their icon's failure (setWaypoints) */
  private waypointsShown: { name: string; pos: AdminPos }[] = [];
  private waypointWatch = false;
  dropsBy: Record<string, string[]> = {};
  private PTS: Uint16Array | null = null;
  private CH: { items: Record<string, number[]>; chests: [number, number, number, number, number][] } | null = null;
  private ORE: Record<string, [number, number, number, number, number][]> | null = null;
  private imgs = new Map<string, Img>();
  private icons: L.Canvas;
  private decor: L.SVG;
  private catLayers: Record<string, L.LayerGroup> = {};
  private pointMk: (L.CircleMarker & { options: ImgMarkerOptions })[] = [];
  /** the category layer each marker is in now (null: filtered out), so applyMarkers moves only what changed */
  private pointIn: (string | null)[] = [];
  private labelLayer: L.LayerGroup | null = null;
  /** the finder's markers: one group per finder (`finderKey`), kept while that finder is on, so a change of the chest
   *  level or another finder only adds or removes what changed instead of making thousands of markers again */
  private finderLayer: L.LayerGroup | null = null;
  private finderSets = new Map<string, { group: L.LayerGroup; chests: { mk: L.Layer; lv: number; on: boolean }[] }>();
  private live: L.LayerGroup;
  private enemyLayer: L.LayerGroup;
  private zoneLayer: L.LayerGroup;
  private altarLayer: L.LayerGroup;
  private altarMarks = new Map<number, L.Marker>();
  private draftLayer: L.LayerGroup;
  private draftCircle: L.Circle | null = null;
  private draftHandle: L.Marker | null = null;
  private draftAt: Spot | null = null;
  private draftDragging = false;
  private draftTint = DRAFT_COLOR;
  // a box draft: its rectangle, a handle per side and corner and one to move it, the box as last drawn, the handle being
  // dragged (the drag draws the box itself; a new size from the form glides the box there)
  private boxRect: L.Rectangle | null = null;
  private boxGrips = new Map<Grip, L.Marker>();
  private boxPlan: Plan | null = null;
  private boxDragging: Grip | null = null;
  private boxAnim = 0;
  private worldLayer: L.LayerGroup;
  private graveLayer: L.LayerGroup;
  private players = new Map<number, PlayerMk>();
  private raf = 0;
  private routeLine: L.Polyline | null = null;
  private routeEnd: L.CircleMarker | null = null;
  private flash: L.CircleMarker | null = null;
  private finderGen = 0;
  follow: number | null = null;
  route: Route | null = null;
  active = true;
  chestLv: [number, number] = [...DEFAULT_CHEST_LV];
  surfaceOnly = false;
  private readability: MapReadability = { ...DEFAULT_READABILITY };

  constructor(el: HTMLElement, root: string, cb: EngineCallbacks, opts: {
    look: Look; view: { x: number; z: number; zoom: number } | null; relief: boolean; readability?: MapReadability;
    /** the art at `root` is hosted (MapArtSource.remote); `localRoot`: the host's own map root (default `root`) */
    remote?: boolean; localRoot?: string;
  }) {
    this.root = root;
    this.localRoot = opts.localRoot ?? root;
    this.remote = !!opts.remote;
    this.cb = cb;
    const map = (this.map = L.map(el, {
      crs: L.CRS.Simple, minZoom: 1, maxZoom: 9, zoomSnap: 0.25, zoomDelta: 0.5, wheelPxPerZoomLevel: 90,
      zoomControl: false, attributionControl: false, preferCanvas: true, maxBoundsViscosity: 0.8,
      zoomAnimation: false, fadeAnimation: false, doubleClickZoom: true,
    }));
    const bounds = this.bounds();
    map.setMaxBounds(bounds.pad(0.15));
    // Leaflet asks only the tiles in view (and keepBuffer around it); hosted tiles go without a referrer and without
    // cookies (an anonymous CORS request: the API answers Access-Control-Allow-Origin: *)
    const tileOpts: L.TileLayerOptions & { referrerPolicy?: ReferrerPolicy } = { tileSize: 256, minNativeZoom: 0, maxNativeZoom: 3, noWrap: true, bounds, keepBuffer: 4 };
    if (this.remote) { tileOpts.referrerPolicy = "no-referrer"; tileOpts.crossOrigin = "anonymous"; }
    this.tiles = L.tileLayer(`${root}tiles/{z}/{x}_{y}.webp`, tileOpts).addTo(map);
    // the world's outline, so the plane reads as a map even without tiles
    L.rectangle(bounds, { color: "#4d413a", weight: 1, fill: false, interactive: false }).addTo(map);
    const probe = opts.relief && document.createElement("canvas").getContext("webgl2");
    if (probe) {
      cb.loading(tr("admin.map.loadingRelief"));
      this.game = new GameMapLayer({
        root, isolineSpacing: opts.look.spacing, playerFogLevel: opts.look.flame, showFog: opts.look.fog, animate: opts.look.animate,
        init: this.remote ? REMOTE_INIT : undefined,
        timeoutMs: this.remote ? ART_FILE_TIMEOUT_MS : undefined,
        onProgress: (a, b) => cb.loading(tr("admin.map.loadingReliefPct", { pct: Math.round((a / b) * 100) })),
        // hosted art: the relief covers the tiles, so they stop loading once it is drawn (each pan and zoom would ask
        // more); they come back if the relief is lost
        onReady: () => { cb.loading(""); el.dataset.relief = "ready"; if (this.remote) this.tiles.remove(); },
        onError: (m) => { cb.loading(""); el.dataset.relief = "error"; if (!map.hasLayer(this.tiles)) this.tiles.addTo(map); cb.error(tr("admin.map.reliefUnavailable", { reason: m })); },
      });
      this.game.addTo(map);
    }
    map.createPane("decor");
    map.getPane("decor")!.style.zIndex = "450";
    map.getPane("decor")!.style.pointerEvents = "none";
    map.createPane("live");
    map.getPane("live")!.style.zIndex = "650";
    this.decor = L.svg({ pane: "decor" });
    this.icons = new MarkerCanvas({ padding: 0.3, tolerance: 2 });
    this.altarLayer = L.layerGroup().addTo(map);
    this.zoneLayer = L.layerGroup().addTo(map);
    this.draftLayer = L.layerGroup().addTo(map);
    this.graveLayer = L.layerGroup().addTo(map);
    this.worldLayer = L.layerGroup().addTo(map);
    this.live = L.layerGroup().addTo(map);
    this.enemyLayer = L.layerGroup().addTo(map);
    if (opts.view) map.setView(this.toLL(opts.view.x, opts.view.z), opts.view.zoom);
    else map.fitBounds(bounds);
    map.on("moveend", () => { const c = this.fromLL(map.getCenter()); cb.view({ x: Math.round(c.x), z: Math.round(c.z), zoom: map.getZoom() }); });
    map.on("dragstart", () => { if (this.follow != null) cb.stopFollow(); cb.closeMenu(); });
    map.on("zoomstart movestart", () => cb.closeMenu());
    map.on("mousemove", (e: L.LeafletMouseEvent) => this.showCoords(this.fromLL(e.latlng)));
    map.on("mouseout", () => cb.coords(null));
    map.on("contextmenu", (e: L.LeafletMouseEvent) => this.spot(e));
    map.on("click", (e: L.LeafletMouseEvent) => this.spot(e));
    const onZoom = () => {
      const z = map.getZoom();
      el.dataset.ltier = String(z >= 5.08 ? 3 : z >= 4.28 ? 2 : z >= 3.28 ? 1 : 0);
      this.layoutLabels();
    };
    map.on("zoomend", onZoom);
    onZoom();
    map.on("layeradd", (e: L.LayerEvent) => { if (e.layer instanceof L.Marker) this.sizeMarker(e.layer); });
    this.setReadability(opts.readability ?? DEFAULT_READABILITY);
  }

  destroy() {
    this.active = false;
    cancelAnimationFrame(this.raf);
    this.game?.pause();
    this.map.remove();
  }

  bounds() {
    return L.latLngBounds(this.map.unproject([0, WORLD], NATIVE), this.map.unproject([WORLD, 0], NATIVE));
  }
  toLL(x: number, z: number) {
    return this.map.unproject([x, WORLD - z], NATIVE);
  }
  fromLL(ll: L.LatLng) {
    const p = this.map.project(ll, NATIVE);
    return { x: p.x, z: WORLD - p.y };
  }
  private stop(e: L.LeafletEvent) {
    L.DomEvent.stop(e as unknown as Event);
    const oe = (e as L.LeafletMouseEvent).originalEvent;
    if (oe) L.DomEvent.stop(oe);
  }
  private point(e: L.LeafletMouseEvent) {
    const cp = e.containerPoint ?? this.map.latLngToContainerPoint(e.latlng);
    return { x: cp.x, y: cp.y };
  }

  private coordReq = 0;
  private showCoords(p: { x: number; z: number }) {
    if (p.x < 0 || p.z < 0 || p.x > WORLD || p.z > WORLD) return this.cb.coords(null);
    this.cb.coords({ ...p, y: Height.quick(p.x, p.z) });
    const id = ++this.coordReq;
    if (Height.base) setTimeout(() => { if (id === this.coordReq) Height.exact(p.x, p.z); }, 250);
  }

  private spot(e: L.LeafletMouseEvent) {
    const p = this.fromLL(e.latlng);
    if (p.x < 0 || p.z < 0 || p.x > WORLD || p.z > WORLD) return this.cb.closeMenu();
    this.cb.menu({ kind: "spot", pos: { x: Math.round(p.x * 10) / 10, z: Math.round(p.z * 10) / 10, y: Height.quick(p.x, p.z) } }, this.point(e));
  }

  setLook(look: Look) {
    this.game?.setLook({ isolineSpacing: look.spacing, playerFogLevel: look.flame, showFog: look.fog, animate: look.animate });
  }
  /** Canvas bounds and DOM marker boxes change together; Leaflet still owns all pointer hit-testing. */
  setReadability(value: Readonly<MapReadability>) {
    this.readability = { ...value };
    const el = this.map.getContainer();
    el.style.setProperty("--map-text-scale", String(SIZE_SCALE[value.labelSize]));
    el.style.setProperty("--map-icon-scale", String(SIZE_SCALE[value.iconSize]));
    // No opt-in selectors at the defaults: the shipped labels keep their original font/size/shadow.
    if (value.labelSize === "m") delete el.dataset.labelSize; else el.dataset.labelSize = value.labelSize;
    if (value.iconSize === "m") delete el.dataset.iconSize; else el.dataset.iconSize = value.iconSize;
    if (value.font === "original") delete el.dataset.labelFont; else el.dataset.labelFont = value.font;
    this.map.eachLayer((l) => {
      if (l instanceof L.Marker) this.sizeMarker(l);
      else if (l instanceof L.CircleMarker) {
        if (l.options.className === "ka-enemy") l.setRadius(5 * SIZE_SCALE[value.iconSize]);
        else l.redraw();
      }
    });
    this.layoutLabels();
  }

  private sizeMarker(marker: L.Marker) {
    const icon = marker.options.icon, el = marker.getElement();
    if (!icon || !el || !/^(ka-player|ka-wp|ka-grave|ka-altar)(?: |$)/.test(icon.options.className ?? "")) return;
    const size = icon.options.iconSize, anchor = icon.options.iconAnchor;
    if (!size || !anchor) return;
    const s = L.point(size), a = L.point(anchor), k = SIZE_SCALE[this.readability.iconSize];
    el.style.width = `${s.x * k}px`;
    el.style.height = `${s.y * k}px`;
    el.style.marginLeft = `${-a.x * k}px`;
    el.style.marginTop = `${-a.y * k}px`;
  }

  pause() {
    this.active = false;
    this.game?.pause();
  }
  resume() {
    this.active = true;
    this.game?.resume();
    setTimeout(() => { this.map.invalidateSize(); this.game?.redraw(); }, 0);
    this.startAnim();
  }

  // ------------------------------------------------------------------ marker categories
  /** An icon tried at these URLs in order (one image per list); null for none. The markers waiting for it are drawn
   *  when it loads, or with their fallback when none of the URLs answers. Each URL is asked once: one that failed is
   *  left out of every later list on the page for a while (finder.ts deadIcon), so nothing is asked again per draw. */
  img(urls: readonly string[]): Img | null {
    if (!urls.length) return null;
    const key = urls.join("\n");
    let im = this.imgs.get(key);
    if (!im) {
      const me = (im = new Image() as Img);
      me.waiting = new Set();
      me.urls = liveIconUrls(urls);
      me.at = 0;
      me.failed = !me.urls.length;
      me.referrerPolicy = "no-referrer";
      const wake = () => { for (const l of me.waiting) if (l._map) l.redraw(); me.waiting.clear(); };
      // an asset API's icon is asked for with CORS (it answers Access-Control-Allow-Origin: *), so the canvas it is
      // drawn on stays readable
      const go = () => { const u = me.urls[me.at]!; me.crossOrigin = isRemoteUrl(u) ? "anonymous" : null; me.src = u; };
      me.onload = wake;
      me.onerror = () => { deadIcon(me.urls[me.at]!); if (++me.at < me.urls.length) go(); else { me.failed = true; wake(); } };
      if (!me.failed) go();
      this.imgs.set(key, me);
    }
    return im;
  }
  /** "Try again": the icons none of whose URLs answered are made anew at the next setFinders. */
  forgetFailedImgs(): void {
    for (const [k, im] of this.imgs) if (im.failed) this.imgs.delete(k);
    this.dropFinderSets();
  }
  /** The finder's markers are made again at the next setFinders (another source, or its icons tried again). */
  private dropFinderSets(): void {
    for (const s of this.finderSets.values()) s.group.remove();
    this.finderSets.clear();
  }
  /** A marker icon of the map art (`i/<name>`). */
  private artImg(name: string | null | undefined): Img | null {
    return this.img(iconUrls([`${this.root}i/`], name));
  }

  /** A JSON file of the map art (`base`: the art's root; the host's own root for its local copies). A hosted file that
   *  does not come within ART_JSON_TIMEOUT_MS (a connection that hangs) is none. */
  private async getJson<T>(path: string, base = this.root): Promise<T | null> {
    const hosted = base === this.root && this.remote;
    const r = await fetch(base + path, hosted ? hostedInit(ART_JSON_TIMEOUT_MS) : undefined).catch(() => null);
    if (!r || !r.ok || !(r.headers.get("content-type") ?? "").includes("json")) return null;
    if (!hosted) return (await r.json()) as T;
    return (await r.json().catch(() => null)) as T | null;
  }

  /** The markers: the game's own (`game/markers.json`, extracted by the launcher, or hosted with the art) when there,
   * else the host's local copy (`data/markers.json`). Texts in `lang` when the game set has it (see setLang). */
  async loadMarkers(lang?: string | null): Promise<MarkerData> {
    const D = (await this.getJson<MarkerData>("game/markers.json")) ?? (await this.getJson<MarkerData>("data/markers.json", this.localRoot));
    if (!D || !Array.isArray(D.points)) throw new Error(tr("admin.map.noMarkerData"));
    this.D = D;
    this.lang = D.lang;
    this.english = { cats: D.cats.map((c) => c.label), points: D.points.map((p) => p[4]), labels: D.labels.map((l) => l[0]) };
    for (const c of D.cats) this.catLayers[c.id] = L.layerGroup();
    this.pointIn = [];
    D.points.forEach((p, i) => {
      const [ci, x, z, y, , , , img] = p;
      const c = D.cats[ci];
      const mk = new ImgMarker(this.toLL(x, z), { renderer: this.icons, size: () => this.readability.iconSize, img: this.artImg(img || c.icon), item: !!img });
      // texts read at show time: setLang replaces them in place
      mk.bindTooltip(() => {
        const [, , , , n, d, lv] = D.points[i];
        return tip(n, `${esc(withLevel(D.cats[ci].label, lv))}${d ? ` · ${esc(d)}` : ""}`, `<em>${esc(posTxt({ x, z, y }))}</em>`);
      }, { direction: "top", offset: [0, -8], className: "ka-tip" });
      const open = (e: L.LeafletMouseEvent) => { this.stop(e); this.cb.menu({ kind: "marker", pos: { x, z, y }, name: D.points[i][4], sub: D.cats[ci].label, idx: i }, this.point(e)); };
      mk.on("click", open);
      mk.on("contextmenu", open);
      this.pointMk[i] = mk;
    });
    this.buildLabels();
    const want = pickLang(D, lang);
    if (want && want !== D.lang) await this.setLang(want);
    return D;
  }

  private english: MarkerTexts | null = null;
  /** The language the marker texts are in now. */
  lang: string | undefined;

  /** Switches the marker, category and place-name texts to another game language (game markers only). */
  async setLang(code: string): Promise<boolean> {
    const D = this.D, en = this.english;
    if (!D || !en || D.source !== "game") return false;
    const t = code === D.lang ? en : await this.getJson<MarkerTexts>(`game/lang/${encodeURIComponent(code)}.json`);
    if (!t || t.points.length !== D.points.length || t.cats.length !== D.cats.length || t.labels.length !== D.labels.length) return false;
    D.cats.forEach((c, i) => { c.label = t.cats[i] || en.cats[i]; });
    D.points.forEach((p, i) => { p[4] = t.points[i] || en.points[i]; });
    D.labels.forEach((l, i) => { l[0] = t.labels[i] || en.labels[i]; });
    this.lang = code;
    const shown = !!this.labelLayer && this.map.hasLayer(this.labelLayer);
    this.labelLayer?.remove();
    this.buildLabels();
    if (shown) this.labelLayer?.addTo(this.map);
    return true;
  }

  private buildLabels() {
    const D = this.D;
    if (!D) return;
    this.labelLayer = L.layerGroup();
    for (const [n, x, z, t] of D.labels)
      L.marker(this.toLL(x, z), { interactive: false, keyboard: false, icon: L.divIcon({ className: `ka-place t${t || 1}`, html: `<span>${esc(n)}</span>`, iconSize: undefined }) }).addTo(this.labelLayer);
  }

  applyMarkers(vis: Record<string, boolean>, names: boolean, found: number[], hideFound: boolean, chestLv: [number, number]) {
    const D = this.D;
    if (!D) return;
    this.chestLv = normalizeChestLv(chestLv);
    const f = new Set(found);
    // only the markers whose place changed move (a slider step moves the few at its edge, not all of them)
    this.pointMk.forEach((mk, i) => {
      const p = D.points[i];
      const isF = f.has(i);
      const opacity = isF ? 0.35 : 1;
      const want = (hideFound && isF) || this.lvOut(p[6]) ? null : D.cats[p[0]].id;
      const had = this.pointIn[i] ?? null;
      if (want !== had) {
        if (had) this.catLayers[had].removeLayer(mk);
        mk.options.opacity = opacity;
        if (want) this.catLayers[want].addLayer(mk);
        this.pointIn[i] = want;
      } else if (mk.options.opacity !== opacity) {
        mk.options.opacity = opacity;
        if (want && this.map.hasLayer(mk)) mk.redraw();
      }
    });
    for (const c of D.cats) {
      const g = this.catLayers[c.id];
      if (vis[c.id]) g.addTo(this.map);
      else g.remove();
    }
    if (names) this.labelLayer?.addTo(this.map);
    else this.labelLayer?.remove();
  }
  private lvOut(lv: number) {
    return levelOutside(lv, this.chestLv[0], this.chestLv[1]);
  }

  // ------------------------------------------------------------------ finder ("Find & filter")
  /** The finder's data: the map art's `data/find.json`, else the host's (AdminHost.mapFinderRoot, its icons at
   *  mapFinderIconsRoot: Kiln's asset API). Works without the map art (a plain background). */
  /** Called again (the host's roots arrived later, "Try again"): the latest call wins; an earlier one still on its way
   *  rejects and changes nothing. */
  async loadFind(host: { data?: string | null; icons?: string | null } = {}): Promise<FindData> {
    const mine = ++this.findGen;
    // the finder's local copy is the host's own (map/data/), never the hosted art's (which has none)
    const { F, src } = await loadFindData(this.localRoot, host);
    if (mine !== this.findGen) throw new Error("superseded");
    // another source (the art's copy, another build of the API): its pts.bin, chests.json and ore.json are read anew
    if (this.findSrc?.data !== src.data) { this.PTS = null; this.CH = null; this.ORE = null; }
    // markers made from the last source (its icons, its data) are made again from this one
    if (this.findSrc?.data !== src.data || this.findSrc?.icons.join("\n") !== src.icons.join("\n")) this.dropFinderSets();
    this.F = F;
    this.findSrc = src;
    this.dropsBy = {};
    for (const [item, d] of Object.entries(F.drops)) for (const s of d.by) (this.dropsBy[s] ??= []).push(item);
    return F;
  }

  private async needFinderData(finders: Finder[]) {
    const src = this.findSrc;
    if (!src) return;
    const get = async (p: string) => {
      const r = await fetch(src.data + p, src.remote ? REMOTE_INIT : undefined);
      if (!r.ok) throw new Error(`${p}: ${r.status}`);
      return r;
    };
    // what a source read is kept only while it is still the source
    const same = () => this.findSrc === src;
    const kinds = new Set(finders.map((f) => f.kind));
    if ((kinds.has("spawns") || kinds.has("gather")) && !this.PTS) { const pts = new Uint16Array(await (await get("pts.bin")).arrayBuffer()); if (same()) this.PTS = pts; }
    if (kinds.has("chests") && !this.CH) {
      const ch = (await (await get("chests.json")).json()) as NonNullable<MapEngine["CH"]>;
      for (const k of Object.keys(ch.items)) { const a = ch.items[k]; for (let i = 1; i < a.length; i++) a[i] += a[i - 1]; }
      if (same()) this.CH = ch;
    }
    if (kinds.has("ore") && !this.ORE) { const ore = (await (await get("ore.json")).json()) as NonNullable<MapEngine["ORE"]>; if (same()) this.ORE = ore; }
  }

  async setFinders(finders: Finder[], surfaceOnly: boolean, chestLv?: readonly [number, number]) {
    const gen = ++this.finderGen;
    this.surfaceOnly = surfaceOnly;
    if (chestLv) this.chestLv = normalizeChestLv(chestLv);
    const F = this.F;
    if (!F) return;
    try {
      await this.needFinderData(finders);
    } catch (e) {
      this.cb.error(tr("admin.map.finderData", { message: (e as Error).message }));
      return;
    }
    if (gen !== this.finderGen) return;
    const parent = (this.finderLayer ??= L.layerGroup().addTo(this.map));
    const wanted = new Set<string>();
    for (const f of finders) {
      if (!F[f.kind]?.[f.slug]) continue;
      // ore depends on "surface only", chests on the chest level (applied below, without making the markers again)
      const key = `${f.kind}:${f.slug}${f.kind === "ore" ? `:${surfaceOnly ? 1 : 0}` : ""}`;
      wanted.add(key);
      let set = this.finderSets.get(key);
      if (!set) {
        const built = this.buildFinder(F, f, surfaceOnly);
        if (!built) continue;
        this.finderSets.set(key, (set = built));
      }
      for (const c of set.chests) {
        const on = !this.lvOut(c.lv);
        if (on === c.on) continue;
        c.on = on;
        if (on) set.group.addLayer(c.mk);
        else set.group.removeLayer(c.mk);
      }
      if (!parent.hasLayer(set.group)) parent.addLayer(set.group);
    }
    for (const [key, set] of this.finderSets) {
      if (wanted.has(key)) continue;
      parent.removeLayer(set.group);
      this.finderSets.delete(key);
    }
  }

  /** One finder's markers (a creature's spawns, a plant's spots, ore, the chests holding an item). Chest markers are made
   *  for every chest with their level, and shown by setFinders' chest level. */
  private buildFinder(F: FindData, f: Finder, surfaceOnly: boolean): { group: L.LayerGroup; chests: { mk: L.Layer; lv: number; on: boolean }[] } | null {
    const e = F[f.kind]?.[f.slug];
    if (!e) return null;
    const g = L.layerGroup();
    const chests: { mk: L.Layer; lv: number; on: boolean }[] = [];
    const img = this.img(finderIconUrls(this.findSrc, e.img));
    const color = e.color || KIND_COLOR[f.kind];
    const add = (x: number, z: number, opts: ImgMarkerOptions & { sub?: string }, t: string | (() => string)) => {
      const mk = new ImgMarker(this.toLL(x, z), { renderer: this.icons, size: () => this.readability.iconSize, img, dot: img ? null : color, fallback: color, ...opts });
      mk.bindTooltip(t, { direction: "top", offset: [0, -8], className: "ka-tip" });
      const open = (ev: L.LeafletMouseEvent) => { this.stop(ev); this.cb.menu({ kind: "marker", pos: { x, z, y: null }, name: e.n, sub: opts.sub ?? "" }, this.point(ev)); };
      mk.on("click", open);
      mk.on("contextmenu", open);
      g.addLayer(mk);
    };
    if ((f.kind === "spawns" || f.kind === "gather") && this.PTS && e.o) {
      const [o, n] = e.o;
      const drops = f.kind === "spawns" ? this.dropsBy[f.slug] ?? [] : [];
      const sub = f.kind === "spawns" ? (e.boss ? tr("admin.map.boss") : tr("admin.map.creatureSpawn")) : e.g ?? "";
      const t = () => tip(e.n, esc(sub), drops.length ? `<em>${esc(tr("admin.map.drops", { list: `${drops.slice(0, 8).join(", ")}${drops.length > 8 ? "…" : ""}` }))}</em>` : "");
      for (let i = o; i < o + n; i++) add(this.PTS[2 * i] / 6, this.PTS[2 * i + 1] / 6, { item: f.kind === "gather", scale: e.boss ? 1.2 : 0.9, sub }, t);
    } else if (f.kind === "chests" && this.CH) {
      // the chest's item in its tooltip: only once its icon has loaded (no broken picture)
      const item = img;
      // one pin per chest type (a common item is in thousands of chests: its URLs are not made per chest)
      const pins = new Map<number, Img | null>();
      const pin = (type: number) => {
        if (!pins.has(type)) pins.set(type, this.img(chestIconUrls(this.root, this.findSrc, type)));
        return pins.get(type)!;
      };
      for (const ci of this.CH.items[f.slug] ?? []) {
        const [x, z, y, type, lv] = this.CH.chests[ci];
        const mk = new ImgMarker(this.toLL(x, z), { renderer: this.icons, size: () => this.readability.iconSize, img: pin(type), fallback: CHEST_COLOR[type] ?? KIND_COLOR.chests, scale: 0.9 });
        mk.bindTooltip(() => `${item && !item.failed && item.complete && item.naturalWidth ? `<img class="ka-tipimg" src="${esc(item.currentSrc || item.src)}" alt="">` : ""}${tip(e.n, esc(withLevel(chestName(type), lv)), `<em>${esc(posTxt({ x, z, y }))}</em>`)}`, { direction: "top", offset: [0, -8], className: "ka-tip" });
        const open = (ev: L.LeafletMouseEvent) => { this.stop(ev); this.cb.menu({ kind: "marker", pos: { x, z, y }, name: tr("admin.map.chestOf", { chest: chestName(type), item: e.n }), sub: "" }, this.point(ev)); };
        mk.on("click", open);
        mk.on("contextmenu", open);
        chests.push({ mk, lv, on: false });
      }
    } else if (f.kind === "ore" && this.ORE) {
      for (const [x, z, vol, surf, depth] of this.ORE[f.slug] ?? []) {
        if (surfaceOnly && !surf) continue;
        const scale = (16 + 10 * Math.min(1, Math.log10(Math.max(1, vol)) / 4)) / 24;
        add(x, z, { scale, opacity: surf ? 1 : 0.45, ring: f.slug.startsWith("archaic-essence") ? "#ff5ad8" : null, sub: tr("admin.map.ore") },
          () => {
            const volume = vol.toLocaleString(formatLocale() ?? "en-US");
            return tip(e.n, esc(depth > 0
              ? surf ? tr("admin.map.oreDepth", { vol: volume, depth }) : tr("admin.map.oreBuriedDepth", { vol: volume, depth })
              : surf ? tr("admin.map.oreVolume", { vol: volume }) : tr("admin.map.oreBuried", { vol: volume })));
          });
      }
    }
    return { group: g, chests };
  }

  flyTo(x: number, z: number, zoom: number) {
    if (this.follow != null) this.cb.stopFollow();
    this.map.setView(this.toLL(x, z), Math.max(this.map.getZoom(), zoom), { animate: false });
    this.flash?.remove();
    this.flash = L.circleMarker(this.toLL(x, z), { radius: 26, color: "#f9c74f", weight: 3, fill: false, className: "ka-flash", interactive: false, pane: "decor", renderer: this.decor }).addTo(this.map);
    setTimeout(() => { this.flash?.remove(); this.flash = null; }, 4000);
  }
  fit() {
    this.map.fitBounds(this.bounds());
  }
  /** Shows a box of the world whole (a base), with some room around it. */
  fitBox(box: MapBox) {
    if (this.follow != null) this.cb.stopFollow();
    this.map.fitBounds(L.latLngBounds(this.toLL(box.min.x, box.min.z), this.toLL(box.max.x, box.max.z)), { padding: [84, 84], maxZoom: 7, animate: false });
  }
  /** A Flame Altar's pin flashes for a few seconds (the Bases page's "Show on the map"). */
  flashAltar(entity: number) {
    const el = this.altarMarks.get(entity)?.getElement();
    if (!el) return;
    el.classList.remove("flash");
    void el.offsetWidth;  // the animation starts again when the pin is asked for twice
    el.classList.add("flash");
    setTimeout(() => el.classList.remove("flash"), 4000);
  }

  // ------------------------------------------------------------------ live overlays
  private playerIcon(p: AdminPlayer) {
    const hp = p.healthMax ? Math.max(0, Math.min(1, (p.health ?? 0) / p.healthMax)) : null;
    return new PlayerIcon({
      className: "ka-player", iconSize: [16, 16], iconAnchor: [8, 8],
      html: `<i></i><span>${esc(p.name || tr("admin.common.playerEntity", { entity: p.entity }))}${hp != null ? "<em></em>" : ""}</span>`,
    }, hp == null ? null : `${Math.round(hp * 100)}%`, teamColor(p.team?.color));
  }

  setPlayers(list: AdminPlayer[]) {
    const players = list.filter((p) => p.pos && Number.isFinite(p.pos.x));
    const seen = new Set<number>();
    const now = performance.now();
    for (const p of players) {
      seen.add(p.entity);
      let r = this.players.get(p.entity);
      if (!r) {
        const mk = L.marker(this.toLL(p.pos!.x, p.pos!.z), { pane: "live", zIndexOffset: 9000, icon: this.playerIcon(p), keyboard: false })
          .bindTooltip(() => { const q = this.players.get(p.entity)?.p ?? p; return tip(q.name || tr("admin.common.playerEntity", { entity: q.entity }), esc(posTxt(q.pos!)), q.healthMax ? `<em>${esc(tr("admin.map.healthTip", { health: Math.round(q.health ?? 0), max: Math.round(q.healthMax) }))}</em>` : ""); }, { direction: "top", offset: [0, -10], className: "ka-tip" })
          .addTo(this.live);
        const open = (e: L.LeafletMouseEvent) => { this.stop(e); this.cb.menu({ kind: "player", entity: p.entity }, this.point(e)); };
        mk.on("click", open);
        mk.on("contextmenu", open);
        r = { mk, from: { ...p.pos! }, to: { ...p.pos! }, cur: { ...p.pos! }, t0: now, key: "", p };
        this.players.set(p.entity, r);
      }
      r.p = p;
      const key = `${p.name}|${p.healthMax ? Math.round(((p.health ?? 0) / p.healthMax) * 20) : ""}|${teamColor(p.team?.color) ?? ""}`;
      if (key !== r.key) { r.key = key; r.mk.setIcon(this.playerIcon(p)); this.sizeMarker(r.mk); }
      if (p.pos!.x !== r.to.x || p.pos!.z !== r.to.z) { r.from = { ...r.cur }; r.to = { ...p.pos! }; r.t0 = now; }
    }
    for (const [e, r] of this.players) if (!seen.has(e)) { r.mk.remove(); this.players.delete(e); }
    this.startAnim();
    this.drawRoute();
    this.layoutLabels();
  }

  playerPos(entity: number): AdminPos | null {
    return this.players.get(entity)?.cur ?? null;
  }

  /** glide the player dots between the ~1 s state pushes */
  private startAnim() {
    if (this.raf || !this.active) return;
    const step = () => {
      this.raf = 0;
      if (!this.active) return;
      const now = performance.now();
      let moving = false;
      for (const [e, r] of this.players) {
        const k = Math.min(1, (now - r.t0) / 950);
        r.cur = { x: r.from.x + (r.to.x - r.from.x) * k, y: r.to.y, z: r.from.z + (r.to.z - r.from.z) * k };
        r.mk.setLatLng(this.toLL(r.cur.x, r.cur.z));
        if (k < 1) moving = true;
        if (this.follow === e) this.map.panTo(this.toLL(r.cur.x, r.cur.z), { animate: false, noMoveStart: true });
      }
      if (this.route) this.drawRoute();
      this.layoutLabels();
      if (moving) this.raf = requestAnimationFrame(step);
    };
    this.raf = requestAnimationFrame(step);
  }

  /** players standing together: stack their name labels */
  private layoutLabels() {
    // The original stacking remains pixel-identical at the defaults. With larger or different lettering, use the
    // actual label boxes (including health bars), rather than a fixed 90 × 16 px guess.
    if (this.readability.labelSize !== "m" || this.readability.font !== "original" || this.readability.iconSize !== "m") {
      const boxes: DOMRect[] = [];
      for (const r of this.players.values()) {
        const el = r.mk.getElement(), label = el?.querySelector("span");
        if (!el || !label) continue;
        el.style.setProperty("--label-stack", "0px");
        let rect = label.getBoundingClientRect(), offset = 0;
        for (const previous of boxes.sort((a, b) => a.top - b.top)) {
          if (rect.left < previous.right + 4 && rect.right > previous.left - 4 && rect.top < previous.bottom + 2 && rect.bottom > previous.top - 2) {
            offset += previous.bottom + 2 - rect.top;
            el.style.setProperty("--label-stack", `${offset}px`);
            rect = label.getBoundingClientRect();
          }
        }
        boxes.push(rect);
      }
      return;
    }
    const pts: L.Point[] = [];
    for (const r of this.players.values()) {
      const el = r.mk.getElement();
      if (!el) continue;
      const pt = this.map.latLngToContainerPoint(r.mk.getLatLng());
      const row = pts.filter((q) => Math.abs(q.x - pt.x) < 90 && Math.abs(q.y - pt.y) < 16).length;
      pts.push(pt);
      el.style.setProperty("--row", String(row));
    }
  }

  /** The admin's waypoints (the launcher's history of the server). The map art's waypoint icon, else (no art: a
   *  rented server's Kilnwarden) a gold dot: never a broken picture; drawn again once when the icon fails. */
  setWaypoints(waypoints: { name: string; pos: AdminPos }[]) {
    this.waypointsShown = waypoints;
    this.worldLayer.clearLayers();
    const wp = this.artImg("g-mapmarker_waypoint.webp");
    if (wp && !wp.failed && !wp.complete && !this.waypointWatch) {
      this.waypointWatch = true;
      wp.addEventListener("error", () => { if (wp.failed) this.setWaypoints(this.waypointsShown); });
    }
    const pic = wp && !wp.failed ? `<img src="${esc(wp.urls[0])}" alt="">` : '<i class="ka-wp-dot"></i>';
    for (const w of waypoints) {
      const mk = L.marker(this.toLL(w.pos.x, w.pos.z), {
        pane: "live", zIndexOffset: 8000, keyboard: false,
        icon: L.divIcon({ className: "ka-wp", iconSize: [26, 26], iconAnchor: [13, 24], html: `${pic}<span>${esc(w.name)}</span>` }),
      }).bindTooltip(() => tip(w.name, esc(tr("admin.map.waypoint")), `<em>${esc(posTxt(w.pos))}</em>`), { direction: "top", offset: [0, -24], className: "ka-tip" }).addTo(this.worldLayer);
      const open = (e: L.LeafletMouseEvent) => { this.stop(e); this.cb.menu({ kind: "waypoint", name: w.name, pos: w.pos }, this.point(e)); };
      mk.on("click", open);
      mk.on("contextmenu", open);
    }
  }

  /** The Graves layer: a grave where a player died (the page passes none while the layer is off, or after a clear). */
  setGraves(graves: { key: string; name: string | null; pos: AdminPos; at: number }[]) {
    this.graveLayer.clearLayers();
    for (const g of graves) {
      const mk = L.marker(this.toLL(g.pos.x, g.pos.z), {
        pane: "live", zIndexOffset: 7000, keyboard: false,
        icon: L.divIcon({ className: "ka-grave", iconSize: [22, 22], iconAnchor: [11, 11], html: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M7 21V9a5 5 0 0 1 10 0v12z" /><path d="M12 9v6M9.5 11.5h5" /></svg>' }),
      }).bindTooltip(() => tip(g.name != null ? tr("admin.map.graveOf", { name: g.name }) : tr("admin.map.graveSomeone"), "", `<em>${esc(posTxt(g.pos))}</em>`), { direction: "top", offset: [0, -10], className: "ka-tip" }).addTo(this.graveLayer);
      const open = (e: L.LeafletMouseEvent) => { this.stop(e); this.cb.menu({ kind: "grave", ...g }, this.point(e)); };
      mk.on("click", open);
      mk.on("contextmenu", open);
    }
  }

  /** Kiln protection zones: dashed circles with their name, under the live markers; click one to edit. With a `look`
   *  (Kilnwarden) a zone is drawn in its kind's colour, its kind's mark before its name. */
  setZones(zones: ZoneShape[]) {
    this.zoneLayer.clearLayers();
    for (const z of zones) {
      if (!z.pos) continue;
      const tint = z.look ? ZONE_COLOR[z.look] : null;
      const style: L.PathOptions = { color: z.active === false ? "#94857a" : tint ?? "#ff8540", weight: 2, dashArray: "6 4", fillColor: tint ?? "#ff6a1a", fillOpacity: 0.08, pane: "decor", renderer: this.decor, interactive: false };
      // a box zone (its own, or a base's) as its box; a sphere as its circle
      const c = z.box
        ? L.rectangle(L.latLngBounds(this.toLL(z.box.min.x, z.box.min.z), this.toLL(z.box.max.x, z.box.max.z)), style)
        : L.circle(this.toLL(z.pos.x, z.pos.z), { ...style, radius: z.radius / 2 ** NATIVE });
      c.addTo(this.zoneLayer);
      const label = L.marker(this.toLL(z.pos.x, z.pos.z), {
        pane: "live", keyboard: false,
        icon: L.divIcon(z.look
          ? { className: `ka-zone ka-zone-${z.look}${z.active === false ? " off" : ""}`, iconSize: [0, 0], html: `<span>${ZONE_MARK[z.look]}${esc(z.name)}</span>` }
          : { className: "ka-zone", iconSize: [0, 0], html: `<span>⛉ ${esc(z.name)}</span>` }),
      }).addTo(this.zoneLayer);
      const open = (e: L.LeafletMouseEvent) => { this.stop(e); this.cb.menu({ kind: "zone", name: z.name }, this.point(e)); };
      label.on("click", open);
      label.on("contextmenu", open);
    }
  }

  /** A zone being made or resized (the map's zone form): its circle, and a handle on its west edge (clear of the menu,
   *  which opens right of the spot) that sizes it when dragged: cb.draftRadius gets each new radius. The circle and handle
   *  stay while only the radius changes, so a drag in progress is never rebuilt under the pointer. */
  setDraft(draft: ZoneDraftShape | null) {
    const box = draft?.shape === "box" && draft.size ? draft.size : null;
    // nothing to draw, or the other shape drawn: start again
    if (!draft || (box ? this.draftCircle : this.boxRect)) {
      cancelAnimationFrame(this.boxAnim);
      this.draftLayer.clearLayers();
      this.draftCircle = this.draftHandle = this.draftAt = null;
      this.draftDragging = false;
      this.boxRect = this.boxPlan = this.boxDragging = null;
      this.boxGrips.clear();
      this.draftTint = DRAFT_COLOR;
    }
    if (!draft) return;
    if (box) return this.setBoxDraft({ cx: draft.pos.x, cz: draft.pos.z, sx: box.x, sz: box.z }, draft.look ?? null);
    const at = { x: draft.pos.x, z: draft.pos.z };
    const edge = (r: number) => this.toLL(at.x - r, at.z);
    // the kind picked for the zone (Kilnwarden's presets) colours its circle and handle; none: the draft's own yellow
    const tint = draft.look ? ZONE_COLOR[draft.look] : DRAFT_COLOR;
    if (this.draftCircle && this.draftHandle && this.draftAt && this.draftAt.x === at.x && this.draftAt.z === at.z) {
      this.draftCircle.setRadius(draft.radius / 2 ** NATIVE);
      if (!this.draftDragging) this.draftHandle.setLatLng(edge(draft.radius));
      if (tint !== this.draftTint) {
        this.draftTint = tint;
        this.draftCircle.setStyle({ color: tint, fillColor: tint });
        this.tintHandle(this.draftHandle, draft.look ?? null);
      }
      return;
    }
    this.draftLayer.clearLayers();
    this.draftAt = at;
    this.draftTint = tint;
    const circle = (this.draftCircle = L.circle(this.toLL(at.x, at.z), { radius: draft.radius / 2 ** NATIVE, color: tint, weight: 2, dashArray: "2 4", fillColor: tint, fillOpacity: 0.1, pane: "decor", renderer: this.decor, interactive: false }).addTo(this.draftLayer));
    const handle = (this.draftHandle = L.marker(edge(draft.radius), {
      pane: "live", zIndexOffset: 9500, keyboard: false, draggable: true, autoPan: false, bubblingMouseEvents: false,
      icon: L.divIcon({ className: "ka-zone-handle", iconSize: [16, 16], iconAnchor: [8, 8] }),
    }).bindTooltip(() => esc(tr("admin.map.dragRadius")), { direction: "left", offset: [-10, 0], className: "ka-tip" }).addTo(this.draftLayer));
    this.tintHandle(handle, draft.look ?? null);
    handle.on("dragstart", () => { this.draftDragging = true; });
    handle.on("drag", () => {
      const r = draggedRadius(at, this.fromLL(handle.getLatLng()));
      circle.setRadius(r / 2 ** NATIVE);
      this.cb.draftRadius?.(r);
    });
    handle.on("dragend", () => { this.draftDragging = false; handle.setLatLng(edge(circle.getRadius() * 2 ** NATIVE)); });
    handle.on("click contextmenu", (e) => this.stop(e));
  }

  /** A box being made or resized: its rectangle, a handle on each side (that side moves, the opposite one stays), on
   *  each corner (Shift keeps the box square) and in the middle (moves it); Alt leaves the 1 m steps. cb.draftBox gets
   *  each new box while a handle is dragged. A box from the form (a chip, a preset) glides there. */
  private setBoxDraft(plan: Plan, look: ZoneLook | null) {
    const tint = look ? ZONE_COLOR[look] : DRAFT_COLOR;
    if (this.boxRect && this.boxPlan) {
      if (tint !== this.draftTint) {
        this.draftTint = tint;
        this.boxRect.setStyle({ color: tint, fillColor: tint });
        for (const m of this.boxGrips.values()) this.tintHandle(m, look);
      }
      const p = this.boxPlan;
      if (this.boxDragging || (p.cx === plan.cx && p.cz === plan.cz && p.sx === plan.sx && p.sz === plan.sz)) return;
      this.glideBox(p, plan);
      return;
    }
    this.draftTint = tint;
    this.boxPlan = plan;
    const bounds = (p: Plan) => { const b = planBox(p); return L.latLngBounds(this.toLL(b.min.x, b.min.z), this.toLL(b.max.x, b.max.z)); };
    this.boxRect = L.rectangle(bounds(plan), { color: tint, weight: 2, dashArray: "2 4", fillColor: tint, fillOpacity: 0.1, pane: "decor", renderer: this.decor, interactive: false }).addTo(this.draftLayer);
    for (const g of BOX_GRIPS) {
      const side = g.length === 1;
      const m = L.marker(this.toLL(gripAt(plan, g).x, gripAt(plan, g).z), {
        pane: "live", zIndexOffset: g === "move" ? 9400 : 9500, keyboard: false, draggable: true, autoPan: false, bubblingMouseEvents: false,
        icon: L.divIcon({ className: `ka-zone-handle ka-box-grip ka-grip-${g}${side ? " side" : g === "move" ? " move" : " corner"}`, iconSize: g === "move" ? [20, 20] : [14, 14], iconAnchor: g === "move" ? [10, 10] : [7, 7] }),
      }).bindTooltip(() => esc(tr(`admin.zones.shape.grip.${g}`)), { direction: g.includes("w") ? "left" : g.includes("e") ? "right" : g === "n" ? "top" : "bottom", offset: [0, 0], className: "ka-tip" }).addTo(this.draftLayer);
      this.tintHandle(m, look);
      // a drag moves the side (corner, box) by as much as the pointer moved: a handle held clear of a small box's edge
      // (placeBox) moves that edge from where it is, never jumps it to the pointer
      let start: Plan = plan, from = { x: 0, z: 0 }, grab = { x: 0, z: 0 };
      m.on("dragstart", () => {
        cancelAnimationFrame(this.boxAnim);
        this.boxDragging = g;
        start = this.boxPlan!;
        from = gripAt(start, g);
        grab = this.fromLL(m.getLatLng());
      });
      m.on("drag", (e) => {
        const oe = (e as L.LeafletEvent & { originalEvent?: MouseEvent }).originalEvent;
        const now = this.fromLL(m.getLatLng());
        const next = dragGrip(start, g, { x: from.x + now.x - grab.x, z: from.z + now.z - grab.z }, { square: !!oe?.shiftKey, free: !!oe?.altKey, from });
        const p = this.boxPlan!;
        if (p.cx === next.cx && p.cz === next.cz && p.sx === next.sx && p.sz === next.sz) return;
        this.placeBox(next, g);
        this.cb.draftBox?.(next);
      });
      m.on("dragend", () => { this.boxDragging = null; this.placeBox(this.boxPlan!); });
      m.on("click contextmenu", (e) => this.stop(e));
      this.boxGrips.set(g, m);
    }
    this.placeBox(plan);
  }

  /** Draws the box draft at `p`: its rectangle and every handle but the one being dragged. A box only a few pixels wide
   *  on the map (zoomed out; the map's menu closes when it zooms) keeps its side handles at least 18 px from its centre
   *  and hides its corners, so every handle stays apart and can be taken. */
  private placeBox(p: Plan, dragged?: Grip) {
    this.boxPlan = p;
    const b = planBox(p);
    this.boxRect?.setBounds(L.latLngBounds(this.toLL(b.min.x, b.min.z), this.toLL(b.max.x, b.max.z)));
    const c = this.map.latLngToLayerPoint(this.toLL(p.cx, p.cz));
    const lo = this.map.latLngToLayerPoint(this.toLL(b.min.x, b.min.z)), hi = this.map.latLngToLayerPoint(this.toLL(b.max.x, b.max.z));
    const tiny = Math.abs(hi.x - lo.x) < 44 || Math.abs(hi.y - lo.y) < 44;
    const MIN = 18;
    for (const [g, m] of this.boxGrips) {
      const el = m.getElement();
      if (el) el.classList.toggle("tiny", tiny && g.length === 2);
      if (g === dragged) continue;
      const at = gripAt(p, g);
      const pt = this.map.latLngToLayerPoint(this.toLL(at.x, at.z));
      if (g === "e") pt.x = Math.max(pt.x, c.x + MIN);
      else if (g === "w") pt.x = Math.min(pt.x, c.x - MIN);
      else if (g === "n") pt.y = Math.min(pt.y, c.y - MIN);
      else if (g === "s") pt.y = Math.max(pt.y, c.y + MIN);
      m.setLatLng(this.map.layerPointToLatLng(pt));
    }
  }

  /** The box draft glides from one box to another (180 ms; at once with reduced motion). */
  private glideBox(from: Plan, to: Plan) {
    cancelAnimationFrame(this.boxAnim);
    if (typeof window === "undefined" || window.matchMedia?.("(prefers-reduced-motion: reduce)").matches) return this.placeBox(to);
    const t0 = performance.now(), dur = 180;
    const lerp = (a: number, b: number, k: number) => a + (b - a) * k;
    const frame = (now: number) => {
      const k = Math.min(1, (now - t0) / dur), e = 1 - (1 - k) ** 3;
      if (k >= 1) return this.placeBox(to);
      this.placeBox({ cx: lerp(from.cx, to.cx, e), cz: lerp(from.cz, to.cz, e), sx: lerp(from.sx, to.sx, e), sz: lerp(from.sz, to.sz, e) });
      this.boxAnim = requestAnimationFrame(frame);
    };
    this.boxAnim = requestAnimationFrame(frame);
  }

  /** The radius handle in its zone kind's colour (map.css reads --zc and data-look). */
  private tintHandle(handle: L.Marker, look: ZoneLook | null) {
    const el = handle.getElement();
    if (!el) return;
    if (look) { el.dataset.look = look; el.style.setProperty("--zc", ZONE_COLOR[look]); }
    else { delete el.dataset.look; el.style.removeProperty("--zc"); }
  }

  /** Flame Altars (altars_list): each altar's build zone as a box under the zones, and the altar as a flame with its
   *  name; abandoned ones in grey. Hover for its level and zone, click for its menu. */
  setAltars(list: AltarShape[]) {
    this.altarLayer.clearLayers();
    this.altarMarks.clear();
    for (const a of list) {
      if (a.hx > 0 && a.hz > 0)
        L.rectangle(L.latLngBounds(this.toLL(a.cx - a.hx, a.cz - a.hz), this.toLL(a.cx + a.hx, a.cz + a.hz)), {
          color: a.abandoned ? "#94857a" : a.color ?? "#7cc6ff", weight: a.guarded ? 3 : 1.5, dashArray: a.abandoned ? "3 5" : undefined, fillColor: a.abandoned ? "#94857a" : a.color ?? "#7cc6ff",
          fillOpacity: a.guarded ? 0.1 : 0.06, pane: "decor", renderer: this.decor, interactive: false,
        }).addTo(this.altarLayer);
      const mk = L.marker(this.toLL(a.x, a.z), {
        pane: "live", zIndexOffset: 6000, keyboard: false,
        icon: L.divIcon({ className: "ka-altar" + (a.abandoned ? " off" : ""), iconSize: [20, 20], iconAnchor: [10, 12],
          html: `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 2c1 4 6 6 6 12a6 6 0 0 1-12 0c0-3 2-5 3-7 1 2 2 3 3 3-1-3 0-6 0-8z" /></svg><span>${esc(a.title)}</span>` }),
      }).bindTooltip(() => tip(a.title, esc(a.sub), a.more.map((l) => `<em>${esc(l)}</em>`).join("")), { direction: "top", offset: [0, -12], className: "ka-tip" }).addTo(this.altarLayer);
      this.altarMarks.set(a.entity, mk);
      const open = (e: L.LeafletMouseEvent) => { this.stop(e); this.cb.menu({ kind: "altar", entity: a.entity }, this.point(e)); };
      mk.on("click", open);
      mk.on("contextmenu", open);
    }
  }

  setEnemies(list: { entity: number; pos: AdminPos; name?: string; label?: string }[]) {
    this.enemyLayer.clearLayers();
    for (const e of list)
      L.circleMarker(this.toLL(e.pos.x, e.pos.z), { renderer: this.icons, className: "ka-enemy", radius: 5 * SIZE_SCALE[this.readability.iconSize], color: "#1a0805", weight: 1.5, fillColor: "#e0533a", fillOpacity: 0.95 })
        .bindTooltip(() => tip(e.label ?? e.name ?? tr("admin.map.enemy"), esc(tr("admin.map.entity", { entity: e.entity })), `<em>${esc(posTxt(e.pos))}</em>`), { direction: "top", className: "ka-tip" })
        .addTo(this.enemyLayer);
  }

  // ------------------------------------------------------------------ route / distance
  routeFrom(): (AdminPos & { name?: string }) | null {
    const r = this.route;
    if (!r) return null;
    if (r.from.kind === "player") {
      const q = this.players.get(r.from.entity);
      return q ? { ...q.cur, name: q.p.name } : null;
    }
    return r.from;
  }
  setRoute(route: Route | null) {
    this.route = route;
    if (!route) { this.routeLine?.remove(); this.routeEnd?.remove(); this.routeLine = this.routeEnd = null; }
    this.drawRoute();
  }
  private drawRoute() {
    const r = this.route;
    if (!r) return;
    const a = this.routeFrom();
    if (!a) { this.routeLine?.remove(); this.routeLine = null; return; }
    const lls = [this.toLL(a.x, a.z), this.toLL(r.to.x, r.to.z)];
    if (!this.routeLine) this.routeLine = L.polyline(lls, { color: "#f9c74f", weight: 3, dashArray: "8 8", opacity: 0.95, interactive: false, pane: "decor", renderer: this.decor }).addTo(this.map);
    else this.routeLine.setLatLngs(lls);
    if (!this.routeEnd) this.routeEnd = L.circleMarker(lls[1], { radius: 9, color: "#f9c74f", weight: 2.5, fill: false, interactive: false, pane: "decor", renderer: this.decor }).addTo(this.map);
    else this.routeEnd.setLatLng(lls[1]);
  }
}

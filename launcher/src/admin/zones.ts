// Protection zones, shared by the Zones page and the map. The op is Kiln.Admin's zones_add (kiln.gameplay; kept in kiln/data/kiln-admin/zones.json).
import { create } from "zustand";
import type { AdminPos } from "../api/admin";
import type { Json } from "../api/shared";
import { t } from "../i18n";
import type { ZoneExtra, ZoneShown } from "./api/protect-admin";
import { steamIdError } from "./common";
import { SIDE_MAX, SIDE_MIN, boxText, okSize, type BoxSize } from "./map/zonebox";
import type { MapBox } from "./map/altars";
import type { GameplayStatus, Zone } from "./types";

export const ACTIONS = ["build", "break", "terraform", "interact", "loot", "craft", "spawn"] as const;
/** Since 0.2.0-dev.31.33 (Kilnwarden only): item moves into and out of containers, and Flame Altar actions. */
export const MORE_ACTIONS = ["transfer", "altar"] as const;
export const DEFAULT_DENY = ["build", "break", "terraform", "interact", "loot"];
/** What a zone action is called (unknown actions show as they are). */
export function actionLabel(a: string): string {
  switch (a) {
    case "build": return t("admin.zones.action.build");
    case "break": return t("admin.zones.action.break");
    case "terraform": return t("admin.zones.action.terraform");
    case "interact": return t("admin.zones.action.interact");
    case "loot": return t("admin.zones.action.loot");
    case "craft": return t("admin.zones.action.craft");
    case "spawn": return t("admin.zones.action.spawn");
    case "transfer": return t("admin.zones.action.transfer");
    case "altar": return t("admin.zones.action.altar");
    default: return a;
  }
}
/** What a zone action covers (tooltip). */
export function actionHint(a: string): string | undefined {
  switch (a) {
    case "build": return t("admin.zones.actionHint.build");
    case "break": return t("admin.zones.actionHint.break");
    case "terraform": return t("admin.zones.actionHint.terraform");
    case "interact": return t("admin.zones.actionHint.interact");
    case "loot": return t("admin.zones.actionHint.loot");
    case "craft": return t("admin.zones.actionHint.craft");
    case "spawn": return t("admin.zones.actionHint.spawn");
    case "transfer": return t("admin.zones.actionHint.transfer");
    case "altar": return t("admin.zones.actionHint.altar");
    default: return undefined;
  }
}

export interface ZoneForm {
  name: string;
  x: string;
  y: string;
  z: string;
  radius: string;
  deny: string[];
  owners: string[];
  allowAdmins: boolean;
  editing: boolean;
  /** Kilnwarden only: the hosts the interact/loot/transfer denies cover (null: all) */
  kinds?: string[] | null;
  /** Kilnwarden only: a safe zone (no PvP) or an arena */
  pvp?: "safe" | "arena" | null;
  /** Kilnwarden only: an altar id; the zone follows that base's box */
  base?: string | null;
  /** Kilnwarden only, where the server lists the "heal" zone effect: percent of their maximum health the players
   *  inside regain every 2 s (1 to 25); null: none */
  heal?: number | null;
  /** Kilnwarden only, where the server lists the "calm" zone effect: enemies leave the players inside alone */
  calm?: boolean;
  /** the zone's shape (0.2.0-dev.32.3): a sphere (centre and radius) or an axis-aligned box (centre and `size`). Only
   *  Kilnwarden's form changes it, where the server lists "box" in gameplay_status.zoneShapes; a box opened in the Kiln
   *  Launcher's form keeps its shape and size (no radius is sent for it). Absent: a sphere */
  shape?: "sphere" | "box";
  /** a box's sides (full lengths in metres, 1 to 4000 each: x east-west, y the height, z north-south). Kept while the
   *  form switches to a sphere and back, as the radius is kept while it is a box */
  size?: BoxSize | null;
}
export const blankZone = (): ZoneForm => ({ name: "", x: "", y: "", z: "", radius: "30", deny: [...DEFAULT_DENY], owners: [], allowAdmins: true, editing: false });

/** A zone as zones_list shows it on Kilnwarden (Kiln.Admin's zone with its 0.2.0-dev.31.33 and dev.32 fields). */
export type ZoneRow = Zone & ZoneExtra & ZoneShown;

/** The zone shapes the server takes (gameplay_status.zoneShapes, 0.2.0-dev.32.3): ["sphere", "box"], or none on an
 *  older Kiln.Admin (its zones are spheres, and a box tile is not offered). */
export function zoneShapesOf(g: GameplayStatus | null | undefined): string[] {
  return (g?.zoneShapes ?? []).filter((s) => s === "sphere" || s === "box");
}

/** A zone's box on the map's floor: a box of its own around its centre by its size (Kiln.Admin's rule: centre and Size
 *  win over the corners), a base's box (zones_list's min and max); null for a sphere. */
export function zoneBoxOf(z: Pick<ZoneRow, "pos" | "shape" | "size" | "min" | "max" | "base">): MapBox | null {
  if (z.shape !== "box") return null;
  if (!z.base && okSize(z.size) && z.pos) return { min: { x: z.pos.x - z.size.x / 2, z: z.pos.z - z.size.z / 2 }, max: { x: z.pos.x + z.size.x / 2, z: z.pos.z + z.size.z / 2 } };
  if (z.min && z.max) return { min: { x: Math.min(z.min.x, z.max.x), z: Math.min(z.min.z, z.max.z) }, max: { x: Math.max(z.min.x, z.max.x), z: Math.max(z.min.z, z.max.z) } };
  if (okSize(z.size) && z.pos) return { min: { x: z.pos.x - z.size.x / 2, z: z.pos.z - z.size.z / 2 }, max: { x: z.pos.x + z.size.x / 2, z: z.pos.z + z.size.z / 2 } };
  return null;
}

/** A zone's shape as the form starts it when the zone is opened to change: a box (its own, or a base's: the box it keeps
 *  when it leaves its base) with its sides brought into 1 to 4000 m each (a base's box may be outside that range;
 *  Kiln.Admin keeps it on detaching only when it is not, so the form starts from the nearest valid sides and always
 *  sends them). A box without `size` (a base's, listed by a Kiln.Admin older than 0.2.0-dev.32.3) is a sphere here, as
 *  it always was: leaving its base there makes it a sphere, with the radius sent. */
export function zoneShapeForm(z: Pick<ZoneRow, "shape" | "size">): Pick<ZoneForm, "shape" | "size"> {
  const side = (v: number) => (Number.isFinite(v) ? Math.max(SIDE_MIN, Math.min(SIDE_MAX, v)) : SIDE_MIN);
  const size = z.size ? { x: side(z.size.x), y: side(z.size.y), z: side(z.size.z) } : null;
  return { shape: z.shape === "box" && size ? "box" : "sphere", size };
}

/** A zone's size in words: a box per side ("24 × 40 m, 30 m high"), a sphere its radius ("30 m"), a base zone that it
 *  follows its base. */
export function zoneSizeText(z: Pick<ZoneRow, "radius" | "base" | "shape" | "size">): string {
  if (z.base) return t("admin.zones.fx.followsBase");
  if (z.shape === "box" && okSize(z.size)) return boxText(z.size);
  return t("admin.map.metres", { n: Math.round(z.radius) });
}

/** What the safe zone preset heals: percent of a player's maximum health every 2 s. */
export const SAFE_HEAL = 4;
/** zones_add's heal range (percent every 2 s). */
export const HEAL_MIN = 1;
export const HEAL_MAX = 25;

/** The kinds of zone the form offers: the two presets, and the full form. */
export type ZoneKind = "pvp" | "safe" | "custom";

/** A preset's fields. A preset changes nothing else: it refuses no action, has no owners, covers every kind of thing
 *  and follows no base; a PvP zone is where players may fight, a safe zone is where they cannot, and it may heal them
 *  and keep enemies off them (each by its switch: `fx`). */
export function presetFields(kind: "pvp" | "safe", fx: { heal: boolean; calm: boolean }, healRate: number | null = SAFE_HEAL): Required<Pick<ZoneForm, "deny" | "owners" | "allowAdmins" | "kinds" | "pvp" | "base" | "heal" | "calm">> {
  const safe = kind === "safe";
  return { deny: [], owners: [], allowAdmins: true, kinds: null, base: null, pvp: safe ? "safe" : "arena", heal: safe && fx.heal ? healRate ?? SAFE_HEAL : null, calm: safe && fx.calm };
}

type KindFields = Pick<ZoneRow, "deny" | "owners" | "allowAdmins" | "kinds" | "pvp" | "base" | "heal" | "calm">;

/** Which preset a zone is: exactly a preset's shape (so saving it as that preset drops nothing), else custom. */
export function zoneKind(z: KindFields): ZoneKind {
  const bare = !z.deny.length && !z.owners.length && z.allowAdmins && !z.kinds?.length && !z.base;
  if (bare && z.pvp === "safe") return "safe";
  if (bare && z.pvp === "arena" && z.heal == null && !z.calm) return "pvp";
  return "custom";
}

/** How a zone is drawn: a PvP zone in ember, a safe zone in green, any other as a protection zone. */
export type ZoneLook = "pvp" | "safe" | "plain";
export const zoneLook = (z: Pick<ZoneRow, "pvp">): ZoneLook => (z.pvp === "arena" ? "pvp" : z.pvp === "safe" ? "safe" : "plain");

/** Why a calm zone keeps no enemy off now (zones_list's calmActive and calmReason); null when it does, when the zone
 *  is not calm, and when the server does not say. */
export function zoneCalmNote(z: Pick<ZoneRow, "calm" | "calmActive" | "calmReason">): string | null {
  if (!z.calm || z.calmActive !== false) return null;
  return z.calmReason ? t("admin.zones.fx.calmOffWhy", { reason: z.calmReason }) : t("admin.zones.fx.calmOff");
}

/** A zone in a few words (the map's popup): what kind it is and what it does, its size, then what it refuses, if
 *  anything: "PvP zone · 30 m", "Safe zone · heals · calm · 30 m", "30 m · refuses Build, Dismantle". */
export function zoneSummary(z: ZoneRow): string {
  const parts: string[] = [];
  if (z.pvp) parts.push(t(`admin.zones.pvp.${z.pvp}`));
  if (z.heal != null) parts.push(t("admin.zones.fx.heals"));
  if (z.calm) parts.push(z.calmActive === false ? t("admin.zones.fx.calmIdle") : t("admin.zones.fx.calms"));
  parts.push(zoneSizeText(z));
  if (z.deny.length) parts.push(t("admin.zones.fx.refuses", { deny: z.deny.map((a) => actionLabel(a)).join(", ") }));
  return parts.join(" · ");
}

/** zones_add args, or the first problem. `extended`: Kilnwarden's fields (transfer and altar, kinds, safe and
 *  PvP zones, base zones); the launcher's Zones page never sends them. `effects`: the zone effects the server lists
 *  (gameplay_status.zoneEffects): heal and calm are sent only when listed, and only then count as something a zone does.
 *  `shapes`: the zone shapes the server takes (gameplay_status.zoneShapes): with "box" listed Kilnwarden's form sends
 *  `shape` (and a box's `size`, never its radius: Kiln.Admin refuses a radius on a box); a box saved by a form that
 *  cannot shape it (the Kiln Launcher's) sends no radius, so Kiln.Admin keeps its shape and size. */
export function zoneArgs(f: ZoneForm, extended = false, effects: readonly string[] = [], shapes: readonly string[] = []): { args?: Record<string, Json>; error?: string } {
  const name = f.name.trim();
  if (!name || name.length > 64) return { error: t("admin.zones.nameRange") };
  const actions: readonly string[] = extended ? [...ACTIONS, ...MORE_ACTIONS] : ACTIONS;
  const base = extended && f.base ? f.base : null;
  const pvp = extended && f.pvp ? f.pvp : null;
  const canHeal = extended && effects.includes("heal"), canCalm = extended && effects.includes("calm");
  const heal = canHeal && f.heal != null ? f.heal : null;
  if (heal !== null && !(heal >= HEAL_MIN && heal <= HEAL_MAX)) return { error: t("admin.zones.healRange", { min: HEAL_MIN, max: HEAL_MAX }) };
  const calm = canCalm && !!f.calm;
  let where: Record<string, Json> = {};
  if (!base) {
    const num = (s: string) => (s.trim() === "" ? NaN : Number(s));
    const pos = { x: num(f.x), y: num(f.y), z: num(f.z) };
    if (![pos.x, pos.y, pos.z].every(Number.isFinite)) return { error: t("admin.zones.needCentre") };
    if (![pos.x, pos.y, pos.z].every((v) => v >= -1e6 && v <= 1e6)) return { error: t("admin.zones.centreRange") };
    const boxes = extended && shapes.includes("box");
    // a box this form cannot shape (the Kiln Launcher's, or a server without "box") is kept as it is only when its size
    // is known (zones_list's `size`, 0.2.0-dev.32.3): a base's box listed by an older Kiln.Admin has none, and leaving
    // its base there makes it a sphere, which needs the radius (Kiln 0.2.0-dev.31.35 refuses it without one)
    if (f.shape === "box" && (boxes || !f.editing || okSize(f.size))) {
      if (boxes) {
        if (!okSize(f.size)) return { error: t("admin.zones.shape.sizeRange") };
        where = { x: pos.x, y: pos.y, z: pos.z, shape: "box", size: { x: f.size.x, y: f.size.y, z: f.size.z } };
      } else if (f.editing) where = { x: pos.x, y: pos.y, z: pos.z };
      else return { error: t("admin.zones.shape.needsKiln") };
    } else {
      const radius = num(f.radius);
      if (!Number.isFinite(radius) || radius < 1 || radius > 2000) return { error: t("admin.zones.radiusRange") };
      // a zone opened as a box (it has sides) and saved as a sphere says so; any other sphere sends what it always sent
      where = { x: pos.x, y: pos.y, z: pos.z, radius, ...(boxes && f.editing && f.size ? { shape: "sphere" } : {}) };
    }
  }
  // a zone must do something: refuse an action, be a PvP or a safe zone, heal, or be calm
  if ((!f.deny.length && !pvp && heal === null && !calm) || f.deny.some((a) => !actions.includes(a))) return { error: t("admin.zones.pickDeny", { actions: (extended ? actions.map((a) => actionLabel(a)) : actions).join(", ") }) };
  if (f.owners.length > 64) return { error: t("admin.zones.ownersMax") };
  for (const o of f.owners) {
    const e = steamIdError(o, true);
    if (e) return { error: e };
  }
  const deny = [...new Set(f.deny)].sort((a, b) => actions.indexOf(a) - actions.indexOf(b));
  const extra: Record<string, Json> = {};
  if (extended) {
    // always sent, null to clear: on a zone that is there already, Kiln.Admin keeps a key the request leaves out (so the
    // launcher's page and the map's radius edit, which never send these, keep them)
    extra.kinds = f.kinds?.length ? [...new Set(f.kinds)] : null;
    extra.pvp = pvp;
    extra.base = base;
    // only to a server that lists the effect (an older Kiln.Admin ignores the keys, and would keep nothing of them)
    if (canHeal) extra.heal = heal;
    if (canCalm) extra.calm = calm;
  }
  return { args: { name, ...where, deny, owners: [...new Set(f.owners)].sort(), allowAdmins: f.allowAdmins, ...extra } };
}

/** A zone the Zones page sends to the map to be shaped there ("Shape it on the map": its box with handles). */
export const useMapZoneEdit = create<{ name: string | null; set: (name: string | null) => void }>((set) => ({ name: null, set: (name) => set({ name }) }));

/** A centre picked on the map for the Zones form ("New zone here…"). */
export const useZoneDraft = create<{ draft: AdminPos | null; set: (p: AdminPos | null) => void }>((set) => ({ draft: null, set: (draft) => set({ draft }) }));

/** Where the map goes when it opens (other pages: "Show on map"). `altar`: that Flame Altar's pin flashes (its entity). */
export interface MapFocus { x: number; z: number; zoom?: number; altar?: number }
/** The map focuses here when it opens (other pages: "Show on map"). */
export const useMapFocus = create<{ focus: MapFocus | null; set: (f: MapFocus | null) => void }>((set) => ({ focus: null, set: (focus) => set({ focus }) }));

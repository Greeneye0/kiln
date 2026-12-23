// Shared admin pieces: op gating, player picker, item names, coordinate inputs,
// validation helpers (so bad input never reaches the game). The pickers (creatures, items, entries) are ./pick.
import { MapPin } from "lucide-react";
import { useMemo, type ReactNode } from "react";
import { useParams } from "react-router-dom";
import { AdminProvider, useAdminQuery, useAdminServerId, useAdminState, useHasOp, useInAdminProvider, type AdminPlayer, type AdminPos, type KnownOp } from "../api/admin";
import type { ServerId } from "../api/shared";
import { t as tr, useT } from "../i18n";
import { pickSpot, useSpotPick } from "./pick/spot";
import { Banner, Button, Select, TextInput, toastError } from "./ui";

// ---------------------------------------------------------------- provider for pages mounted on their own

/** A page component that works inside <AdminRoutes> and on its own route (serverId from the URL). */
export function withAdmin<P extends object>(Page: (p: P) => ReactNode) {
  return function AdminPage(props: P) {
    const inside = useInAdminProvider();
    const { id } = useParams();
    if (inside || !id) return <Page {...props} />;
    return (
      <AdminProvider serverId={id}>
        <Page {...props} />
      </AdminProvider>
    );
  };
}

// ---------------------------------------------------------------- op gating

/** Children when the server serves every op in `ops`; else a "needs a newer Kiln.Admin" note (nothing while offline). */
export function NeedsOp({ ops, children, what }: { ops: KnownOp | (KnownOp | string)[]; children: ReactNode; what?: string }) {
  const t = useT();
  const st = useAdminState();
  const list = Array.isArray(ops) ? ops : [ops];
  const missing = list.filter((o) => !st.ops.has(o));
  if (!st.session) return null;
  if (missing.length)
    return (
      <Banner tone="ember" title={what ? t("admin.common.whatNeedsNewer", { what }) : t("admin.common.needsNewer")}>
        {t("admin.common.noOpYet", { ops: missing.map((m) => `'${m}'`).join(", ") })}
      </Banner>
    );
  return <>{children}</>;
}

/** The players in the world now (from the state push). */
export function usePlayers(): AdminPlayer[] {
  const st = useAdminState();
  return st.state?.players ?? [];
}

export const playerName = (p: AdminPlayer | undefined | null) => p?.name || (p?.entity != null ? tr("admin.common.playerEntity", { entity: p.entity }) : tr("admin.common.someone"));

export function PlayerSelect({ value, onChange, players, placeholder, exclude, id }: { value: number | null; onChange: (e: number | null) => void; players: AdminPlayer[]; placeholder?: string; exclude?: number; id?: string }) {
  const t = useT();
  const opts = players.filter((p) => p.entity !== exclude).map((p) => ({ value: String(p.entity), label: playerName(p) }));
  return <Select id={id} value={value == null ? "" : String(value)} onChange={(v) => onChange(v ? Number(v) : null)} options={[{ value: "", label: opts.length ? placeholder ?? t("admin.common.pickPlayer") : t("admin.common.nobodyOnline") }, ...opts]} />;
}

/** A rarity as give_item takes it ("Common" ... "Legendary"), shown in the current language (others as they are). */
export function rarityLabel(r: string): string {
  switch (r) {
    case "Common": return tr("admin.players.rarities.common");
    case "Uncommon": return tr("admin.players.rarities.uncommon");
    case "Rare": return tr("admin.players.rarities.rare");
    case "Epic": return tr("admin.players.rarities.epic");
    case "Legendary": return tr("admin.players.rarities.legendary");
    default: return r;
  }
}

// ---------------------------------------------------------------- names of what mods add (kiln.content definitions)

/** A mod's item or recipe as content_definitions lists it. */
export interface DefinitionLike {
  kind: string;
  name: string;
  displayName?: string | null;
  definition?: unknown;
}

const textOf = (v: unknown): string | null => (typeof v === "string" && v.length > 0 ? v : null);

/** What players see: the definition's displayName, else its English (or every-language) name in texts; a recipe without
 * a name of its own is named after the first thing it makes (`items`: display names by debug name). Null when the mod
 * gave it no name. */
export function definitionName(d: DefinitionLike, items?: ReadonlyMap<string, string>): string | null {
  const body = (d.definition ?? {}) as { texts?: Record<string, { name?: unknown }>; outputs?: { item?: unknown }[] };
  const own = textOf(d.displayName) ?? textOf(body.texts?.en?.name) ?? textOf(body.texts?.["*"]?.name);
  if (own || d.kind !== "recipe") return own;
  const made = textOf(body.outputs?.[0]?.item);
  return made ? items?.get(made) ?? null : null;
}

/** Display names of the items mods add, by debug name (empty while loading or without content_definitions). */
export function useModItemNames(): ReadonlyMap<string, string> {
  const has = useHasOp("content_definitions");
  const defs = useAdminQuery<DefinitionLike[]>("content_definitions", {}, { enabled: has, staleTime: 30_000 });
  return useMemo(() => {
    const m = new Map<string, string>();
    for (const d of defs.data ?? []) {
      const n = d.kind === "item" ? definitionName(d) : null;
      if (n) m.set(d.name, n);
    }
    return m;
  }, [defs.data]);
}

// ---------------------------------------------------------------- coordinates

export interface CoordText {
  x: string;
  y: string;
  z: string;
}
export const coordText = (p?: AdminPos | null): CoordText => (p ? { x: String(round1(p.x)), y: String(round1(p.y)), z: String(round1(p.z)) } : { x: "", y: "", z: "" });
export const round1 = (n: number) => Math.round(n * 10) / 10;

/** Parses x/y/z text; null + message when one is missing or out of the world's range (±1e6). */
export function parseCoords(c: CoordText): { pos: AdminPos | null; error: string | null } {
  const v = { x: Number(c.x), y: Number(c.y), z: Number(c.z) };
  if ([c.x, c.y, c.z].some((s) => s.trim() === "") || ![v.x, v.y, v.z].every(Number.isFinite)) return { pos: null, error: tr("admin.common.enterXyz") };
  if (![v.x, v.y, v.z].every((n) => n > -1e6 && n < 1e6)) return { pos: null, error: tr("admin.common.coordsRange") };
  return { pos: v, error: null };
}

/** A position: "Pick on the map" (the map dialog, where the admin routes mount one: pick/MapPick.tsx) and the three
 *  number boxes, which stay as the raw way in. `what`: what the spot is for (the dialog's title). */
export function CoordInputs({ value, onChange, idPrefix, what }: { value: CoordText; onChange: (c: CoordText) => void; idPrefix?: string; what?: string }) {
  const t = useT();
  const canPick = useSpotPick((s) => s.hosted > 0);
  const fromMap = async () => {
    const p = await pickSpot(what ? t("admin.pick.spot.titleFor", { what }) : t("admin.pick.spot.title"));
    if (!p) return;
    // a spot the map knows no height for keeps the form's own y, and says that it needs one
    if (p.y === null) {
      onChange({ x: String(round1(p.x)), y: value.y, z: String(round1(p.z)) });
      if (value.y.trim() === "") toastError({ message: tr("admin.pick.spot.noHeight") });
    } else onChange(coordText({ x: p.x, y: p.y, z: p.z }));
  };
  return (
    <div className="ka-coords-box">
      <div className="ka-coords">
        {(["x", "y", "z"] as const).map((k) => (
          <TextInput key={k} id={idPrefix ? `${idPrefix}-${k}` : undefined} inputMode="decimal" placeholder={k === "y" ? t("admin.common.yHeight") : k} aria-label={k} value={value[k]}
            onChange={(e) => onChange({ ...value, [k]: e.target.value })} className="ka-coord" />
        ))}
      </div>
      {canPick ? <Button size="s" className="ka-mapbtn" onClick={fromMap}><MapPin aria-hidden />{t("admin.pick.spot.button")}</Button> : null}
    </div>
  );
}

/** The room of a row's buttons (.ka-row-actions) where a table's `max-content` column has none: in the head, and in a row
 *  without them. The buttons' words with their look, neither seen nor reachable. The head and each row are grids of their
 *  own, so the column is equally wide in all of them only while these are the words of the other rows' buttons. `edged`: the
 *  word of a first button that is not a ghost. */
export function RowActionsSpace({ edged, labels }: { edged?: string | false; labels: (string | false)[] }) {
  return (
    <span className="ka-row-actions ka-row-actions-space" aria-hidden="true">
      {edged ? <span className="k-btn k-btn-s">{edged}</span> : null}
      {labels.map((label, i) => (label ? <span key={i} className="k-btn k-btn-s k-btn-ghost">{label}</span> : null))}
    </span>
  );
}

// ---------------------------------------------------------------- validation (extensions/kiln.py)

export const STEAM_ID = /^\d{17}$/;
export const NODE = /^(\*|[a-z0-9_:-]+(\.[a-z0-9_:-]+)*(\.\*)?)$/;
export const GROUP = /^[A-Za-z0-9_:-]{1,40}$/;
export const BACKUP_NAME = /^(?!\.)[A-Za-z0-9._-]{1,64}$/;
export const FIELD = /^(\[\d{1,4}\]\.)?[A-Za-z_][A-Za-z0-9_]*(\[\d{1,4}\])?(\.[A-Za-z_][A-Za-z0-9_]*(\[\d{1,4}\])?){0,8}$/;
export const MOD_ID = /^[A-Za-z0-9._-]{1,80}$/;

/** A SteamID64 as text; `strict`: an individual account (zone owners). */
export function steamIdError(v: string, strict = false): string | null {
  const s = v.trim();
  if (!STEAM_ID.test(s) || !s.startsWith("765611") || (strict && BigInt(s) <= 76561197960265728n)) return tr("admin.common.steamIdFormat");
  return null;
}

export function nodeError(v: string): string | null {
  const n = v.trim().toLowerCase();
  if (n.startsWith("-")) return tr("admin.common.nodeNoMinus");
  if (!n || n.length > 128 || !NODE.test(n)) return tr("admin.common.nodeFormat");
  return null;
}

/** The current server's id (inside an AdminProvider). */
export const useServerId = (): ServerId => useAdminServerId();

// Two other mods on the same game code (0.2.0-dev.32.12): the Mods page's warning, in words, and (kiln#343) the pairs
// left to their engine, read only. Backend: kiln_manage::foreign_overlap (foreign_clashes). Pure, so the unit tests read
// the sentences without a launcher.
import type { AcknowledgedClash, ClashMod, ClashPlace, ForeignClash, ForeignClashes, ModKind } from "../api/commands";
import type { ModRow } from "./mods";
import { hasKey, t } from "../i18n";

/** A sigdb symbol in a player's words: its area ("ui/NativeTextLine": the game's menu and on-screen text code), the
 *  game function by its name when Kiln has no words for the area, "the same game code" without one. */
export function placeWords(symbol: string | null | undefined): string {
  if (!symbol) return t("shell.foreignClash.placeNone");
  const area = symbol.split("/")[0].toLowerCase();
  const key = `shell.foreignClash.area.${area}`;
  if (symbol.includes("/") && /^[a-z0-9]+$/.test(area) && hasKey(key)) return t("shell.foreignClash.placeArea", { area: t(key), symbol });
  return t("shell.foreignClash.placeSymbol", { symbol });
}

/** One warning: the sentence, the mods the player can switch off, and the normalized version-pinned pair. */
export interface ClashLine {
  key: string;
  text: string;
  /** The sides in the profile and on, in the pair's order: "Switch <name> off". */
  off: { kind: ModKind; id: string; name: string }[];
  /** Order-independent normalized pair `(aId, aVersion, bId, bVersion)` for "Works for me, don't show again". */
  pair: AcknowledgedClash;
}

type Row = Pick<ModRow, "kind" | "id" | "name" | "on" | "entry"> & { version?: string | null };

// A same-id mod in this profile is not necessarily the copy that made the patch.
const rowOf = (m: ClashMod, rows: Row[]) => (m.on != null && m.kind && m.id ? rows.find((r) => r.kind === m.kind && r.id === m.id) ?? null : null);

/** Canonical side identifier matching Rust `ClashMod::key`. */
export function clashSideKey(m: ClashMod): string {
  if (m.kind && m.id) return `${m.kind}:${m.id.toLowerCase()}`;
  return `dll:${(m.modulePath ?? m.modules[0] ?? "").toLowerCase()}`;
}

/** Order-independent normalized pair record matching Rust `AcknowledgedClash::new`. */
export function normalizeClashPair(
  aId: string,
  aVersion: string | null | undefined,
  bId: string,
  bVersion: string | null | undefined,
): AcknowledgedClash {
  const a = [aId.trim().toLowerCase(), (aVersion ?? "").trim()] as const;
  const b = [bId.trim().toLowerCase(), (bVersion ?? "").trim()] as const;
  const [lo, hi] = a[0] < b[0] || (a[0] === b[0] && a[1] <= b[1]) ? [a, b] : [b, a];
  return { key: `${lo[0]}|${hi[0]}`, aId: lo[0], aVersion: lo[1], bId: hi[0], bVersion: hi[1] };
}

/** True when `pair` is suppressed by a version-matching entry in `acked`. */
export function isClashAcknowledged(pair: AcknowledgedClash, acked: readonly AcknowledgedClash[] | null | undefined): boolean {
  if (!acked?.length) return false;
  return acked.some((a) => {
    const norm = normalizeClashPair(a.aId, a.aVersion, a.bId, a.bVersion);
    return norm.key === pair.key
      && norm.aId === pair.aId
      && norm.aVersion === pair.aVersion
      && norm.bId === pair.bId
      && norm.bVersion === pair.bVersion;
  });
}

function sentence(c: ForeignClash, a: string, b: string): string {
  const p: ClashPlace = c.places[0];
  const place = placeWords(p?.symbol);
  if (c.how === "needs") {
    return p?.feature ? t("shell.foreignClash.needs", { a, b, place, feature: p.feature }) : t("shell.foreignClash.needsNoFeature", { a, b, place });
  }
  return c.how === "bytes" ? t("shell.foreignClash.bytes", { a, b, place }) : t("shell.foreignClash.function", { a, b, place });
}

/** Both sides of a pair as the Mods list names them, with their rows; null when a side is switched off since that start
 *  (that is the fix). */
function sides(c: ForeignClash, rows: Row[]): { ra: Row | null; rb: Row | null; a: string; b: string } | null {
  const ra = rowOf(c.a, rows), rb = rowOf(c.b, rows);
  if ((ra && !ra.on) || (rb && !rb.on) || c.a.on === false || c.b.on === false) return null;
  return { ra, rb, a: ra?.name || c.a.name, b: rb?.name || c.b.name };
}

/** Splits active clashes into visible warnings (`lines`) and currently suppressed warnings (`suppressed`). Only
 *  `report.clashes`: the pairs left to their engine are never warnings ({@link engineManagedLines}). */
export function partitionClashes(report: ForeignClashes | null | undefined, rows: Row[]): { lines: ClashLine[]; suppressed: ClashLine[] } {
  const lines: ClashLine[] = [];
  const suppressed: ClashLine[] = [];
  for (const c of report?.clashes ?? []) {
    const named = sides(c, rows);
    if (!named) continue;
    const { ra, rb, a, b } = named;
    const off: ClashLine["off"] = [];
    for (const [m, r, name] of [[c.a, ra, a], [c.b, rb, b]] as const) {
      if (r?.on && r.entry && m.kind && m.id) off.push({ kind: m.kind, id: m.id, name });
    }
    const pair = normalizeClashPair(
      clashSideKey(c.a),
      ra?.version ?? c.a.version ?? "",
      clashSideKey(c.b),
      rb?.version ?? c.b.version ?? "",
    );
    const line: ClashLine = { key: c.key, text: sentence(c, a, b), off, pair };
    if (isClashAcknowledged(pair, report?.acknowledged)) suppressed.push(line);
    else lines.push(line);
  }
  return { lines, suppressed };
}

/** The visible warnings of `report` for the Mods page's rows: each mod named as the list shows it; a pair with a side
 *  switched off since that start or marked OK for these exact versions is gone. */
export function clashLines(report: ForeignClashes | null | undefined, rows: Row[]): ClashLine[] {
  return partitionClashes(report, rows).lines;
}

/** A pair left to its engine (kiln#343), read only: its key and the sentence a warning would say. */
export interface EngineManagedLine {
  key: string;
  text: string;
}

/** The pairs `report` left to their engine (kiln#343: both mods' own manifests say their engine manages two of its mods
 *  on one game function, and they share nothing else), in the warnings' words, each mod named as the list shows it; a
 *  pair with a side switched off since that start is gone. Never a Play warning: the hidden-warnings dialog lists them. */
export function engineManagedLines(report: ForeignClashes | null | undefined, rows: Row[]): EngineManagedLine[] {
  const out: EngineManagedLine[] = [];
  for (const c of report?.engineManaged ?? []) {
    const named = sides(c, rows);
    if (named) out.push({ key: c.key, text: sentence(c, named.a, named.b) });
  }
  return out;
}

/** Old Greeneye copies were acknowledged by temporary path before #343: a launcher before 0.2.0-dev.33.15 named a
 *  shadow copy in a player's own `greeneye/<id>/.hot/` folder by its path, `dll:greeneye/<id>/.hot/<stem>.<pid>.<n>.dll`.
 *  Offer cleanup only when both unversioned paths map to a pair the hidden-warnings dialog lists as left to its engine
 *  ({@link engineManagedLines}, the same `rows`). Never infer safety from absence. */
export function legacyHotKeys(report: ForeignClashes | null | undefined, rows: Row[] = []): string[] {
  if (!report?.session) return [];
  const matchesDll = (m: ClashMod) => m.kind === "greeneye" && m.id && m.engineManaged &&
    m.modules.some((name) => name.toLowerCase() === m.id!.toLowerCase() + ".dll");
  const managed = new Set((report.engineManaged ?? [])
    .filter((c) => c.how === "function" && matchesDll(c.a) && matchesDll(c.b) && sides(c, rows))
    .map((c) => c.key));
  if (!managed.size) return [];
  const acknowledged = report.acknowledged ?? [];
  // the backend removes by key: never offer a key that also has a version-pinned record (a hand-edited file)
  const pinned = new Set(acknowledged.filter((a) => a.aVersion || a.bVersion).map((a) => a.key));
  const keys = new Set<string>();
  // Conservative subset of foreign_overlap::hot_name: the folder a mod id (manifest::id_rule), the DLL stem that id,
  // a decimal u32 process id (both copies from one start) and generation
  const hot = /^dll:greeneye\/([a-z0-9][a-z0-9._-]{0,63})\/\.hot\/\1\.([1-9]\d{0,9})\.([1-9]\d{0,9})\.dll$/;
  for (const a of acknowledged) {
    if (pinned.has(a.key) || a.key !== normalizeClashPair(a.aId, "", a.bId, "").key) continue;
    const x = hot.exec(a.aId);
    const y = hot.exec(a.bId);
    if (!x || !y || x[2] !== y[2] || [x[2], x[3], y[3]].some((n) => Number(n) > 0xffffffff)) continue;
    if (report.clashes.some((c) => c.key === a.key)) continue;
    const pair = normalizeClashPair("greeneye:" + x[1], "", "greeneye:" + y[1], "");
    if (managed.has(pair.key)) keys.add(a.key);
  }
  return [...keys];
}

/** The hidden-warnings dialog has nothing left to show: no pair marked OK and none left to its engine. Showing the last
 *  marked pair again closes it only then. */
export function hiddenClashesEmpty(acknowledged: readonly AcknowledgedClash[], engine: readonly EngineManagedLine[]): boolean {
  return acknowledged.length === 0 && engine.length === 0;
}

/** What the "Hidden clash warnings" item counts: the pairs marked OK and the pairs left to their engine. */
export function hiddenClashCount(report: ForeignClashes | null | undefined, rows: Row[]): number {
  return (report?.acknowledged?.length ?? 0) + engineManagedLines(report, rows).length;
}

function sideDisplayName(sideId: string, rows: Row[], clashes: readonly ForeignClash[]): string {
  const colon = sideId.indexOf(":");
  const prefix = colon > 0 ? sideId.slice(0, colon).toLowerCase() : "";
  const rest = colon > 0 ? sideId.slice(colon + 1) : sideId;
  if (prefix && prefix !== "dll") {
    const r = rows.find((x) => x.kind === prefix && x.id.toLowerCase() === rest.toLowerCase());
    if (r?.name) return r.name;
  }
  for (const c of clashes) {
    for (const m of [c.a, c.b]) {
      if (clashSideKey(m) === sideId.toLowerCase() && m.name) return m.name;
    }
  }
  return rest || sideId;
}

/** Human-readable display names and versions for a persisted acknowledged pair. */
export function acknowledgedLabel(
  ack: AcknowledgedClash,
  rows: Row[],
  clashes: readonly ForeignClash[] = [],
): { aName: string; aVersion: string; bName: string; bVersion: string } {
  return {
    aName: sideDisplayName(ack.aId, rows, clashes),
    aVersion: ack.aVersion,
    bName: sideDisplayName(ack.bId, rows, clashes),
    bVersion: ack.bVersion,
  };
}

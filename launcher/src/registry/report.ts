// Format 1: schema/state-registry.schema.json, native/services/content/registry/report.cpp.
// Only a bounded, display-only projection crosses into React. Unknown members are ignored.
import published from "../../../schema/registry/ids.lock.json";
import { t } from "../i18n";
export const REPORT_LIMITS = { bytes: 8 * 1024 * 1024, containers: 8 * 1024 * 1024 / 16, rows: 500, writers: 64, text: 2048, depth: 48 } as const;
const kilnFields = new Map(Object.entries(published.registries).map(([name, spec]) => [name, new Set(Object.keys(spec.fields))]));
// Raw maps (since 0.2.0-dev.32, buffs.configs): fields of kind map, whose keys are the game's config ids ("configs.0x765574f2")
const rawMaps = new Map(Object.entries(published.registries).map(([name, spec]) =>
  [name, new Set(Object.entries(spec.fields as Record<string, { kind?: string }>).filter(([, f]) => f.kind === "map").map(([k]) => k))]));
const MAP_KEY = /^([a-z][A-Za-z0-9]*)\.0x[0-9a-f]{8}$/;
/** A raw map key of a Kiln map field ("configs.0x765574f2"), or false. */
export function isRawMapKey(registry: string, field: string): boolean {
  const m = MAP_KEY.exec(field);
  return !!m && !!rawMaps.get(registry)?.has(m[1]);
}
function isKilnField(registry: string, field: string): boolean {
  // a declared registry ("<mod>:<name>", "kiln:<name>"; since 0.2.0-dev.32, G13): its fields are Kiln names by its declaration,
  // which ids.lock does not list; only a declared registry's name holds a ':'
  if (registry.includes(":")) return true;
  const normalized = field.replace(/\[(?:\d+|\*)\]/g, "[]");
  const fields = kilnFields.get(registry);
  return (!!fields && (fields.has(normalized) || fields.has(normalized.replace(/\[\]$/, "")))) || isRawMapKey(registry, field);
}
type ObjectRow = Record<string, unknown>;
// certainty is the label in the current language; certain says whether Kiln observed it (the page's tone).
/** rawMap: the raw map key the writer named this field by (since 0.2.0-dev.32: "configs.0xfe2ff8bc", one target with the named
 * field), else "". */
/** generation: the Gate's (since 0.2.0-dev.32): "old SDK" for a mod built before the Gate (and every older path), "new SDK"
 * for one built for it. stacked: a "base": "game" op's two values ("Computed on the game's 250; 2000 had it stacked ..."), else "". */
export interface RegistryWriter { element: string; owner: string; kind: string; stage: string; operation: string; value: string; certainty: string; certain: boolean; rawMap: string;
  generation: string; stacked: string }
export interface RegistryField {
  /** registry|id|field|n (n: earlier rows with the same place): a React key that follows the row across pages and refetches. */
  key: string;
  registry: string; id: string; field: string; applies: string; baseOrigin: string; base: string;
  /** The entry's name (registry.json "displayName", since 0.2.0-dev.32: the game's text, Kiln's catalog, the adding mod's, or
   * one made from the id); "" when the report gives none: show the id. The id stays the row's identity (hover, search). */
  name: string;
  result: string; winner: string; writers: RegistryWriter[]; writersOmitted: number; formulaInputs: string;
  /** A raw map key's own row (since 0.2.0-dev.32: the raw tier, what the key means is not proven). */
  rawMap: boolean;
  /** Old-SDK layers lie below new-SDK layers on this field (the Gate's two stacks, since 0.2.0-dev.32). */
  mixed: boolean;
}
/** The Gate's live side (registry.json's Gate members, since 0.2.0-dev.32 round 3): what mods hold and write on live values,
 * what became of a removed mod's values, events and actions, raw memory, other loaders. */
export interface RegistryGate {
  read: string; holdsEnabled: boolean; holds: number; holdMods: number; once: number;
  worlds: string[];
  live: { key: string; place: string; detail: string; writers: { who: string; text: string }[] }[];
  removals: { text: string; who: string; detail: string }[];
  events: { title: string; writers: string[] }[];
  raw: { text: string; covered: string; outcome: string }[];
  loaders: { text: string; ownCode: boolean; detail: string }[];
  /** Rows left out: by the native report at its cap (gate.truncated) and past this view's own row limit. */
  omitted: number;
}
export interface RegistryDeclared { text: string; refused: string[] }
export interface RegistryAsset { text: string; layers: string[] }
export interface RegistryGameFunctionConflict { id: string; name: string; kind: string; winner: string; losers: string[] }
export interface RegistryGameFunctionRow { id: string; name: string; side: string; stability: string; state: string; hooked: boolean; subscribers: number }
export interface RegistryGameFunctions {
  registered: number; resolved: number; hooked: number; subscribers: number; overrides: number; conflictsCount: number; faults: number;
  functions: RegistryGameFunctionRow[]; conflicts: RegistryGameFunctionConflict[]; omitted: number;
}
/** rawMap: the raw map key a side named a named field by (since 0.2.0-dev.32: "configs.0xfe2ff8bc", one target, two names), else
 * "" (also on a conflict of a key's own chain, whose field is labelled raw map instead). */
/** field: the place as the report writes it ("items[game:x].maxStack", or a hidden or unknown field's label); with a name
 * (since 0.2.0-dev.32) a row shows registry, name and `place` (the field part alone) instead, the id on a hover. */
export interface RegistryConflict { field: string; kind: string; winner: string; loser: string; certainty: string; certain: boolean; text: string; rawMap: string;
  registry: string; id: string; name: string; place: string }
/** field: "registry · id · field" (or a hidden or unknown field's label); with a name (since 0.2.0-dev.32) a row shows
 * registry, name and `place` (the field alone) instead, the id on a hover. */
export interface RegistryRefusal { owner: string; field: string; stage: string; reason: string; registry: string; id: string; name: string; place: string }
/** Edits that wait for a restart: refused rows whose reason starts with the stable token
 * "RestartRequired: " (native report.h). total: counts.restartRequired (every row, also those the native cap left out). */
export interface RegistryRestart { total: number; rows: RegistryRefusal[] }
export const RESTART_TOKEN = "RestartRequired: ";
/** One package of registry.json's "replay": `who` "shroudforge:<id>" / "eml:<id>" ("" for the opt-in file itself), `line`
 * the sentence players read, `optIn` what the start read from the opt-in file. */
export interface RegistryReplayRow { who: string; line: string; state: string; optIn: boolean }
export interface RegistryReport {
  written: string; generation: number; phase: string; baseOrigin: string; baseWriter: string; verified: boolean;
  /** Whether the archive writer's packages are named (base.journal, since 0.2.0-dev.31.17); empty: nothing to say. */
  journal: string;
  /** Effect replay (registry.json "replay", next release): one row per ShroudForge or EML package the start's journal lists
   * (and per opted-in one it does not); empty: none. */
  replay: RegistryReplayRow[];
  fields: RegistryField[]; conflicts: RegistryConflict[]; refused: RegistryRefusal[]; restart: RegistryRestart;
  entries: { kind: string; registry: string; id: string; name: string; state: string; owner: string; source: string; reason: string }[]; omitted: number; empty: boolean;
  /** Earlier writers left out of field chains: native's truncated.writers plus this view's own 64-writer cut. */
  writersOmitted: number;
  /** The Gate's live side; null: a report without it (a Kiln before the Gate). gateUnreadable: it was there but did not read. */
  gate: RegistryGate | null; gateUnreadable: boolean;
  /** Canonical game functions registry summary and override conflicts; null when absent on older cores or unreadable. */
  gameFunctions: RegistryGameFunctions | null;
  /** Registries Kiln and mods declared (since 0.2.0-dev.32 round 3); the asset registry's entries with a layer and its conflict lines. */
  declared: RegistryDeclared[]; assets: RegistryAsset[]; assetConflicts: string[];
}
function object(x: unknown): ObjectRow {
  if (x === null || typeof x !== "object" || Array.isArray(x)) throw new Error(t("registry.error.malformed", { part: "object" }));
  return x as ObjectRow;
}
function array(x: unknown): unknown[] {
  if (!Array.isArray(x)) throw new Error(t("registry.error.malformed", { part: "list" }));
  return x;
}
function text(x: unknown): string {
  if (typeof x !== "string") throw new Error(t("registry.error.malformed", { part: "text" }));
  // Raw addresses are not Kiln identifiers. Also remove terminal/bidi/zero-width controls that could disguise an owner,
  // and never cut a surrogate pair in half.
  let cut = x.slice(0, REPORT_LIMITS.text);
  if (/[\ud800-\udbff]$/.test(cut)) cut = cut.slice(0, -1);
  const s = cut.replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f\u061c\u200b-\u200f\u202a-\u202e\u2060-\u2064\u2066-\u2069\ufeff]/g, "")
    // a config id as Kiln's own words name it ("config 0x765574f2": a raw map's key, since 0.2.0-dev.32) is no native detail
    .replace(/\b(?:RVA|offset)\s*[:=]?\s*(?:0x[\da-f]+|\d+)\b|(?<!\.)\b0x[\da-f]{6,}\b/gi, (m: string, at: number, all: string) =>
      /^0x[\da-f]{8}$/i.test(m) && /config $/i.test(all.slice(Math.max(0, at - 7), at)) ? m : "[native detail hidden]");
  return s + (x.length > REPORT_LIMITS.text ? "…" : "");
}
function count(x: unknown): number {
  if (!Number.isSafeInteger(x) || (x as number) < 0) throw new Error(t("registry.error.malformed", { part: "count" }));
  return x as number;
}
// A raw member path a mod wrote can sit inside native text attached to a Kiln field (compose.cpp: "... over a's raw path
// ItemDesc.m_stackSize", "items[x].maxStack and raw path X are one place", "raw path \"P\" is inside ...", place_text's
// "items[x].P (raw)", a FieldRef's "items[x].raw:p"). Display text never names one.
const RAW_HIDDEN = "raw path (details hidden)";
export function redactRaw(s: string): string {
  return s
    .replace(/\braw paths? "(?:[^"\\]|\\.)*"(?:\s*(?:and|,)\s*"(?:[^"\\]|\\.)*")*/g, RAW_HIDDEN)
    .replace(/\braw path (?!\(details hidden\))[^\s,;:()"]+/g, RAW_HIDDEN)
    .replace(/[^\s"]*\.raw:[^\s,;:()"]+|[^\s"]+ \(raw\)/g, RAW_HIDDEN);
}
const omitted = (x: unknown): number => x === undefined ? 0 : count(x);
const optional = (x: unknown): string => x === undefined ? "" : text(x);
// A row's entry name (registry.json "displayName", since 0.2.0-dev.32; owner 11-29: rows show the name, the id on a hover):
// "" when the report has none (an older Kiln, no names callback), and the row shows its id as before.
const displayName = (row: ObjectRow): string => typeof row.displayName === "string" ? text(row.displayName).trim() : "";
// A replayed package's stand-in writer (stage.cpp effect replay: mod "replay.sf.<id>" / "replay.eml.<id>", its writer rows
// marked "standIn"); null: not that form. Only ids a standIn row carries are read so: a Kiln mod may have such an id too.
// `packages`: the replay rows' stand-in mod ids -> the package (an id with a capital letter carries a hash in its mod id).
function replayOwner(mod: string, packages?: Map<string, string>): string | null {
  const who = packages?.get(mod);
  const p = who ? /^(shroudforge|eml):(.+)$/.exec(who) : null;
  if (p) return t(p[1] === "eml" ? "registry.replayedEml" : "registry.replayedSf", { id: p[2] });
  const m = /^replay\.(sf|eml)\.(.+)$/.exec(mod);
  return m ? t(m[1] === "eml" ? "registry.replayedEml" : "registry.replayedSf", { id: m[2] }) : null;
}
// An archive-writer package (report.cpp: "shroudforge:<id>", "eml:<id>", "kiln-eml:unattributed",
// "shroudforge-hosted:unattributed") as players read it.
function archiveOwner(who: string): string {
  if (who === "kiln-eml:unattributed") return t("registry.archiveUnattributed");
  if (who === "shroudforge-hosted:unattributed") return t("registry.archiveUnattributedHosted");
  const m = /^(shroudforge|eml):(.+)$/.exec(who);
  return m ? t(m[1] === "eml" ? "registry.emlPackage" : "registry.sfPackage", { id: m[2] }) : who;
}
// An archive-writer row names the entry its package wrote, or (an EML pass's journal, `named: "field"`, next
// release) this field.
function writerKind(kind: string, named?: unknown): string {
  if (kind === "archiveWriter") return t(named === "field" ? "registry.kind.archiveWriterField" : "registry.kind.archiveWriter");
  if (kind === "runtimeWriter") return t("registry.kind.runtimeWriter");  // J3b (sfi R3): a package of kiln mode at run time
  return kind === "drift" ? t("registry.kind.drift") : kind;
}
// base.journal: absent in a report from before 0.2.0-dev.31.17, and nothing to say when the start had no archive writer.
function journalLine(base: ObjectRow): string {
  if (base.journal === undefined) return "";
  const j = object(base.journal), state = text(j.state);
  if (state === "read" && j.writer === "shroudforge")
    return t(j.truncated === true ? "registry.journal.truncatedHosted" : "registry.journal.readHosted", { packages: count(j.packages), entries: count(j.entries) });
  if (state === "read") return t(j.truncated === true ? "registry.journal.truncated" : "registry.journal.read", { packages: count(j.packages), entries: count(j.entries) });
  if (state === "none" && text(base.writer) === "none") return "";
  return t("registry.journal.notNamed", { reason: j.text === undefined ? t(`registry.journal.${state === "stale" || state === "unreadable" ? state : "none"}`) : redactRaw(text(j.text)) });
}
// registry.json "replay": absent before the next release and when the start's journal lists no package.
function replayRows(x: unknown): RegistryReplayRow[] {
  if (x === undefined) return [];
  return array(x).slice(0, REPORT_LIMITS.rows).map(y => {
    const r = object(y), who = text(r.who), state = text(r.state);
    const known = ["recorded", "replayed", "refused", "none"].includes(state) ? state : "none";
    return { who, state: known, optIn: r.optIn === true, line: t("registry.replay.row", {
      who: who ? archiveOwner(who) : t("registry.replay.optIn"),
      state: t(`registry.replay.state.${known}`),
      text: redactRaw(text(r.text)),
    }) };
  });
}
// records: named from kiln.assets' write records (a run-time writer of kiln mode, J3b), not from a journal
function certainty(x: unknown, records = false): string {
  if (x === "named" && records) return t("registry.certainty.namedRecords");
  return t(`registry.certainty.${x === "certain" || x === "named" || x === "bestEffort" ? x : "unknown"}`);
}
const ADVANCED_FIELD = () => t("registry.advancedField");
const unknownField = (field: string) => t("registry.unknownField", { field });

// Values may contain lists/records, but never recursively stringify an untrusted tree wholesale.
function value(x: unknown, leftOut: unknown = 0): string {
  let budget = 128;
  function bounded(v: unknown, depth: number): unknown {
    if (--budget < 0 || depth > 4) return "… omitted";
    if (v === null || typeof v === "boolean") return v;
    if (typeof v === "number") return Number.isFinite(v) ? v : "Invalid number";
    if (typeof v === "string") return text(v);
    if (Array.isArray(v)) {
      const rows = v.slice(0, 16).map(a => bounded(a, depth + 1));
      if (v.length > 16) rows.push(`… ${v.length - 16} omitted`);
      return rows;
    }
    const o = object(v);
    const all = Object.keys(o), keys = all.filter(k => !/^(raw|offset|rva|address|function|gameFunction)$/i.test(k));
    const rows: ObjectRow = Object.create(null);
    for (const k of keys.slice(0, 16)) rows[text(k)] = bounded(o[k], depth + 1);
    if (keys.length > 16) rows["…"] = `${keys.length - 16} omitted`;
    if (all.length > keys.length) rows["… hidden"] = `${all.length - keys.length} hidden`;
    return rows;
  }
  const result = text(JSON.stringify(bounded(x, 0)));
  const n = omitted(leftOut);
  return result + (n ? ` (${n} omitted)` : "");
}

// The native writer caps rows, not bytes (report.cpp: 20,000 fields x 64 writers x 64-entry lists can pass 8 MiB): say
// where the whole file is, rather than only that it is too large.
function checkEnvelope(input: string) {
  if (input.length > REPORT_LIMITS.bytes || new TextEncoder().encode(input).length > REPORT_LIMITS.bytes) throw new Error(t("registry.error.tooLarge"));
  // Work is bounded by the byte cap: JSON.parse is linear in it. What costs memory beyond the text are containers (each
  // object/list is an allocation), so those are capped in proportion to the byte cap: one per 16 bytes. A native report
  // spends far more than that per container (about 60 bytes for a field row), so any real report up to 8 MiB passes, while
  // a document of empty lists/objects meant to inflate memory does not. Separators are not counted (at most one per byte).
  let depth = 0, quoted = false, escape = false, containers = 0;
  for (const c of input) {
    if (quoted) {
      if (escape) escape = false;
      else if (c === "\\") escape = true;
      else if (c === '"') quoted = false;
    } else if (c === '"') quoted = true;
    else if (c === "{" || c === "[") {
      if (++depth > REPORT_LIMITS.depth) throw new Error(t("registry.error.nesting"));
      if (++containers > REPORT_LIMITS.containers) throw new Error(t("registry.error.structure"));
    } else if (c === "}" || c === "]") depth--;
  }
}

export function parseRegistryReport(input: string): RegistryReport {
  checkEnvelope(input);
  let parsed: unknown;
  try { parsed = JSON.parse(input); } catch { throw new Error(t("registry.error.notJson")); }
  const r = object(parsed);
  if (r.format !== 1) throw new Error(t("registry.error.format"));
  const written = text(r.written);
  if (!/^\d{4}-\d\d-\d\dT/.test(written) || !Number.isFinite(Date.parse(written))) throw new Error(t("registry.error.malformed", { part: "timestamp" }));
  const base = object(r.base), regmap = object(r.regmap), totals = object(r.counts), truncated = object(r.truncated);
  if (typeof regmap.verified !== "boolean") throw new Error(t("registry.error.malformed", { part: "regmap.verified" }));
  const fields = array(r.fields), conflicts = array(r.conflicts), refused = array(r.refused), added = array(r.added), removed = array(r.removed);
  let left = 0, total = 0;
  for (const [key, rows] of Object.entries({ fields, conflicts, refused, added, removed })) {
    total += Math.max(count(totals[key]), rows.length);
    left += count(truncated[key]) + Math.max(0, rows.length - REPORT_LIMITS.rows);
  }
  // the stand-in writers' mod ids (writer rows with "standIn", effect replay): a winner or a writer of one names the package
  const standIns = new Set<string>();
  for (const x of fields.slice(0, REPORT_LIMITS.rows))
    for (const y of array(object(x).writers)) {
      const w = object(y);
      if (w.standIn === true && typeof w.mod === "string") standIns.add(w.mod);
    }
  // a run-time writer's place and name ("<registry>[<id>].<field>|shroudforge:<package>"): a conflict line naming it was
  // named from kiln.assets' write records (J3b)
  const runtimeNamed = new Set<string>();
  for (const x of fields.slice(0, REPORT_LIMITS.rows)) {
    const f = object(x);
    for (const y of array(f.writers)) {
      const w = object(y);
      if (w.kind === "runtimeWriter" && typeof w.who === "string") runtimeNamed.add(`${text(f.registry)}[${text(f.id)}].${text(f.field)}|${w.who}`);
    }
  }
  // the replay rows name each package's stand-in mod id ("mod"): its label is the package's own id, whatever the mod id holds
  const packages = new Map<string, string>();
  for (const x of r.replay === undefined ? [] : array(r.replay).slice(0, REPORT_LIMITS.rows)) {
    const p = object(x);
    if (typeof p.mod === "string" && typeof p.who === "string") packages.set(p.mod, p.who);
  }
  // a winner or a line's writer that is a package ("shroudforge:<id>": a run-time writer of kiln mode, J3b) is named as one; a
  // Kiln mod's id has no ':'
  const owner = (x: unknown): string => x === null ? t("registry.baseOwner") : (standIns.has(text(x)) && replayOwner(text(x), packages)) ||
    (/^(shroudforge|eml):[^\s]+$|^(kiln-eml|shroudforge-hosted):unattributed$/.test(text(x)) ? archiveOwner(text(x)) : text(x));
  let launcherWriterCut = 0;
  const seen = new Map<string, number>();
  const fieldRows = fields.slice(0, REPORT_LIMITS.rows).map(x => {
    const f = object(x), b = object(f.base), chain = array(f.writers);
    const skip = Math.max(0, chain.length - REPORT_LIMITS.writers);
    launcherWriterCut += skip;
    const raw = f.raw === true, unknown = !raw && !isKilnField(text(f.registry), text(f.field));
    const rawMap = !raw && f.rawMap === true && isRawMapKey(text(f.registry), text(f.field));
    const field = raw ? ADVANCED_FIELD() : unknown ? unknownField(text(f.field)) : rawMap ? t("registry.rawMapField", { field: text(f.field) }) : text(f.field);
    const place = `${text(f.registry)}|${text(f.id)}|${raw ? "raw" : text(f.field)}`, n = seen.get(place) ?? 0;  // never a raw path
    seen.set(place, n + 1);
    return {
      key: `${place}|${n}`,
      registry: text(f.registry), id: text(f.id), field, applies: text(f.applies), name: displayName(f),
      baseOrigin: text(b.origin), base: value(b.value, b.entriesLeftOut), result: value(f.result, f.resultEntriesLeftOut), winner: owner(f.winner),
      formulaInputs: f.formulaInputs === undefined ? "" : value(f.formulaInputs), rawMap,
      writersOmitted: omitted(f.writersLeftOut) + skip,
      writers: chain.slice(skip).map(x => {
        const w = object(x);
        // an element edit names its element ("entries[3].chance", report.cpp writer_json): shown when the lock knows the
        // list and leaf, so a chain says which element an operation changed
        const element = w.element === undefined || raw ? "" : isKilnField(text(f.registry), text(w.element)) ? text(w.element) : t("registry.elementHidden");
        const kind = text(w.kind), who = optional(w.who);
        return { element, owner: (kind === "archiveWriter" || kind === "runtimeWriter") && who ? archiveOwner(who) : (w.standIn === true && replayOwner(text(w.mod), packages)) || who || optional(w.mod) || t("registry.referenceCheck"), kind: writerKind(kind, w.named), stage: optional(w.stage),
          // an archive-writer package: kiln-eml's journal names the entry (or the field) it wrote, not what it did there
          operation: kind === "archiveWriter" ? t(w.named === "field" ? "registry.archiveOpField" : "registry.archiveOp")
            : w.list !== undefined ? value(w.list, w.listEntriesLeftOut) : w.op !== undefined ? value(w.op, w.opEntriesLeftOut) : t("registry.referenceOp"),
          value: value(w.value, w.valueEntriesLeftOut), certainty: certainty(w.certainty, kind === "runtimeWriter"), certain: w.certainty === "certain",
          rawMap: !raw && typeof w.rawMap === "string" && isRawMapKey(text(f.registry), w.rawMap) ? w.rawMap : "",
          generation: generationLabel(w.generation),
          stacked: w.base === "game" ? t("registry.stacked", { game: value(w.gameValue), stacked: value(w.stacked) }) : "" };
      }),
      mixed: chain.some(x => object(x).generation === 1) && chain.some(x => { const w = object(x); return w.generation !== 1 && ["registry", "oldPatch", "oldPack", "code"].includes(text(w.kind)); }),
    };
  });
  const refusedRows = refused.slice(0, REPORT_LIMITS.rows).map(x => {
    // Only a refusal the runtime marks raw (an Advanced-tier raw path, report.cpp) is redacted. A name the lock does not
    // know (a typo, or a field of a newer Kiln) is what the author wrote, and the reason is the one thing they can act on.
    const f = object(x), field = optional(f.field), registry = optional(f.registry), reason = redactRaw(text(f.reason));
    const raw = f.raw === true;
    const unknown = !raw && !!field && !isKilnField(registry, field);
    const place = [registry, optional(f.id), field].filter(Boolean).join(" · ");
    // a name stands for the id (never on a hidden or an unknown field's row, whose label stays as it is)
    const name = raw || unknown || !optional(f.id) ? "" : displayName(f);
    return { owner: text(f.mod), field: raw ? ADVANCED_FIELD() : unknown ? unknownField(place) : place, registry, id: optional(f.id), name, place: raw ? "" : field,
      stage: text(f.stage), reason: raw ? `${reason.startsWith("RestartRequired:") ? "RestartRequired: " : reason.startsWith("Unproven:") ? "Unproven: " : ""}${t("registry.advancedReason")}` : reason };
  });
  const restartRows = refusedRows.filter(x => x.reason.startsWith(RESTART_TOKEN));
  // the Gate's members: each read on its own, so a member this launcher cannot read leaves the definitions and the other
  // members readable
  let gate: RegistryGate | null = null, gateUnreadable = false, gameFunctions: RegistryGameFunctions | null = null,
    declared: RegistryDeclared[] = [], assets: RegistryAsset[] = [], assetConflicts: string[] = [];
  const member = (read: () => void) => {
    try {
      read();
    } catch {
      gateUnreadable = true;
    }
  };
  member(() => { gate = r.gate === undefined ? null : gateSection(r); });
  member(() => { gameFunctions = r.gameFunctions === undefined ? null : gameFunctionsSection(r.gameFunctions); });
  member(() => { declared = r.declared === undefined ? [] : declaredRows(r.declared); });
  member(() => { if (r.assets !== undefined) [assets, assetConflicts] = assetRows(r.assets); });
  return {
    gate, gateUnreadable, gameFunctions, declared, assets, assetConflicts,
    written, generation: count(r.generation), phase: text(r.phase), baseOrigin: text(base.origin), baseWriter: text(base.writer), verified: regmap.verified,
    restart: { total: Math.max(totals.restartRequired === undefined ? 0 : count(totals.restartRequired), restartRows.length), rows: restartRows },
    journal: journalLine(base),
    replay: replayRows(r.replay),
    fields: fieldRows, writersOmitted: omitted(truncated.writers) + launcherWriterCut,
    conflicts: conflicts.slice(0, REPORT_LIMITS.rows).map(x => {
      const c = object(x), field = text(c.field);
      const registry = text(c.registry), prefix = `${registry}[${text(c.id)}].`;
      const raw = c.raw === true || !field.startsWith(prefix), own = field.slice(prefix.length), unknown = !raw && !isKilnField(registry, own);
      // a raw map key's own chain (no named field takes part): labelled raw map; c.rawMap names it too, which is no second name
      const keyed = !raw && !unknown && isRawMapKey(registry, own);
      return { field: raw ? ADVANCED_FIELD() : unknown ? unknownField(field) : keyed ? t("registry.rawMapField", { field }) : field, kind: text(c.kind),
        registry, id: text(c.id), name: raw || unknown ? "" : displayName(c), place: raw || unknown ? "" : keyed ? t("registry.rawMapField", { field: own }) : own,
        winner: owner(c.winner), loser: c.loser === null ? t("registry.noOwner") : owner(c.loser),
        certainty: certainty(c.certainty, [c.winner, c.loser].some(p => typeof p === "string" && runtimeNamed.has(`${field}|${p}`))),
        certain: c.certainty === "certain", text: raw ? t("registry.advancedConflict") : redactRaw(text(c.text)),
        rawMap: !raw && !keyed && typeof c.rawMap === "string" && isRawMapKey(registry, c.rawMap) ? c.rawMap : "" };
    }),
    refused: refusedRows,
    entries: [added, removed].flatMap((rows, index) => rows.slice(0, REPORT_LIMITS.rows).map(x => {
      const e = object(x);
      const state = typeof e.state === "string" && ["pendingWorld", "registered", "hidden", "disabled"].includes(e.state) ? e.state : "";
      return { kind: index === 0 ? t("registry.added") : t("registry.removed"), registry: text(e.registry), id: text(e.id), name: displayName(e), state,
        owner: optional(e.mod), source: optional(e.source), reason: redactRaw(optional(e.reason)) };
    })),
    omitted: left, empty: total === 0,
  };
}

// ---- the Gate's members (registry.json, since 0.2.0-dev.32 round 3: native report.cpp gate_members) ----
const generationLabel = (g: unknown): string => t(g === 1 ? "registry.generationNew" : "registry.generationOld");
const num = (x: unknown): number => x === undefined ? 0 : count(x);
const pick = (x: unknown, known: string[], fallback: string): string => typeof x === "string" && known.includes(x) ? x : fallback;
function writerKindText(kind: string, cadence: unknown): string {
  const hold = /^hold:(pin|min|max|range)$/.exec(kind);
  if (hold) return t("registry.gate.hold", { hold: t(`registry.gate.${hold[1]}`), cadence: t(`registry.gate.${pick(cadence, ["step", "change", "inline"], "step")}`) });
  return t(`registry.gate.${pick(kind, ["once", "action", "list"], "once")}`);
}
function gateSection(r: ObjectRow): RegistryGate {
  const g = object(r.gate), c = object(g.counts);
  const worlds = Object.entries(g.worlds === undefined ? {} : object(g.worlds)).flatMap(([side, x]) => {
    const w = object(x);
    if (!num(w.turns) && !num(w.holds) && !num(w.queued)) return [];
    return [t("registry.gate.world", { side: text(side), step: num(w.step), turns: num(w.turns), queued: num(w.queued), us: num(w.turnUsLast), max: num(w.turnUsMax), lag: num(w.holdLag) })];
  });
  const live = (r.instance === undefined ? [] : array(r.instance)).slice(0, REPORT_LIMITS.rows).map((x, i) => {
    const row = object(x), place = `${text(row.registry)}.${text(row.field)}`;
    return { key: `${place}|${i}`, place, detail: t("registry.gate.liveRow", { keys: num(row.keys), changes: num(row.gameChanges) }),
      writers: array(row.writers).slice(0, REPORT_LIMITS.writers).map(y => {
        const w = object(y);
        return { who: text(w.who), text: t("registry.gate.writer", { kind: writerKindText(text(w.kind), w.cadence), generation: generationLabel(w.generation), keys: num(w.keys),
          removal: t(`registry.gate.${pick(w.removal, ["revert", "keep"], "revert")}`) })
          + (w.removed === true ? ` · ${t("registry.gate.writerRemoved")}` : "") };
      }) };
  });
  const outcomes = ["reverted", "kept", "drifted", "parked", "dropped", "released", "pending", "uncertain", "restored", "unpatched", "other"];
  const removals = (g.removals === undefined ? [] : array(g.removals)).slice(0, REPORT_LIMITS.rows).map(x => {
    const m = object(x), ref = text(m.ref);
    // a raw entry's removal ("raw[<symbol, game path or address>]", gate_core.cpp removed_row): what became of it, never where
    // it was (as the raw section)
    return { text: t("registry.gate.removalRow", { mod: text(m.mod), ref: ref.startsWith("raw[") ? t("registry.gate.rawTitle") : redactRaw(ref),
      outcome: t(`registry.gate.outcome.${pick(m.outcome, outcomes.filter(o => o !== "other"), "unrecognized")}`) }),
      who: m.who === undefined ? "" : t("registry.gate.changedBy", { who: text(m.who) }), detail: m.detail === undefined ? "" : redactRaw(text(m.detail)) };
  });
  const events = [
    ...(r.events === undefined ? [] : array(r.events)).slice(0, REPORT_LIMITS.rows).map(x => {
      const e = object(x);
      return { title: t("registry.gate.event", { event: text(e.event), field: optional(e.field) }), writers: array(e.writers).slice(0, REPORT_LIMITS.writers).map(y => {
        const w = object(y), by = w.overriddenBy === undefined ? "" : ` · ${t("registry.gate.overridden", { count: num(w.overridden), by: text(w.overriddenBy) })}`;
        return t("registry.gate.eventWriter", { who: text(w.who), writes: num(w.writes) }) + by;
      }) };
    }),
    ...(r.actions === undefined ? [] : array(r.actions)).slice(0, REPORT_LIMITS.rows).map(x => {
      const a = object(x);
      return { title: t("registry.gate.actionRow", { action: text(a.action) }), writers: array(a.writers).slice(0, REPORT_LIMITS.writers).map(y => {
        const w = object(y);
        return [t("registry.gate.actionWriter", { who: text(w.who), calls: num(w.calls) }),
          num(w.noted) ? t("registry.gate.noted", { count: num(w.noted) }) : "", num(w.refused) ? t("registry.gate.refusedCalls", { count: num(w.refused) }) : ""].filter(Boolean).join(" · ");
      }) };
    }),
  ];
  // raw entries: who and what kind, never where (a game path, a symbol or an address is native detail)
  const raw = (r.raw === undefined ? [] : array(r.raw)).slice(0, REPORT_LIMITS.rows).map(x => {
    const w = object(x);
    return { text: t("registry.gate.rawRow", { who: text(w.who), kind: t(w.kind === "patch" ? "registry.gate.rawPatch" : "registry.gate.rawWrite"),
      generation: generationLabel(w.generation), class: optional(w.class) }),
      covered: typeof w.covered === "string" && w.covered && isKilnField(w.covered.split(".")[0], w.covered.split(".").slice(1).join("."))
        ? t("registry.gate.rawCovered", { field: text(w.covered) }) : "",
      outcome: redactRaw(optional(w.outcome)) };
  });
  const loaders = (r.loaders === undefined ? [] : array(r.loaders)).slice(0, REPORT_LIMITS.rows).map(x => {
    const l = object(x), packages = l.packages === undefined ? [] : array(l.packages).slice(0, 64).map(text);
    return l.how === "outside"
      ? { text: t("registry.gate.outside", { loader: text(l.loader) }), ownCode: false, detail: redactRaw(optional(l.detail)) }
      : { text: t("registry.gate.hosted", { loader: text(l.loader), packages: packages.join(", ") || "-" }), ownCode: l.ownCode === "bestEffort", detail: "" };
  });
  // rows left out (review-gate-g14): the native report's at its cap, and the ones past this view's limit
  const cut = g.truncated === undefined ? {} : object(g.truncated);
  const lists: [unknown, string][] = [[r.instance, "instance"], [g.removals, "removals"], [r.events, "events"], [r.actions, "actions"],
    [r.raw, "raw"], [r.loaders, "loaders"]];
  const omitted = lists.reduce((n, [rows, name]) => n + num(cut[name]) + (Array.isArray(rows) ? Math.max(0, rows.length - REPORT_LIMITS.rows) : 0), 0);
  return { read: text(g.written), holdsEnabled: g.holdsEnabled !== false, holds: num(c.holds), holdMods: num(c.holdMods), once: num(c.once),
    worlds, live, removals, events, raw, loaders, omitted };
}
function declaredRows(x: unknown): RegistryDeclared[] {
  return array(x).slice(0, REPORT_LIMITS.rows).map(y => {
    const d = object(y), refused = d.refused === undefined ? [] : array(d.refused).slice(0, 16).map(z => redactRaw(text(z)));
    return { text: d.registry === undefined ? `${text(d.declaredBy)} · ${optional(d.source)}`
      : t("registry.gate.declaredRow", { registry: text(d.registry), version: optional(d.version), by: text(d.declaredBy), fields: num(d.fields), entries: num(d.entries) }), refused };
  });
}
function assetRows(x: unknown): [RegistryAsset[], string[]] {
  const a = object(x);
  const entries = array(a.entries).slice(0, REPORT_LIMITS.rows).map(y => {
    const e = object(y);
    return { text: t("registry.gate.assetRow", { asset: text(e.id), kind: text(e.kind), winner: e.winner === null ? t("registry.baseOwner") : text(e.winner) }),
      layers: array(e.layers).slice(0, REPORT_LIMITS.writers).map(z => {
        const l = object(z);
        return t("registry.gate.assetLayer", { who: text(l.who), generation: generationLabel(l.generation) }) + (l.served === true ? ` · ${t("registry.gate.assetServed")}` : "");
      }) };
  });
  const conflicts = array(a.conflicts).slice(0, REPORT_LIMITS.rows).map(y => {
    const c = object(y);
    return t("registry.gate.assetConflict", { asset: text(c.asset), text: redactRaw(text(c.text)) });
  });
  return [entries, conflicts];
}
function gameFunctionsSection(x: unknown): RegistryGameFunctions {
  const gf = object(x);
  const c = gf.counts === undefined ? {} : object(gf.counts);
  const rawFuncs = gf.functions === undefined ? [] : array(gf.functions);
  const rawConflicts = gf.conflicts === undefined ? [] : array(gf.conflicts);
  const cut = gf.truncated === undefined ? {} : object(gf.truncated);
  // never pass native rva or symbol into React; redact any raw address or path inside display strings
  const functions = rawFuncs.slice(0, REPORT_LIMITS.rows).map(y => {
    const f = object(y);
    const subscribers = f.subscribers === undefined ? 0 : Array.isArray(f.subscribers) ? f.subscribers.length : count(f.subscribers);
    return {
      id: redactRaw(text(f.id)),
      name: typeof f.displayName === "string" ? redactRaw(text(f.displayName)).trim() : "",
      side: optional(f.side),
      stability: optional(f.stability),
      state: optional(f.state),
      hooked: f.hooked === true,
      subscribers,
    };
  });
  const conflicts = rawConflicts.slice(0, REPORT_LIMITS.rows).map(y => {
    const row = object(y);
    const rawLosers = row.losers === undefined ? [] : array(row.losers);
    const losers = rawLosers.slice(0, REPORT_LIMITS.writers).map(item => {
      if (typeof item === "string") return redactRaw(text(item)).trim();
      const lo = object(item);
      return typeof lo.owner === "string" ? redactRaw(text(lo.owner)).trim() : "";
    }).filter(Boolean);
    return {
      id: redactRaw(text(row.function)),
      name: typeof row.displayName === "string" ? redactRaw(text(row.displayName)).trim() : "",
      kind: redactRaw(row.kind === undefined ? "override" : text(row.kind)),
      winner: redactRaw(text(row.winner)),
      losers,
    };
  });
  const omitted = num(cut.functions) + num(cut.conflicts)
    + Math.max(0, rawFuncs.length - REPORT_LIMITS.rows)
    + Math.max(0, rawConflicts.length - REPORT_LIMITS.rows);
  return {
    registered: num(c.registered),
    resolved: num(c.resolved),
    hooked: num(c.hooked),
    subscribers: num(c.subscribers),
    overrides: num(c.overrides),
    conflictsCount: Math.max(num(c.conflicts), rawConflicts.length),
    faults: num(c.faults),
    functions,
    conflicts,
    omitted,
  };
}

/** No PID equality: the native report has a Windows PID even under Proton. Never call a snapshot live telemetry. */
export function reportFreshness(written: string, status?: { running: boolean; started?: string | null }, now = Date.now()): string | null {
  const at = Date.parse(written);
  if (!Number.isFinite(at) || at > now + 60_000) return t("registry.fresh.clock");
  if (!status) return t("registry.fresh.process");
  if (!status.running) return t("registry.fresh.stopped");
  if (status.started && at < Date.parse(status.started)) return t("registry.fresh.previousStart");
  if (now - at > 86_400_000) return t("registry.fresh.old");
  if (!status.started || !Number.isFinite(Date.parse(status.started))) return t("registry.fresh.start");
  return null;
}

// SPDX-License-Identifier: MIT
// The character look lists the launcher's appearance pickers show (the save editor's Appearance tab and the server
// character profile editor), made offline from Kiln's own extracted game data: Kiln.Visuals' shipped table
// managed/services/Kiln.Visuals/Data/character-looks.tsv (tools/kfc `character-looks`, from a client's
// CharacterPresetCollection and FbUiBundle.characterCustomizationOptions; docs/kiln/services/appearance.md). Never from a
// running game. One table per game build the TSV was made from; the launcher picks the table of the selected install's
// build, else the newest older one, else the newest (src/editor/kiln/looks.js). The game's own body parts (the items a
// Kiln look layer's Parts may name, by slot) come from Kiln.Visuals' Data/character-parts.tsv (tools/kfc).
//
//   bun scripts/gen-character-looks.ts            writes src/editor/data/character-looks.json
//   bun scripts/gen-character-looks.ts --check    exit 1 when the committed file is not what the TSV makes
//
// A new game build with new looks: run `kfc character-looks --build <steam build>` (Kiln.Visuals' table), then this.
// scripts/gen-character-looks.test.ts fails while the two disagree.
import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const ROOT = join(import.meta.dir, "..", "..");
export const TSV = join(ROOT, "managed/services/Kiln.Visuals/Data/character-looks.tsv");
export const OUT = join(ROOT, "launcher/src/editor/data/character-looks.json");
export const PARTS_TSV = join(ROOT, "managed/services/Kiln.Visuals/Data/character-parts.tsv");

type Row = { kind: string; n: number; id: string; knowledge: string; extra: string[] };
export interface LookTable {
  build: number | null;
  svn: number | null;
  presets: { n: number; id: string; body: number; voice: string; hair: string; beard: string; hairColor: string;
    beardColor: string; skin: string; eyeBrows: string; eyes: string }[];
  colors: Record<"skin" | "hair" | "eyes" | "eyebrows", { n: number; id: string; swatch: string; knowledge?: string }[]>;
  voices: { n: number; id: string }[];
  hairstyles: { n: number; id: string; name: string; knowledge?: string }[];
  beards: { n: number; id: string; name: string; knowledge?: string }[];
}
/** The game's body parts by Kiln.Visuals BodyPartSlot name, in the table's order: {n, id, name (DisplayNames.Looks)}. */
export type LookParts = Record<string, { n: number; id: string; name: string }[]>;
export interface LookData { source: string; tables: LookTable[]; parts?: LookParts }

// ---- the name Kiln derives from a looks item's debug name (managed/Kiln.Api/DisplayNames.cs, Looks/StyleWords/Word):
// "VC_Hair_01_02_pony_bun" is "Hair: Pony Bun". The game has no text of its own for these items; Kiln.Items names them so.
const COMPOUNDS: Record<string, string> = {
  chincurtain: "Chin Curtain", muttonchops: "Mutton Chops", circlebeard: "Circle Beard", soulpatch: "Soul Patch",
  longtied: "Long Tied", frenchcrop: "French Crop", spacebuns: "Space Buns", widelong: "Wide Long", hightop: "High Top",
  haircap: "Hair Cap", sideparting: "Side Parting",
};
const NOISE = new Set(["loot", "crafting", "dummy", "unused", "placeholder"]);
const NOISE_PART = /^(AG\d+|hook[A-Za-z]*|WIP|OLD|(?:[Bb][Oo][Ss][Ss])?[Hh][Ee][Aa][Ll][Tt][Hh][Bb][Aa][Rr]|Gen\d+|[Dd][Ee][Pp][Rr][Ee][Cc][Aa][Tt][Ee][Dd]|[Bb][Aa][Cc][Kk][Uu][Pp]|\d+k|REWARD)$/;
const CAMEL = /[A-Z]{2,}(?=[A-Z][a-z]|\d|$)|[A-Z]?[a-z]+|[A-Z]+|\d+/g;
const ROMAN = /^(?=[IVXLC]+$)C{0,3}(XC|XL|L?X{0,3})(IX|IV|V?I{0,3})$/;
const SIZE = /^\d+(m|cm|x\d+)$/i;
const isNumber = (t: string) => /^[0-9]+$/.test(t);
const isHexId = (t: string) => /^0[xX][0-9a-fA-F]+$/.test(t) || (/^[0-9a-fA-F]{8}$/.test(t) && /[0-9]/.test(t));
const isTier = (t: string) => t.length === 2 && (t[0] === "T" || t[0] === "t") && /[0-9]/.test(t[1]);
const isHandedness = (t: string) => t.length >= 2 && (t.at(-1) === "H" || t.at(-1) === "h") && /^[0-9]*$/.test(t.slice(0, -1));
function word(t: string) {
  if (isHexId(t) || SIZE.test(t)) return t.toLowerCase();
  if (isHandedness(t) || isTier(t)) return t.toUpperCase();
  const upper = !/[a-z]/.test(t);
  if (upper && (ROMAN.test(t) || t.length <= 3)) return t;
  if (upper) return t[0] + t.slice(1).toLowerCase();
  return t[0].toUpperCase() + t.slice(1);
}
function styleWords(part: string): string[] {
  const out: string[] = [];
  for (const m of part.match(CAMEL) ?? []) {
    if (isNumber(m)) continue;
    const compound = COMPOUNDS[m.toLowerCase()];
    if (compound) out.push(...compound.split(" "));
    else out.push(word(m.toLowerCase()));
  }
  return out;
}
/** DisplayNames.Looks: "<Part>: <Style>", the part alone when no style is left; null for a name that is not VC_. */
export function looksName(debug: string): string | null {
  if (debug.length < 4 || !/^VC_/i.test(debug)) return null;
  const parts = debug.slice(3).split(/[_\-\s.:/\\]+/).filter((p) => p.length > 0);
  if (!parts.length) return null;
  const first = parts[0].replace(/[0-9]+$/, "");
  if (!first) return null;
  const body = first.toLowerCase() === "body" && parts.length > 1;
  const part = styleWords(body ? parts[1] : first).join(" ");
  const style: string[] = [];
  for (const p of parts.slice(body ? 2 : 1))
    if (!isNumber(p) && !NOISE_PART.test(p)) for (const w of styleWords(p)) if (!NOISE.has(w.toLowerCase())) style.push(w);
  if (!part) return null;
  if (!style.length) return body ? `Body: ${part}` : part;
  return `${part}: ${style.join(" ")}`;
}

// ---- the table ----
const hex = (s: string) => {
  if (!/^[0-9a-fA-F]{8}$/.test(s)) throw new Error(`character-looks: not an 8-digit hex id: ${s}`);
  return s.toLowerCase();
};
const locked = (k: string) => (hex(k) === "00000000" ? {} : { knowledge: hex(k) });

export function build(tsv: string, source = "managed/services/Kiln.Visuals/Data/character-looks.tsv", partsTsv: string | null = null): LookData {
  const rows: Row[] = [];
  let build: number | null = null, svn: number | null = null;
  for (const raw of tsv.split("\n")) {
    const line = raw.replace(/\r$/, "");
    if (!line) continue;
    if (line.startsWith("#")) {
      build ??= Number(/client (\d+)/.exec(line)?.[1]) || null;
      svn ??= Number(/svn=(\d+)/.exec(line)?.[1]) || null;
      continue;
    }
    const f = line.split("\t");
    if (f.length < 4 || !/^\d+$/.test(f[1])) continue;
    rows.push({ kind: f[0], n: Number(f[1]), id: hex(f[2]), knowledge: f[3], extra: f.slice(4) });
  }
  const of = (kind: string) => rows.filter((r) => r.kind === kind);
  const table: LookTable = {
    build, svn,
    presets: of("preset").map((r) => {
      const [body, voice, hair, beard, hairColor, beardColor, skin, eyeBrows, eyes] = r.extra;
      if (body !== "female" && body !== "male") throw new Error(`character-looks: preset ${r.id} has body ${body}`);
      return { n: r.n, id: r.id, body: body === "male" ? 1 : 0, voice: hex(voice), hair: hex(hair), beard: hex(beard),
        hairColor: hex(hairColor), beardColor: hex(beardColor), skin: hex(skin), eyeBrows: hex(eyeBrows), eyes: hex(eyes) };
    }),
    colors: Object.fromEntries((["skin", "hair", "eyes", "eyebrows"] as const).map((k) =>
      [k, of(k).map((r) => ({ n: r.n, id: r.id, swatch: hex(`00${r.extra[0]}`).slice(2), ...locked(r.knowledge) }))])) as LookTable["colors"],
    voices: of("voice").map((r) => ({ n: r.n, id: r.id })),
    hairstyles: of("hairstyle").map((r) => ({ n: r.n, id: r.id, name: looksName(r.extra[0] ?? "") ?? "", ...locked(r.knowledge) })),
    beards: of("beard").map((r) => ({ n: r.n, id: r.id, name: looksName(r.extra[0] ?? "") ?? "", ...locked(r.knowledge) })),
  };
  if (!table.presets.length || !table.colors.skin.length || !table.hairstyles.length) throw new Error("character-looks: the table is empty");
  return { source, tables: [table], ...(partsTsv != null ? { parts: buildParts(partsTsv) } : {}) };
}

// the part TSV's slot words as Kiln.Visuals' BodyPartSlot names them
const PART_SLOTS: Record<string, string> = { head: "Head", neck: "Neck", collar: "Collar", chest: "Chest", waist: "Waist", crotch: "Crotch",
  upperarms: "UpperArms", lowerarms: "LowerArms", hands: "Hands", upperlegs: "UpperLegs", lowerlegs: "LowerLegs", feet: "Feet" };

/** The body parts of Data/character-parts.tsv (`part  number  id  debugName` rows). */
export function buildParts(tsv: string): LookParts {
  const out: LookParts = {};
  for (const raw of tsv.split("\n")) {
    const line = raw.replace(/\r$/, "");
    if (!line || line.startsWith("#")) continue;
    const f = line.split("\t");
    const slot = PART_SLOTS[f[0]?.toLowerCase() ?? ""];
    if (!slot || !/^\d+$/.test(f[1] ?? "")) throw new Error(`character-parts: bad row ${JSON.stringify(line)}`);
    (out[slot] ??= []).push({ n: Number(f[1]), id: hex(f[2]), name: looksName(f[3] ?? "") ?? "" });
  }
  if (!out.Head?.length) throw new Error("character-parts: no heads");
  return out;
}

/** One entry per line, as the TSV has one row per line (small diffs when a game update adds looks). */
export function render(data: LookData) {
  const rows = (list: object[], pad: string) => `[\n${list.map((o) => `${pad}  ${JSON.stringify(o)}`).join(",\n")}\n${pad}]`;
  const table = (t: LookTable) => [
    `    "build": ${JSON.stringify(t.build)}`, `    "svn": ${JSON.stringify(t.svn)}`,
    `    "presets": ${rows(t.presets, "    ")}`,
    `    "colors": {\n${Object.entries(t.colors).map(([k, v]) => `      ${JSON.stringify(k)}: ${rows(v, "      ")}`).join(",\n")}\n    }`,
    `    "voices": ${rows(t.voices, "    ")}`, `    "hairstyles": ${rows(t.hairstyles, "    ")}`, `    "beards": ${rows(t.beards, "    ")}`,
  ].join(",\n");
  const parts = data.parts
    ? `,\n  "parts": {\n${Object.entries(data.parts).map(([k, v]) => `    ${JSON.stringify(k)}: ${rows(v, "    ")}`).join(",\n")}\n  }`
    : "";
  return `{\n  "source": ${JSON.stringify(data.source)},\n  "tables": [\n${data.tables.map((t) => `   {\n${table(t)}\n   }`).join(",\n")}\n  ]${parts}\n}\n`;
}

if (import.meta.main) {
  const text = render(build(readFileSync(TSV, "utf8"), undefined, readFileSync(PARTS_TSV, "utf8")));
  if (process.argv.includes("--check")) {
    let now = "";
    try { now = readFileSync(OUT, "utf8"); } catch { /* missing */ }
    if (now !== text) {
      console.error(`${OUT} is not what ${TSV} makes: run bun scripts/gen-character-looks.ts`);
      process.exit(1);
    }
  } else {
    writeFileSync(OUT, text);
    console.log(`wrote ${OUT}`);
  }
}

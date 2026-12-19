// A character look -> what the 3D preview draws (src/editor/kiln/look-parts.js), against REAL game data on the PC. Every
// test here is skipped unless its environment variable names the data, so the runners (and CI) skip them; real game
// data never leaves the PC and nothing here is committed from it. Run on the PC only (tools/run exec --need local-fs):
//   KILN_CHAR_STUDY=<dev33/out/char-preview-study>  the study's reads: kfc/collection.json (every CharacterPreset and
//                   colour preset), kfc/ui-options.json (the creator's order), spike/assets/<look>/scene.json (the spike's
//                   resolved looks: mask, parts, their models' blend shapes and the ones it raised)
//   KILN_CHARACTER_INDEX=<character-assets/index.json>  lane 1's whole index (dev33/out/char3d-art/FORMAT.md): every
//                   creator preset x body type x head jaw x beard, as the synthetic matrix in unit/look-parts.test.ts
import { expect, test } from "bun:test";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
// @ts-ignore: browser module
import * as P from "../src/editor/kiln/look-parts.js";
// @ts-ignore: browser module
import { lookCatalog, withPreset } from "../src/editor/kiln/looks.js";

const STUDY = process.env.KILN_CHAR_STUDY ?? "";
const INDEX = process.env.KILN_CHARACTER_INDEX ?? "";
const json = (p: string) => JSON.parse(readFileSync(p, "utf8"));
const catalog = lookCatalog(null);
type Creator = { n: number; id: number; body: number; voice: number; hair: number; beard: number; skin: number; hairColor: number; beardColor: number; eyes: number; eyeBrows: number };
const creator = catalog.creatorPresets as Creator[];
const blank = { body: 1, voice: 0, preset: 0, hair: 0, beard: 0, hairColor: 0, beardColor: 0, skin: 0, eyeBrows: 0, eyes: 0, newProportions: true };
const lookOf = (c: Creator) => withPreset({ ...blank }, c.id, catalog);
const v = (x: { value?: number } | number | undefined) => (typeof x === "number" ? x : x?.value ?? 0) >>> 0;

// CharacterPreset: its numeric ids (presetId, the parts, the colours, the voice) and the same as GUIDs in `references`
const PAIRS: [string, string][] = [["head", "head"], ["hair", "hair"], ["beard", "beard"], ...["neck", "collar", "chest", "waist", "crotch",
  "upperArms", "lowerArms", "hands", "upperLegs", "lowerLegs", "feet", "armourHead", "armourUpperBody", "armourArms", "armourLowerBody",
  "armourFeet"].map((s) => [s, s] as [string, string]), ["hairColorPresetId", "hairColor"], ["beardColorPresetId", "beardColor"],
  ["skinColorPresetId", "skinColorReference"], ["eyeBrowColorPresetId", "eyeBrowColorReference"], ["eyeColorPresetId", "eyeColorReference"],
  ["voicePackId", "voicePackId"]];

test.skipIf(!STUDY)("study: every preset's ids are FNV-1a-32 of its GUIDs (the reader's GUID path on the game's own data)", () => {
  const col = json(join(STUDY, "kfc/collection.json"));
  expect(col.presets.length).toBeGreaterThanOrEqual(25);
  let n = 0;
  for (const p of col.presets) for (const [id, ref] of PAIRS) {
    const g = p.references?.[ref];
    if (typeof g !== "string") continue;
    expect(P.guidId(g)).toBe(v(p[id]));
    n++;
  }
  console.log(`study: ${col.presets.length} presets, ${n} references checked`);
  expect(n).toBeGreaterThan(col.presets.length * 10);
});

test.skipIf(!STUDY)("study: the editor's creator presets are the game's (body, styles, colours, voice), and the reader reads them", () => {
  const col = json(join(STUDY, "kfc/collection.json"));
  const ix = P.readIndex({ presets: col.presets, colors: col.colors });
  expect(ix.presets.size).toBe(col.presets.length);
  expect(ix.colors.size).toBe(col.colors.length);
  for (const c of creator) {
    const p = ix.presets.get(c.id >>> 0);
    expect(p).toBeTruthy();
    expect(p.body).toBe(c.body);
    expect(p.parts.hair ?? 0).toBe(c.hair >>> 0);
    expect(p.parts.beard ?? 0).toBe(c.beard >>> 0);
    expect(p.colors).toEqual({ skin: c.skin >>> 0, hair: c.hairColor >>> 0, beard: c.beardColor >>> 0, eyes: c.eyes >>> 0, eyeBrows: c.eyeBrows >>> 0 });
    const raw = col.presets.find((x: { presetId: { value: number } }) => v(x.presetId) === c.id >>> 0);
    expect(v(raw.voicePackId)).toBe(c.voice >>> 0);
  }
  // the creator's order (ui-options.json presetObject GUIDs): when they are the presets' own ids, it is the editor's
  const ui = json(join(STUDY, "kfc/ui-options.json"));
  const order = (ui.presets as { presetObject: string }[]).map((x) => P.guidId(x.presetObject));
  const known = order.filter((id) => ix.presets.has(id)).length;
  console.log(`study: ui-options presets ${order.length} (${known} by preset id), creator presets ${creator.length}, collection ${col.presets.length}`);
  if (known === order.length) expect(order).toEqual(creator.map((c) => c.id >>> 0));
  // colours: the creator's hair colours draw through a gradient, the skin, eye and eyebrow colours through tint bytes
  for (const id of (catalog.lists.hair as { id: number }[]).map((x) => x.id)) {
    expect(ix.colors.get(id >>> 0)?.gradient).toBeTruthy();
  }
  for (const list of ["skin", "eyes", "eyebrows"]) for (const { id } of catalog.lists[list] as { id: number }[]) {
    const c = ix.colors.get(id >>> 0);
    expect(c?.tint?.length).toBe(3);
    expect(c.tint.every((b: number) => Number.isInteger(b) && b >= 0 && b <= 255)).toBe(true);
  }
});

test.skipIf(!STUDY)("study: the spike's looks: the morph rule (the slot's mask, flag order) raises what the spike raised; the colours match", () => {
  const col = json(join(STUDY, "kfc/collection.json"));
  const ix = P.readIndex({ presets: col.presets, colors: col.colors });
  const dir = join(STUDY, "spike/assets");
  const looks = readdirSync(dir).filter((d) => existsSync(join(dir, d, "scene.json")));
  expect(looks.length).toBeGreaterThan(0);
  let parts = 0;
  for (const l of looks) {
    const s = json(join(dir, l, "scene.json"));
    const mask = new Set<string>(s.mask);
    for (const p of s.parts) {
      const want = [...p.activeBlendShapes].sort((a: string, b: string) => P.BLEND_FLAGS.indexOf(a) - P.BLEND_FLAGS.indexOf(b));
      expect({ look: l, slot: p.slot, morphs: P.morphsOf(p.blendShapes, p.slot, mask) }).toEqual({ look: l, slot: p.slot, morphs: want });
      parts++;
    }
    // the look's colours as resolveModel reads them from the preset (the spike drew the preset's)
    const presetId = v(s.presetId) || P.idOf(s.presetId);
    const c = creator.find((x) => x.id >>> 0 === presetId);
    if (!c) continue;
    const m = P.resolveModel({ look: lookOf(c) }, ix);
    expect(m.gender).toBe(s.gender === "female" || s.gender === "Female" ? "female" : "male");
    expect(P.hex8(m.colors.skin.id)).toBe(s.colours.skin.id);
    expect(P.hex8(m.colors.eyes.id)).toBe(s.colours.eyes.id);
    expect(P.hex8(m.colors.eyeBrows.id)).toBe(s.colours.eyebrows.id);
    expect(P.hex8(m.colors.hair.id)).toBe(s.colours.hair.id);
    // the tint is the colour's bytes (study 3.5): round(clamp(linear) x 255) of what the spike read
    expect(m.colors.skin.bytes).toEqual(s.colours.skin.linear.map((x: number) => Math.round(Math.min(1, Math.max(0, x)) * 255)));
  }
  console.log(`study: ${looks.length} spike looks, ${parts} parts' morphs checked`);
});

// ---- lane 1's whole index (FORMAT.md) ----

test.skipIf(!INDEX)("index: every creator preset x body type x beard x head jaw resolves with no fallback, to files the index names", () => {
  const raw = json(INDEX);
  const root = dirname(INDEX);
  expect(Math.trunc(Number(raw.format))).toBe(1);
  const ix = P.readIndex(raw);
  // the index's model-choice table is the client's (FORMAT.md rule 3: shield on the upper body and the arms only)
  expect(ix.slots.size).toBeGreaterThanOrEqual(19);
  for (const s of ix.slots.keys()) for (const hides of [[], ["Shield"]]) expect(P.slotMask(s, hides, ix.slots)).toEqual(P.slotMask(s, hides));
  const files = new Map<string, boolean>();
  const beards = (catalog.listOf("beard") as { id: number }[]).map((b) => b.id >>> 0);
  const hairs = (catalog.listOf("hair") as { id: number }[]).map((h) => h.id >>> 0);
  // every hairstyle and beard the editor offers is in the index
  for (const id of [...hairs, ...beards]) if (id) expect(ix.items.has(id)).toBe(true);
  const heads = [...ix.items.values()].filter((i: { slot: string; blendShapeMask: string[] }) => i.slot === "BodyPart_Head");
  let n = 0;
  const fallbacks = new Map<string, number>();
  for (const c of creator) for (const body of [0, 1]) for (const beard of beards) {
    const look = { ...lookOf(c), body, beard };
    const m = P.resolveModel({ look }, ix);
    n++;
    for (const f of m.fallbacks) fallbacks.set(`${f.what}:${f.why}`, (fallbacks.get(`${f.what}:${f.why}`) ?? 0) + 1);
    expect(m.parts.some((p: { slot: string }) => p.slot === "head")).toBe(true);
    for (const p of m.parts) {
      expect(p.model.kind).toBe("game");
      const model = raw.models[p.model.key];
      expect(model?.file).toBeTruthy();
      if (!files.has(model.file)) files.set(model.file, existsSync(join(root, model.file)));
      expect(files.get(model.file)).toBe(true);
      // a morph the model does not have is never raised; at most four
      expect(p.morphs.every((s: string) => model.blendShapes.includes(s))).toBe(true);
      expect(p.morphs.length).toBeLessThanOrEqual(4);
    }
    // the beard takes the head's jaw when its model has that shape
    const head = m.parts.find((p: { slot: string }) => p.slot === "head");
    const jaw = (ix.items.get(head.item)?.blendShapeMask ?? []).find((f: string) => /^Jaw\d\d$/.test(f));
    const b = m.parts.find((p: { slot: string }) => p.slot === "beard");
    if (b && jaw && raw.models[b.model.key].blendShapes.includes(jaw)) expect(b.morphs).toContain(jaw);
    for (const k of ["hair", "beard"]) {
      const g = m.colors[k].gradient;
      if (m.colors[k].id) expect(g && existsSync(join(root, g))).toBe(true);
    }
    for (const k of ["skin", "eyes", "eyeBrows"]) expect(m.colors[k].bytes.length).toBe(3);
  }
  // every head jaw on every beard: the beard model's jaw morph follows the head (the creator's preset heads)
  for (const h of heads) for (const beard of beards.filter(Boolean)) {
    const it = ix.items.get(beard);
    const key = P.chooseModel(it, "beard", new Set(h.blendShapeMask));
    expect(key && raw.models[key]).toBeTruthy();
  }
  console.log(`index: ${n} looks resolved, ${heads.length} heads x ${beards.length - 1} beards; fallbacks ${JSON.stringify([...fallbacks])}`);
  expect([...fallbacks]).toEqual([]);
});

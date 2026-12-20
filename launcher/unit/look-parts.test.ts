// A character look -> what the 3D preview draws (src/editor/kiln/look-parts.js), against a SYNTHETIC index shaped like the
// character art's (unit/char-index-fixture.ts; no game data): the game's model choice (masks, visualModels, hideMask),
// morphs (Female, the head's JawNN on beards), colours, the creator look (bare body + the preset's starter clothes), the
// body size, and mods' looks (a glTF part, a `Like` item, a missing mod, an unknown id) falling back to the game's own.
import { expect, test } from "bun:test";
// @ts-ignore: browser module
import * as P from "../src/editor/kiln/look-parts.js";
// @ts-ignore: browser module
import { lookCatalog, withPreset } from "../src/editor/kiln/looks.js";
import { BODY, HOOD_PRESET, JAWS, MOD, beardName, gradientFile, hairName, headName, itemId, jawOf, syntheticIndex, syntheticModLooks, tintOf } from "./char-index-fixture";

const catalog = lookCatalog(null);
const RAW = syntheticIndex();
const index = P.readIndex(RAW);
const mods = P.readModLooks(syntheticModLooks());
const creator = catalog.creatorPresets as { n: number; id: number; body: number; hair: number; beard: number; skin: number; hairColor: number; beardColor: number; eyes: number; eyeBrows: number }[];
const beards = (catalog.listOf("beard") as { id: number }[]).filter((b) => b.id !== 0);
const lookOf = (n: number) => withPreset({ body: 1, voice: 0, preset: 0, hair: 0, beard: 0, hairColor: 0, beardColor: 0, skin: 0, eyeBrows: 0, eyes: 0, newProportions: true },
  creator[n - 1].id, catalog);
const part = (m: any, slot: string) => m.parts.find((p: any) => p.slot === slot);
const slots = (m: any) => m.parts.map((p: any) => p.slot);
const colorOf = (id: number) => index.colors.get(id >>> 0);

test("ids: a GUID's game id is FNV-1a-32 of its .NET bytes; ids read as numbers, hex or GUIDs", () => {
  // kiln.content's rule, the vector of crates/kiln-manage/src/gameart/modded.rs (Kiln_Kitbash_Sword)
  expect(P.guidId("0f8d4b7e-61a3-4c0f-9b9a-7e3a52c1d0a4")).toBe(0x68338301);
  expect(P.guidId("00000000-0000-0000-0000-000000000000")).toBe(0);
  expect(P.idOf("0x8dda1c5c")).toBe(0x8dda1c5c);
  expect(P.idOf("8dda1c5c")).toBe(0x8dda1c5c);
  expect(P.idOf(0x8dda1c5c)).toBe(0x8dda1c5c);
  expect(P.idOf("0f8d4b7e-61a3-4c0f-9b9a-7e3a52c1d0a4")).toBe(0x68338301);
  expect(P.idOf(null)).toBe(0);
  expect(P.idOf("not an id")).toBeNull();
  expect(P.idOf(-1)).toBeNull();
});

test("the slot masks and hide names are the index's partSlots when it has them (FORMAT.md rule 3), the client's otherwise", () => {
  const ix = P.readIndex({ format: 1, partSlots: [
    { part: "armourArms", hide: null, mask: ["Female"], shield: true },
    { part: "armourUpperBody", hide: null, mask: ["Female", "Tight"], shield: false },
    { part: "chest", hide: "BodyPart_Chest", mask: ["Female", "Hat"] },
    { part: "nonsense", mask: ["Female"] }, { part: "head", mask: "Female" }, null] });
  expect([...ix.slots.keys()]).toEqual(["armourArms", "armourUpperBody", "chest"]);
  // shield: true adds Shield unless the item hides it
  expect(P.slotMask("armourArms", [], ix.slots)).toEqual(["Female", "Shield"]);
  expect(P.slotMask("armourArms", ["Shield"], ix.slots)).toEqual(["Female"]);
  // the table, not the slot's name, says so: no shield flag, no Shield (the client's own table would add it)
  expect(P.slotMask("armourUpperBody", [], ix.slots)).toEqual(["Female", "Tight"]);
  expect(P.slotMask("armourUpperBody", [])).toEqual(["Female", "Tight", "ArmsTight01", "Shield"]);
  // a slot the table leaves out: the client's
  expect(P.slotMask("hair", [], ix.slots)).toEqual(["Female", "Hat", "Hood"]);
  const chest = { visualModel: "c", visualModels: [{ mask: ["Hat"], model: "c-hat" }], hideMask: [] };
  expect(P.chooseModel(chest, "chest", new Set(["Hat"]), ix.slots)).toBe("c-hat");
  expect(P.chooseModel(chest, "chest", new Set(["Hat"]))).toBe("c");
  expect(P.morphsOf(["Hat", "Female"], "chest", new Set(["Female", "Hat"]), [], ix.slots)).toEqual(["Female", "Hat"]);
  // the spike's index has no table
  expect(P.readIndex({ format: 1 }).slots.size).toBe(0);
  // resolveModel reads it: a starter chest hides BodyPart_Chest; a table whose chest has no hide name draws the chest
  const raw = syntheticIndex();
  const look = lookOf(1);
  expect(P.resolveModel({ look }, P.readIndex(raw)).hidden).toContain("chest");
  raw.partSlots = raw.partSlots.map((e) => (e.part === "chest" ? { ...e, hide: null } : e));
  const shown = P.resolveModel({ look }, P.readIndex(raw));
  expect(shown.hidden).not.toContain("chest");
  expect(shown.parts.some((p) => p.slot === "chest")).toBe(true);
});

test("the game's model choice: exact mask match, slot masks, the shield rule, morphs in flag order and at most four", () => {
  const hair = { visualModel: "plain", visualModels: [{ mask: ["Hood"], model: "hood" }, { mask: ["Female", "Hood"], model: "hood-f" }], hideMask: [] };
  expect(P.chooseModel(hair, "hair", new Set(["Hood"]))).toBe("hood");
  expect(P.chooseModel(hair, "hair", new Set(["Female", "Hood"]))).toBe("hood-f");
  // a jaw is not among the hair's flags: the hood entry still matches
  expect(P.chooseModel(hair, "hair", new Set(["Hood", "Jaw03"]))).toBe("hood");
  // Female alone has no entry: the plain model (no "closest" entry)
  expect(P.chooseModel(hair, "hair", new Set(["Female"]))).toBe("plain");
  const arms = { visualModel: "arms", visualModels: [{ mask: ["Shield"], model: "arms-shield" }], hideMask: [] };
  expect(P.chooseModel(arms, "armourArms", new Set(["Shield"]))).toBe("arms-shield");
  // an item that hides the shield does not look at the Shield flag
  expect(P.chooseModel({ ...arms, hideMask: ["Shield"] }, "armourArms", new Set(["Shield"]))).toBe("arms");
  // the head only looks at Female
  expect(P.slotMask("head")).toEqual(["Female"]);
  expect(P.slotMask("beard")).toEqual(["Female", ...JAWS]);
  expect(P.morphsOf(["Jaw05", "Female", "Hat"], "beard", new Set(["Female", "Jaw05", "Hat"]))).toEqual(["Female", "Jaw05"]);
  expect(P.morphsOf(["Tight", "Female", "ArmsTight01", "Shield"], "armourUpperBody", new Set(["Female", "Tight", "ArmsTight01", "Shield", "Hood"])))
    .toEqual(["Female", "Shield", "Tight", "ArmsTight01"]);
  expect(P.morphsOf(["Female", "Hat", "Hood"], "hair", new Set(["Female", "Hat", "Hood", "Jaw01"])).length).toBe(3);
  // an entry without a model still wins (the game draws nothing in the slot), it is not skipped for visualModel
  const capped = { visualModel: "plain", visualModels: [{ mask: ["Hat"], model: null }], hideMask: [] };
  expect(P.chooseModel(capped, "hair", new Set(["Hat"]))).toBeNull();
  expect(P.chooseModel(capped, "hair", new Set())).toBe("plain");
  // body slots (BodyPart_* 0..14, hair and beard too) take the character's three colours, the armour slots the item's
  expect(["head", "hair", "eyeBrow", "beard", "feet"].every(P.isBodySlot)).toBe(true);
  expect(P.STARTER_SLOTS.some(P.isBodySlot) || P.isBodySlot("tail")).toBe(false);
  expect(P.HIDE_NAME.upperArms).toBe("BodyPart_UpperArms");
  expect(P.HIDE_NAME.armourUpperBody).toBe("Armour_UpperBody");
  expect(P.HIDE_NAME.eyeBrow).toBe("BodyPart_EyeBrow");
});

test("every creator preset x body type x head jaw: the creator look with the game's models, morphs and colours", () => {
  expect(creator.length).toBe(25);
  let n = 0;
  for (let jaw = 1; jaw <= 16; jaw++) {
    const ix = P.readIndex(syntheticIndex({ jaw: () => jaw }));
    for (const p of creator) for (const body of [0, 1]) {
      const female = body === 0;
      const beard = beards[(p.n + jaw) % beards.length].id;
      const look = { ...lookOf(p.n), body, beard };
      const m = P.resolveModel({ look }, ix, mods);
      n++;
      expect(m.fallbacks).toEqual([]);
      expect(m.gender).toBe(female ? "female" : "male");
      expect(m.preset).toEqual({ id: p.id, n: p.n });
      // the bare body under the preset's starter clothes: the chest, crotch and feet are under them
      const hood = p.n === HOOD_PRESET;
      expect(m.hidden.sort()).toEqual(["chest", "crotch", "feet"]);
      const want = ["head", ...(look.hair ? ["hair"] : []), "beard", ...BODY.filter((s) => !["chest", "crotch", "feet"].includes(s)),
        ...(hood ? ["armourHead"] : []), "armourUpperBody", "armourArms", "armourLowerBody", "armourFeet"];
      expect(slots(m)).toEqual(want);
      // the head is the preset's (per gender of the preset), and raises its jaw
      const presetFemale = p.body === 0;
      expect(part(m, "head").model).toEqual({ kind: "game", key: `m:head:${presetFemale ? "female" : "male"}:${jaw}` });
      expect(part(m, "head").item).toBe(itemId(headName(presetFemale, jaw)));
      expect(m.mask).toEqual([...(female ? ["Female"] : []), ...(hood ? ["Hood"] : []), JAWS[jaw - 1]]);
      // body parts: the female model through visualModels {Female}
      for (const s of ["neck", "collar", "waist", "upperArms", "lowerArms", "hands", "upperLegs", "lowerLegs"]) {
        expect(part(m, s).model.key).toBe(`m:${s.toLowerCase()}:${female ? "female" : "male"}`);
        expect(part(m, s).morphs).toEqual([]);
      }
      // the beard: the head's jaw morph, and Female on a female body
      expect(part(m, "beard").item).toBe(beard);
      expect(part(m, "beard").morphs).toEqual([...(female ? ["Female"] : []), JAWS[jaw - 1]]);
      expect(part(m, "beard").gradient).toBe("beard");
      // the hair: the hood's cut under the hood, else the plain model with its Female morph
      if (look.hair) {
        const h = part(m, "hair");
        const i = (catalog.listOf("hair") as { id: number }[]).findIndex((x) => x.id === look.hair) + 1;
        expect(h.model.key).toBe(hood ? `m:hair:${i}:hood${female ? ":f" : ""}` : `m:hair:${i}`);
        expect(h.morphs).toEqual(!hood && female ? ["Female"] : []);
      }
      // the character's colours go on the body slots only; the starter clothes take the item's (R3)
      for (const x of m.parts) expect(x.tint).toBe(x.slot.startsWith("armour") ? "item" : "body");
      // starter clothes: Female morph on a female body; Tight and Shield are never raised in the creator
      expect(part(m, "armourUpperBody").morphs).toEqual(female ? ["Female"] : []);
      expect(part(m, "armourArms").model.key).toBe("m:starter:arms");
      expect(part(m, "armourFeet").model.key).toBe(female ? "m:starter:feet:f" : "m:starter:feet");
      // colours: the preset's, the tint as the instance's RGBA8, the hair and beard through their gradients
      const skin = colorOf(p.skin);
      expect(m.colors.skin.id).toBe(p.skin);
      expect(m.colors.skin.bytes).toEqual(skin.tint);
      expect(skin.tint).toEqual(tintOf(RAW.colors[P.hex8(p.skin)].color));
      expect(m.colors.eyes.id).toBe(p.eyes);
      expect(m.colors.eyeBrows.id).toBe(p.eyeBrows);
      expect(m.colors.hair.gradient).toBe(gradientFile(p.hairColor.toString(16).padStart(8, "0")));
      expect(m.colors.beard.gradient).toBe(gradientFile(p.beardColor.toString(16).padStart(8, "0")));
      expect(m.scale).toEqual([1, 1, 1]);
    }
  }
  expect(n).toBe(25 * 2 * 16);
});

test("every beard x jaw: the beard takes exactly the head's jaw; the game's None beard draws nothing", () => {
  for (const b of beards) for (let jaw = 1; jaw <= 16; jaw++) {
    const ix = P.readIndex(syntheticIndex({ jaw: () => jaw }));
    const m = P.resolveModel({ look: { ...lookOf(1), beard: b.id } }, ix, mods);
    expect(part(m, "beard").morphs).toEqual([JAWS[jaw - 1]]);
  }
  const none = P.resolveModel({ look: { ...lookOf(5), beard: 0 } }, index, mods);
  expect(part(none, "beard")).toBeUndefined();
  expect(none.colors.beard.source).toBe("look");
});

test("the creator look: the preset's starter clothes, a preset without clothes for a slot draws the bare part", () => {
  const raw = syntheticIndex();
  // Preset 01 without starter legs: the crotch shows
  const p1 = raw.presets.find((p) => p.number === 1)!;
  p1.parts.armourLowerBody = "00000000";
  const m = P.resolveModel({ look: lookOf(1) }, P.readIndex(raw), mods);
  expect(slots(m)).toContain("crotch");
  expect(slots(m)).not.toContain("armourLowerBody");
  expect(m.hidden.sort()).toEqual(["chest", "feet"]);
  // nothing but the look decides it: no gear is read, every part comes from the preset or the look
  for (const x of m.parts) expect(["preset", "look"]).toContain(x.source);
});

test("item colours: a starter item's own `tints` go to its part (tint 'item'), none for an item without them or a body part", () => {
  const raw = syntheticIndex();
  const legs = raw.itemNames["Armor_T0_Starter_Legs"], chest = raw.itemNames["Armor_T0_Starter_Chest"];
  const head = raw.presets.find((p) => p.number === 1)!.parts.head;
  raw.items[legs].tints = [[200, 30, 10], [0, 128, 255], [255, 255, 255]];
  raw.items[chest].tints = null;
  // a body part's own colours are never read (the character's skin, eyebrow and eye colours draw it), nor bad triples
  raw.items[head].tints = [[1, 2, 3], [4, 5, 6], [7, 8, 9]];
  const feet = raw.itemNames["Armor_T0_Starter_Feet"];
  raw.items[feet].tints = [[300, 0, 0], [0, 0, 0], [0, 0, 0]];
  const ix = P.readIndex(raw);
  expect(ix.items.get(parseInt(legs, 16)).tints).toEqual([[200, 30, 10], [0, 128, 255], [255, 255, 255]]);
  expect(ix.items.get(parseInt(feet, 16)).tints).toBeNull();
  const m = P.resolveModel({ look: lookOf(1) }, ix, mods);
  expect(part(m, "armourLowerBody")).toMatchObject({ tint: "item", tints: [[200, 30, 10], [0, 128, 255], [255, 255, 255]] });
  expect(part(m, "armourUpperBody").tint).toBe("item");
  expect(part(m, "armourUpperBody")).not.toHaveProperty("tints");
  expect(part(m, "armourFeet")).not.toHaveProperty("tints");
  expect(part(m, "head")).toMatchObject({ tint: "body" });
  expect(part(m, "head")).not.toHaveProperty("tints");
  // a body part given by Kiln's layer (an item in an armour-free slot) stays a body part
  const withHands = P.resolveModel({ look: lookOf(1), parts: { Hands: "VC_Body_hands_01" } }, ix, mods);
  expect(part(withHands, "hands")).not.toHaveProperty("tints");
  // the index without the field (lane 1's older art): untinted, as before
  const old = syntheticIndex();
  expect(part(P.resolveModel({ look: lookOf(1) }, P.readIndex(old), mods), "armourLowerBody")).not.toHaveProperty("tints");
  expect(P.itemTints([[1, 2, 3], [4, 5, 6]])).toBeNull();
  expect(P.itemTints([[1, 2, 3, 99], [4, 5, 6], [7, 8, 9]])).toEqual([[1, 2, 3], [4, 5, 6], [7, 8, 9]]);
});

test("colours: 0 takes the preset's (skin, eyebrows, eyes); a hair colour of 0 draws no gradient; unknown ids fall back", () => {
  const look = { ...lookOf(2), skin: 0, eyes: 0, eyeBrows: 0, hairColor: 0 };
  const m = P.resolveModel({ look }, index, mods);
  expect(m.colors.skin).toMatchObject({ id: creator[1].skin, source: "preset" });
  expect(m.colors.eyes).toMatchObject({ id: creator[1].eyes, source: "preset" });
  expect(m.colors.eyeBrows).toMatchObject({ id: creator[1].eyeBrows, source: "preset" });
  expect(m.colors.hair).toEqual({ id: 0, source: "none", gradient: null, hex: null });
  const u = P.resolveModel({ look: { ...lookOf(2), skin: 0x0badc0de, hairColor: 0x0badc0de } }, index, mods);
  expect(u.colors.skin.source).toBe("preset");
  expect(u.colors.hair.source).toBe("none");
  expect(u.fallbacks).toEqual(expect.arrayContaining([{ what: "skin", why: "unknown", detail: "0badc0de" }, { what: "hairColor", why: "unknown", detail: "0badc0de" }]));
  // the preset's colour missing from the art too: untinted, and said
  const raw = syntheticIndex();
  delete raw.colors[P.hex8(creator[1].eyes)];
  const w = P.resolveModel({ look: { ...lookOf(2), eyes: 0 } }, P.readIndex(raw), mods);
  expect(w.colors.eyes).toEqual({ id: 0, source: "none", bytes: [255, 255, 255], linear: [1, 1, 1], hex: null });
  expect(w.fallbacks).toEqual([{ what: "eyes", why: "default", detail: P.hex8(creator[1].eyes) }]);
});

test("mod colours: skin drawn exactly; hair through its Base colour's gradient (as the game draws it today), else the nearest", () => {
  const look = { ...lookOf(1), skin: MOD.skin, hairColor: MOD.hairColor, beardColor: MOD.hairColorNoBase };
  const m = P.resolveModel({ look, base: lookOf(1), mods: { skin: MOD.skin, hairColor: MOD.hairColor, beardColor: MOD.hairColorNoBase } }, index, mods);
  expect(m.colors.skin).toMatchObject({ id: MOD.skin, source: "mod", mod: "character-looks", bytes: [0xc8, 0x50, 0x2a], hex: "#c8502a" });
  expect(m.colors.skin.linear).toEqual([0xc8 / 255, 0x50 / 255, 0x2a / 255]);
  const hairs = catalog.lists.hair as { id: number; swatch: string }[];
  expect(m.colors.hair).toMatchObject({ id: hairs[4].id, source: "mod", gradient: gradientFile(hairs[4].id.toString(16).padStart(8, "0")),
    hex: "#a0d8ff", mod: { color: "#a0d8ff", tips: "#ffffff", mod: "character-looks" } });
  // no Base: the game's hair colour nearest to it (redmean), which for its own swatch is that colour
  expect(m.colors.beard.id).toBe(hairs[7].id);
  expect(m.fallbacks).toEqual([]);
  // the same by block name (a server profile)
  const p = P.resolveModel({ look: lookOf(1), mods: { skin: "character-looks:ember", hairColor: "Character-Looks:Frost" } }, index, mods);
  expect(p.colors.skin.source).toBe("mod");
  expect(p.colors.hair.id).toBe(hairs[4].id);
  // a mod colour of a mod that isn't installed: the game's colour the bytes hold
  const gone = P.resolveModel({ look: { ...lookOf(1), skin: 0x7f00ffff, hairColor: 0x7f00fffe }, base: lookOf(1), mods: { skin: 0x7f00ffff, hairColor: 0x7f00fffe } }, index, mods);
  expect(gone.colors.skin).toMatchObject({ id: creator[0].skin, source: "fallback" });
  expect(gone.colors.hair).toMatchObject({ id: creator[0].hairColor, source: "fallback" });
  expect(gone.fallbacks.map((f: { what: string }) => f.what).sort()).toEqual(["hairColor", "skin"]);
  // redmean, as Kiln.Visuals CharacterCatalog.ColorDistance
  expect(P.colorDistance([10, 20, 30], [10, 20, 30])).toBe(0);
  expect(P.colorDistance([255, 0, 0], [0, 0, 0])).toBe((512 + 127) * 255 * 255);
});

test("mod hair colours take the game colour Kiln.Visuals gives them: a hair kind's Base, any other kind the nearest", () => {
  const hairs = catalog.lists.hair as { id: number; swatch: string }[];
  const skins = catalog.lists.skin as { id: number }[];
  const raw = syntheticModLooks();
  raw.colors.push(
    // an eye colour with a Base, used as a hair colour: ModLooks.BaseOf is not asked, the nearest hair colour is
    { id: "7f00c010", key: "character-looks:sea", mod: "character-looks", kind: "Eyes", color: `#${hairs[7].swatch}`, base: `0x${P.hex8(hairs[4].id)}` } as any,
    // a hair colour whose Base is a colour without a gradient (a skin colour): that Base, and no gradient, as the game
    { id: "7f00c011", key: "character-looks:ash", mod: "character-looks", kind: "Hair", color: "#808080", base: `0x${P.hex8(skins[0].id)}` } as any,
    // a hair colour whose Base the character art lacks: said, and the bytes' colour drawn
    { id: "7f00c012", key: "character-looks:lost", mod: "character-looks", kind: "Beard", color: "#808080", base: "0x0badc0de" } as any,
  );
  const ml = P.readModLooks(raw);
  const base = lookOf(1);
  const m = P.resolveModel({ look: { ...base, hairColor: 0x7f00c010, beardColor: 0x7f00c011 }, base, mods: { hairColor: 0x7f00c010, beardColor: 0x7f00c011 } }, index, ml);
  expect(m.colors.hair).toMatchObject({ id: hairs[7].id, source: "mod", gradient: gradientFile(P.hex8(hairs[7].id)) });
  expect(m.colors.beard).toMatchObject({ id: skins[0].id, source: "mod", gradient: null, hex: "#808080" });
  expect(m.fallbacks).toEqual([]);
  const lost = P.resolveModel({ look: { ...base, beardColor: 0x7f00c012 }, base, mods: { beardColor: 0x7f00c012 } }, index, ml);
  expect(lost.colors.beard).toMatchObject({ id: base.beardColor, source: base.beardColor ? "fallback" : "none" });
  expect(lost.fallbacks).toEqual([{ what: "beardColor", why: "mod-base-unknown", detail: "0badc0de" }]);
  // the nearest is searched in the creator's list order (ties to the earlier), not in the order of the colours' keys: an
  // all-digit id ("12345678") comes first among an object's keys, and must not win a tie it comes later in the list for
  const ix = syntheticIndex();
  const twin = P.hex8(hairs[2].id);
  ix.colors["12345678"] = { ...ix.colors[twin], kinds: ["hair"], gradient: { file: "grad/12345678.webp", size: [256, 1], srgb: true } };
  ix.lists.hair.push("12345678");
  expect(Object.keys(ix.colors)[0]).toBe("12345678");
  const tie = P.resolveModel({ look: { ...base, hairColor: 0x7f00c003 }, base, mods: { hairColor: 0x7f00c003 } }, P.readIndex(ix),
    P.readModLooks({ colors: [{ id: "7f00c003", kind: "Hair", color: `#${hairs[2].swatch}`, base: null }] }));
  expect(tie.colors.hair.id).toBe(hairs[2].id);
});

test("a mod hairstyle's glTF: the female and hood files by the same rule, its own morphs, the gradient of the hair colour", () => {
  const base = lookOf(4); // female, Preset 04
  const look = { ...base, hair: MOD.hairGltf };
  const m = P.resolveModel({ look, base, mods: { hair: MOD.hairGltf } }, index, mods);
  expect(part(m, "hair")).toEqual({ slot: "hair", item: MOD.hairGltf, name: "Kiln_Braids", source: "mod", mod: "character-looks", gradient: "hair",
    tint: "body", model: { kind: "gltf", url: "modded/looks/character-looks/models/braids.glb", attach: null }, morphs: ["Female"] });
  const male = P.resolveModel({ look: { ...lookOf(1), hair: MOD.hairGltf }, base: lookOf(1), mods: { hair: MOD.hairGltf } }, index, mods);
  expect(part(male, "hair").morphs).toEqual([]);
  // under Preset 03's hood: the female hood file
  const hooded = P.resolveModel({ look: { ...lookOf(HOOD_PRESET), body: 0, hair: MOD.hairGltf }, base: lookOf(HOOD_PRESET), mods: { hair: MOD.hairGltf } }, index, mods);
  expect(part(hooded, "hair").model.url).toBe("modded/looks/character-looks/models/braids-hood.glb");
  expect(part(hooded, "hair").morphs).toEqual(["Female"]);
  // by block name, as a server profile names it
  const prof = P.resolveModel({ look: base, mods: { hair: "character-looks:braids" } }, index, mods);
  expect(part(prof, "hair").model.kind).toBe("gltf");
});

test("a mod look like a game item: its models, the jaw morph; an item: model the same", () => {
  const look = { ...lookOf(5), beard: MOD.beardLike, hair: MOD.hairItemModel };
  const m = P.resolveModel({ look, base: lookOf(5), mods: { beard: MOD.beardLike, hair: MOD.hairItemModel } }, index, mods);
  expect(part(m, "beard")).toMatchObject({ item: MOD.beardLike, source: "like", mod: "character-looks", model: { kind: "game", key: "m:beard:3" },
    morphs: [JAWS[jawOf(5) - 1]] });
  expect(part(m, "hair")).toMatchObject({ item: MOD.hairItemModel, source: "like", model: { kind: "game", key: "m:hair:5" } });
  expect(m.fallbacks).toEqual([]);
});

test("missing or unknown mod looks fall back to the game's bytes, then the preset's: never a blank slot, never a throw", () => {
  const base = lookOf(1);
  // a mod that isn't installed (no entry): the hairstyle the bytes hold
  const gone = P.resolveModel({ look: { ...base, hair: 0x7f001234 }, base, mods: { hair: 0x7f001234 } }, index, mods);
  expect(part(gone, "hair")).toMatchObject({ item: base.hair, source: "fallback", model: { kind: "game" } });
  expect(gone.fallbacks).toEqual([{ what: "hair", why: "unknown", detail: "7f001234" }]);
  // a profile's "mod:block" of a mod this launcher lacks
  const prof = P.resolveModel({ look: base, mods: { hair: "other-mod:mohawk" } }, index, mods);
  expect(part(prof, "hair").item).toBe(base.hair);
  expect(prof.fallbacks).toEqual([{ what: "hair", why: "mod-missing", detail: "other-mod:mohawk" }]);
  // the mod is there but has nothing to draw with (no glTF copied, like nothing)
  const broken = P.resolveModel({ look: { ...base, hair: MOD.broken }, base, mods: { hair: MOD.broken } }, index, mods);
  expect(part(broken, "hair").item).toBe(base.hair);
  expect(broken.fallbacks[0].why).toBe("mod-undrawable");
  // bytes this table doesn't know either (a newer game): the preset's hairstyle
  const odd = P.resolveModel({ look: { ...base, hair: 0x7f001234 }, base: { ...base, hair: 0x01020304 }, mods: { hair: 0x7f001234 } }, index, mods);
  expect(part(odd, "hair").item).toBe(creator[0].hair);
  // an unknown body type (a mod's): the bytes' body
  const body = P.resolveModel({ look: { ...base, body: 7 }, base }, index, mods);
  expect(body.gender).toBe("male");
  // an unknown preset: the bytes' preset; none known at all: the first creator preset of the body
  expect(P.resolveModel({ look: { ...base, preset: 0x01020304 }, base }, index, mods).preset.id).toBe(creator[0].id);
  const none = P.resolveModel({ look: { ...base, body: 0, preset: 0x01020304 }, base: { ...base, body: 0, preset: 0x01020304 } }, index, mods);
  expect(none.preset.id).toBe(creator.find((p) => p.body === 0)!.id);
  expect(none.parts.length).toBeGreaterThan(10);
  // garbage in: still a body
  for (const look of [{}, { body: 1 }, { preset: "x", hair: "y", skin: null }]) {
    const m = P.resolveModel({ look }, index, mods);
    expect(m.parts.length).toBeGreaterThan(10);
    expect(m.colors.skin.bytes.length).toBe(3);
  }
  expect(P.resolveModel({ look: base }, null, mods)).toBeNull();
});

test("a part that can't be drawn gives way to the bytes', then the preset's, with the masks worked out again: never blank", () => {
  const base = lookOf(1);
  const hairs = catalog.listOf("hair") as { id: number }[];
  const n = (id: number) => hairs.findIndex((h) => h.id === id) + 1;
  // a game hairstyle whose model the character art lacks: the preset's hairstyle, said once
  const raw = syntheticIndex();
  const other = hairs.find((h) => h.id && h.id !== base.hair)!.id;
  delete raw.models[raw.items[P.hex8(other)].visualModel as string];
  const lost = P.resolveModel({ look: { ...base, hair: other } }, P.readIndex(raw), mods);
  expect(part(lost, "hair")).toMatchObject({ item: base.hair, source: "fallback", model: { kind: "game", key: `m:hair:${n(base.hair)}` } });
  expect(lost.fallbacks).toEqual([{ what: "hair", why: "model-missing", detail: `m:hair:${n(other)}` }]);
  // a mod hairstyle whose {Hood} file this launcher could not copy: under Preset 03's hood, the bytes' hairstyle (its
  // hood cut), not the mod's plain file (the game would draw the hood file there)
  const noHood = syntheticModLooks();
  (noHood.items[0] as any).visualModels[0].model = null;
  const hb = lookOf(HOOD_PRESET);
  const hooded = P.resolveModel({ look: { ...hb, hair: MOD.hairGltf }, base: hb, mods: { hair: MOD.hairGltf } }, index, P.readModLooks(noHood));
  expect(part(hooded, "hair")).toMatchObject({ item: hb.hair, source: "fallback", model: { kind: "game", key: `m:hair:${n(hb.hair)}:hood` } });
  expect(hooded.fallbacks).toEqual([{ what: "hair", why: "mod-undrawable", detail: "Kiln_Braids" }]);
  // without the hood the same mod hairstyle draws its own plain file
  expect(part(P.resolveModel({ look: { ...base, hair: MOD.hairGltf }, base, mods: { hair: MOD.hairGltf } }, index, P.readModLooks(noHood)), "hair").model.kind)
    .toBe("gltf");
  // the masks are worked out again: a mod hairstyle that raises Hat, whose Hat file is gone, gives way and Hat goes with it
  const hat = syntheticModLooks();
  Object.assign(hat.items[0], { fits: ["Hat"], visualModels: [{ mask: ["Hat"], model: null }] });
  const capped = P.resolveModel({ look: { ...base, hair: MOD.hairGltf }, base, mods: { hair: MOD.hairGltf } }, index, P.readModLooks(hat));
  expect(capped.mask).toEqual(["Jaw01"]);
  expect(part(capped, "hair")).toMatchObject({ item: base.hair, source: "fallback", model: { kind: "game", key: `m:hair:${n(base.hair)}` } });
  expect(capped.fallbacks).toEqual([{ what: "hair", why: "mod-undrawable", detail: "Kiln_Braids" }]);
  // a Kiln body part whose model the art lacks: the preset's part
  const raw2 = syntheticIndex();
  const head9 = itemId(headName(false, 9));
  delete raw2.models[raw2.items[P.hex8(head9)].visualModel as string];
  const part9 = P.resolveModel({ look: base, parts: { Head: head9 } }, P.readIndex(raw2), mods);
  expect(part(part9, "head")).toMatchObject({ item: itemId(headName(false, 1)), source: "preset" });
  expect(part9.mask).toEqual(["Jaw01"]);
  expect(part9.fallbacks).toEqual([{ what: "head", why: "model-missing", detail: "m:head:male:9" }]);
});

test("Kiln's body parts: a mod glTF part, a game part, 0 hides the slot, armour still hides what it covers, unknown slots noted", () => {
  const base = lookOf(1);
  const m = P.resolveModel({ look: base, parts: { Hands: MOD.handsGltf, Neck: 0, Head: itemId(headName(false, 9)), Chest: MOD.handsGltf, Tail: 5 } }, index, mods);
  expect(part(m, "hands")).toMatchObject({ source: "mod", model: { kind: "gltf", url: "modded/looks/character-looks/models/claws.glb" }, morphs: [] });
  expect(part(m, "neck")).toBeUndefined();
  expect(m.hidden).toContain("neck");
  expect(part(m, "head").item).toBe(itemId(headName(false, 9)));
  expect(m.mask).toEqual(["Jaw09"]);
  // the starter chest hides the body's chest, a custom one included (the game's rule)
  expect(part(m, "chest")).toBeUndefined();
  expect(m.fallbacks).toEqual([{ what: "Tail", why: "unknown-slot" }]);
  // a profile's names: "none", a mod part by block name, a game part by its name; a missing mod part keeps the preset's
  const p = P.resolveModel({ look: base, parts: { neck: "none", hands: "character-looks:claws", head: headName(false, 2), feet: "gone:boots", lowerArms: "gone:x" } }, index, mods);
  expect(part(p, "neck")).toBeUndefined();
  expect(part(p, "hands").model.kind).toBe("gltf");
  expect(part(p, "head").item).toBe(itemId(headName(false, 2)));
  expect(part(p, "lowerArms").item).toBe(itemId("VC_Body_lowerArms_01"));
  expect(p.fallbacks).toEqual([{ what: "feet", why: "mod-missing", detail: "gone:boots" }, { what: "lowerArms", why: "mod-missing", detail: "gone:x" }]);
});

test("a mod preset: its game Base's body and starter clothes with its own parts; a missing one keeps the bytes' preset", () => {
  const base = lookOf(1);
  const m = P.resolveModel({ look: { ...base, preset: MOD.preset }, base, mods: { preset: MOD.preset } }, index, mods);
  expect(m.preset.id).toBe(creator[6].id);
  expect(part(m, "head").item).toBe(itemId(headName(false, 11)));
  const byName = P.resolveModel({ look: base, mods: { preset: "character-looks:tiefling" } }, index, mods);
  expect(byName.preset.id).toBe(creator[6].id);
  const gone = P.resolveModel({ look: { ...base, preset: 0x7f00dddd }, base, mods: { preset: 0x7f00dddd } }, index, mods);
  expect(gone.preset.id).toBe(creator[0].id);
  expect(gone.fallbacks).toEqual([{ what: "preset", why: "unknown", detail: "7f00dddd" }]);
});

test("the preview draws one scale from height and retains the saved width", () => {
  const look = lookOf(1);
  expect(P.resolveModel({ look, shape: { height: 1.2 } }, index, mods).scale).toEqual([1.2, 1.2, 1.2]);
  const shape = { height: 0.8, width: 1.048 };
  const model = P.resolveModel({ look, shape }, index, mods);
  expect(model.shape).toEqual(shape);
  expect(model.scale).toEqual([0.8, 0.8, 0.8]);
  for (const height of [1e-30, 1e30]) {
    const extreme = P.resolveModel({ look, shape: { height, width: 1.048 } }, index, mods);
    expect(extreme.shape.height).toBe(height);
    expect(extreme.scale).toEqual([1, 1, 1]);
  }
  expect(P.resolveModel({ look, shape: { width: 1.15 } }, index, mods).scale).toEqual([1, 1, 1]);
  expect(P.resolveModel({ look, shape: { height: -1, width: Number.NaN } }, index, mods).scale).toEqual([1, 1, 1]);
  expect(P.resolveModel({ look: { ...look, newProportions: false } }, index, mods).newProportions).toBe(false);
});

test("the index reader takes the spike's forms: GUID references, equipment blocks, colour presets by GUID and HDR colours", () => {
  const head = "0f8d4b7e-61a3-4c0f-9b9a-7e3a52c1d0a4", chest = "7d3e9b52-1c84-4f0a-a6d7-5e2b8c9f1a03";
  const skin = "010932d7-557d-4dd5-9960-e538ff6e1c9e", hairCol = "11111111-2222-3333-4444-555555555555";
  const raw = {
    presets: [{ presetId: { value: 0x8dda1c5c }, gender: "Male", references: { head, chest, hair: "00000000-0000-0000-0000-000000000000" },
      skinColorPresetId: { value: P.guidId(skin) }, hairColorPresetId: { value: P.guidId(hairCol) } }],
    items: [
      { guid: head, debugName: "VC_Head_Male_01", equipment: { visualModel: "AAAA0000-0000-0000-0000-000000000001", blendShapeMask: ["Jaw03"] } },
      { guid: chest, debugName: "VC_Body_Chest_01", equipment: { visualModel: "aaaa0000-0000-0000-0000-000000000002",
        visualModels: [{ mask: ["Female"], model: "aaaa0000-0000-0000-0000-000000000003" }] } },
    ],
    models: [{ guid: "aaaa0000-0000-0000-0000-000000000001", blendShapes: [] }, { guid: "AAAA0000-0000-0000-0000-000000000002" },
      { guid: "aaaa0000-0000-0000-0000-000000000003" }],
    colours: [{ colorPresetId: { value: P.guidId(skin) }, color: { red: 0.5, green: 0.25, blue: 0.125, intensity: 2 }, uiDisplayColor: { red: 1, green: 0.5, blue: 0 } },
      { colorPresetId: { value: P.guidId(hairCol) }, gradientFile: "tex/gradient-hair.png" }],
  };
  const ix = P.readIndex(raw);
  const m = P.resolveModel({ look: { body: 0, preset: 0x8dda1c5c, hair: 0, beard: 0, skin: 0, hairColor: 0 } }, ix);
  expect(slots(m)).toEqual(["head", "chest"]);
  expect(part(m, "head").model.key).toBe("aaaa0000-0000-0000-0000-000000000001");
  expect(part(m, "chest").model.key).toBe("aaaa0000-0000-0000-0000-000000000003");
  expect(m.mask).toEqual(["Female", "Jaw03"]);
  expect(m.colors.skin).toMatchObject({ source: "preset", bytes: [255, 128, 64], hex: "#ff8000" });
  expect(m.colors.hair.source).toBe("none");
  // a part whose model the index lacks is noted, not drawn
  delete (raw.models as unknown[])[0];
  const m2 = P.resolveModel({ look: { body: 1, preset: 0x8dda1c5c } }, P.readIndex(raw));
  expect(slots(m2)).toEqual(["chest"]);
  // (this index has no eyebrow or eye colours: those are untinted, and said)
  const untinted = [{ what: "eyeBrows", why: "default" }, { what: "eyes", why: "default" }];
  expect(m.fallbacks).toEqual(untinted);
  expect(m2.fallbacks).toEqual([{ what: "head", why: "model-missing", detail: "aaaa0000-0000-0000-0000-000000000001" }, ...untinted]);
  // a visualModels entry with a zero model is kept: on a female body the chest draws nothing, as in the game, and that
  // is the game's look, not a fallback
  (raw.items[1] as any).equipment.visualModels[0].model = "00000000-0000-0000-0000-000000000000";
  const m3 = P.resolveModel({ look: { body: 0, preset: 0x8dda1c5c } }, P.readIndex(raw));
  expect(slots(m3)).toEqual([]);
  expect(m3.fallbacks).toEqual([{ what: "head", why: "model-missing", detail: "aaaa0000-0000-0000-0000-000000000001" }, ...untinted]);
  expect(P.resolveModel({ look: { body: 1, preset: 0x8dda1c5c } }, P.readIndex(raw)).parts.map((p: any) => p.slot)).toEqual(["chest"]);
  expect(P.readIndex(null)).toBeNull();
});

test("the shared data: set directly (tests, the mock), read back, forgotten; the art's own prefix next to the editor's", () => {
  expect(P.lookBases("/assets-local/editor/")).toEqual({ editor: "/assets-local/editor/", art: "/assets-local/character/" });
  expect(P.lookBases("kiln-asset://localhost/editor/").art).toBe("kiln-asset://localhost/character/");
  expect(P.lookBases("http://kiln-asset.localhost/editor/").art).toBe("http://kiln-asset.localhost/character/");
  P.setLookData({ index: syntheticIndex(), mods: syntheticModLooks(), base: "/assets-local/editor/" });
  expect(P.lookData().state).toBe("ready");
  expect(P.resolveModel({ look: lookOf(1) }, P.lookData().index, P.lookData().mods).urls)
    .toEqual({ editor: "/assets-local/editor/", art: "/assets-local/character/" });
  expect(P.lookData().index.presets.size).toBe(54);
  expect(P.lookData().mods.items.size).toBe(5);
  let calls = 0;
  const off = P.subscribeLookData(() => { calls++; });
  P.resetLookData();
  expect(calls).toBe(1);
  expect(P.lookData().state).toBe("idle");
  off();
  P.setLookData({ index: null });
  expect(P.lookData().state).toBe("none");
  P.resetLookData();
});

test("the shared data: a load the data was forgotten during never lands over the newer one", async () => {
  const realFetch = globalThis.fetch;
  const pending: { url: string; answer: (body: unknown) => void }[] = [];
  globalThis.fetch = ((url: string) => new Promise<Response>((resolve) => {
    pending.push({ url: String(url), answer: (body) => resolve(new Response(JSON.stringify(body), { status: 200 })) });
  })) as unknown as typeof fetch;
  try {
    P.resetLookData();
    const first = P.loadLookData("/assets-local/editor/");
    expect(P.lookData().state).toBe("loading");
    // new character art while the first load runs: forgotten, and a viewport loads again
    P.resetLookData();
    const second = P.loadLookData("/assets-local/editor/");
    expect(pending.length).toBe(4);
    expect(pending[2].url).toMatch(/^\/assets-local\/character\/index\.json\?v=\d+$/);
    expect(pending[2].url).not.toBe(pending[0].url);
    // the old answer comes first: dropped
    pending[0].answer({ format: 1, presets: [] });
    pending[1].answer({});
    await first;
    expect(P.lookData().state).toBe("loading");
    pending[2].answer(syntheticIndex());
    pending[3].answer(syntheticModLooks());
    await second;
    expect(P.lookData().state).toBe("ready");
    expect(P.lookData().index.presets.size).toBe(54);
    expect(P.lookData().mods.items.size).toBe(5);
  } finally {
    globalThis.fetch = realFetch;
    P.resetLookData();
  }
});

test("new art or new mods: every file read after asks past the webview's cache (the index's and the view's own)", () => {
  P.resetLookData();
  const g = Number(P.lookDataUrl("/assets-local/character/geo/a.bin").match(/\?v=(\d+)$/)?.[1]);
  expect(g).toBeGreaterThan(0);
  P.resetLookData();
  // the same file names in the new art: another address, so a kept copy of the old one is never read
  expect(P.lookDataUrl("/assets-local/character/geo/a.bin")).toBe(`/assets-local/character/geo/a.bin?v=${g + 1}`);
  expect(P.lookDataUrl("kiln-asset://localhost/character/tex/b.ktx2")).toBe(`kiln-asset://localhost/character/tex/b.ktx2?v=${g + 1}`);
  expect(P.lookDataUrl("/assets-local/editor/modded/looks/x.gltf?y=1")).toBe(`/assets-local/editor/modded/looks/x.gltf?y=1&v=${g + 1}`);
});

test("FORMAT.md's index: maps by id, the creator's numbers, preset colours by FORMAT's keys, tint bytes, gradient files", () => {
  expect(index.build).toBe("1326332");
  expect(index.presets.size).toBe(RAW.presets.length);
  const p = RAW.presets[0];
  expect(p.number).toBe(1);
  const ip = index.presets.get(parseInt(p.id, 16))!;
  expect(ip).toMatchObject({ n: 1, body: p.gender === "female" ? 0 : 1 });
  expect(P.hex8(ip.colors.eyeBrows)).toBe(p.colors.eyebrows);
  // "00000000" parts are empty slots, not items
  expect(Object.values(ip.parts)).not.toContain(0);
  const hairCol = RAW.lists.hair[0];
  expect(index.colors.get(parseInt(hairCol, 16))).toMatchObject({ gradient: `grad/${hairCol}.webp`, kinds: ["hair"] });
  // skin, eye and eyebrow colours draw through their tint bytes
  const skin = index.colors.get(parseInt(RAW.lists.skin[0], 16))!;
  expect(skin.tint).toEqual(RAW.colors[RAW.lists.skin[0]].tint);
  // the hair colour kinds filter the nearest-colour search: an NPC-only colour (kinds []) is never picked
  const raw = syntheticIndex();
  const ink = syntheticModLooks().colors.find((c) => c.id === P.hex8(MOD.hairColorNoBase))!;
  raw.colors["0badf00d"] = { kinds: [], number: {}, color: [0, 0, 0], tint: [0, 0, 0], ui: ink.color.slice(1).match(/../g)!.map((x) => parseInt(x, 16) / 255),
    gradient: { file: "grad/0badf00d.webp", size: [256, 1], srgb: true }, knowledge: "00000000" };
  const m = P.resolveModel({ look: { ...lookOf(1), beardColor: MOD.hairColorNoBase } }, P.readIndex(raw), mods);
  expect(P.hex8(m.colors.beard.id)).not.toBe("0badf00d");
});

test("the fixture's hairstyles and beards are the editor's look lists (every pick resolves)", () => {
  expect(index.items.get((catalog.listOf("hair") as { id: number }[])[1].id)?.name).toBe(hairName(2));
  expect(index.items.get(beards[0].id)?.name).toBe(beardName(2));
});

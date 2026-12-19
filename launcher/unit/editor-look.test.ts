// The save editor's Appearance tab and the server profile look pickers: the look codec (shared/character-look.mjs, the
// same bytes as crates/kiln-manage/src/saves/editor_look.rs), Kiln's look layer, the game's lists and their rules
// (kiln/looks.js), and the names a server profile writes.
import { expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
// @ts-ignore: shared browser codec
import * as L from "../src/editor/shared/character-look.mjs";
// @ts-ignore
import * as K from "../src/editor/kiln/looks.js";
// @ts-ignore
import { describeChange } from "../src/editor/kiln/history.js";

const PRESET_01 = 0x8dda1c5c;
// Preset 01's look as 38 bytes: the same in crates/kiln-manage/src/saves/editor_look.rs (look_bytes_round_trip_in_both_sizes)
const GOLDEN = "0155b55cd65c1cda8df21cc5f300000000c1554d23c1554d232910f52de72eae1a4ae4df6d01";
const look = () => ({ body: 1, voice: 0xd65cb555, preset: PRESET_01, hair: 0xf3c51cf2, beard: 0, hairColor: 0x234d55c1,
  beardColor: 0x234d55c1, skin: 0x2df51029, eyeBrows: 0x1aae2ee7, eyes: 0x6ddfe44a, newProportions: true });

test("a look round-trips through 38 bytes, and 37 before character revision 5", () => {
  const bytes = L.encodeLook(look());
  expect(bytes.length).toBe(38);
  expect(bytes[0]).toBe(1);
  expect(bytes.readUInt32LE(5)).toBe(PRESET_01);
  expect(bytes[37]).toBe(1);
  expect(Buffer.from(bytes).toString("hex")).toBe(GOLDEN);
  expect(L.decodeLook(Buffer.from(GOLDEN, "hex"))).toEqual(look());
  expect(L.decodeLook(bytes)).toEqual(look());
  const old = L.encodeLook(look(), 37);
  expect(old.length).toBe(37);
  expect(L.decodeLook(old)).toEqual({ ...look(), newProportions: false });
  expect(L.lookSize(4)).toBe(37);
  expect(L.lookSize(5)).toBe(38);
  expect(() => L.decodeLook(new Uint8Array(36))).toThrow();
  expect(() => L.encodeLook({ ...look(), hair: -1 })).toThrow();
  expect(() => L.encodeLook({ ...look(), body: 256 })).toThrow();
  expect(() => L.encodeLook(look(), 40)).toThrow();
});

test("writing a look changes only the block's first bytes", () => {
  const payload = Buffer.concat([L.encodeLook({ ...look(), skin: 0 }), Buffer.from(Array.from({ length: 64 }, (_, i) => i))]);
  const out = L.writeLook(payload, 7, look());
  expect(out.length).toBe(payload.length);
  expect(L.readLook(out, 7)).toEqual(look());
  expect(Buffer.compare(out.subarray(38), payload.subarray(38))).toBe(0);
  // revision 4: 37 bytes, the 38th is the record's own
  const old = L.writeLook(payload, 4, look());
  expect(old[37]).toBe(payload[37]);
  expect(L.readLook(old, 4)).toEqual({ ...look(), newProportions: false });
  expect(L.changedFields(look(), { ...look(), skin: 1, newProportions: false })).toEqual(["skin", "newProportions"]);
  expect(L.sameLook(look(), { ...look() })).toBe(true);
  expect(() => L.readLook(new Uint8Array(10), 7)).toThrow();
});

test("Kiln's look layer reads in any case, writes as Kiln does and only ever loses fields here", () => {
  expect(L.readLayer(undefined)).toBeNull();
  expect(L.readLayer({ Body: null, Hair: 0 })).toBeNull();
  const layer = L.readLayer({ body: null, hair: 0x7f00beef, Skin: 0x1234 });
  expect(layer).toMatchObject({ body: null, hair: 0x7f00beef, skin: 0x1234, eyes: 0 });
  expect(L.layerFields(layer)).toEqual(["hair", "skin"]);
  expect(L.layerJson(layer)).toEqual({ Body: null, Voice: 0, Preset: 0, Hair: 0x7f00beef, Beard: 0, HairColor: 0, BeardColor: 0,
    Skin: 0x1234, EyeBrows: 0, Eyes: 0 });
  expect(L.readLayer(L.layerJson(layer))).toEqual(layer);
  expect(() => L.readLayer({ Body: 300 })).toThrow();
  expect(() => L.readLayer({ Hair: -1 })).toThrow();
  expect(() => L.readLayer([1])).toThrow();
  expect(L.overLook(look(), layer)).toMatchObject({ hair: 0x7f00beef, skin: 0x1234, eyes: look().eyes });
  const less = L.clearLayer(layer, ["hair"]);
  expect(L.layerFields(less)).toEqual(["skin"]);
  expect(L.clearLayer(less, ["skin"])).toBeNull();
  expect(L.sameLayer(null, { body: null, hair: 0 })).toBe(true);
  expect(L.sameLayer(layer, less)).toBe(false);
  expect(L.readLayer({ Body: 7 })).toMatchObject({ body: 7 });
  // custom body parts (Kiln.Visuals LookOverlayValue.Parts) and the body size (Shape): read, written back (Shape before
  // Parts, as Kiln's member order), kept when a field is taken out, gone when the whole layer goes
  const parted = L.readLayer({ Hair: 0x7f00beef, Parts: { Chest: 7, Hands: 0 }, Shape: { Height: 1.2 } });
  expect(L.layerParts(parted)).toEqual([["Chest", 7], ["Hands", 0]]);
  expect(L.layerJson(parted)).toMatchObject({ Hair: 0x7f00beef, Parts: { Chest: 7, Hands: 0 } });
  expect(L.layerJson(parted).Shape).toEqual({ Height: 1.2, Width: null, Labels: null, Colliders: null, Step: null, Camera: null });
  expect(Object.keys(L.layerJson(parted)).slice(-2)).toEqual(["Shape", "Parts"]);
  expect(L.layerJson(layer)).not.toHaveProperty("Parts");
  expect(L.layerJson(layer)).not.toHaveProperty("Shape");
  expect(L.readLayer(L.layerJson(parted))).toEqual(parted);
  expect(L.readLayer({ Parts: { Chest: 7 } })).not.toBeNull();
  expect(L.readLayer({ Parts: {} })).toBeNull();
  expect(L.readLayer({ Shape: { Height: 1.2 } })).toMatchObject({ shape: { Height: 1.2 }, parts: null });
  expect(() => L.readLayer({ Shape: { Height: "tall" } })).toThrow();
  expect(() => L.readLayer({ Shape: [1] })).toThrow();
  expect(() => L.readLayer({ Parts: { Chest: -1 } })).toThrow();
  expect(() => L.readLayer({ Parts: [7] })).toThrow();
  expect(L.layerParts(L.clearLayer(parted, ["hair"]))).toEqual([["Chest", 7], ["Hands", 0]]);
  expect(L.sameLayer(parted, L.clearLayer(parted, ["hair"]))).toBe(false);
  expect(L.sameLayer(parted, { ...parted, parts: { Chest: 7 } })).toBe(false);
  expect(L.sameLayer(parted, L.readLayer(L.layerJson(parted)))).toBe(true);
});

test("the game's lists: what a new look may name, and what a preset sets", () => {
  const c = K.lookCatalog();
  expect(c.build).toBe(27410447);
  expect(K.lookCatalog(99999999)).toBe(c); // a newer build: the newest older table
  expect(K.lookCatalog(1)).toBe(c); // an older build than any table: the newest
  expect(c.creatorPresets).toHaveLength(25);
  for (const f of ["body", "voice", "preset", "hair", "beard", "hairColor", "beardColor", "skin", "eyeBrows", "eyes"]) {
    expect(K.gameKnows(c, f, look()[f as keyof ReturnType<typeof look>] as number)).toBe(true);
  }
  expect(K.gameKnows(c, "body", 2)).toBe(false);
  expect(K.gameKnows(c, "preset", 0)).toBe(false);
  expect(K.gameKnows(c, "hair", 0)).toBe(true);
  expect(K.gameKnows(c, "skin", PRESET_01)).toBe(false);
  // only changed fields count: the save's own unknown hair stays
  const before = { ...look(), hair: 0x7f00beef };
  expect(K.lookProblems(before, { ...before, skin: 0x1e70734c }, c)).toEqual([]);
  expect(K.lookProblems(before, { ...before, eyes: 0x1234, body: 7 }, c)).toEqual(["body", "eyes"]);
  const p2 = c.creatorPresets[1];
  const next = K.withPreset(look(), p2.id, c);
  expect(next).toMatchObject({ preset: p2.id, body: p2.body, voice: p2.voice, hair: p2.hair, skin: p2.skin, eyes: p2.eyes, newProportions: true });
  expect(K.lookProblems(look(), next, c)).toEqual([]);
  expect(K.lookFromPreset(PRESET_01, c)).toEqual(look());
  expect(K.swatch(c, "skin", look().skin)).toMatch(/^#[0-9a-f]{6}$/);
  expect(K.swatch(c, "skin", 0)).toBeNull();
});

test("labels in the launcher's words", () => {
  const c = K.lookCatalog();
  const t = (key: string, v: Record<string, unknown> = {}) => `${key.split(".").pop()}${Object.keys(v).length ? ":" + Object.values(v).join(",") : ""}`;
  expect(K.lookLabel(t, c, "body", 1)).toBe("male");
  expect(K.lookLabel(t, c, "preset", PRESET_01)).toBe("presetN:01");
  expect(K.lookLabel(t, c, "voice", look().voice)).toMatch(/^voiceN:\d\d$/);
  expect(K.lookLabel(t, c, "hair", 0)).toBe("none");
  expect(K.lookLabel(t, c, "hair", c.listOf("hair")[3].id)).toBe("04 · Pony Bun");
  expect(K.lookLabel(t, c, "hair", c.listOf("hair")[3].id, () => "Bun (game text)")).toBe("Bun (game text)");
  expect(K.lookLabel(t, c, "skin", look().skin)).toMatch(/^colourN:\d\d$/);
  expect(K.lookLabel(t, c, "hair", 0x7f00beef)).toBe("unknown:7f00beef");
  expect(K.layerLabel(t, c, "hair", 0x7f00beef)).toBe("modValue:7f00beef");
  expect(K.layerLabel(t, c, "body", 7)).toBe("bodyN:7");
  const npc = c.lists.presets.find((p: { n: number }) => p.n === 0);
  expect(K.lookLabel(t, c, "preset", npc.id)).toBe(`npcPreset:${K.hexId(npc.id)}`);
});

test("profile names are the ones a server reads back to the same look", () => {
  const c = K.lookCatalog();
  expect(K.profileName(c, "body", 0)).toBe("female");
  expect(K.profileName(c, "preset", PRESET_01)).toBe("Preset 01");
  expect(K.profileName(c, "hair", 0)).toBe("none");
  expect(K.profileName(c, "beard", 0)).toBe("none");
  expect(K.profileName(c, "skin", look().skin)).toMatch(/^Skin \d\d$/);
  expect(K.profileName(c, "hairColor", look().hairColor)).toMatch(/^Hair Colour \d\d$/);
  expect(K.profileName(c, "eyes", look().eyes)).toMatch(/^Eye Colour \d\d$/);
  expect(K.profileName(c, "eyeBrows", look().eyeBrows)).toMatch(/^Eyebrow Colour \d\d$/);
  // repeated style names (four "Pony Bun"s): the first by name, the others by their item id in hex (FindStyle takes the
  // first of a name; it also reads an id, which CheckName lets through when it is not all digits)
  const buns = c.listOf("hair").filter((h: { name: string }) => h.name === "Hair: Pony Bun");
  expect(buns).toHaveLength(4);
  expect(K.profileName(c, "hair", buns[0].id)).toBe("Hair: Pony Bun");
  expect(K.profileName(c, "hair", buns[1].id)).toBe(K.hexId(buns[1].id));
  const npc = c.lists.presets.find((p: { n: number }) => p.n === 0);
  expect(K.profileName(c, "preset", npc.id)).toBeNull();
  // every choice of the pickers has a name, and the names are the fixture's: Kiln.Saves.Tests reads the same file through
  // the server's own codec (CheckName) and ProfileLooks (CharacterCatalog.Find*), so a name the server would not read
  // back to the same look fails there
  const rows: { field: string; id: string; name: string }[] = [];
  for (const field of K.PROFILE_FIELDS) {
    const list = field === "body" ? [{ id: 0 }, { id: 1 }] : field === "preset" ? c.creatorPresets : c.listOf(field);
    for (const e of list) {
      const name = K.profileName(c, field, e.id);
      expect(name).not.toBeNull();
      expect(K.resolveProfileName(c, field, name)).toBe(e.id);
      rows.push({ field, id: K.hexId(e.id), name });
    }
  }
  expect(rows).toHaveLength(2 + 25 + 10 + 40 + 14 + 23 + 23 + 15 + 8 + 15);
  expect(rows).toEqual(JSON.parse(readFileSync(join(import.meta.dir, "fixtures/profile-look-names.json"), "utf8")));
  // hand-written names a server also takes, and ones it refuses
  expect(K.resolveProfileName(c, "hair", "pony bun")).toBe(buns[0].id);
  expect(K.resolveProfileName(c, "preset", "preset 01")).toBe(PRESET_01);
  expect(K.resolveProfileName(c, "preset", "8dda1c5c")).toBe(PRESET_01);
  expect(K.resolveProfileName(c, "preset", "0x8dda1c5c")).toBeNull();
  expect(K.resolveProfileName(c, "preset", "1")).toBeNull();
  expect(K.resolveProfileName(c, "preset", " Preset 01")).toBeNull();
  expect(K.resolveProfileName(c, "body", "MALE")).toBe(1);
  expect(K.resolveProfileName(c, "skin", "Hair Colour 01")).toBeNull();
});

test("an appearance pick is one undo step with its own label", () => {
  const base = { level: 1, xp: 0, knowledge: [], skills: [], main: [], extra: [], equipment: [], look: look(), lookLayer: null };
  expect(describeChange(base, { ...base, look: { ...look(), skin: 1 } }).label.key).toBe("changeLook");
  expect(describeChange(base, { ...base, lookLayer: { body: null, hair: 1 } }).label.key).toBe("changeLook");
});

test("the layer's body size reads as Kiln.Visuals' LookShapeValue.ToShape does", () => {
  expect(L.layerShape(null)).toBeNull();
  expect(L.layerShape({ Hair: 0 })).toBeNull();
  // every factor 1: the game's size
  expect(L.layerShape({ Shape: { Height: 1 } })).toBeNull();
  // a factor left out, null or not above 0 follows the height; a bad height reads as 1
  expect(L.layerShape({ Shape: { Height: 1.08, Width: null } })).toEqual({ height: 1.08, width: 1.08, labels: 1.08, colliders: 1.08, step: 1.08, camera: 1.08 });
  expect(L.layerShape({ shape: { height: 1.2, width: 0.9, step: -1, camera: Number.NaN } }))
    .toEqual({ height: 1.2, width: 0.9, labels: 1.2, colliders: 1.2, step: 1.2, camera: 1.2 });
  expect(L.layerShape({ SHAPE: { Height: 0, Width: 1.1 } })).toEqual({ height: 1, width: 1.1, labels: 1, colliders: 1, step: 1, camera: 1 });
});

test("the body size tab writes the layer's height and width and keeps the factors it does not show", () => {
  const blank = L.withShape(null, { height: 1.1 });
  expect(blank.shape).toEqual({ Height: 1.1, Width: null, Labels: null, Colliders: null, Step: null, Camera: null });
  expect(L.layerFields(blank)).toEqual([]);
  expect(L.layerEmpty(blank)).toBe(false);
  expect(L.layerJson(blank)).toMatchObject({ Body: null, Hair: 0, Shape: { Height: 1.1, Width: null } });
  // another Kiln's factors and members stay; only the height and width change
  const kept = L.readLayer({ Skin: 9, Shape: { Height: 1.2, Step: 0.8, Future: { a: 1 } } });
  const wider = L.withShape(kept, { height: 1.25, width: 1.15 });
  expect(wider.shape).toEqual({ Height: 1.25, Width: 1.15, Labels: null, Colliders: null, Step: 0.8, Camera: null, Future: { a: 1 } });
  expect(wider.skin).toBe(9);
  expect(L.sameLayer(kept, wider)).toBe(false);
  expect(L.sameLayer(wider, L.readLayer(L.layerJson(wider)))).toBe(true);
  expect(L.shapeOf(wider.shape)).toEqual({ height: 1.25, width: 1.15, labels: 1.25, colliders: 1.25, step: 0.8, camera: 1.25 });
  // the game's normal size takes the size out; a size that draws as the game's is none; an empty layer is none
  expect(L.withShape(wider, null)).toEqual({ ...wider, shape: null });
  expect(L.withShape(blank, null)).toBeNull();
  expect(L.withShape(null, { height: 1 })).toBeNull();
  expect(L.withShape(null, { height: 1, width: 1 })).toBeNull();
  expect(L.clearLayer(wider, ["shape"])).toEqual({ ...wider, shape: null });
  expect(L.clearLayer(blank, ["shape"])).toBeNull();
});

test("the body parts tab sets, hides and gives back one slot at a time", () => {
  const one = L.withPart(null, "Chest", 0x7f00a010);
  expect(one).toMatchObject({ body: null, hair: 0, shape: null, parts: { Chest: 0x7f00a010 } });
  expect(L.layerJson(one)).toMatchObject({ Parts: { Chest: 0x7f00a010 } });
  const two = L.withPart(one, "Hands", 0);
  expect(L.layerParts(two)).toEqual([["Chest", 0x7f00a010], ["Hands", 0]]);
  // a slot named in another case is the same slot
  expect(L.layerParts(L.withPart(two, "chest", 5))).toEqual([["Hands", 0], ["chest", 5]]);
  // null gives the slot back to the game; the last slot leaves no layer
  expect(L.layerParts(L.withPart(two, "Hands", null))).toEqual([["Chest", 0x7f00a010]]);
  expect(L.withPart(one, "Chest", null)).toBeNull();
  // the rest of the layer stays
  const mixed = L.withPart(L.readLayer({ Hair: 0x7f00beef, Shape: { Height: 1.1 } }), "Feet", 3);
  expect(mixed).toMatchObject({ hair: 0x7f00beef, shape: { Height: 1.1 }, parts: { Feet: 3 } });
  expect(L.clearLayer(mixed, ["parts"])).toMatchObject({ hair: 0x7f00beef, shape: { Height: 1.1 }, parts: null });
});

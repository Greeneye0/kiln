// The save editor's mod look pickers (src/editor/kiln/mod-looks.js): a pick goes into the character as Kiln's
// Appearance.Set puts it there (AppearanceRuntime.Split: the game's bytes keep a game look under each mod look, owner
// pick D1), a race is CharacterLook.WithPreset (the preset, then every look it names), the pickers' groups and the Kiln
// runtime each pick needs.
import { expect, test } from "bun:test";
// @ts-ignore: shared browser codec
import * as L from "../src/editor/shared/character-look.mjs";
// @ts-ignore
import * as K from "../src/editor/kiln/looks.js";
// @ts-ignore
import * as M from "../src/editor/kiln/mod-looks.js";
// @ts-ignore
import { readModLooks } from "../src/editor/kiln/look-parts.js";

const catalog = K.lookCatalog();
const list = (f: string) => catalog.listOf(f) as { id: number; swatch?: string }[];
const hex = (n: number) => `0x${(n >>> 0).toString(16).padStart(8, "0")}`;
const P = catalog.creatorPresets as Record<string, number>[];
const BASE = P[0];
// the character's game bytes: preset 01's look
const look = () => K.lookFromPreset(BASE.id, catalog);

const MOD = { hairBased: 0x7f00b001, hairPlain: 0x7f00b002, beard: 0x7f00b003, skin: 0x7f00c001, skinNear: 0x7f00c002, hairColor: 0x7f00c003,
  eyes: 0x7f00c004, race: 0x7f00d001, part: 0x7f00e001, locked: 0x7f00c005, modsOnly: 0x7f00c006, off: 0x7f00c007 } as const;
const skin = list("skin"), hairColors = list("hairColor"), styles = list("hair"), beards = list("beard");

/** A race's 38 bytes: preset `base`'s look with a mod skin and a game hairstyle the base preset doesn't have. */
const raceBytes = () => {
  const l = { ...K.lookFromPreset(P[3].id, catalog), preset: MOD.race, skin: MOD.skin, hair: styles[2].id, body: 0 };
  return Buffer.from(L.encodeLook(l)).toString("hex");
};

const mods = () => readModLooks({
  format: 1,
  items: [
    { id: hex(MOD.hairBased), key: "races:braids", mod: "races", kind: "hair", displayName: "Braids", base: hex(styles[3].id) },
    { id: hex(MOD.hairPlain), key: "races:spikes", mod: "races", kind: "hair", name: "Kiln_Spikes" },
    { id: hex(MOD.beard), key: "races:forked", mod: "other", kind: "beard", base: hex(beards[2].id) },
    { id: hex(MOD.part), key: "races:horns", mod: "races", kind: "part", slot: "Head", displayName: "Horns" },
  ],
  colors: [
    { id: hex(MOD.skin), key: "races:ash", mod: "races", kind: "Skin", color: "#8090a0", base: hex(skin[2].id), name: "Ash" },
    // no base: the game colour of its kind closest to it (this one is skin[3]'s exactly)
    { id: hex(MOD.skinNear), key: "races:near", mod: "races", kind: "Skin", color: `#${skin[3].swatch}` },
    { id: hex(MOD.hairColor), key: "races:frost", mod: "races", kind: "Hair", color: `#${hairColors[6].swatch}`, base: hex(hairColors[4].id) },
    { id: hex(MOD.eyes), key: "races:glow", mod: "races", kind: "Eyes", color: "#40ff40" },
    { id: hex(MOD.locked), key: "races:gold", mod: "races", kind: "Skin", color: "#ffd700", unlock: "Knowledge: gold" },
    { id: hex(MOD.modsOnly), key: "races:prize", mod: "races", kind: "Skin", color: "#ff00ff", unlock: "Mods only" },
    { id: hex(MOD.off), key: "gone:x", mod: "gone", kind: "Skin", color: "#00ffff", enabled: false },
  ],
  presets: [{ id: hex(MOD.race), key: "races:elf", mod: "races", base: hex(P[3].id), name: "Elf", group: "Elves", look: raceBytes() }],
  mods: [
    { id: "races", name: "Race Pack", enabled: true, report: true, pending: false },
    { id: "other", name: "Other", enabled: true, report: true, pending: false },
    { id: "waiting", name: "Waiting Pack", enabled: true, report: false, pending: true },
    { id: "gone", name: "Gone", enabled: false, report: true, pending: false },
  ],
});

test("a mod hairstyle goes into the layer; the bytes get its game like-style, else keep theirs", () => {
  const m = mods();
  const before = look();
  const a = M.pickModField(before, null, "hair", MOD.hairBased, catalog, m);
  expect(a.layer).toMatchObject({ hair: MOD.hairBased, skin: 0, shape: null, parts: null });
  expect(L.layerFields(a.layer)).toEqual(["hair"]);
  expect(a.look).toEqual({ ...before, hair: styles[3].id });
  // no like-style: the bytes keep the game hairstyle they had
  const b = M.pickModField(before, null, "hair", MOD.hairPlain, catalog, m);
  expect(b.look).toEqual(before);
  expect(b.layer.hair).toBe(MOD.hairPlain);
  // a game hairstyle picked over a mod's takes the mod's out of the layer
  const c = M.pickModField(a.look, a.layer, "hair", styles[1].id, catalog, m);
  expect(c.layer).toBeNull();
  expect(c.look.hair).toBe(styles[1].id);
  // the other mod looks stay when one field changes
  const d = M.pickModField(a.look, a.layer, "beard", MOD.beard, catalog, m);
  expect(d.layer).toMatchObject({ hair: MOD.hairBased, beard: MOD.beard });
  expect(d.look.hair).toBe(styles[3].id);
  expect(d.look.beard).toBe(beards[2].id);
});

test("a mod colour goes into the layer; the bytes get its base, else the closest game colour of the field", () => {
  const m = mods();
  const before = look();
  expect(M.pickModField(before, null, "skin", MOD.skin, catalog, m)).toEqual({ look: { ...before, skin: skin[2].id },
    layer: expect.objectContaining({ skin: MOD.skin }) });
  expect(M.pickModField(before, null, "skin", MOD.skinNear, catalog, m).look.skin).toBe(skin.find((x) => x.swatch === skin[3].swatch)!.id);
  // a hair colour is a beard's too (same kind): its base
  expect(M.pickModField(before, null, "beardColor", MOD.hairColor, catalog, m).look.beardColor).toBe(hairColors[4].id);
  // a skin colour as a hair colour (another kind): the hair colour closest to it
  const near = M.nearestColor(catalog, "hairColor", [0x80, 0x90, 0xa0]);
  expect(near).not.toBe(0);
  expect(M.pickModField(before, null, "hairColor", MOD.skin, catalog, m).look.hairColor).toBe(near);
  // a colour no mod reports: the bytes keep theirs
  const unknown = M.pickModField(before, null, "eyes", 0x7f00ffff, catalog, m);
  expect(unknown.look).toEqual(before);
  expect(unknown.layer.eyes).toBe(0x7f00ffff);
  // every byte a pick the pickers offer writes is one the game's own lists have (owner pick D1): any mod colour in any
  // colour field, a mod's hairstyles in the hair and its beards in the beard
  const offered: [string, number[]][] = [...["skin", "hairColor", "beardColor", "eyes", "eyeBrows"].map((f): [string, number[]] =>
    [f, [MOD.skin, MOD.skinNear, MOD.hairColor, MOD.eyes]]), ["hair", [MOD.hairBased, MOD.hairPlain]], ["beard", [MOD.beard]]];
  for (const [f, ids] of offered) {
    for (const id of ids) expect([f, id, K.lookProblems(before, M.pickModField(before, null, f, id, catalog, m).look, catalog)]).toEqual([f, id, []]);
  }
});

test("the nearest game colour matches Kiln's (redmean, the first of a tie)", () => {
  for (const c of hairColors.slice(0, 8)) {
    const rgb = [0, 2, 4].map((i) => parseInt(c.swatch!.slice(i, i + 2), 16));
    expect(M.nearestColor(catalog, "hairColor", rgb)).toBe(hairColors.find((x) => x.swatch === c.swatch)!.id);
  }
  expect(M.nearestColor(catalog, "skin", null)).toBe(0);
});

test("a race sets its preset first, then every look it names; body parts come off, the body size stays", () => {
  const m = mods();
  const race = m.presets.get(MOD.race);
  const named = M.presetLook(race);
  expect(named).toMatchObject({ preset: MOD.race, skin: MOD.skin, hair: styles[2].id, body: 0 });
  // the character wears a mod hairstyle, a body part and a size
  const start = M.pickModField(look(), null, "hair", MOD.hairBased, catalog, m);
  const worn = L.withShape(L.withPart(start.layer, "Chest", MOD.part), { height: 1.1 });
  const r = M.pickRace(start.look, worn, race, catalog, m);
  // the bytes: the race's game preset, then the race's own game looks over it (its hairstyle, not the preset's)
  expect(r.look.preset).toBe(P[3].id);
  expect(r.look.hair).toBe(styles[2].id);
  expect(r.look.hair).not.toBe(P[3].hair);
  expect(r.look.body).toBe(0);
  expect(r.look.skin).toBe(skin[2].id);
  for (const f of ["voice", "beard", "hairColor", "beardColor", "eyeBrows", "eyes"]) expect(r.look[f]).toBe(named[f]);
  // the layer: the race and its mod skin; the old mod hairstyle and the body part are gone, the size stays
  expect(r.layer).toMatchObject({ preset: MOD.race, skin: MOD.skin, hair: 0, parts: null, shape: { Height: 1.1 } });
  expect(K.lookProblems(start.look, r.look, catalog)).toEqual([]);
  // a race whose look Kiln has not written: nothing to put on
  expect(M.pickRace(start.look, worn, { ...race, look: null }, catalog, m)).toBeNull();
  expect(M.presetLook({ look: "zz" })).toBeNull();
});

test("taking a mod look off leaves the rest of the layer as it was", () => {
  const m = mods();
  const a = M.pickModField(look(), null, "skin", MOD.skin, catalog, m);
  const b = M.pickModField(a.look, L.withShape(a.layer, { height: 0.9 }), "eyes", MOD.eyes, catalog, m);
  expect(L.layerFields(b.layer)).toEqual(["skin", "eyes"]);
  const off = L.clearLayer(b.layer, ["skin"]);
  expect(off).toMatchObject({ skin: 0, eyes: MOD.eyes, shape: { Height: 0.9 } });
  expect(L.clearLayer(L.clearLayer(off, ["eyes"]), ["shape"])).toBeNull();
});

test("the pickers list each enabled mod's looks under it; Mods only looks and disabled mods are not offered", () => {
  const groups = M.modGroups(mods());
  expect(groups.map((g: { mod: { id: string } }) => g.mod.id)).toEqual(["races", "other"]);
  const races = groups[0];
  expect(races.mod.name).toBe("Race Pack");
  expect(races.presets.map((p: { id: number }) => p.id)).toEqual([MOD.race]);
  expect(races.colors.skin.map((c: { id: number }) => c.id)).toEqual([MOD.skin, MOD.skinNear, MOD.locked]);
  expect(races.colors.skin[2].unlock).toBe("Knowledge: gold");
  // a hair colour is offered for the hair and the beard
  expect(races.colors.hairColor.map((c: { id: number }) => c.id)).toEqual([MOD.hairColor]);
  expect(races.colors.beardColor.map((c: { id: number }) => c.id)).toEqual([MOD.hairColor]);
  expect(races.colors.eyes.map((c: { id: number }) => c.id)).toEqual([MOD.eyes]);
  expect(races.hair.map((c: { id: number }) => c.id)).toEqual([MOD.hairBased, MOD.hairPlain]);
  expect(races.parts.map((c: { id: number }) => c.id)).toEqual([MOD.part]);
  expect(groups[1].beard.map((c: { id: number }) => c.id)).toEqual([MOD.beard]);
  expect(M.pendingMods(mods()).map((x: { id: string }) => x.id)).toEqual(["waiting"]);
  expect(M.modGroups(readModLooks(null))).toEqual([]);
});

test("a mod with only body parts has nothing under its name on the Mod looks tab (its parts are on the Body parts tab)", () => {
  const looks = readModLooks({
    format: 1,
    items: [{ id: hex(MOD.part), key: "claws:claws", mod: "claws", kind: "part", slot: "Hands", displayName: "Claws" }],
    mods: [{ id: "claws", name: "Claw Pack", enabled: true, report: true, pending: false }],
  });
  const groups = M.modGroups(looks);
  expect(groups.map((g: { mod: { id: string } }) => g.mod.id)).toEqual(["claws"]);
  expect(groups.filter(M.showsModLooks)).toEqual([]);
  // with one mod look beside them it is shown
  expect(M.modGroups(mods()).filter(M.showsModLooks).map((g: { mod: { id: string } }) => g.mod.id)).toEqual(["races", "other"]);
});

test("each pick needs a Kiln runtime that reads it; an older one would drop it", () => {
  expect(M.runtimeReads(null, "hair")).toBe(false);
  // the launcher mock's runtime, older than either
  expect(M.runtimeReads("0.2.0-dev+20261104.0f1ffa6", "hair")).toBe(false);
  expect(M.runtimeReads("0.2.0-dev.33.16", "hair")).toBe(false);
  expect(M.runtimeReads("0.2.0-dev.33.17", "hair")).toBe(true);
  expect(M.runtimeReads("0.2.0-dev.33.17", "beard")).toBe(true);
  for (const what of ["preset", "skin", "parts", "shape"]) {
    expect(M.runtimeReads("0.2.0-dev.33.17", what)).toBe(false);
    expect(M.runtimeReads("0.2.0-dev.33.17.1", what)).toBe(true);
    expect(M.runtimeReads("0.2.0-dev.33.18+20261219.abc1234", what)).toBe(true);
    expect(M.runtimeReads("0.2.0", what)).toBe(true);
  }
});

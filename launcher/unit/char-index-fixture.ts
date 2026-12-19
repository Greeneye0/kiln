// A SYNTHETIC character art index (char3d-art's `index.json`, dev33/out/char3d-art/FORMAT.md format 1) for the
// look -> parts tests (unit/look-parts.test.ts) and the editor wiring (tests/editor-appearance.spec.ts). No game data:
// the preset, hairstyle, beard and colour ids are the ones Kiln already ships in data/character-looks.json (the creator's
// lists by id); every body part, model, colour value and gradient here is made up, shaped like the real index:
//  - body parts per slot, a male model with a {Female} visualModels entry (VC_Body_Chest_01 in the real data);
//  - heads per gender, each raising one jaw (JawNN) in its blendShapeMask;
//  - hair: a plain model with a Female morph and {Hat}, {Hood}, {Female, Hat}, {Female, Hood} variants;
//  - beards: one model with Female and Jaw01..16 morphs;
//  - starter clothes: a chest that hides the body's chest and has Female and Tight morphs, arms with a {Shield} variant,
//    legs hiding the crotch, feet with a {Female} variant hiding the feet; Preset 03 also wears a hood raising Hood.
// Shaped as FORMAT.md section 3 (maps keyed by id, `number`, `parts`, `tint` bytes, `grad/<id>.webp`) except that model
// ids are readable names ("m:hair:2") instead of FNV hex: the resolver treats a model id as an opaque key.
import looks from "../src/editor/data/character-looks.json" with { type: "json" };
import * as P from "../src/editor/kiln/look-parts.js";
// @ts-ignore: shared browser codec
import { encodeLook } from "../src/editor/shared/character-look.mjs";

export const JAWS = Array.from({ length: 16 }, (_, i) => `Jaw${String(i + 1).padStart(2, "0")}`);
export const BODY = ["neck", "collar", "chest", "waist", "crotch", "upperArms", "lowerArms", "hands", "upperLegs", "lowerLegs", "feet"];
export const HOOD_PRESET = 3;

const table = looks.tables[0];
const hex = (n: number) => (n >>> 0).toString(16).padStart(8, "0");
// a made-up id per name (FNV-1a-32 of the name; real ids are FNV-1a-32 of a GUID)
export function fakeId(name: string) {
  let h = 0x811c9dc5;
  for (const c of Buffer.from(name)) h = Math.imul(h ^ c, 0x01000193) >>> 0;
  return h >>> 0;
}
export const itemId = (name: string) => fakeId(`item:${name}`);
export const headName = (female: boolean, jaw: number) => `VC_Head_${female ? "Female" : "Male"}_${String(jaw).padStart(2, "0")}`;
export const jawOf = (n: number) => ((Math.max(1, n) - 1) % 16) + 1;
export const hairName = (i: number) => `VC_Hair_${String(i).padStart(2, "0")}`;
export const beardName = (i: number) => `VC_Beard_${String(i).padStart(2, "0")}`;
export const gradientFile = (id: string) => `grad/${id}.webp`;

/** sRGB swatch bytes -> a made-up linear colour (the real one is the creator's HdrColorRgb). */
const linear = (sw: string) => [0, 2, 4].map((i) => Math.round(((parseInt(sw.slice(i, i + 2), 16) / 255) ** 2.2) * 1000) / 1000);
const ui = (sw: string) => [0, 2, 4].map((i) => parseInt(sw.slice(i, i + 2), 16) / 255);
/** FORMAT.md Color.tint: round(clamp(color, 0, 1) x 255). */
export const tintOf = (c: number[]) => c.map((x) => Math.round(Math.min(1, Math.max(0, x)) * 255));
const GUID = (n: number) => `${hex(n)}-0000-4000-8000-${hex(fakeId(`guid:${n}`))}0000`;

/** The synthetic index; `jaw(presetNumber, female)` picks each preset's head jaw (default: its own number). */
export function syntheticIndex(opts: { jaw?: (n: number, female: boolean) => number } = {}) {
  const jaw = opts.jaw ?? ((n: number) => jawOf(n));
  const items: Record<string, Record<string, unknown>> = {};
  const itemNames: Record<string, string> = {};
  const models: Record<string, Record<string, unknown>> = {};
  const model = (key: string, blendShapes: string[] = []) => {
    models[key] = { guid: GUID(fakeId(key)), name: key, file: `geo/${key}.bin`, bytes: 0, skeleton: "87b29df6", blendShapes, groups: [], submeshes: [] };
    return key;
  };
  const item = (name: string, slot: string, eq: Record<string, unknown>, id = itemId(name)) => {
    items[hex(id)] = { guid: GUID(id), name, slot, visualModel: null, visualModels: [], hideMask: [], blendShapeMask: [], ...eq };
    itemNames[name] = hex(id);
    return id;
  };
  // model keys are compared without case (the real ones are GUIDs): written in lower case here
  for (const s of BODY) item(`VC_Body_${s}_01`, `BodyPart_${s}`, {
    visualModel: model(`m:${s.toLowerCase()}:male`), visualModels: [{ mask: ["Female"], model: model(`m:${s.toLowerCase()}:female`) }] });
  for (const female of [false, true]) for (let j = 1; j <= 16; j++) {
    item(headName(female, j), "BodyPart_Head", { visualModel: model(`m:head:${female ? "female" : "male"}:${j}`), blendShapeMask: [JAWS[j - 1]] });
  }
  table.hairstyles.forEach((h, i) => {
    const k = `m:hair:${i + 1}`;
    item(hairName(i + 1), "BodyPart_Hair", { visualModel: model(k, ["Female"]), visualModels: [
      { mask: ["Hat"], model: model(`${k}:hat`) }, { mask: ["Hood"], model: model(`${k}:hood`) },
      { mask: ["Female", "Hat"], model: model(`${k}:hat:f`) }, { mask: ["Female", "Hood"], model: model(`${k}:hood:f`) }] }, parseInt(h.id, 16));
  });
  table.beards.forEach((b, i) => {
    if (parseInt(b.id, 16) === 0) return;
    item(beardName(i + 1), "BodyPart_Beard", { visualModel: model(`m:beard:${i + 1}`, ["Female", ...JAWS]) }, parseInt(b.id, 16));
  });
  const starter = {
    armourUpperBody: item("Armor_T0_Starter_Chest", "Armour_UpperBody", { visualModel: model("m:starter:chest", ["Female", "Tight"]), hideMask: ["BodyPart_Chest"] }),
    armourArms: item("Armor_T0_Starter_Arms", "Armour_Arms", { visualModel: model("m:starter:arms", ["Female"]),
      visualModels: [{ mask: ["Shield"], model: model("m:starter:arms:shield") }] }),
    armourLowerBody: item("Armor_T0_Starter_Legs", "Armour_LowerBody", { visualModel: model("m:starter:legs", ["Female"]), hideMask: ["BodyPart_Crotch"] }),
    armourFeet: item("Armor_T0_Starter_Feet", "Armour_Feet", { visualModel: model("m:starter:feet"),
      visualModels: [{ mask: ["Female"], model: model("m:starter:feet:f") }], hideMask: ["BodyPart_Feet"] }),
  };
  const hood = item("Armor_T0_Starter_Hood", "Armour_Head", { visualModel: model("m:starter:hood", ["Female"]), blendShapeMask: ["Hood"] });
  const colors: Record<string, Record<string, any>> = {};
  const lists: Record<string, string[]> = { skin: [], hair: [], eyes: [], eyebrows: [], hairstyles: [], beards: [], voices: [] };
  for (const [kind, rows] of Object.entries(table.colors)) (rows as { id: string; swatch: string }[]).forEach((c, i) => {
    const list = kind === "eyeBrows" ? "eyebrows" : kind;
    lists[list].push(c.id);
    // hair colours draw through their gradient (their `color` is 0); the others through `tint`
    const color = kind === "hair" ? [0, 0, 0] : linear(c.swatch);
    const e = (colors[c.id] ??= { kinds: [], number: {}, color, tint: tintOf(color), ui: ui(c.swatch), gradient: null, knowledge: "00000000" });
    e.kinds.push(list);
    e.number[list] = i + 1;
    if (kind === "hair") e.gradient = { file: gradientFile(c.id), size: [256, 1], srgb: true };
  });
  lists.hairstyles = table.hairstyles.map((h) => h.id);
  lists.beards = table.beards.map((b) => b.id);
  // the creator's order (number 1..N), then the presets it does not offer (number 0)
  const presets = [...table.presets].sort((a, b) => (a.n || 1e3) - (b.n || 1e3)).map((p, i) => {
    const female = p.body === 0;
    const n = p.n || i + 1;
    const parts: Record<string, string> = { head: hex(itemId(headName(female, jaw(n, female)))), hair: p.hair, beard: p.beard };
    for (const s of BODY) parts[s] = hex(itemId(`VC_Body_${s}_01`));
    for (const [s, id] of Object.entries(starter)) parts[s] = hex(id);
    parts.armourHead = p.n === HOOD_PRESET ? hex(hood) : "00000000";
    return { id: p.id, guid: GUID(parseInt(p.id, 16)), number: p.n, gender: female ? "female" : "male", voice: "00000000", parts,
      colors: { skin: p.skin, hair: p.hairColor, beard: p.beardColor, eyes: p.eyes, eyebrows: p.eyeBrows } };
  });
  const view = (yaw: number) => ({ lookAt: [1.1, 0.97, 0], distance: 4.6, pitch: 2, yaw, fov: 30, mirrored: true });
  return {
    format: 1, recipe: 1, game: { build: "1326332", kfcVersion: "1326332|synthetic", steamBuild: String(table.build) }, yawSign: -1,
    texCap: 1024, fallbackCap: 512, blendShapes: P.BLEND_FLAGS,
    // FORMAT.md's form: the masks without Shield, `shield: true` on the upper body and the arms
    partSlots: P.SLOTS.filter((s) => s !== "eyeBrow").map((s) => ({ part: s, hide: s.startsWith("armour") ? null : P.HIDE_NAME[s],
      mask: P.slotMask(s, ["Shield"]), shield: s === "armourUpperBody" || s === "armourArms" })),
    views: { pregame: { fullBody: view(148.5), head: view(160) }, ingame: {} },
    presets, lists, colors, items, itemNames, models, materials: {}, textures: {}, skeletons: {}, poses: {}, problems: [],
  };
}

/** Installed mods' looks (kiln-manage modded looks), as the tests use them. 0x7f00beef is the mock's mod hairstyle
 *  (api/mockEditor.ts: Brienne). */
export const MOD = {
  hairGltf: 0x7f00beef, beardLike: 0x7f00be01, hairItemModel: 0x7f00be02, handsGltf: 0x7f00be03, broken: 0x7f00be04,
  skin: 0x7f00c001, hairColor: 0x7f00c002, hairColorNoBase: 0x7f00c003, preset: 0x7f00d001, gold: 0x7f00c004, prize: 0x7f00c005,
};
export function syntheticModLooks() {
  const presets = table.presets.filter((p) => p.n > 0);
  return {
    format: 1,
    items: [
      { id: hex(MOD.hairGltf), key: "character-looks:braids", mod: "character-looks", kind: "hair", name: "Kiln_Braids",
        model: { gltf: "modded/looks/character-looks/models/braids.glb", morphs: ["Female", "Hat"] },
        visualModels: [{ mask: ["Hood"], model: { gltf: "modded/looks/character-looks/models/braids-hood.glb", morphs: [] } },
          { mask: ["Female", "Hood"], model: { gltf: "modded/looks/character-looks/models/braids-hood.glb", morphs: ["Female"] } }],
        hides: [], fits: [] },
      { id: hex(MOD.beardLike), key: "character-looks:long-beard", mod: "character-looks", kind: "beard", name: "Kiln_LongBeard",
        like: beardName(3) },
      { id: hex(MOD.hairItemModel), key: "character-looks:pony", mod: "character-looks", kind: "hair", name: "Kiln_Pony",
        model: { item: hairName(5) } },
      { id: hex(MOD.handsGltf), key: "character-looks:claws", mod: "character-looks", kind: "part", slot: "Hands", name: "Kiln_Claws",
        model: { gltf: "modded/looks/character-looks/models/claws.glb", morphs: ["Female"] }, hides: [], fits: [] },
      // a look whose glTF this launcher could not copy and that is like nothing: undrawable
      { id: hex(MOD.broken), key: "character-looks:broken", mod: "character-looks", kind: "hair", name: "Kiln_Broken", model: null },
    ],
    colors: [
      { id: hex(MOD.skin), key: "character-looks:ember", mod: "character-looks", kind: "Skin", color: "#c8502a", base: null },
      { id: hex(MOD.hairColor), key: "character-looks:frost", mod: "character-looks", kind: "Hair", color: "#a0d8ff", tips: "#ffffff",
        base: `0x${table.colors.hair[4].id}` },
      { id: hex(MOD.hairColorNoBase), key: "character-looks:ink", mod: "character-looks", kind: "Hair", color: `#${table.colors.hair[7].swatch}`,
        tips: "#000000", base: null },
    ],
    presets: [{ id: hex(MOD.preset), key: "character-looks:tiefling", mod: "character-looks", base: `0x${presets[6].id}`,
      parts: { Head: headName(false, 11) } }],
  };
}

/** syntheticModLooks with what the save editor's pickers show (kiln-manage modded_looks: names, unlocks, a race's own look
 *  as 38 bytes, the mods and whether Kiln has read them): a race "Tiefling" (Preset 07's game looks with the mod skin and
 *  Preset 03's hairstyle), named colours, the claws a Hands part, a colour only mods give (not offered), a knowledge-locked
 *  one, a mod the game has not loaded yet and a disabled one. */
export function pickerModLooks() {
  const base = syntheticModLooks();
  const presets = table.presets.filter((p) => p.n > 0);
  const p7 = presets[6], id = (h: string) => parseInt(h, 16) >>> 0;
  const race = Buffer.from(encodeLook({ body: 0, voice: id(p7.voice), preset: MOD.preset, hair: id(presets[2].hair), beard: 0, hairColor: id(p7.hairColor),
    beardColor: id(p7.beardColor), skin: MOD.skin, eyeBrows: id(p7.eyeBrows), eyes: id(p7.eyes), newProportions: true })).toString("hex");
  const names: Record<string, Record<string, unknown>> = {
    [hex(MOD.hairGltf)]: { displayName: "Braids" }, [hex(MOD.beardLike)]: { displayName: "Long beard", base: `0x${table.beards[3].id}` },
    [hex(MOD.hairItemModel)]: { displayName: "Pony", base: `0x${table.hairstyles[5].id}` }, [hex(MOD.handsGltf)]: { displayName: "Claws" },
    [hex(MOD.broken)]: { enabled: false },
  };
  return {
    ...base,
    items: base.items.map((it) => ({ ...it, enabled: true, unlock: null, preview: null, ...(names[it.id] ?? {}) })),
    colors: [
      ...base.colors.map((c, i) => ({ ...c, name: ["Ember", "Frost", "Ink"][i], unlock: null, enabled: true })),
      { id: hex(MOD.gold), key: "character-looks:gold", mod: "character-looks", kind: "Skin", color: "#d8b048", base: null, name: "Gold",
        unlock: "Knowledge: gold", enabled: true },
      { id: hex(MOD.prize), key: "character-looks:prize", mod: "character-looks", kind: "Skin", color: "#ff00ff", base: null, name: "Prize",
        unlock: "Mods only", enabled: true },
    ],
    presets: base.presets.map((p) => ({ ...p, name: "Tiefling", group: "Infernal", look: race, unlock: null, preview: null, enabled: true })),
    mods: [
      { id: "character-looks", name: "Character Looks", enabled: true, report: true, pending: false },
      { id: "waiting-pack", name: "Waiting Pack", enabled: true, report: false, pending: true },
      { id: "gone", name: "Gone", enabled: false, report: true, pending: false },
    ],
  };
}

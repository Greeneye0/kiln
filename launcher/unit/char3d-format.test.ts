// The character art reader (src/editor/kiln/char3d/format.js) over the SYNTHETIC cube-man (unit/fixtures/char3d: lane
// char3d-art's FORMAT.md format 1), refusals of bad files, the look as lane char3d-parts' scene.model, the spike's
// single-look layout, and the textures' KTX2 / GPU choices.
import { expect, test } from "bun:test";
// @ts-ignore: browser modules
import * as F from "../src/editor/kiln/char3d/format.js";
// @ts-ignore
import * as M from "../src/editor/kiln/char3d/maths.js";
// @ts-ignore
import * as T from "../src/editor/kiln/char3d/textures.js";
import { makeCubeman, JOINTS } from "./fixtures/char3d/cubeman";

const close = (a: ArrayLike<number>, b: ArrayLike<number>, eps = 1e-5) => {
  expect(a.length).toBe(b.length);
  for (let i = 0; i < a.length; i++) expect(Math.abs(a[i] - b[i])).toBeLessThan(eps);
};
const ab = (u: Uint8Array) => u.buffer.slice(u.byteOffset, u.byteOffset + u.byteLength);

test("the cube-man's chest reads back from its FORMAT.md file: f32 streams, u8 normalised colour and weights, u16 joints", () => {
  const cm = makeCubeman();
  const m = (cm.index as any).models.chest;
  const buf = ab(cm.files.get(m.file)!);
  expect(buf.byteLength).toBe(m.bytes);
  const g = F.parseGroup(buf, m.groups[0], { jointCount: 4 });
  const index = F.parseIndex(buf, m.submeshes[0].index, g.vertexCount);
  expect(g.vertexCount).toBe(24);
  expect(index).toBeInstanceOf(Uint16Array);
  expect(index.length).toBe(36);
  // the first face is +z: its first vertex is at (-0.25, 0.65, 0.15) (the art is in the view's space already)
  close(g.position.slice(0, 3), [-0.25, 0.65, 0.15]);
  close(g.normal.slice(0, 3), [0, 0, 1]);
  close(g.tangent.slice(0, 4), [1, 0, 0, 1]);
  close(g.uv.slice(0, 2), [0, 1]);
  close(g.color.slice(0, 4), [1, 1, 1, 1]);
  close(g.weights.slice(0, 4), [1, 0, 0, 0]);
  expect(Array.from(g.joints.slice(0, 4))).toEqual([1, 0, 0, 0]);
  // the Female blend shape moves only the top vertices, forward and outward
  const d = g.morphs.Female;
  expect(d.length).toBe(72);
  for (let i = 0; i < 24; i++) {
    const y = g.position[i * 3 + 1];
    if (y < 1.2) close(d.slice(i * 3, i * 3 + 3), [0, 0, 0]);
    else expect(Math.sign(d[i * 3])).toBe(Math.sign(g.position[i * 3]) || 0);
  }
  // every face is counter-clockwise from outside (three.js's front faces, FORMAT.md section 2)
  for (let t = 0; t < index.length; t += 3) {
    const p = [0, 1, 2].map((k) => Array.from(g.position.slice(index[t + k] * 3, index[t + k] * 3 + 3)));
    const e1 = p[1].map((v, k) => v - p[0][k]), e2 = p[2].map((v, k) => v - p[0][k]);
    const n = [e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]];
    const vn = Array.from(g.normal.slice(index[t] * 3, index[t] * 3 + 3));
    expect(n[0] * vn[0] + n[1] * vn[1] + n[2] * vn[2]).toBeGreaterThan(0);
  }
});

test("a model of two vertex groups and a group of two submeshes: each index is local to its group", () => {
  const cm = makeCubeman();
  const idx = cm.index as any;
  const head = idx.models.head, hair = idx.models.hair;
  const hb = ab(cm.files.get(head.file)!);
  expect(head.submeshes.map((s: any) => [s.group, s.material, s.flags])).toEqual([[0, "m-face", []], [1, "m-eyes", ["DoubleSided"]]]);
  const eyes = F.parseGroup(hb, head.groups[1], { jointCount: 4 });
  expect(eyes.vertexCount).toBe(48);
  const ei = F.parseIndex(hb, head.submeshes[1].index, eyes.vertexCount);
  expect(Math.max(...ei)).toBe(47);
  close(eyes.position.slice(0, 3), [0.04, 1.63, 0.165]);
  // the hair: one group, the cap's triangles and the card's
  const rb = ab(cm.files.get(hair.file)!);
  const g = F.parseGroup(rb, hair.groups[0], { jointCount: 4 });
  const [cap, card] = hair.submeshes.map((s: any) => F.parseIndex(rb, s.index, g.vertexCount));
  expect(Math.max(...cap)).toBe(23);
  expect(Math.min(...card)).toBe(24);
  expect(hair.blendShapes).toEqual([]);
  expect(idx.models.beard.blendShapes).toEqual(["Jaw03"]);
});

test("bad geometry stops with a reason, not garbage", () => {
  const st = (offset: number, count: number, type: string, size: number) => ({ offset, count, type, size, normalized: false });
  const buf = new ArrayBuffer(64);
  expect(() => F.parseGroup(buf, { streams: {} })).toThrow(/no position/);
  expect(() => F.parseGroup(buf, { vertexCount: 9, streams: { position: st(0, 9, "f32", 3) } })).toThrow(/outside the file/);
  expect(() => F.parseGroup(buf, { vertexCount: 3, streams: { position: st(0, 3, "q32", 3) } })).toThrow(/unknown stream type/);
  expect(() => F.parseGroup(buf, { vertexCount: 3, streams: { position: st(2, 3, "f32", 3) } })).toThrow(/outside the file/);
  expect(() => F.parseGroup(buf, { vertexCount: 4, streams: { position: st(0, 3, "f32", 3) } })).toThrow(/position has 9 values for 4/);
  const ok = new Float32Array(16);
  expect(() => F.parseGroup(ok.buffer, { vertexCount: 3, streams: { position: st(0, 3, "f32", 3), normal: st(0, 2, "f32", 3) } })).toThrow(/normal has 6 values/);
  expect(() => F.parseGroup(ok.buffer, { vertexCount: 3, streams: { position: st(0, 3, "f32", 3) }, morphs: { Female: st(0, 2, "f32", 3) } })).toThrow(/Female has 6 values/);
  expect(() => F.parseGroup(ok.buffer, { vertexCount: 3, streams: { position: st(0, 3, "f32", 3), joints: st(36, 3, "u16", 4) } })).toThrow(/joints without weights/);
  const ix = new Uint16Array(ok.buffer, 36, 3);
  ix.set([0, 1, 7]);
  expect(() => F.parseIndex(ok.buffer, st(36, 3, "u16", 1), 3)).toThrow(/index 7 past 3/);
  ix.set([0, 1, 2]);
  expect(Array.from(F.parseIndex(ok.buffer, st(36, 3, "u16", 1), 3))).toEqual([0, 1, 2]);
  expect(() => F.parseIndex(ok.buffer, st(36, 2, "u16", 1), 3)).toThrow(/multiple of 3/);
  expect(() => F.parseIndex(ok.buffer, st(0, 3, "f32", 1), 3)).toThrow(/not u16 or u32/);
  // the spike's per-submesh files (Python struct codes): the same checks
  new Uint32Array(ok.buffer, 40, 3).set([0, 1, 2]);
  expect(() => F.parseGeometry(ok.buffer, { position: [0, 9, "f"] })).toThrow(/no index/);
  expect(F.parseGeometry(ok.buffer, { position: [0, 9, "f"], index: [40, 3, "I"] }).vertexCount).toBe(3);
  expect(F.parseGeometry(ok.buffer, { position: [0, 9, "f"], color: [0, 12, "Bn"], index: [40, 3, "I"] }).color).toBeInstanceOf(Float32Array);
});

test("a joint past the skeleton is refused", () => {
  const cm = makeCubeman();
  const m = (cm.index as any).models.arm;
  expect(() => F.parseGroup(ab(cm.files.get(m.file)!), m.groups[0], { jointCount: 3 })).toThrow(/joint 3 past 3/);
});

test("the skeleton and still poses skin the arm down on the view's +x side; a pose's skin matrices equal its local TRS", () => {
  const cm = makeCubeman();
  const art = F.normaliseArt(cm.index);
  const { pose, skeleton, skeletonId } = F.poseOf(art, "male");
  expect(skeletonId).toBe("sk01");
  expect(F.jointCountOf(skeleton)).toBe(JOINTS.length);
  const skin = M.skinMatrices(skeleton, pose);  // FORMAT.md section 6 (b): `skin` directly
  close(skin.flat(), M.skinMatrices(skeleton, { local: pose.local }).flat(), 1e-9);  // (a): local TRS, the same
  const m = art.models.arm;
  const g = F.parseGroup(ab(cm.files.get(m.file)!), m.groups[0], { jointCount: JOINTS.length });
  // the hand end of the arm (bind x = 0.9) hangs at y = 0.75 under the shoulder (x = 0.3) after the still pose
  let lowest = Infinity;
  for (let i = 0; i < g.vertexCount; i++) {
    const p = M.skinPoint(Array.from(g.position.slice(i * 3, i * 3 + 3)), Array.from(g.joints.slice(i * 4, i * 4 + 4)), Array.from(g.weights.slice(i * 4, i * 4 + 4)), skin);
    expect(p[0]).toBeGreaterThan(0.2);
    expect(p[0]).toBeLessThan(0.4);
    lowest = Math.min(lowest, p[1]);
  }
  expect(lowest).toBeCloseTo(0.75, 5);
  // the female pose (only `local` here) differs (-80 degrees): the hand is a little out from the body
  const f = F.poseOf(art, "female");
  expect(f.pose.skin).toBeUndefined();
  const hand = M.skinPoint([0.9, 1.35, 0], [3, 0, 0, 0], [1, 0, 0, 0], M.skinMatrices(f.skeleton, f.pose));
  expect(hand[0]).toBeCloseTo(0.3 + 0.6 * Math.cos((80 * Math.PI) / 180), 5);
  // a missing pose is the bind pose (FORMAT.md section 6): identity skin matrices
  const bare = F.poseOf({ ...art, poses: {} }, "female");
  expect(bare.pose).toBeNull();
  expect(bare.skeletonId).toBe("sk01");
  close(M.skinMatrices(bare.skeleton, bare.pose)[3], M.identity());
});

test("normaliseArt: FORMAT.md's views (lookAt mirrored back to the game's for the creator camera), yawSign, the major format", () => {
  const cm = makeCubeman();
  const art = F.normaliseArt(cm.index);
  expect(art.yawSign).toBe(-1);
  expect(art.views.head).toEqual({ lookAt: { x: 0, y: 1.62, z: 0 }, distance: 2.2, pitch: 0, yaw: 180, fov: 14 });
  expect(Object.keys(art.views)).toEqual(["fullBody", "head", "eyeColorView"]);
  // the spike's numbers for p01's full-body view: the file's mirrored x reads back as the game's -1.1
  expect(F.viewOf({ lookAt: [1.1, 0.97, 0], distance: 4.6, pitch: 2, yaw: 148.5, fov: 30, mirrored: true }).lookAt).toEqual({ x: -1.1, y: 0.97, z: 0 });
  expect(F.viewOf({ lookAt: { x: -1.1, y: 0.97, z: 0 }, distance: 4.6, pitch: 2, yaw: 148.5, fov: 30 }).lookAt).toEqual({ x: -1.1, y: 0.97, z: 0 });
  expect(() => F.normaliseArt({ format: 2, models: {} })).toThrow(/format 2; this launcher reads format 1/);
  expect(F.normaliseArt({ format: "1.4", models: {} }).models).toEqual({});
  expect(() => F.normaliseArt(null)).toThrow(/no index/);
});

test("materialDesc: FORMAT.md's material (PBR flags) with the submesh's render flags; the spike's record as it is", () => {
  const cm = makeCubeman();
  const idx = cm.index as any;
  const d = F.materialDesc(idx.materials["m-hair"], ["AlphaTested", "DoubleSided", "HashedAlpha"]);
  expect(d.name).toBe("cube_hairstyle");
  expect(d.multiplyAlbedoVertexColorChannelSwizzle).toBe(0);
  expect(d.anisotropyStrength).toBe(0.3);
  expect(d.maps.albedo).toBe("hair-albedo");
  const f = F.materialFlags(d);
  for (const k of ["AlphaTested", "HashedAlpha", "DoubleSided", "EnableGradientMap", "MultiplyAlphaByVertexAlpha"]) expect(f.has(k)).toBe(true);
  const body = F.materialDesc(idx.materials["m-body"], []);
  expect([body.tintBits, body.constantReflectance, body.multiplyAlbedoVertexColorChannelSwizzle, body.anisotropyStrength]).toEqual([1, 0.5, 255, 0]);
  const spike = { name: "s", renderFlags: ["AlphaTested"], pbrFlags: ["SampleAo"], tintBits: 0, maps: {} };
  expect(F.materialDesc(spike)).toBe(spike);
  expect(F.materialFlags(F.materialDesc(spike, ["DoubleSided"]))).toEqual(new Set(["AlphaTested", "DoubleSided", "SampleAo"]));
  expect(F.materialDesc(undefined, ["DoubleSided"]).renderFlags).toEqual(["DoubleSided"]);
});

test("materialDesc: an empty `flags` and null top-level fields come from the decoded block (per layer: layer 0)", () => {
  // the shape lane char3d-art's extractor writes today (synthetic values): flags [], constantReflectance null,
  // texCoordScaling [null, null]; the block has the PbrMaterialFlags bits and every field per layer
  const m = {
    guid: "g", name: "synthetic_face_tint", effect: "Pbr", flags: [], tintBits: 3, constantReflectance: null, texCoordScaling: [null, null],
    albedoVertexColorSwizzle: 255, maps: { albedo: "a" },
    block: {
      flags: (1 << 3) | (1 << 5) | (1 << 2),  // SampleAo, EnableContactShadows, EnableGradientMap
      constantReflectance: [0.47, 0], texCoordScaling: [{ x: 2, y: 3 }, { x: 0, y: 0 }], anisotropyStrength: [0.25, 0],
      albedoTintShaderData: [{ enableLayerBitMask: 1 }, { enableLayerBitMask: 0 }], multiplyAlbedoVertexColorChannelSwizzle: 255,
    },
  };
  const d = F.materialDesc(m, ["AlphaTested"]);
  expect(d.pbrFlags).toEqual(["EnableGradientMap", "SampleAo", "EnableContactShadows"]);
  expect(d.renderFlags).toEqual(["AlphaTested"]);
  expect(d.tintBits).toBe(3);  // the index's own field first
  expect(d.texCoordScaling).toEqual([2, 3]);
  expect(d.constantReflectance).toBe(0.47);
  expect(d.anisotropyStrength).toBe(0.25);
  expect(d.multiplyAlbedoVertexColorChannelSwizzle).toBe(255);
  expect(F.PBR_FLAGS.length).toBe(15);
  // the block's tint mask when the index has none; a zero scale is not a scale; nothing at all gives the defaults
  expect(F.materialDesc({ ...m, tintBits: null }).tintBits).toBe(1);
  expect(F.materialDesc({ ...m, block: { ...m.block, texCoordScaling: [{ x: 0, y: 0 }] } }).texCoordScaling).toEqual([1, 1]);
  const bare = F.materialDesc({ name: "bare", flags: [], maps: {} });
  expect([bare.pbrFlags, bare.tintBits, bare.texCoordScaling, bare.constantReflectance, bare.multiplyAlbedoVertexColorChannelSwizzle, bare.anisotropyStrength])
    .toEqual([[], 0, [1, 1], 0.5, 255, 0]);
  // named flags win over the block's bits
  expect(F.materialDesc({ ...m, flags: ["EnableHashedAlpha"] }).pbrFlags).toEqual(["EnableHashedAlpha"]);
});

test("normaliseDraw reads lane char3d-parts' scene.model: model keys, morph flags, tint bytes, gradients, glTF parts", () => {
  const cm = makeCubeman();
  const model = cm.draw({ gender: "female", jaw: true, gltf: true });
  model.urls = { art: "kiln-asset://localhost/character/", editor: "kiln-asset://localhost/editor/" };
  model.shape = { height: 1.1, width: 0.95 };
  const d = F.normaliseDraw(model, { hair: 0xc2, beard: "0x00000000" });
  expect(d.gender).toBe("female");
  expect(d.parts.map((p: any) => p.slot)).toEqual(["chest", "lowerLegs", "upperArms", "head", "beard", "hair", "armourHead"]);
  expect(d.parts[0]).toEqual({ slot: "chest", kind: "game", model: "chest", morphs: { Female: 1 }, gradient: null, tint: "body" });
  expect(d.parts[4]).toEqual({ slot: "beard", kind: "game", model: "beard", morphs: { Jaw03: 1 }, gradient: "beard", tint: "body" });
  // a mod's glTF part: drawn from its own file (its url relative to urls.editor), morphs by flag
  expect(d.parts[6]).toEqual({ slot: "armourHead", kind: "gltf", model: "mod:modded/looks/hats/hat.glb", url: "modded/looks/hats/hat.glb", attach: "j2", morphs: { Female: 1 }, gradient: null, tint: "item" });
  expect(d.gltf).toEqual([d.parts[6]]);
  expect(d.editor).toBe("kiln-asset://localhost/editor/");
  // what a part that can't be drawn gives way to: the preset (ids as the index writes them), the blend mask, the game's
  // own hair and beard under the look's layer (scene.base)
  expect(d.preset).toBe("a0000001");
  expect(d.mask).toEqual(["Female", "Jaw03"]);
  expect(d.gameItems).toEqual({ hair: "000000c2", beard: null });
  expect(F.normaliseDraw({ parts: [] }).gameItems).toEqual({ hair: null, beard: null });
  // whose colours a part takes: lane char3d-parts' `tint` ('item': the starter clothes); without it, armour slots are clothes
  expect(F.normaliseDraw(cm.draw({ clothes: true })).parts.find((p: any) => p.slot === "lowerLegs").tint).toBe("item");
  expect(F.normaliseDraw({ parts: [{ slot: "armourLowerBody", model: "t" }, { slot: "chest", model: "c" }, { slot: "hair", model: "h", tint: "item" }] })
    .parts.map((p: any) => p.tint)).toEqual(["item", "body", "item"]);
  // an item's own colours (FORMAT.md items[].tints: three RGB byte triples) pass through; anything else is none
  const legs = (o: any) => F.normaliseDraw(cm.draw(o)).parts.find((p: any) => p.slot === "lowerLegs");
  expect(legs({ clothes: true, legTints: [[10, 20, 30, 255], [1, 2, 3], [4, 5, 6]] }).tints).toEqual([[10, 20, 30], [1, 2, 3], [4, 5, 6]]);
  expect(legs({ clothes: true, legTints: [[10, 20, 300], [1, 2, 3], [4, 5, 6]] }).tints).toBeUndefined();
  expect(legs({ clothes: true, legTints: [[10, 20, 30]] }).tints).toBeUndefined();
  expect(legs({ clothes: false, legTints: [[10, 20, 30], [1, 2, 3], [4, 5, 6]] }).tints).toBeUndefined();
  expect(d.colours.skin.bytes).toEqual([242, 153, 107]);
  expect(d.colours.eyebrows.bytes).toEqual([51, 26, 13]);
  expect(d.colours.hair).toEqual({ gradient: "grad/c-hair.png" });
  expect(d.base).toBe("kiln-asset://localhost/character/");
  expect(d.shape).toEqual({ height: 1.1, width: 0.95 });
  // a colour id 0 (none) has no gradient: drawn without one
  expect(F.normaliseDraw({ ...model, colors: { ...model.colors, beard: { id: 0, source: "none", gradient: null, hex: null } } }).colours.beard).toBeNull();
  // no shape: the scale's; the plain form (model keys as strings, morph weights) reads the same
  expect(F.normaliseDraw({ parts: [], scale: [1.1, 1.2, 1.1] }).shape).toEqual({ height: 1.2, width: 1.1 });
  expect(F.normaliseDraw({ parts: [{ slot: "hair", model: "hair", morphs: { Hat: 0.5 } }, { slot: "x", model: "y", hidden: true }], colours: { skin: [0.5, 0.5, 0.5] } }))
    .toMatchObject({ gender: "male", parts: [{ slot: "hair", model: "hair", morphs: { Hat: 0.5 }, gradient: "hair", tint: "body" }], colours: { skin: { linear: [0.5, 0.5, 0.5] } } });
  expect(F.normaliseDraw(null)).toBeNull();
  const art = F.normaliseArt(cm.index);
  expect(F.partsToDraw({ parts: [...d.parts, { slot: "x", model: "nope" }] }, art).missing).toEqual([{ slot: "x", model: "nope" }]);
  expect(F.partsToDraw(d, art).ok.map((p: any) => p.slot)).toContain("armourHead");
  // a part that names its own fallback (lane char3d-parts may) keeps it; a glTF part without a url is left out
  expect(F.normaliseDraw({ parts: [{ slot: "hair", model: { kind: "gltf", url: "modded/looks/a/h.glb" }, fallback: { key: "hair", morphs: ["Hat"] } }, { slot: "beard", model: { kind: "gltf" } }] }).parts)
    .toEqual([{ slot: "hair", kind: "gltf", model: "mod:modded/looks/a/h.glb", url: "modded/looks/a/h.glb", attach: null, morphs: {}, gradient: "hair", tint: "body", fallback: { key: "hair", morphs: ["Hat"] } }]);
});

test("hex8: ids as the index writes them, from numbers or hex text; none for 0 and anything else", () => {
  expect(F.hex8(0xa0000001)).toBe("a0000001");
  expect(F.hex8(0xc2)).toBe("000000c2");
  expect(F.hex8("0xC2")).toBe("000000c2");
  expect(F.hex8(" 00000c2 ")).toBe("000000c2");
  for (const bad of [0, -1, 1.5, 2 ** 32, "0", "0x", "xyz", "123456789", null, undefined, {}]) expect(F.hex8(bad as any)).toBeNull();
});

test("gamePartFor: the part a look names, else the game's own hair or beard, else the preset's, under the blend mask; failed models passed over", () => {
  const cm = makeCubeman();
  const raw = cm.index as any;
  const draw = F.normaliseDraw(cm.draw());
  const hair = draw.parts.find((p: any) => p.slot === "hair");
  // the preset's hair (its item VC_Hair_Cube -> model hair), with the part's gradient and tint
  expect(F.gamePartFor(raw, draw, hair)).toEqual({ slot: "hair", kind: "game", model: "hair", morphs: {}, gradient: "hair", tint: "body", source: "preset", item: "VC_Hair_Cube" });
  // a model that failed already is passed over: nothing left
  expect(F.gamePartFor(raw, draw, hair, new Set(["hair"]))).toBeNull();
  // the game's own hair under the look's layer comes first (here an item drawing hair2)
  const raw2 = { ...raw, items: { ...raw.items, "000000d1": { name: "VC_Hair_Game", slot: "BodyPart_Hair", visualModel: "hair2", visualModels: [], hideMask: [] } } };
  expect(F.gamePartFor(raw2, { ...draw, gameItems: { hair: "000000d1", beard: null } }, hair)).toMatchObject({ model: "hair2", source: "game", item: "VC_Hair_Game" });
  // the part's own fallback wins when the art has it
  expect(F.gamePartFor(raw, draw, { ...hair, fallback: { key: "hair2", morphs: ["Hat"] } })).toMatchObject({ model: "hair2", morphs: { Hat: 1 }, source: "look" });
  expect(F.gamePartFor(raw, draw, { ...hair, fallback: { key: "nope", morphs: [] } })).toMatchObject({ model: "hair", source: "preset" });
  // the blend mask picks the item's model for it (FORMAT.md rules 3 and 4): a female look's hair under its mask, and the
  // morphs the model has among the slot's mask
  const raw3 = { ...raw, models: { ...raw.models, hair: { ...raw.models.hair, blendShapes: ["Female"] } },
    items: { ...raw.items, "000000c2": { ...raw.items["000000c2"], visualModels: [{ mask: ["Female"], model: "hair2" }] } } };
  expect(F.gamePartFor(raw3, { ...draw, mask: ["Female", "Jaw03"] }, hair)).toMatchObject({ model: "hair2", morphs: {} });
  expect(F.gamePartFor({ ...raw3, items: raw.items }, { ...draw, mask: ["Female"] }, hair)).toMatchObject({ model: "hair", morphs: { Female: 1 } });
  // FORMAT.md: an entry of the game's data without a model (`"model": null`) still wins the match: no model from that
  // item, so the next fallback (here the game's own hair) is drawn, never the item's default model
  const raw5 = { ...raw2, items: { ...raw2.items, "000000c2": { ...raw.items["000000c2"], visualModels: [{ mask: ["Female"], model: null }] } } };
  expect(F.gameModelOf(raw5, raw5.items["000000c2"], "hair", new Set(["Female"]))).toEqual({ key: null, morphs: [] });
  expect(F.gamePartFor(raw5, { ...draw, mask: ["Female"], gameItems: { hair: "000000d1", beard: null } }, hair)).toMatchObject({ model: "hair2", source: "game" });
  expect(F.gamePartFor(raw5, { ...draw, mask: ["Female"] }, hair)).toBeNull();
  // no preset, no game item: none
  expect(F.gamePartFor(raw, { ...draw, preset: null }, hair)).toBeNull();
  expect(F.gamePartFor(raw, draw, { ...hair, slot: "armourHead" })).toBeNull();
  // an item part takes the item's own colours
  const raw4 = { ...raw, items: { ...raw.items, "000000c4": { ...raw.items["000000c4"], tints: [[1, 2, 3], [4, 5, 6], [7, 8, 9]] } } };
  expect(F.gamePartFor(raw4, draw, { slot: "lowerLegs", kind: "gltf", tint: "item", gradient: null })).toMatchObject({ model: "legs", source: "preset", tint: "item", tints: [[1, 2, 3], [4, 5, 6], [7, 8, 9]] });
  expect(F.gamePartFor(raw4, draw, { slot: "lowerLegs", kind: "gltf", tint: "body", gradient: null }).tints).toBeUndefined();
});

test("normaliseArt reads the spike's single-look scene.json, and drawOfSpike its look", () => {
  const scene = {
    format: 1, gender: "female", posed: true,
    colours: { skin: { linear: [0.9, 0.6, 0.4] }, eyebrows: { linear: [0.1, 0.1, 0.1] }, eyes: { linear: [0.2, 0.3, 0.4] }, hair: { gradient: "1418838c-b4cd-4aab-932a-6b219c1a900e", gradientFile: "tex/gradient-hair.png" }, beard: { gradient: "50da1f4b-7bba-475c-98e6-397a244ff3ea" } },
    views: { characterCustomizationPregame: { fullBody: { lookAt: { x: -1.1, y: 1, z: 0 }, distance: 4, pitch: 0, yaw: 150, fov: 30 } } },
    parts: [{ slot: "head", modelGuid: "g-head", blendShapes: ["Jaw01"], submeshes: [{ bin: "geo/head.0.bin", streams: {}, material: { name: "m" } }] }],
    textures: [{ role: "albedo", file: "tex/000-albedo.png" }],
  };
  const art = F.normaliseArt(scene);
  expect(art.posed).toBe(true);
  expect(Object.keys(art.models)).toEqual(["g-head"]);
  expect(art.views.fullBody).toEqual({ lookAt: { x: -1.1, y: 1, z: 0 }, distance: 4, pitch: 0, yaw: 150, fov: 30 });
  expect(art.textures).toEqual({});
  const d = F.drawOfSpike(scene);
  expect(d.gender).toBe("female");
  expect(d.parts).toEqual([{ slot: "head", kind: "game", model: "g-head", morphs: {}, gradient: null, tint: "body" }]);
  expect(d.colours.skin).toEqual({ linear: [0.9, 0.6, 0.4] });
  expect(d.colours.hair).toEqual({ gradient: "tex/gradient-hair.png" });
  expect(d.colours.beard).toBeNull();
  expect(d.posed).toBe(true);
});

test("texture sources: KTX2 for a GPU that takes the format, else the picture", () => {
  const cm = makeCubeman({ bc: true });
  const idx = cm.index as any;
  const src = F.textureSource("skin-albedo", idx);
  expect(src).toEqual({ bc: "tex/skin-albedo.ktx2", image: "tex/skin-albedo.png", format: 146, srgb: true });
  expect(F.textureSource("flat-normal", idx).srgb).toBe(false);
  expect(F.textureSource("tex/x.png", idx)).toEqual({ bc: null, image: "tex/x.png", format: null, srgb: null });
  expect(F.textureSource("grad/c-hair.png", idx).image).toBe("grad/c-hair.png");
  // without the KTX2 files (the plain fixture): the fallback picture only
  expect(F.textureSource("skin-albedo", makeCubeman().index)).toEqual({ bc: null, image: "tex/skin-albedo.png", format: "R8G8B8A8_unorm", srgb: true });
  const all = { bc: { s3tc: true, s3tcSrgb: true, rgtc: true, bptc: true } };
  const none = { bc: { s3tc: false, s3tcSrgb: false, rgtc: false, bptc: false } };
  const noBptc = { bc: { s3tc: true, s3tcSrgb: true, rgtc: true, bptc: false } };
  expect(T.pickSource(src, all)).toEqual({ kind: "bc", path: "tex/skin-albedo.ktx2", fallback: "tex/skin-albedo.png" });
  expect(T.pickSource(src, none)).toEqual({ kind: "image", path: "tex/skin-albedo.png", fallback: null });
  expect(T.pickSource(src, noBptc).kind).toBe("image");
  expect(T.pickSource(F.textureSource("params", idx), noBptc).kind).toBe("bc");
  expect(T.bcNeeds("BC1_RGB_srgb_block")).toEqual(["s3tc", "s3tcSrgb"]);
  expect(T.bcNeeds("BC5_unorm_block")).toEqual(["rgtc"]);
  expect(T.bcNeeds(146)).toEqual(["bptc"]);
  expect(T.bcNeeds("R8G8B8A8_unorm")).toBeNull();
});

test("KTX2: the fixture's BC files parse with full mip chains; other files are refused", () => {
  const cm = makeCubeman({ bc: true });
  for (const [name, vk, block] of [["skin-albedo", 146, 16], ["flat-normal", 141, 16], ["params", 131, 8], ["body-tint0", 139, 8]] as const) {
    const k = T.parseKtx2(ab(cm.files.get(`tex/${name}.ktx2`)!));
    expect(k.vkFormat).toBe(vk);
    expect([k.width, k.height]).toEqual([16, 16]);
    expect(k.levels.map((l: { width: number }) => l.width)).toEqual([16, 8, 4, 2, 1]);
    expect(k.levels[0].data.length).toBe(16 * block);
    expect(k.levels[4].data.length).toBe(block);
  }
  expect(() => T.parseKtx2(new ArrayBuffer(100))).toThrow(/not a KTX2/);
  const bad = cm.files.get("tex/params.ktx2")!.slice();
  new DataView(bad.buffer).setUint32(12, 37, true);  // R8G8B8A8_UNORM
  expect(() => T.parseKtx2(bad.buffer)).toThrow(/not a character-art BC format/);
  const zstd = cm.files.get("tex/params.ktx2")!.slice();
  new DataView(zstd.buffer).setUint32(44, 2, true);
  expect(() => T.parseKtx2(zstd.buffer)).toThrow(/supercompression/);
  const short = cm.files.get("tex/params.ktx2")!.slice(0, 120);
  expect(() => T.parseKtx2(short.buffer)).toThrow(/short|past the end/);
});

test("textureBytes: a texture's GPU memory for the idle budget (KTX2 levels, data, a picture with or without mips)", () => {
  const cm = makeCubeman({ bc: true });
  const k = T.compressedTexture(ab(cm.files.get("tex/skin-albedo.ktx2")!), { srgb: true });
  expect(T.textureBytes(k)).toBe([16, 8, 4, 2, 1].reduce((a, s) => a + Math.ceil(s / 4) ** 2 * 16, 0));  // BC7: 16 bytes a block
  expect(T.textureBytes(T.gradientTexture([[1, 0, 0]]))).toBe(256 * 4);
  expect(T.textureBytes({ image: { width: 512, height: 256 } })).toBe(Math.round(512 * 256 * 4 * 4 / 3));
  expect(T.textureBytes({ image: { width: 512, height: 256 }, generateMipmaps: false })).toBe(512 * 256 * 4);
  expect(T.textureBytes(null)).toBe(0);
});

test("the GPU probe reads the BC extensions and spots software renderers", () => {
  const fake = (exts: string[], renderer: string) => ({
    isWebGL2: true, RENDERER: 0x1f01, MAX_TEXTURE_SIZE: 0x0d33,
    getExtension: (n: string) => (n === "WEBGL_debug_renderer_info" ? { UNMASKED_RENDERER_WEBGL: 0x9246 } : exts.includes(n) ? {} : null),
    getParameter: (p: number) => (p === 0x9246 ? renderer : p === 0x0d33 ? 16384 : null),
  });
  const p = T.probeGpu(fake(["WEBGL_compressed_texture_s3tc", "EXT_texture_compression_rgtc", "EXT_texture_compression_bptc"], "ANGLE (AMD, Vulkan 1.3 (AMD Custom GPU 0405 (RADV VANGOGH)))"));
  expect(p.webgl2).toBe(true);
  expect(p.bc).toEqual({ s3tc: true, s3tcSrgb: false, rgtc: true, bptc: true });
  expect(p.software).toBe(false);
  expect(p.maxTexture).toBe(16384);
  expect(T.gpuTakes(p, "BC7_srgb_block")).toBe(true);
  expect(T.gpuTakes(p, "BC1_RGB_srgb_block")).toBe(false);
  expect(T.probeGpu(fake([], "ANGLE (Google, Vulkan 1.3.0 (SwiftShader Device (Subzero)))")).software).toBe(true);
  expect(T.probeGpu(fake([], "llvmpipe (LLVM 19.1.7, 256 bits)")).software).toBe(true);
  expect(T.probeGpu(null).webgl2).toBe(false);
});

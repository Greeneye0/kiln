// SPDX-License-Identifier: MIT
// A SYNTHETIC character for the character view's tests: a cube-man with a skeleton and two still poses, a "Female" blend
// shape on the chest and a "Jaw03" one on the beard, skin / eyebrow / iris tint masks, hashed-alpha hair with vertex
// colours and 256x1 colour gradients. Written as lane char3d-art's FORMAT.md format 1 (index.json, geo/<model>.bin with
// vertex groups and submeshes, tex/<id>.ktx2 + the 8-bit fallback, grad/<colour>), in the view's right-handed space as
// that format is; the look is lane char3d-parts' `scene.model` (look-parts.js resolveModel's shape). Made here from
// numbers; no game data. The fallback pictures are PNG (node has no WebP writer; the view decodes either).
import { deflateSync } from "node:zlib";
import { compose, invertAffine, skinMatrices } from "../../../src/editor/kiln/char3d/maths.js";

// ---------------------------------------------------------------- PNG and KTX2 writers
const CRC = (() => {
  const t = new Uint32Array(256);
  for (let n = 0; n < 256; n++) { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; t[n] = c >>> 0; }
  return t;
})();
function crc32(b: Uint8Array) { let c = 0xffffffff; for (const x of b) c = CRC[(c ^ x) & 0xff] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; }
function chunk(type: string, data: Uint8Array) {
  const out = new Uint8Array(12 + data.length);
  const dv = new DataView(out.buffer);
  dv.setUint32(0, data.length);
  for (let i = 0; i < 4; i++) out[4 + i] = type.charCodeAt(i);
  out.set(data, 8);
  dv.setUint32(8 + data.length, crc32(out.subarray(4, 8 + data.length)));
  return out;
}
/** RGBA8 pixels (row 0 first) -> PNG bytes. */
export function png(w: number, h: number, rgba: Uint8Array): Uint8Array {
  const raw = new Uint8Array(h * (w * 4 + 1));
  for (let y = 0; y < h; y++) { raw[y * (w * 4 + 1)] = 0; raw.set(rgba.subarray(y * w * 4, (y + 1) * w * 4), y * (w * 4 + 1) + 1); }
  const ihdr = new Uint8Array(13);
  const dv = new DataView(ihdr.buffer);
  dv.setUint32(0, w); dv.setUint32(4, h); ihdr[8] = 8; ihdr[9] = 6;
  const parts = [new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", ihdr), chunk("IDAT", new Uint8Array(deflateSync(raw))), chunk("IEND", new Uint8Array())];
  const out = new Uint8Array(parts.reduce((a, p) => a + p.length, 0));
  let o = 0;
  for (const p of parts) { out.set(p, o); o += p.length; }
  return out;
}
const fill = (w: number, h: number, f: (x: number, y: number) => number[]) => {
  const a = new Uint8Array(w * h * 4);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) a.set(f(x, y), (y * w + x) * 4);
  return a;
};

// BC blocks of one constant colour
const rgb565 = (r: number, g: number, b: number) => ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3);
function bc1(r: number, g: number, b: number) { const c = rgb565(r, g, b); return new Uint8Array([c & 255, c >> 8, c & 255, c >> 8, 0, 0, 0, 0]); }
function bc4(v: number) { return new Uint8Array([v, v, 0, 0, 0, 0, 0, 0]); }
function bc5(x: number, y: number) { const o = new Uint8Array(16); o.set(bc4(x), 0); o.set(bc4(y), 8); return o; }
/** BC7 mode 6, endpoint 0 everywhere: each channel is (c >> 1) << 1 with p-bit 0 (an even value). */
function bc7(r: number, g: number, b: number, a: number) {
  const bits: number[] = [0, 0, 0, 0, 0, 0, 1];
  const put = (v: number, n: number) => { for (let i = 0; i < n; i++) bits.push((v >> i) & 1); };
  for (const c of [r, g, b, a]) { put(c >> 1, 7); put(c >> 1, 7); }
  put(0, 1); put(0, 1);
  while (bits.length < 128) bits.push(0);
  const o = new Uint8Array(16);
  bits.forEach((bit, i) => { o[i >> 3] |= bit << (i & 7); });
  return o;
}
/** A KTX2 file (no supercompression) of `w` x `h` with every level filled by `block` (full mip chain). */
export function ktx2(vkFormat: number, w: number, h: number, block: Uint8Array): Uint8Array {
  const levels: Uint8Array[] = [];
  for (let l = 0; ; l++) {
    const lw = Math.max(1, w >> l), lh = Math.max(1, h >> l);
    const n = Math.ceil(lw / 4) * Math.ceil(lh / 4);
    const d = new Uint8Array(n * block.length);
    for (let i = 0; i < n; i++) d.set(block, i * block.length);
    levels.push(d);
    if (lw === 1 && lh === 1) break;
  }
  const head = 80 + levels.length * 24;
  let off = Math.ceil(head / 16) * 16;
  const offs: number[] = [];
  for (const l of levels) { offs.push(off); off = Math.ceil((off + l.length) / 16) * 16; }
  const out = new Uint8Array(off);
  out.set([0xab, 0x4b, 0x54, 0x58, 0x20, 0x32, 0x30, 0xbb, 0x0d, 0x0a, 0x1a, 0x0a]);
  const dv = new DataView(out.buffer);
  dv.setUint32(12, vkFormat, true); dv.setUint32(16, 1, true); dv.setUint32(20, w, true); dv.setUint32(24, h, true);
  dv.setUint32(28, 0, true); dv.setUint32(32, 0, true); dv.setUint32(36, 1, true); dv.setUint32(40, levels.length, true); dv.setUint32(44, 0, true);
  levels.forEach((l, i) => {
    dv.setBigUint64(80 + i * 24, BigInt(offs[i]), true);
    dv.setBigUint64(88 + i * 24, BigInt(l.length), true);
    dv.setBigUint64(96 + i * 24, BigInt(l.length), true);
    out.set(l, offs[i]);
  });
  return out;
}

// ---------------------------------------------------------------- geometry (built in the view's space, CCW fronts)
type V3 = [number, number, number];
type Geo = { position: number[]; normal: number[]; tangent: number[]; uv: number[]; color: number[]; joints: number[]; weights: number[]; morphs: Record<string, number[]> };
type Sub = { index: number[]; material: string; flags: string[] };
const empty = (): Geo => ({ position: [], normal: [], tangent: [], uv: [], color: [], joints: [], weights: [], morphs: {} });
// faces: normal, tangent (u), bitangent (v), with t x b = n
const FACES: [V3, V3, V3][] = [
  [[0, 0, 1], [1, 0, 0], [0, 1, 0]], [[0, 0, -1], [-1, 0, 0], [0, 1, 0]],
  [[1, 0, 0], [0, 0, -1], [0, 1, 0]], [[-1, 0, 0], [0, 0, 1], [0, 1, 0]],
  [[0, 1, 0], [1, 0, 0], [0, 0, -1]], [[0, -1, 0], [1, 0, 0], [0, 0, 1]],
];
/** Adds a box (centre c, size s) bound fully to `joint`, with vertex colour `rgba`; returns its triangles' indices. */
function box(g: Geo, c: V3, s: V3, joint: number, rgba = [1, 1, 1, 1]): number[] {
  const index: number[] = [];
  for (const [n, t, b] of FACES) {
    const base = g.position.length / 3;
    const half = (v: V3) => Math.abs(v[0]) * s[0] / 2 + Math.abs(v[1]) * s[1] / 2 + Math.abs(v[2]) * s[2] / 2;
    const d = half(n), ht = half(t), hb = half(b);
    for (const [su, sv] of [[-1, -1], [1, -1], [1, 1], [-1, 1]]) {
      for (let k = 0; k < 3; k++) g.position.push(c[k] + n[k] * d + t[k] * ht * su + b[k] * hb * sv);
      g.normal.push(...n);
      g.tangent.push(...t, 1);
      g.uv.push((su + 1) / 2, (1 - sv) / 2);
      g.color.push(...rgba);
      g.joints.push(joint, 0, 0, 0);
      g.weights.push(1, 0, 0, 0);
    }
    index.push(base, base + 1, base + 2, base, base + 2, base + 3);
  }
  return index;
}
/** A morph that moves the vertices `pick` selects by `delta`. */
function morph(g: Geo, name: string, pick: (p: V3) => boolean, delta: (p: V3) => V3) {
  const d: number[] = [];
  for (let i = 0; i < g.position.length; i += 3) {
    const p: V3 = [g.position[i], g.position[i + 1], g.position[i + 2]];
    d.push(...(pick(p) ? delta(p) : [0, 0, 0]));
  }
  g.morphs[name] = d;
}

/** FORMAT.md section 4: the streams of one model back to back, each on a 4-byte boundary, no header. */
class Bin {
  chunks: Uint8Array[] = [];
  len = 0;
  add(type: "f32" | "u16" | "u8", size: number, values: number[], normalized = false) {
    this.len = Math.ceil(this.len / 4) * 4;
    const per = type === "f32" ? 4 : type === "u16" ? 2 : 1;
    const b = new Uint8Array(values.length * per);
    const dv = new DataView(b.buffer);
    values.forEach((v, i) => {
      if (type === "f32") dv.setFloat32(i * 4, v, true);
      else if (type === "u16") dv.setUint16(i * 2, v, true);
      else dv.setUint8(i, v);
    });
    const at = this.len;
    this.chunks.push(Object.assign(b, { at }) as Uint8Array);
    this.len += b.length;
    return { offset: at, count: values.length / size, type, size, normalized };
  }
  bytes() {
    const out = new Uint8Array(Math.ceil(this.len / 4) * 4);
    for (const c of this.chunks) out.set(c, (c as Uint8Array & { at: number }).at);
    return out;
  }
}
/** A vertex group's streams (FORMAT.md's table: f32 position/normal/tangent/uv, u8 colour and weights normalised, u16
 *  joints, f32 morph deltas). */
function group(bin: Bin, g: Geo) {
  const streams = {
    position: bin.add("f32", 3, g.position), normal: bin.add("f32", 3, g.normal), tangent: bin.add("f32", 4, g.tangent),
    uv: bin.add("f32", 2, g.uv), color: bin.add("u8", 4, g.color.map((v) => Math.round(v * 255)), true),
    joints: bin.add("u16", 4, g.joints), weights: bin.add("u8", 4, g.weights.map((v) => Math.round(v * 255)), true),
  };
  const morphs = Object.fromEntries(Object.entries(g.morphs).map(([k, v]) => [k, bin.add("f32", 3, v)]));
  return { vertexCount: g.position.length / 3, streams, morphs };
}

// ---------------------------------------------------------------- glTF (a mod's own models: WornLook.Model)
/** A glTF's buffer: accessors appended on 4-byte boundaries. */
class GBin {
  chunks: { at: number; b: Uint8Array }[] = [];
  len = 0;
  views: Record<string, unknown>[] = [];
  accessors: Record<string, unknown>[] = [];
  add(values: number[], type: "SCALAR" | "VEC2" | "VEC3" | "VEC4" | "MAT4", comp: "f32" | "u16", minmax = false) {
    this.len = Math.ceil(this.len / 4) * 4;
    const per = comp === "f32" ? 4 : 2;
    const b = new Uint8Array(values.length * per);
    const dv = new DataView(b.buffer);
    values.forEach((v, i) => (comp === "f32" ? dv.setFloat32(i * 4, v, true) : dv.setUint16(i * 2, v, true)));
    this.chunks.push({ at: this.len, b });
    this.views.push({ buffer: 0, byteOffset: this.len, byteLength: b.length });
    this.len += b.length;
    const n = { SCALAR: 1, VEC2: 2, VEC3: 3, VEC4: 4, MAT4: 16 }[type];
    const acc: Record<string, unknown> = { bufferView: this.views.length - 1, componentType: comp === "f32" ? 5126 : 5123, count: values.length / n, type };
    if (minmax) acc.min = [0, 1, 2].map((k) => Math.min(...values.filter((_, i) => i % 3 === k))), acc.max = [0, 1, 2].map((k) => Math.max(...values.filter((_, i) => i % 3 === k)));
    this.accessors.push(acc);
    return this.accessors.length - 1;
  }
  /** Raw bytes (an embedded image) as a buffer view; returns the view's index. */
  view(bytes: Uint8Array) {
    this.len = Math.ceil(this.len / 4) * 4;
    this.chunks.push({ at: this.len, b: bytes });
    this.views.push({ buffer: 0, byteOffset: this.len, byteLength: bytes.length });
    this.len += bytes.length;
    return this.views.length - 1;
  }
  bytes() {
    const out = new Uint8Array(Math.ceil(this.len / 4) * 4);
    for (const c of this.chunks) out.set(c.b, c.at);
    return out;
  }
}
/** A .glb: the JSON chunk and one binary chunk. */
export function glb(json: Record<string, unknown>, bin: Uint8Array | null): Uint8Array {
  let j = new TextEncoder().encode(JSON.stringify(json));
  const jl = Math.ceil(j.length / 4) * 4;
  const jp = new Uint8Array(jl).fill(0x20); jp.set(j); j = jp;
  const bl = bin ? Math.ceil(bin.length / 4) * 4 : 0;
  const total = 12 + 8 + jl + (bin ? 8 + bl : 0);
  const out = new Uint8Array(total);
  const dv = new DataView(out.buffer);
  dv.setUint32(0, 0x46546c67, true); dv.setUint32(4, 2, true); dv.setUint32(8, total, true);
  dv.setUint32(12, jl, true); dv.setUint32(16, 0x4e4f534a, true); out.set(j, 20);
  if (bin) { dv.setUint32(20 + jl, bl, true); dv.setUint32(24 + jl, 0x004e4942, true); out.set(bin, 28 + jl); }
  return out;
}
/** A box mesh's accessors in a glTF buffer: {POSITION, NORMAL, TEXCOORD_0, indices, count}. */
function gltfBox(gb: GBin, c: V3, s: V3) {
  const g = empty();
  const index = box(g, c, s, 0);
  return {
    attributes: { POSITION: gb.add(g.position, "VEC3", "f32", true), NORMAL: gb.add(g.normal, "VEC3", "f32"), TEXCOORD_0: gb.add(g.uv, "VEC2", "f32") },
    indices: gb.add(index, "SCALAR", "u16"), count: g.position.length / 3, position: g.position,
  };
}
const translate = (t: V3) => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, t[0], t[1], t[2], 1];
/** The mod models the tests draw (synthetic: no game data):
 *  - hats/hat.glb: a rigid green hat for `attach` j2 (the head joint): its origin is the joint, a box 0.38 m above it;
 *    a morph target spelled `female` (any case is the game's flag) lifts it 0.05 m; an embedded 2x2 picture as its colour;
 *  - sleeves/models/sleeve.gltf: a red sleeve skinned to a node named `j3_Arm` (the cube-man's arm joint, as `kiln skeleton
 *    player` names joints) under `j1`, its buffer and picture in files beside it (bin/sleeve.bin, ../tex/white.png);
 *    sleeve-off.gltf: the same bound to an arm 0.1 m higher than the skeleton's (refused, as the cook refuses it);
 *  - evil/*.gltf: models that name files they may not: a web address, another mod's folder, an absolute path, a host. */
export const MOD_HAT = { url: "modded/looks/hats/hat.glb", lift: 0.38, morph: 0.05, colour: [0, 1, 0] };
export const MOD_SLEEVE = { url: "modded/looks/sleeves/models/sleeve.gltf", offPose: "modded/looks/sleeves/models/sleeve-off.gltf", centre: [0.6, 1.35, 0] as V3, size: [0.66, 0.19, 0.19] as V3, colour: [1, 0, 0] };
export const MOD_EVIL = ["http://127.0.0.1:9/evil.bin", "../../hats/hat.glb", "/etc/passwd", "//127.0.0.1:9/evil.bin", "%2e%2e/%2e%2e/hats/hat.glb", "file:///etc/passwd"];
function modModels(files: Map<string, Uint8Array>) {
  const white = png(2, 2, new Uint8Array(16).fill(255));
  // the hat: one .glb, everything inside it
  {
    const gb = new GBin();
    const b = gltfBox(gb, [0, MOD_HAT.lift, 0], [0.36, 0.1, 0.36]);
    const lift = gb.add(Array.from({ length: b.count }, () => [0, MOD_HAT.morph, 0]).flat(), "VEC3", "f32", true);
    const img = gb.view(white);
    const json = {
      asset: { version: "2.0" }, scene: 0, scenes: [{ nodes: [0] }], nodes: [{ name: "hat", mesh: 0 }],
      meshes: [{ name: "hat", extras: { targetNames: ["female"] }, primitives: [{ attributes: b.attributes, indices: b.indices, material: 0, targets: [{ POSITION: lift }] }] }],
      materials: [{ name: "green", pbrMetallicRoughness: { baseColorFactor: [...MOD_HAT.colour, 1], baseColorTexture: { index: 0 }, metallicFactor: 0, roughnessFactor: 1 } }],
      textures: [{ source: 0 }], images: [{ bufferView: img, mimeType: "image/png" }],
      buffers: [{ byteLength: 0 }], bufferViews: gb.views, accessors: gb.accessors,
    };
    const bin = gb.bytes();
    json.buffers[0].byteLength = bin.length;
    files.set(MOD_HAT.url, glb(json, bin));
  }
  // the sleeve: a .gltf with its buffer and picture in files of its own; and the same sleeve bound to an arm 0.1 m higher
  // than the character's (its joint is not at the skeleton's bind pose: the cook refuses it, so the view does)
  const sleeve = (url: string, bin: string, armY: number) => {
    const gb = new GBin();
    const b = gltfBox(gb, MOD_SLEEVE.centre, MOD_SLEEVE.size);
    const joints = gb.add(Array.from({ length: b.count }, () => [0, 0, 0, 0]).flat(), "VEC4", "u16");
    const weights = gb.add(Array.from({ length: b.count }, () => [1, 0, 0, 0]).flat(), "VEC4", "f32");
    const ibm = gb.add(translate([-0.3, -armY, 0]), "MAT4", "f32");
    const bytes = gb.bytes();
    const json = {
      asset: { version: "2.0" }, scene: 0, scenes: [{ nodes: [0, 2] }],
      nodes: [{ name: "j1", translation: [0, 1, 0], children: [1] }, { name: "j3_Arm", translation: [0.3, armY - 1, 0] }, { name: "sleeve", mesh: 0, skin: 0 }],
      skins: [{ joints: [1], inverseBindMatrices: ibm }],
      meshes: [{ name: "sleeve", primitives: [{ attributes: { ...b.attributes, JOINTS_0: joints, WEIGHTS_0: weights }, indices: b.indices, material: 0 }] }],
      materials: [{ name: "red", pbrMetallicRoughness: { baseColorFactor: [...MOD_SLEEVE.colour, 1], baseColorTexture: { index: 0 }, metallicFactor: 0, roughnessFactor: 1 } }],
      textures: [{ source: 0 }], images: [{ uri: "../tex/white.png" }],
      buffers: [{ uri: bin, byteLength: bytes.length }], bufferViews: gb.views, accessors: gb.accessors,
    };
    files.set(url, new TextEncoder().encode(JSON.stringify(json)));
    files.set(`modded/looks/sleeves/models/${bin}`, bytes);
  };
  sleeve(MOD_SLEEVE.url, "bin/sleeve.bin", 1.35);
  sleeve(MOD_SLEEVE.offPose, "bin/sleeve-off.bin", 1.45);
  files.set("modded/looks/sleeves/tex/white.png", white);
  // refused: each names one file it may not read (the view must fetch none of them)
  MOD_EVIL.forEach((uri, i) => {
    const gb = new GBin();
    const b = gltfBox(gb, [0, 1.8, 0], [0.3, 0.1, 0.3]);
    const json = {
      asset: { version: "2.0" }, scene: 0, scenes: [{ nodes: [0] }], nodes: [{ name: "j2_Head", children: [1] }, { name: "hair", mesh: 0 }],
      meshes: [{ primitives: [{ attributes: b.attributes, indices: b.indices }] }],
      buffers: [{ uri, byteLength: gb.bytes().length }], bufferViews: gb.views, accessors: gb.accessors,
    };
    files.set(`modded/looks/evil/m${i}.gltf`, new TextEncoder().encode(JSON.stringify(json)));
  });
}

// ---------------------------------------------------------------- the cube-man
/** Joints (the view's space): root, spine, head, right arm (the shoulder at +x). */
export const JOINTS: { name: string; parent: number; at: V3 }[] = [
  { name: "root", parent: -1, at: [0, 0, 0] }, { name: "spine", parent: 0, at: [0, 1.0, 0] },
  { name: "head", parent: 1, at: [0, 1.5, 0] }, { name: "arm", parent: 1, at: [0.3, 1.35, 0] },
];
/** The still poses: the arm hangs down (male: -90 degrees about z, female: -80). */
export const ARM_DOWN = { male: -90, female: -80 };
const quatZ = (deg: number): [number, number, number, number] => [0, 0, Math.sin((deg * Math.PI) / 360), Math.cos((deg * Math.PI) / 360)];

/** The colours of the test look (linear), and the gradients' ends (sRGB bytes). */
export const COLOURS = { skin: [0.95, 0.6, 0.42], eyebrows: [0.2, 0.1, 0.05], eyes: [0.1, 0.35, 0.8] };
export const GRADIENT_ENDS = { dark: [40, 20, 10], light: [230, 150, 90] };
/** FORMAT.md `tint`: round(clamp(colour) x 255), the bytes the game puts in the instance. */
export const tintOf = (c: number[]) => c.map((v) => Math.round(Math.min(1, Math.max(0, v)) * 255));

export type DrawOptions = { gender?: string; jaw?: boolean; hair?: string | null; beard?: boolean; gltf?: boolean; clothes?: boolean; legTints?: number[][] | null;
  /** a mod hairstyle: its model url (MOD_EVIL's `modded/looks/evil/m<i>.gltf`: refused, the preset's hair instead) */
  modHair?: string | null;
  /** the upper arms as a mod's sleeve (MOD_SLEEVE, skinned on the arm joint); "off": the one bound to another pose */
  modArm?: boolean | "off" };
/** The preset of the test look (its parts are what a part the view can't draw gives way to) and its hair item. */
export const PRESET = { id: 0xa0000001, hair: "000000c2" };
export type Cubeman = { files: Map<string, Uint8Array>; index: Record<string, unknown>; draw: (o?: DrawOptions) => Record<string, any> };

export function makeCubeman({ bc = false }: { bc?: boolean } = {}): Cubeman {
  const files = new Map<string, Uint8Array>();
  const models: Record<string, unknown> = {};
  /** A model: its vertex groups and submeshes (each a material and the triangles of one group). */
  const addModel = (key: string, groups: { g: Geo; subs: Sub[] }[]) => {
    const bin = new Bin();
    const gs = groups.map(({ g }) => group(bin, g));
    const submeshes = groups.flatMap(({ subs }, gi) => subs.map((sm) => ({ group: gi, material: sm.material, index: bin.add("u16", 1, sm.index), effect: "Pbr", flags: sm.flags })));
    const buf = bin.bytes();
    files.set(`geo/${key}.bin`, buf);
    const all = groups.flatMap(({ g }) => g.position);
    const axis = (k: number, f: (...v: number[]) => number) => f(...all.filter((_, i) => i % 3 === k));
    models[key] = {
      guid: `00000000-0000-0000-0000-${key.padStart(12, "0").slice(-12)}`, name: `cube_${key}`, file: `geo/${key}.bin`, bytes: buf.length, skeleton: "sk01",
      bounds: { min: [0, 1, 2].map((k) => axis(k, Math.min)), max: [0, 1, 2].map((k) => axis(k, Math.max)) },
      blendShapes: [...new Set(groups.flatMap(({ g }) => Object.keys(g.morphs)))], groups: gs, submeshes,
    };
  };
  const HAIR_FLAGS = ["AlphaTested", "DoubleSided", "HashedAlpha"];
  // the body: chest (Female widens and pushes the top forward), legs, arm, head (face and eyes: two vertex groups), beard
  // (Jaw03 drops the chin), hair (one group, two submeshes: the cap and a card behind the head)
  const chest = empty(); const chestTris = box(chest, [0, 1.0, 0], [0.5, 0.7, 0.3], 1);
  morph(chest, "Female", (p) => p[1] > 1.2, (p) => [p[0] * 0.12, 0, p[2] > 0 ? 0.08 : 0]);
  addModel("chest", [{ g: chest, subs: [{ index: chestTris, material: "m-body", flags: [] }] }]);
  const legs = empty(); const legTris = [...box(legs, [-0.13, 0.33, 0], [0.18, 0.66, 0.2], 0), ...box(legs, [0.13, 0.33, 0], [0.18, 0.66, 0.2], 0)];
  addModel("legs", [{ g: legs, subs: [{ index: legTris, material: "m-body", flags: [] }] }]);
  const arm = empty(); const armTris = box(arm, [0.6, 1.35, 0], [0.6, 0.15, 0.15], 3);
  addModel("arm", [{ g: arm, subs: [{ index: armTris, material: "m-body", flags: [] }] }]);
  const head = empty(); const headTris = box(head, [0, 1.62, 0], [0.3, 0.3, 0.3], 2);
  const eyes = empty(); const eyeTris = [...box(eyes, [0.07, 1.65, 0.155], [0.06, 0.04, 0.02], 2), ...box(eyes, [-0.07, 1.65, 0.155], [0.06, 0.04, 0.02], 2)];
  addModel("head", [{ g: head, subs: [{ index: headTris, material: "m-face", flags: [] }] }, { g: eyes, subs: [{ index: eyeTris, material: "m-eyes", flags: ["DoubleSided"] }] }]);
  const beard = empty(); const beardTris = box(beard, [0, 1.5, 0.12], [0.24, 0.1, 0.1], 2, [1, 1, 1, 1]);
  morph(beard, "Jaw03", (p) => p[1] < 1.5, () => [0, -0.06, 0]);
  addModel("beard", [{ g: beard, subs: [{ index: beardTris, material: "m-hair", flags: HAIR_FLAGS }] }]);
  const hair = empty();
  const capTris = box(hair, [0, 1.8, -0.02], [0.34, 0.08, 0.34], 2, [0.9, 0.9, 0.9, 1]);
  // a hair card behind the head: its alpha columns test the alpha test and the hashed blend pass
  const cardTris = box(hair, [0, 1.55, -0.2], [0.4, 0.4, 0.01], 2, [1, 1, 1, 1]);
  addModel("hair", [{ g: hair, subs: [{ index: capTris, material: "m-hair", flags: HAIR_FLAGS }, { index: cardTris, material: "m-hair", flags: HAIR_FLAGS }] }]);
  const hair2 = empty(); const hair2Tris = box(hair2, [0, 1.84, 0], [0.36, 0.14, 0.36], 2, [0.7, 0.7, 0.7, 1]);
  addModel("hair2", [{ g: hair2, subs: [{ index: hair2Tris, material: "m-hair", flags: HAIR_FLAGS }] }]);
  modModels(files);

  // textures: the 8-bit fallback always; the KTX2 file (real BC1/BC4/BC5/BC7 blocks) too with `bc`
  const textures: Record<string, unknown> = {};
  const tex = (key: string, w: number, h: number, srgb: boolean, f: (x: number, y: number) => number[], k?: { vk: number; block: Uint8Array; format: string; channels: number }) => {
    files.set(`tex/${key}.png`, png(w, h, fill(w, h, f)));
    const fallback = { file: `tex/${key}.png`, size: [w, h], color: "rgba" };
    if (bc && k) {
      files.set(`tex/${key}.ktx2`, ktx2(k.vk, 16, 16, k.block));
      textures[key] = { format: k.format, vkFormat: k.vk, srgb, channels: k.channels, size: [16, 16], levels: 5, ktx2: `tex/${key}.ktx2`, fallback };
    } else textures[key] = { format: "R8G8B8A8_unorm", srgb, channels: 4, fallback };
  };
  tex("skin-albedo", 8, 8, true, () => [242, 232, 224, 255], { vk: 146, block: bc7(242, 232, 224, 254), format: "BC7_srgb_block", channels: 4 });
  tex("flat-normal", 4, 4, false, () => [128, 128, 255, 255], { vk: 141, block: bc5(128, 128), format: "BC5_unorm_block", channels: 2 });
  tex("params", 4, 4, false, () => [0, 180, 255, 255], { vk: 131, block: bc1(0, 180, 255), format: "BC1_RGB_unorm_block", channels: 4 });
  // the skin mask: all skin but the bottom quarter (the underwear stays the albedo's colour)
  tex("body-tint0", 8, 8, false, (_x, y) => (y >= 6 ? [0, 0, 0, 255] : [255, 255, 255, 255]), { vk: 139, block: bc4(255), format: "BC4_unorm_block", channels: 1 });
  // the face: skin below the brow line, eyebrows on the top quarter
  tex("face-tint0", 8, 8, false, (_x, y) => (y < 2 ? [0, 0, 0, 255] : [255, 255, 255, 255]));
  tex("face-tint1", 8, 8, false, (_x, y) => (y < 2 ? [255, 255, 255, 255] : [0, 0, 0, 255]));
  tex("eyes-albedo", 4, 4, true, () => [255, 255, 255, 255]);
  tex("eyes-tint2", 8, 8, false, (x, y) => (Math.hypot(x - 3.5, y - 3.5) < 3 ? [255, 255, 255, 255] : [0, 0, 0, 255]));
  // hair: a grey ramp along u (the gradient's coordinate), alpha in columns: 1, 0.75, 0.25 (blend pass), 0.02 (dropped)
  tex("hair-albedo", 8, 8, true, (x) => [96 + x * 16, 96 + x * 16, 96 + x * 16, [255, 255, 191, 191, 64, 64, 5, 5][x]]);
  // the colour gradients (FORMAT.md grad/<colorId>: 256x1 sRGB)
  files.set("grad/c-hair.png", png(256, 1, fill(256, 1, (x) => GRADIENT_ENDS.dark.map((d, k) => Math.round(d + (GRADIENT_ENDS.light[k] - d) * (x / 255))).concat(255))));
  files.set("grad/c-ash.png", png(256, 1, fill(256, 1, (x) => [60 + x * 0.6, 60 + x * 0.6, 70 + x * 0.6, 255].map(Math.round))));

  // materials as FORMAT.md has them: the PBR flags here, the render flags on each submesh
  const pbr = { effect: "Pbr", constantReflectance: 0.5, albedoVertexColorSwizzle: 255, texCoordScaling: [1, 1], block: {} };
  const materials = {
    "m-body": { ...pbr, guid: "00000000-0000-0000-0000-00000000b0d1", name: "cube_body_tint", flags: ["SampleAo"], tintBits: 1, maps: { albedo: "skin-albedo", normal: "flat-normal", params: "params", tint0: "body-tint0" } },
    "m-face": { ...pbr, guid: "00000000-0000-0000-0000-00000000fac3", name: "cube_face_tint", flags: ["SampleAo"], tintBits: 3, maps: { albedo: "skin-albedo", normal: "flat-normal", params: "params", tint0: "face-tint0", tint1: "face-tint1" } },
    "m-eyes": { ...pbr, guid: "00000000-0000-0000-0000-0000000000e5", name: "cube_teeth_eyes", flags: ["SampleAo", "FlipBackfaceNormals"], tintBits: 4, maps: { albedo: "eyes-albedo", normal: "flat-normal", params: "params", tint2: "eyes-tint2" } },
    "m-hair": { ...pbr, guid: "00000000-0000-0000-0000-00000000ba12", name: "cube_hairstyle", flags: ["EnableHashedAlpha", "EnableGradientMap", "SampleAo", "EnableAnisotropicSpecular", "MultiplyAlphaByVertexAlpha"], tintBits: 0, albedoVertexColorSwizzle: 0, block: { anisotropyStrength: 0.3 }, maps: { albedo: "hair-albedo", normal: "flat-normal", params: "params" } },
  };

  // the skeleton (inverse bind matrices) and the still poses: parent-relative TRS and their skin matrices (FORMAT.md
  // section 6 gives both; the female pose here has only `local`, so the view's own composition is exercised too)
  const inverseBind = JOINTS.map((j) => invertAffine(compose(j.at)));
  const skeleton = { guid: "00000000-0000-0000-0000-0000000005c1", jointCount: JOINTS.length, parents: JOINTS.map((j) => j.parent), nameHashes: JOINTS.map((_, i) => `0000000${i}`), hierarchyHash: "0000000000000000", inverseBind, rest: [] as unknown[] };
  const local = (deg: number) => JOINTS.map((j, i) => {
    const p = j.parent < 0 ? [0, 0, 0] : JOINTS[j.parent].at;
    return { t: [j.at[0] - p[0], j.at[1] - p[1], j.at[2] - p[2]], r: i === 3 ? quatZ(deg) : [0, 0, 0, 1], s: [1, 1, 1] };
  });
  skeleton.rest = local(0);
  const male = local(ARM_DOWN.male);
  const index = {
    format: 1, recipe: 1, game: { build: "synthetic" }, yawSign: -1, texCap: 1024, fallbackCap: 512,
    blendShapes: ["Female", "Hat", "Hood", "Jaw01", "Jaw02", "Jaw03"],
    views: { pregame: {
      fullBody: { lookAt: [0, 0.95, 0], distance: 4.2, pitch: 0, yaw: 180, fov: 30, mirrored: true },
      head: { lookAt: [0, 1.62, 0], distance: 2.2, pitch: 0, yaw: 180, fov: 14, mirrored: true },
      eyeColorView: { lookAt: [0, 1.65, 0], distance: 1.3, pitch: 0, yaw: 180, fov: 12, mirrored: true },
    } },
    // the preset and its items: what a part that can't be drawn gives way to (format.js gamePartFor, FORMAT.md rules 3, 4)
    presets: [{ id: PRESET.id.toString(16), number: 1, gender: "male", parts: { head: "000000c1", hair: PRESET.hair, upperArms: "000000c3", lowerLegs: "000000c4" }, colors: {} }],
    lists: {}, colors: {},
    items: {
      "000000c1": { name: "VC_Head_Cube", slot: "BodyPart_Head", visualModel: "head", visualModels: [], hideMask: [], blendShapeMask: [], tints: null },
      [PRESET.hair]: { name: "VC_Hair_Cube", slot: "BodyPart_Hair", visualModel: "hair", visualModels: [], hideMask: [], blendShapeMask: [], tints: null },
      "000000c3": { name: "VC_Arm_Cube", slot: "BodyPart_UpperArms", visualModel: "arm", visualModels: [], hideMask: [], blendShapeMask: [], tints: null },
      "000000c4": { name: "VC_Legs_Cube", slot: "BodyPart_LowerLegs", visualModel: "legs", visualModels: [], hideMask: [], blendShapeMask: [], tints: null },
    },
    itemNames: {},
    partSlots: [{ part: "hair", hide: "BodyPart_Hair", mask: ["Female", "Hat", "Hood"], shield: false }],
    models, materials, textures,
    skeletons: { sk01: skeleton },
    poses: {
      male: { clip: "synthetic-male", skeleton: "sk01", time: 0, frame: 0, fps: 30, frames: 1, local: male, skin: skinMatrices(skeleton, { local: male }) },
      female: { clip: "synthetic-female", skeleton: "sk01", time: 0, frame: 0, fps: 30, frames: 1, local: local(ARM_DOWN.female) },
    },
    problems: [],
  };
  files.set("index.json", new TextEncoder().encode(JSON.stringify(index)));
  /** The look in lane char3d-parts' `scene.model` shape (look-parts.js resolveModel). */
  const draw = ({ gender = "male", jaw = false, hair = "hair", beard = true, gltf = false, clothes = false, legTints = null, modHair = null, modArm = false }: DrawOptions = {}) => {
    // clothes: the legs are the preset's starter trousers (`tint: 'item'`, the item's own colours: legTints, or none)
    const part = (slot: string, key: string, morphs: string[] = [], gradient: string | null = null, tint = "body") =>
      ({ slot, item: `i-${key}`, name: `VC_${key}`, source: "preset", mod: null, gradient, tint, model: { kind: "game", key }, morphs });
    const tint = (c: number[]) => ({ id: 1, source: "preset", bytes: tintOf(c), linear: tintOf(c).map((b) => b / 255), hex: null });
    return {
      format: 1, build: "synthetic", urls: null, body: gender === "female" ? 1 : 0, gender, preset: { id: PRESET.id, n: 1 },
      mask: [...(gender === "female" ? ["Female"] : []), ...(jaw ? ["Jaw03"] : [])], hidden: [],
      parts: [
        part("chest", "chest", gender === "female" ? ["Female"] : []), { ...part("lowerLegs", "legs", [], null, clothes ? "item" : "body"), ...(clothes && legTints ? { tints: legTints } : {}) },
        modArm ? { slot: "upperArms", item: "i-sleeve", name: "a mod sleeve", source: "mod", mod: "sleeves", gradient: null, tint: "body", model: { kind: "gltf", url: modArm === "off" ? MOD_SLEEVE.offPose : MOD_SLEEVE.url, attach: null }, morphs: [] } : part("upperArms", "arm"),
        part("head", "head"),
        ...(beard ? [part("beard", "beard", jaw ? ["Jaw03"] : [], "beard")] : []),
        ...(modHair ? [{ slot: "hair", item: "i-modhair", name: "a mod hairstyle", source: "mod", mod: "evil", gradient: "hair", tint: "body", model: { kind: "gltf", url: modHair, attach: null }, morphs: [] }]
          : hair ? [part("hair", hair, [], "hair")] : []),
        ...(gltf ? [{ slot: "armourHead", item: "i-hat", name: "a mod hat", source: "mod", mod: "hats", gradient: null, tint: "item", model: { kind: "gltf", url: MOD_HAT.url, attach: "j2" }, morphs: gender === "female" ? ["Female"] : [] }] : []),
      ],
      colors: {
        skin: tint(COLOURS.skin), eyeBrows: tint(COLOURS.eyebrows), eyes: tint(COLOURS.eyes),
        hair: { id: 2, source: "preset", gradient: "grad/c-hair.png", hex: null }, beard: { id: 3, source: "preset", gradient: "grad/c-ash.png", hex: null },
      },
      shape: { height: 1, width: 1 }, scale: [1, 1, 1], newProportions: true, fallbacks: [],
    };
  };
  return { files, index, draw };
}

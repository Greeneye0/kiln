// SPDX-License-Identifier: MIT
// Reading the character art (Game art kind `character`) and the look to draw into plain arrays, with no three.js and no
// DOM. Two inputs:
//   - the art: dev33/out/char3d-art/FORMAT.md format 1 (index.json, geo/<modelId>.bin, tex/<texId>.ktx2|.webp,
//     grad/<colorId>.webp), already in the view's right-handed space (x mirrored, counter-clockwise fronts). The study
//     spike's scene.json (tools/charpreview/extract.py: one look, a .bin per submesh, posed, morphs baked) is read too, for
//     the PC's side-by-side checks against the game's tiles.
//   - the look: LookViewport's `scene.model` (lane char3d-parts look-parts.js resolveModel: parts by the index's model
//     keys, morph flags, tint bytes, gradient files, body scale), read by normaliseDraw into "the draw".
import { halfToFloat } from './maths.js';

/** The art's format this file reads (FORMAT.md section 7: a different major is refused). */
export const FORMAT_MAJOR = 1;

// a stream's element types: FORMAT.md's names, and the spike's Python struct codes (a trailing n = normalised)
const TYPES = {
  f32: Float32Array, u32: Uint32Array, i32: Int32Array, u16: Uint16Array, i16: Int16Array, u8: Uint8Array, i8: Int8Array, f16: Uint16Array,
  f: Float32Array, I: Uint32Array, i: Int32Array, H: Uint16Array, h: Int16Array, B: Uint8Array, b: Int8Array, e: Uint16Array,
};
const HALF = new Set(['f16', 'e']);
const NORM_MAX = new Map([[Uint8Array, 255], [Uint16Array, 65535], [Uint32Array, 4294967295], [Int8Array, 127], [Int16Array, 32767], [Int32Array, 2147483647]]);
/** Components per vertex of each vertex stream. */
export const ITEM_SIZE = { position: 3, normal: 3, tangent: 4, uv: 2, color: 4, joints: 4, weights: 4 };

/** A stream entry -> {offset, values, type, normalized}: FORMAT.md's {offset, count, type, size, normalized} (count =
 *  elements, values = count x size) or the spike's [byteOffset, values, fmt]. */
function streamOf(entry, name) {
  if (Array.isArray(entry) && entry.length >= 3) {
    const fmt = String(entry[2]);
    const normalized = fmt.endsWith('n');
    return { offset: entry[0], values: entry[1], type: normalized ? fmt.slice(0, -1) : fmt, normalized, size: null };
  }
  if (entry && typeof entry === 'object') {
    const size = Number(entry.size ?? 1);
    return { offset: entry.offset, values: Number(entry.count) * size, type: String(entry.type), normalized: !!entry.normalized, size };
  }
  throw new Error(`${name}: bad stream entry`);
}

/** One stream of a geometry file as a flat typed array (float16 and normalised integers become Float32Array). */
export function readStream(buf, entry, name = 'stream') {
  const st = streamOf(entry, name);
  const T = TYPES[st.type];
  if (!T) throw new Error(`${name}: unknown stream type ${st.type}`);
  const size = T.BYTES_PER_ELEMENT;
  const { offset: off, values: count } = st;
  if (!Number.isInteger(off) || !Number.isInteger(count) || off < 0 || count < 0 || off % size || off + count * size > buf.byteLength) {
    throw new Error(`${name}: stream at ${off}, ${count} x ${st.type} is outside the file (${buf.byteLength} bytes)`);
  }
  const ab = buf instanceof ArrayBuffer ? buf : buf.buffer;
  const at = (buf instanceof ArrayBuffer ? 0 : buf.byteOffset) + off;
  // an aligned view where possible; a copy when the file's offset isn't aligned for the type
  const raw = at % size === 0 ? new T(ab, at, count) : new T(ab.slice(at, at + count * size));
  if (HALF.has(st.type)) { const o = new Float32Array(count); for (let i = 0; i < count; i++) o[i] = halfToFloat(raw[i]); return o; }
  if (st.normalized && NORM_MAX.has(T)) {
    const max = NORM_MAX.get(T), o = new Float32Array(count);
    for (let i = 0; i < count; i++) o[i] = Math.max(-1, raw[i] / max);
    return o;
  }
  return raw;
}

/**
 * One vertex group (FORMAT.md `Group`: {vertexCount, streams, morphs}) -> {vertexCount, position, normal?, tangent?, uv?,
 * color?, joints?, weights?, morphs: {shape: deltas}}. Checks every stream's length and every joint against its range, so
 * a bad file stops here with a reason instead of drawing garbage.
 */
export function parseGroup(buf, group, { jointCount = Infinity } = {}) {
  const streams = group?.streams ?? {};
  if (!streams.position) throw new Error('geometry: no position stream');
  const out = { morphs: {} };
  for (const [name, entry] of Object.entries(streams)) if (name in ITEM_SIZE) out[name] = readStream(buf, entry, name);
  for (const [name, entry] of Object.entries(group.morphs ?? {})) out.morphs[name] = Float32Array.from(readStream(buf, entry, `blend shape ${name}`));
  const n = group.vertexCount ?? out.position.length / 3;
  if (!Number.isInteger(n) || out.position.length !== n * 3) throw new Error(`geometry: position has ${out.position.length} values for ${n} vertices`);
  out.vertexCount = n;
  for (const [name, k] of Object.entries(ITEM_SIZE)) {
    if (out[name] && out[name].length !== n * k) throw new Error(`geometry: ${name} has ${out[name].length} values for ${n} vertices`);
  }
  for (const [name, d] of Object.entries(out.morphs)) {
    if (d.length !== n * 3) throw new Error(`geometry: blend shape ${name} has ${d.length} values for ${n} vertices`);
  }
  if (out.joints || out.weights) {
    if (!out.joints || !out.weights) throw new Error('geometry: joints without weights');
    const j = out.joints instanceof Uint16Array || out.joints instanceof Uint8Array ? out.joints : Uint16Array.from(out.joints);
    for (let i = 0; i < j.length; i++) if (j[i] >= jointCount && out.weights[i] > 0) throw new Error(`geometry: joint ${j[i]} past ${jointCount} joints`);
    out.joints = j;
  }
  return out;
}

/** A submesh's triangle list (u16 or u32, local to its group), checked against the group's vertex count. */
export function parseIndex(buf, entry, vertexCount, name = 'index') {
  const index = readStream(buf, entry, name);
  if (!(index instanceof Uint16Array || index instanceof Uint32Array)) throw new Error(`geometry: ${name} is not u16 or u32`);
  if (index.length % 3) throw new Error(`geometry: ${name} count is not a multiple of 3`);
  for (let i = 0; i < index.length; i++) if (index[i] >= vertexCount) throw new Error(`geometry: ${name} ${index[i]} past ${vertexCount} vertices`);
  return index;
}

/** The spike's per-submesh file (all streams in one table, the index among them) -> parseGroup's result plus `index`. */
export function parseGeometry(buf, streams, { jointCount = Infinity } = {}) {
  const g = parseGroup(buf, { streams }, { jointCount });
  if (!streams.index) throw new Error('geometry: no index stream');
  g.index = parseIndex(buf, streams.index, g.vertexCount);
  return g;
}

// ---- the art index ----

/** PbrMaterialFlags and the submesh's render flags (RenderMaterialFlagMask) as one set. */
export const materialFlags = (m) => new Set([...(m?.renderFlags ?? []), ...(m?.pbrFlags ?? [])]);

/** keen::PbrMaterialFlags by bit (the block's `flags`, the spike's extract.py PBR_FLAGS). */
export const PBR_FLAGS = ['EnableDissolve', 'EnableHashedAlpha', 'EnableGradientMap', 'SampleAo', 'SampleOpacity', 'EnableContactShadows',
  'EnableAnisotropicSpecular', 'FlipBackfaceNormals', 'MultiplyAlphaByVertexAlpha', 'DisableFrostShader', 'DisableSnowShader',
  'DisableWetnessShader', 'EnableFrostShaderGlitter', 'LegacyTranslucency', 'FoliageTranslucency'];
const layer0 = (v) => (Array.isArray(v) ? v[0] : v);  // a block field per layer
const fin = (...xs) => xs.find((x) => typeof x === 'number' && Number.isFinite(x));
const pairOf = (v) => {
  if (Array.isArray(v) && v.length >= 2 && typeof v[0] === 'number' && typeof v[1] === 'number' && Number.isFinite(v[0]) && Number.isFinite(v[1])) return [v[0], v[1]];
  if (v && typeof v === 'object' && Number.isFinite(v.x) && Number.isFinite(v.y)) return [v.x, v.y];
  return null;
};

/**
 * A material record -> the one material.js reads: {guid, name, pbrFlags, renderFlags, tintBits, texCoordScaling,
 * constantReflectance, multiplyAlbedoVertexColorChannelSwizzle, anisotropyStrength, maps}. FORMAT.md keeps the render
 * flags on the submesh (`flags`) and the PBR flags on the material (`flags`); the spike has both on the material. Where
 * the index's own field is empty or null, the decoded `block` (every field per layer: layer 0 is the one drawn) gives it.
 */
export function materialDesc(m, submeshFlags = null) {
  if (!m) return { pbrFlags: [], renderFlags: submeshFlags ?? [], maps: {} };
  if (m.pbrFlags || m.renderFlags) {
    return submeshFlags?.length ? { ...m, renderFlags: [...new Set([...(m.renderFlags ?? []), ...submeshFlags])] } : m;
  }
  const b = m.block ?? {};
  const bits = typeof b.flags === 'number' ? b.flags : null;
  const pbrFlags = Array.isArray(m.flags) && m.flags.length ? m.flags : bits != null ? PBR_FLAGS.filter((_, i) => (bits >>> i) & 1) : [];
  const scale = pairOf(m.texCoordScaling) ?? pairOf(Array.isArray(b.texCoordScaling) ? b.texCoordScaling[0] : b.texCoordScaling);
  return {
    guid: m.guid, name: m.name, effect: m.effect, pbrFlags, renderFlags: submeshFlags ?? [],
    tintBits: fin(m.tintBits, b.albedoTintShaderData?.[0]?.enableLayerBitMask, 0),
    texCoordScaling: scale && scale[0] > 0 && scale[1] > 0 ? scale : [1, 1],
    constantReflectance: fin(m.constantReflectance, layer0(b.constantReflectance), 0.5),
    multiplyAlbedoVertexColorChannelSwizzle: fin(m.albedoVertexColorSwizzle, m.multiplyAlbedoVertexColorChannelSwizzle, b.multiplyAlbedoVertexColorChannelSwizzle, 255),
    anisotropyStrength: fin(m.anisotropyStrength, layer0(b.anisotropyStrength), b.anisotropy, 0),
    maps: m.maps ?? {},
  };
}

/** A texture reference (an index texture id, a path, or a record) -> {bc, image, format, srgb}: `bc` the KTX2 file for a
 *  GPU that takes its format, `image` the 8-bit picture (FORMAT.md's WebP fallback, or a PNG). */
export function textureSource(ref, art) {
  if (!ref) return null;
  const t = typeof ref === 'string' ? (art?.textures?.[ref] ?? ref) : ref;
  if (typeof t === 'string') return /\.ktx2$/i.test(t) ? { bc: t, image: null, format: null, srgb: null } : { bc: null, image: t, format: null, srgb: null };
  const fb = t.fallback;
  return {
    bc: t.ktx2 ?? t.bc ?? null,
    image: (typeof fb === 'string' ? fb : fb?.file) ?? t.webp ?? t.png ?? t.image ?? t.file ?? null,
    format: t.vkFormat ?? t.format ?? null,
    srgb: typeof t.srgb === 'boolean' ? t.srgb : null,
  };
}

/** A creator view -> {lookAt: {x, y, z} in the game's space, distance, pitch, yaw, fov} (maths.js creatorCamera's input).
 *  FORMAT.md writes lookAt as [x, y, z] already mirrored (`mirrored: true`); the spike as the game's {x, y, z}. */
export function viewOf(v) {
  if (!v || typeof v !== 'object') return null;
  const a = v.lookAt;
  const lookAt = Array.isArray(a) ? { x: (v.mirrored ? -a[0] : a[0]) + 0, y: a[1], z: a[2] } : { x: a?.x ?? 0, y: a?.y ?? 0, z: a?.z ?? 0 };  // + 0: no -0
  return { lookAt, distance: v.distance, pitch: v.pitch ?? 0, yaw: v.yaw ?? 0, fov: v.fov ?? 30 };
}

/**
 * The art as the view reads it: {views, yawSign, skeletons, poses, models, materials, textures, posed}. Accepts FORMAT.md's
 * index and the spike's scene.json (its models are inline in its parts, already posed). Refuses another major format.
 */
export function normaliseArt(src) {
  if (!src || typeof src !== 'object') throw new Error('character art: no index');
  if (src.format != null && Math.trunc(Number(src.format)) !== FORMAT_MAJOR) {
    throw new Error(`can't draw here: the character art is format ${src.format}; this launcher reads format ${FORMAT_MAJOR}`);
  }
  const raw = src.views?.pregame ?? src.views?.characterCustomizationPregame ?? {};
  const views = Object.fromEntries(Object.entries(raw).map(([k, v]) => [k, viewOf(v)]).filter(([, v]) => v));
  const skeletons = { ...(src.skeletons ?? {}) };
  if (src.skeleton && !Object.keys(skeletons).length) skeletons.default = src.skeleton;
  const art = {
    views, yawSign: Number(src.yawSign) || -1, skeletons, poses: src.poses ?? {}, models: { ...(src.models ?? {}) },
    materials: src.materials ?? {}, textures: src.textures && !Array.isArray(src.textures) ? src.textures : {}, posed: !!src.posed,
  };
  if (Array.isArray(src.parts)) {
    for (const p of src.parts) art.models[p.modelGuid ?? p.model ?? p.slot] = { submeshes: p.submeshes, blendShapes: p.blendShapes ?? [] };
  }
  return art;
}

/** The still pose of a body (FORMAT.md section 6: a missing one is the bind pose) and the skeleton it moves. */
export function poseOf(art, gender) {
  const pose = art.poses?.[gender === 'female' ? 'female' : 'male'] ?? null;
  const ids = Object.keys(art.skeletons ?? {});
  const id = pose?.skeleton && art.skeletons[pose.skeleton] ? pose.skeleton : ids[0] ?? null;
  return { pose, skeletonId: id, skeleton: id ? art.skeletons[id] : null };
}

/** A skeleton's joint count. */
export const jointCountOf = (sk) => (sk ? Number(sk.jointCount ?? sk.parents?.length ?? sk.inverseBind?.length) || 0 : 0);

// ---- the draw ----

const tintOf = (c) => (Array.isArray(c) ? { linear: c } : c && typeof c === 'object' ? c : null);
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const gradOf = (c) => {
  if (!c || typeof c !== 'object') return null;
  // a file: lane char3d-parts' 'grad/<id>.webp', FORMAT.md's {file}, the spike's gradientFile (its `gradient` is the
  // colour's gradient resource GUID, not a file)
  const file = c.gradientFile ?? (typeof c.gradient === 'string' ? (GUID.test(c.gradient) ? null : c.gradient) : c.gradient?.file ?? null);
  if (file) return { gradient: file };
  if (c.stops) return { stops: c.stops };
  if (c.bytes || c.linear) return { bytes: c.bytes, linear: c.linear };
  return null;
};

/**
 * The look to draw -> "the draw": {gender, parts: [{slot, model: the index's model key, morphs: {shape: weight},
 * gradient: 'hair' | 'beard' | null}], gltf: [the mod parts not drawn yet], colours: {skin, eyebrows, eyes: {bytes} |
 * {linear}; hair, beard: {gradient} | {stops} | null}, shape: {height, width} | null, base: the files' prefix | null,
 * posed}. Reads lane char3d-parts' `scene.model` (parts' model {kind: 'game', key}, morphs [flag], colours with `bytes`,
 * `eyeBrows`, `urls.art`) and the plain form above.
 */
export function normaliseDraw(d) {
  if (!d || typeof d !== 'object') return null;
  const parts = [], gltf = [];
  for (const p of d.parts ?? []) {
    if (!p || p.hidden) continue;
    const m = p.model;
    if (m && typeof m === 'object' && m.kind === 'gltf') { gltf.push(p); continue; }
    const key = m && typeof m === 'object' ? m.key : m;
    if (key == null) continue;
    const morphs = Array.isArray(p.morphs) ? Object.fromEntries(p.morphs.map((n) => [n, 1])) : { ...(p.morphs ?? {}) };
    const gradient = p.gradient !== undefined ? p.gradient : p.slot === 'beard' ? 'beard' : p.slot === 'hair' ? 'hair' : null;
    // whose colours the part takes: 'body' (the character's skin, eyebrow and eye) or 'item' (the starter clothes: the
    // item's own, which the art does not carry yet, so none: never the skin's). A look without it: the armour slots
    // are clothes.
    const tint = p.tint === 'item' || p.tint === 'body' ? p.tint : /^armour/i.test(String(p.slot ?? '')) ? 'item' : 'body';
    // an item's own colours (FORMAT.md `items[].tints`: three RGB byte triples, or null when the item sets none)
    const byte = (b) => Number.isInteger(b) && b >= 0 && b <= 255;
    const tints = tint === 'item' && Array.isArray(p.tints) && p.tints.length === 3 && p.tints.every((t) => Array.isArray(t) && t.length >= 3 && t.slice(0, 3).every(byte))
      ? p.tints.map((t) => t.slice(0, 3)) : null;
    parts.push({ slot: p.slot, model: String(key), morphs, gradient, tint, ...(tints ? { tints } : {}) });
  }
  const c = d.colors ?? d.colours ?? {};
  const sc = Array.isArray(d.scale) ? d.scale : null;
  return {
    gender: d.gender === 'female' ? 'female' : 'male',
    parts, gltf,
    colours: { skin: tintOf(c.skin), eyebrows: tintOf(c.eyebrows ?? c.eyeBrows), eyes: tintOf(c.eyes), hair: gradOf(c.hair), beard: gradOf(c.beard) },
    shape: d.shape ?? (sc ? { height: sc[1], width: sc[0] } : null),
    base: d.urls?.art ?? d.base ?? null,
    posed: !!d.posed,
  };
}

/** The spike's scene.json carries one look; this is its draw (its morphs are baked into the positions). */
export function drawOfSpike(scene) {
  const c = scene.colours ?? {};
  return normaliseDraw({
    gender: scene.gender ?? 'male',
    parts: (scene.parts ?? []).map((p) => ({ slot: p.slot, model: p.modelGuid ?? p.model ?? p.slot, morphs: {} })),
    colours: { skin: c.skin?.linear ?? null, eyebrows: c.eyebrows?.linear ?? null, eyes: c.eyes?.linear ?? null, hair: c.hair, beard: c.beard },
    posed: !!scene.posed,
  });
}

/** Checks a draw against the art: the parts whose model the art has, and the ones it hasn't. */
export function partsToDraw(draw, art) {
  const ok = [], missing = [];
  for (const p of draw?.parts ?? []) (art.models[p.model] ? ok : missing).push(p);
  return { ok, missing };
}

/** Which colour's gradient a slot's materials sample (the beard's on the beard, else the hair's). */
export const gradientSlot = (slot) => (slot === 'beard' ? 'beard' : 'hair');

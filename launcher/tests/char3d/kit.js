// SPDX-License-Identifier: MIT
// Browser-side helpers of tests/char3d.spec.ts, loaded from the dev server (/tests/char3d/kit.js): a counter of live
// WebGL objects, a probe that draws known inputs through the character material's GLSL and reads the pixels back, and a
// mount of the character view over a SYNTHETIC art the test serves. Not part of the launcher's build.
import * as THREE from 'three';
import { createMaterial, DEBUG_MODES, disposeMaterial, sharedUniforms } from '/src/editor/kiln/char3d/material.js';
import { mountCharacterView } from '/src/editor/kiln/char3d/CharacterView.js';
import { artSource } from '/src/editor/kiln/char3d/index.js';

const KINDS = ['Buffer', 'Texture', 'Program', 'Shader', 'Framebuffer', 'Renderbuffer', 'VertexArray', 'Query', 'Sampler'];

/** Counts the WebGL2 objects made and not deleted, from now on (every context of the page). */
export function countGl() {
  if (window.__glLive) return window.__glLive;
  const live = Object.fromEntries(KINDS.map((k) => [k, 0]));
  const made = new WeakSet();
  const P = WebGL2RenderingContext.prototype;
  for (const k of KINDS) {
    const mk = P[`create${k}`], del = P[`delete${k}`];
    if (!mk || !del) continue;
    P[`create${k}`] = function (...a) { const o = mk.apply(this, a); if (o) { made.add(o); live[k]++; } return o; };
    P[`delete${k}`] = function (o) { if (o && made.has(o)) { made.delete(o); live[k]--; } return del.call(this, o); };
  }
  window.__glLive = live;
  return live;
}

/** What a bare three.js renderer leaves alive after one frame, dispose() and forceContextLoss(): three's own
 *  context-lifetime objects (its default textures), freed with the context. The view may leave no more than this. */
export function bareLeftovers() {
  const live = countGl();
  const before = { ...live };
  const canvas = document.createElement('canvas');
  const r = new THREE.WebGLRenderer({ canvas });
  r.render(new THREE.Scene(), new THREE.PerspectiveCamera());
  r.dispose();
  r.forceContextLoss();
  return Object.fromEntries(Object.entries(live).map(([k, n]) => [k, n - before[k]]));
}

/** Hides the BC texture extensions (a GPU without them: the RGBA pictures must be used). */
export function hideBc() {
  const P = WebGL2RenderingContext.prototype, get = P.getExtension;
  P.getExtension = function (n) { return /compressed_texture_s3tc|texture_compression_(rgtc|bptc)/.test(n) ? null : get.call(this, n); };
}

const tex1 = (rgba, srgb) => {
  const t = new THREE.DataTexture(new Uint8Array(rgba), 1, 1, THREE.RGBAFormat, THREE.UnsignedByteType);
  t.colorSpace = srgb ? THREE.SRGBColorSpace : THREE.NoColorSpace;
  t.needsUpdate = true;
  return t;
};

/**
 * Draws each case through the character material on a full-screen square and returns the centre pixel's bytes. A case:
 * {desc, albedo: [r,g,b,a] sRGB bytes, masks: [m0, m1, m2] bytes, params?: bytes, normal?: bytes, tints: [[r,g,b] x 3]
 * (values the shader gets), vertexColour: [r,g,b,a], gradient: [[r,g,b] bytes x 256] | null, flat: [r,g,b] | null,
 * slot, pass, debug ('albedo' | 'normal' | 'alpha' | 'tint' | null for the lit colour), clear: [r,g,b] 0..1}.
 */
export function probeMaterial(cases) {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = 8;
  const gl = canvas.getContext('webgl2', { antialias: false, alpha: false, preserveDrawingBuffer: false });
  const r = new THREE.WebGLRenderer({ canvas, context: gl });
  r.outputColorSpace = THREE.SRGBColorSpace;
  const scene = new THREE.Scene();
  const cam = new THREE.OrthographicCamera(-1, 1, 1, -1, 0.1, 2);
  cam.position.z = 1;
  const out = [];
  for (const c of cases) {
    const geo = new THREE.PlaneGeometry(2, 2);
    const vc = c.vertexColour ?? [1, 1, 1, 1];
    geo.setAttribute('color', new THREE.BufferAttribute(new Float32Array([...vc, ...vc, ...vc, ...vc]), 4));
    const m = c.masks ?? [0, 0, 0];
    const maps = { albedo: tex1(c.albedo ?? [255, 255, 255, 255], true), tint0: tex1([m[0], m[0], m[0], 255]), tint1: tex1([m[1], m[1], m[1], 255]), tint2: tex1([m[2], m[2], m[2], 255]) };
    if (c.params) maps.params = tex1(c.params);
    if (c.normal) maps.normal = tex1(c.normal);
    const shared = sharedUniforms();
    const t = c.tints ?? [[1, 1, 1], [1, 1, 1], [1, 1, 1]];
    shared.kTintColor0.value.set(...t[0]); shared.kTintColor1.value.set(...t[1]); shared.kTintColor2.value.set(...t[2]);
    let grad = null;
    if (c.gradient) {
      grad = new THREE.DataTexture(new Uint8Array(c.gradient.flatMap((x) => [...x, 255])), c.gradient.length, 1, THREE.RGBAFormat, THREE.UnsignedByteType);
      grad.colorSpace = THREE.SRGBColorSpace; grad.minFilter = grad.magFilter = THREE.LinearFilter; grad.wrapS = grad.wrapT = THREE.ClampToEdgeWrapping; grad.needsUpdate = true;
      shared.kGradHair.value = grad; shared.kGradModeHair.value = 1;
    } else if (c.flat) { shared.kGradModeHair.value = 2; shared.kFlatHair.value.set(...c.flat); }
    shared.kDebug.value = c.debug === null ? 0 : DEBUG_MODES[c.debug ?? 'albedo'];
    const mat = createMaterial(c.desc, { maps, shared, slot: c.slot ?? 'hair', pass: c.pass ?? 'opaque', look: { cornea: { strength: 0 } } });
    const mesh = new THREE.Mesh(geo, mat);
    scene.add(mesh);
    const k = c.clear ?? [0, 0, 0];
    r.setClearColor(new THREE.Color().setRGB(k[0], k[1], k[2], THREE.SRGBColorSpace), 1);
    r.render(scene, cam);
    const px = new Uint8Array(4);
    gl.readPixels(4, 4, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, px);
    out.push(Array.from(px));
    scene.remove(mesh);
    disposeMaterial(mat);
    geo.dispose();
    for (const x of Object.values(maps)) x.dispose();
    grad?.dispose();
  }
  r.dispose();
  r.forceContextLoss();
  return out;
}

/**
 * Mounts the character view in `host` over the art the test serves at `base`; returns {view, ctx log, ready promise,
 * set(patch)}. The look goes in as the editor gives it: `scene.model` (lane char3d-parts), `modelState` 'ready'; pass
 * `scene` to start elsewhere (model null and modelState 'loading', say).
 */
export function mountFixture(host, { base = '/char3d-fixture/', index = 'index.json', draw, scene = {}, options = {} } = {}) {
  const log = [];
  let ready;
  const readyP = new Promise((res, rej) => { ready = { res, rej }; });
  const ctx = {
    compact: !!options.compact, reducedMotion: !!options.reducedMotion,
    ready: () => { log.push('ready'); ready.res(true); },
    fail: (e) => { log.push(`fail: ${e?.message ?? e}`); ready.rej(e); },
  };
  let current = { model: draw ?? null, modelState: draw ? 'ready' : 'loading', view: 'body', yaw: 0, ...scene };
  const view = mountCharacterView(host, current, ctx, { art: artSource({ base, editor: base, index }), ...options });
  view.resize(host.clientWidth, host.clientHeight, window.devicePixelRatio || 1);
  view.update(current);
  const set = (patch) => { current = { ...current, ...patch }; view.update(current); return current; };
  return { view, log, ready: readyP, set, get scene() { return current; } };
}

/**
 * The view's character drawn into a linear float target (no tone mapping, no backdrop or floor, a clear of 0 alpha): RGB is
 * the light it sends to the camera times its coverage, A the coverage. With one light on at a time these pictures add up
 * (light is linear), which the fidelity lane's lighting search uses. `w` x `h` at the view's camera; returns the pixels
 * averaged down by `k` (bottom row first) as a Float32Array.
 */
export function renderLinear(debug, w, h, k = 2) {
  const r = debug.renderer;
  const rt = new THREE.WebGLRenderTarget(w, h, { type: THREE.FloatType, samples: 4 });
  const hide = ['backdrop', 'floor'].map((n) => debug.scene.getObjectByName(n)).filter((o) => o && o.visible);
  for (const o of hide) o.visible = false;
  const clear = r.getClearColor(new THREE.Color()), alpha = r.getClearAlpha();
  r.setClearColor(0x000000, 0);
  r.setRenderTarget(rt);
  r.clear();
  r.render(debug.scene, debug.camera);
  const px = new Float32Array(w * h * 4);
  r.readRenderTargetPixels(rt, 0, 0, w, h, px);
  r.setRenderTarget(null);
  r.setClearColor(clear, alpha);
  for (const o of hide) o.visible = true;
  rt.dispose();
  const W = Math.floor(w / k), H = Math.floor(h / k), out = new Float32Array(W * H * 4);
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) for (let c = 0; c < 4; c++) {
    let s = 0;
    for (let dy = 0; dy < k; dy++) for (let dx = 0; dx < k; dx++) s += px[((y * k + dy) * w + x * k + dx) * 4 + c];
    out[(y * W + x) * 4 + c] = s / (k * k);
  }
  return out;
}

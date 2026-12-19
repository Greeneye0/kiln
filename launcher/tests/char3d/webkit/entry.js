// SPDX-License-Identifier: MIT
// The character view in WebKitGTK (the launcher's Linux webview), driven by harness.py: bundled by run.sh with bun, served
// with the art by harness.py's own server. PC only: the art is the real extracted client art, which never leaves the PC.
//   ?mode=auto|fallback|probe   the view's texture choice (fallback: options.textures, the 8-bit pictures everywhere;
//                         probe: options.software 'probe', glprobe.js finds a software GL by timing and picks the pictures)
//   &presets=1-25         the creator presets of draws.json (lane char3d-parts' look, real/draws.ts)
//   &tag=<name>           prefix of what it writes back (POST /result, /png, /mark, /done)
// It writes: <tag>-probe.json (WebGL 1 and 2: renderer, version, every extension, limits), per preset art-NN-<tag>.png
// (the tile camera, 2x the game's tile) and art-NN-<tag>-body.png (the body view, 480x640) read from the drawing buffer,
// <tag>-presets.json (first frame time, textures, GPU texture bytes, parts, warnings), then one view through all the
// presets (the editor's case: pools and memory over 25 looks, <tag>-cycle.json), then <tag>-frames.json: the time of one
// draw at the tile's and the body view's size (draw + a 1 px read, which waits for the GPU) and the draws the view makes
// on its own while idle and while hidden (both must be none). Each draw time is taken with stage.js LOOK, then without its
// back light, then with it again (the third light's own cost).
//   &tiles=1              harness.py serves the game's preset tiles at /tiles/<id>.webp (--tiles): each tile-camera
//                         picture is scored against its tile with the fidelity test's code (../fidelity.js), so its
//                         limits are checked on this GPU too: <tag>-fidelity.json (scores only, no pictures).
import { mountCharacterView } from '../../../src/editor/kiln/char3d/CharacterView.js';
import { LOOK } from '../../../src/editor/kiln/char3d/stage.js';
import * as FID from '../fidelity.js';
import { viewOf } from '../../../src/editor/kiln/char3d/format.js';
import { tileCamera } from '../../../src/editor/kiln/char3d/maths.js';

const q = new URLSearchParams(location.search);
const MODE = ['fallback', 'probe'].includes(q.get('mode')) ? q.get('mode') : 'auto';
const TAG = q.get('tag') ?? MODE;
const [P0, P1] = (q.get('presets') ?? '1-25').split('-').map(Number);
const TILES = q.get('tiles') === '1';
const TILE = [256, 368];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const post = (path, body, type = 'application/json') => fetch(path, { method: 'POST', headers: { 'content-type': type }, body });
const log = (...a) => { console.log('[harness]', ...a); post('/log', a.map(String).join(' '), 'text/plain').catch(() => {}); };

// ---- what the GPU and WebKit give WebGL ----
function probe() {
  const out = {};
  for (const kind of ['webgl2', 'webgl']) {
    const c = document.createElement('canvas');
    const gl = c.getContext(kind);
    if (!gl) { out[kind] = null; continue; }
    const dbg = gl.getExtension('WEBGL_debug_renderer_info');
    for (const e of gl.getSupportedExtensions() ?? []) if (/compressed/i.test(e)) gl.getExtension(e);  // so COMPRESSED_TEXTURE_FORMATS lists them
    out[kind] = {
      renderer: dbg ? gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER),
      vendor: dbg ? gl.getParameter(dbg.UNMASKED_VENDOR_WEBGL) : gl.getParameter(gl.VENDOR),
      version: gl.getParameter(gl.VERSION), glsl: gl.getParameter(gl.SHADING_LANGUAGE_VERSION),
      maxTexture: gl.getParameter(gl.MAX_TEXTURE_SIZE), extensions: gl.getSupportedExtensions(),
      compressedFormats: Array.from(gl.getParameter(gl.COMPRESSED_TEXTURE_FORMATS) ?? []).map((f) => `0x${f.toString(16)}`),
    };
    gl.getExtension('WEBGL_lose_context')?.loseContext();
  }
  out.userAgent = navigator.userAgent;
  out.devicePixelRatio = devicePixelRatio;
  return out;
}

// ---- GPU texture bytes the page holds (WebGL2 calls: three allocates with texStorage2D / texImage2D) ----
const BPP = {
  0x8058: 4, 0x8c43: 4, 0x8051: 3, 0x8c41: 3, 0x822b: 2, 0x8229: 1, 0x881a: 8, 0x8814: 16, 0x822f: 4, 0x8230: 8, 0x822d: 2, 0x822e: 4, 0x81a6: 3, 0x81a5: 2, 0x88f0: 4, 0x8cac: 4,
  // BC (bytes per pixel): BC1 0.5, BC3 1, BC4 0.5, BC5 1, BC7 1
  0x83f0: 0.5, 0x83f1: 0.5, 0x83f3: 1, 0x8c4c: 0.5, 0x8c4d: 0.5, 0x8c4f: 1, 0x8dbb: 0.5, 0x8dbc: 0.5, 0x8dbd: 1, 0x8dbe: 1, 0x8e8c: 1, 0x8e8d: 1,
};
const BC = new Set([0x83f0, 0x83f1, 0x83f3, 0x8c4c, 0x8c4d, 0x8c4f, 0x8dbb, 0x8dbc, 0x8dbd, 0x8dbe, 0x8e8c, 0x8e8d]);
const live = new Map();
let unit = 0;
const bound = new Map();
function trackTextures() {
  const P = WebGL2RenderingContext.prototype;
  const wrap = (name, f) => { const o = P[name]; P[name] = function (...a) { f.call(this, a); return o.apply(this, a); }; };
  const key = (gl, target) => `${unit}:${target}`;
  wrap('activeTexture', ([u]) => { unit = u; });
  wrap('bindTexture', function ([target, t]) { bound.set(key(this, target), t); });
  wrap('deleteTexture', ([t]) => { live.delete(t); });
  wrap('texStorage2D', function ([target, levels, fmt, w, h]) {
    const t = bound.get(key(this, target));
    const bpp = BPP[fmt] ?? 4, bc = BC.has(fmt);
    let b = 0;
    for (let l = 0, x = w, y = h; l < levels; l++, x = Math.max(1, x >> 1), y = Math.max(1, y >> 1)) b += bc ? Math.ceil(x / 4) * Math.ceil(y / 4) * 16 * bpp : x * y * bpp;
    if (t) live.set(t, (target === this.TEXTURE_CUBE_MAP ? 6 : 1) * b);
  });
  wrap('texImage2D', function (a) {
    const t = bound.get(key(this, a[0] >= 0x8515 && a[0] <= 0x851a ? this.TEXTURE_CUBE_MAP : a[0]));
    if (!t || a.length < 9) return;
    const [, level, fmt, w, h] = a;
    const prev = level === 0 ? 0 : live.get(t) ?? 0;
    live.set(t, prev + (BPP[fmt] ?? 4) * w * h);
  });
}
const textureBytes = () => { let s = 0; for (const b of live.values()) s += b; return Math.round(s); };
// ---- GPU buffer bytes (vertex and index data: bufferData sizes, by the bound buffer) ----
const buffers = new Map();
const boundBuf = new Map();
function trackBuffers() {
  const P = WebGL2RenderingContext.prototype;
  const wrap = (name, f) => { const o = P[name]; P[name] = function (...a) { f.call(this, a); return o.apply(this, a); }; };
  wrap('bindBuffer', ([target, b]) => { boundBuf.set(target, b); });
  wrap('deleteBuffer', ([b]) => { buffers.delete(b); });
  wrap('bufferData', ([target, data]) => {
    const b = boundBuf.get(target);
    if (b) buffers.set(b, typeof data === 'number' ? data : data?.byteLength ?? 0);
  });
}
const bufferBytes = () => { let s = 0; for (const b of buffers.values()) s += b; return s; };

// ---- the art, served by harness.py at /art/ ----
const get = async (url) => { const r = await fetch(url); if (!r.ok) throw new Error(`${url} answered ${r.status}`); return r.arrayBuffer(); };
let indexP = null;
const art = {
  base: '/art/', editor: '/art/',
  index: () => (indexP ??= get('/art/index.json').then((b) => JSON.parse(new TextDecoder().decode(b)))),
  bytes: (path, at) => get((at ?? '/art/') + path),
};

function hostOf(w, h) {
  const host = document.getElementById('host');
  host.style.width = `${w}px`; host.style.height = `${h}px`;
  return host;
}
function mount(scene, ctxLog) {
  let done;
  const ready = new Promise((res, rej) => { done = { res, rej }; });
  const ctx = { compact: false, reducedMotion: true, ready: () => done.res(true), fail: (e) => { ctxLog.push(`fail: ${e?.message ?? e}`); done.rej(e); } };
  const host = hostOf(TILE[0] * 2, TILE[1] * 2);
  const view = mountCharacterView(host, scene, ctx, MODE === 'probe' ? { art, software: 'probe' } : { art, textures: MODE });
  view.resize(TILE[0] * 2, TILE[1] * 2, 1);
  view.update(scene);
  return { view, ready };
}
async function picture(view, name) {
  const [w, h] = view.debug.size();
  const px = new Uint8Array(view.debug.readPixels(0, 0, w, h));
  await post(`/png/${name}.png?w=${w}&h=${h}`, px, 'application/octet-stream');
}

/** The view's tile-camera picture (2x the tile) scored against the game's tile of preset `d`, as the fidelity test does. */
async function scoreTile(view, d) {
  await view.debug.drawn();
  const [w, h] = view.debug.size();
  const { lit, mask } = FID.readCharacter(view.debug, w, h);
  const img = new Image();
  img.src = `/tiles/${d.id}.webp`;
  await img.decode();
  const c = document.createElement('canvas');
  c.width = img.naturalWidth; c.height = img.naturalHeight;
  const cx = c.getContext('2d', { willReadFrequently: true });
  cx.drawImage(img, 0, 0);
  const { score } = FID.scoreDrawing({ lit, mask, w, h, k: 2, tile: cx.getImageData(0, 0, c.width, c.height).data, tw: c.width, th: c.height });
  return { n: d.n, id: d.id, gender: d.gender, ...score };
}

/** One draw's time: draw, then read 1 px (the read waits for the GPU to finish); `n` of them after 5 to warm up, or as
 *  many as fit in `budgetMs` (at least 5: a software GL takes a second or more per draw, and the harness has 900 s). */
function timeDraws(view, n, budgetMs = 3000) {
  const { renderer, scene, camera } = view.debug;
  const gl = renderer.getContext(), px = new Uint8Array(4);
  const one = () => { renderer.render(scene, camera); gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, px); };
  for (let i = 0; i < 5; i++) one();
  const t = [];
  const start = performance.now();
  while (t.length < n && (t.length < 5 || performance.now() - start < budgetMs)) { const t0 = performance.now(); one(); t.push(performance.now() - t0); }
  const k = t.length;
  const mean = (performance.now() - start) / k;  // WebKit's clock is coarse (1 ms): the mean of the run is the fine number
  t.sort((a, b) => a - b);
  const r = (v) => Math.round(v * 100) / 100;
  return { draws: k, mean: r(mean), median: r(t[k >> 1]), p90: r(t[Math.floor(k * 0.9)]), min: r(t[0]), max: r(t[k - 1]) };
}

async function main() {
  const pr = probe();
  await post(`/result/${TAG}-probe.json`, JSON.stringify(pr, null, 1));
  log('probe', pr.webgl2?.renderer, (pr.webgl2?.extensions ?? []).filter((e) => /compress|s3tc|rgtc|bptc/i.test(e)).join(' '));
  if (!pr.webgl2) { await post('/done', '{}'); return; }
  trackTextures();
  trackBuffers();
  const draws = JSON.parse(new TextDecoder().decode(await get('/draws.json')));
  const raw = await art.index();
  const tileCam = tileCamera(viewOf(raw.views.pregame.presetView));
  const rows = [], fidelity = [];
  // 1. each preset in its own view, as the real spec draws it (a fresh page there): pictures and the first frame
  for (let n = P0; n <= P1; n++) {
    const d = draws.find((x) => x.n === n);
    if (!d?.model) continue;
    const nn = String(n).padStart(2, '0');
    const warnings = [];
    const keep = console.warn;
    console.warn = (...a) => { warnings.push(a.map(String).join(' ').slice(0, 300)); keep(...a); };
    const t0 = performance.now();
    const { view, ready } = mount({ model: d.model, modelState: 'ready', view: 'body', yaw: 0 }, warnings);
    let ok = true;
    try { await ready; } catch { ok = false; }
    const firstFrameMs = Math.round(performance.now() - t0);
    if (ok) {
      view.debug.setCamera(tileCam);
      await sleep(100);
      await picture(view, `art-${nn}-${TAG}`);
      if (TILES) {
        const f = await scoreTile(view, d);
        fidelity.push(f);
        log(`preset ${nn} ${d.gender} colour ${f.colour.toFixed(2)} ssim ${f.ssim.toFixed(3)} iou ${f.iou.toFixed(3)}`);
      }
      hostOf(480, 640);
      view.resize(480, 640, 1);
      view.update({ model: d.model, modelState: 'ready', view: 'body', yaw: 0 });
      await sleep(300);
      await picture(view, `art-${nn}-${TAG}-body`);
    }
    const st = view.debug.stats();
    rows.push({ n, id: d.id, ok, firstFrameMs, textureBytes: textureBytes(), textures: st.textures, gpu: { bc: st.gpu.bc, forced: st.gpu.forced ?? null, renderer: st.gpu.renderer, software: st.gpu.software ?? false, softwareWhy: st.gpu.softwareWhy ?? null, timing: st.gpu.timing ?? null },
      parts: st.parts.map((p) => `${p.slot}:${p.meshes.length}`), reports: st.reports, memory: st.memory, programs: st.programs, warnings });
    view.dispose();
    console.warn = keep;
    await post(`/mark?label=${TAG}-preset-${nn}`, '');
    log(`preset ${n}: ${ok ? 'ok' : 'FAILED'} ${firstFrameMs} ms, ${(textureBytes() / 1048576).toFixed(1)} MB textures after dispose`);
  }
  await post(`/result/${TAG}-presets.json`, JSON.stringify(rows, null, 1));
  if (TILES && fidelity.length) {
    const mean = (k) => +(fidelity.reduce((a, r) => a + r[k], 0) / fidelity.length).toFixed(4);
    const all = fidelity.length === 25;
    const summary = {
      presets: fidelity.length, colour: { mean: mean('colour'), worst: Math.max(...fidelity.map((r) => r.colour)) },
      ssim: { mean: mean('ssim'), worst: Math.min(...fidelity.map((r) => r.ssim)) }, iou: { mean: mean('iou'), worst: Math.min(...fidelity.map((r) => r.iou)) },
      thresholds: FID.THRESHOLDS, over: all ? FID.overLimits(fidelity) : null,
    };
    await post(`/result/${TAG}-fidelity.json`, JSON.stringify({ summary, rows: fidelity }, null, 1));
    log(`fidelity: colour ${summary.colour.mean} / ${summary.colour.worst}, ssim ${summary.ssim.mean} / ${summary.ssim.worst}, iou worst ${summary.iou.worst}; ${all ? `over the limits: ${summary.over.length ? summary.over.join('; ') : 'none'}` : 'not all 25: limits not checked'}`);
  }
  // 2. one view through every preset, the editor's case (its pools keep what the next look shares)
  const cycle = [];
  const first = draws.find((x) => x.n === P0);
  const { view, ready } = mount({ model: first.model, modelState: 'ready', view: 'body', yaw: 0 }, []);
  await ready;
  for (let n = P0; n <= P1; n++) {
    const d = draws.find((x) => x.n === n);
    if (!d?.model) continue;
    const t0 = performance.now();
    const before = view.debug.stats().textures.builds;
    view.update({ model: d.model, modelState: 'ready', view: 'body', yaw: 0 });
    // settled: no new builds for 300 ms (the view swaps the whole look in at once)
    let last = -1, still = 0;
    while (still < 3 && performance.now() - t0 < 20000) { await sleep(100); const b = view.debug.stats().textures.builds; still = b === last ? still + 1 : 0; last = b; }
    const st = view.debug.stats();
    cycle.push({ n, settleMs: Math.round(performance.now() - t0 - 300), builds: st.textures.builds - before, textureBytes: textureBytes(), bufferBytes: bufferBytes(), memory: st.memory, pools: st.pools });
    await post(`/mark?label=${TAG}-cycle-${String(n).padStart(2, '0')}`, '');
  }
  view.dispose();
  await sleep(200);
  cycle.push({ n: 'disposed', textureBytes: textureBytes(), bufferBytes: bufferBytes() });
  await post(`/mark?label=${TAG}-cycle-disposed`, '');
  await post(`/result/${TAG}-cycle.json`, JSON.stringify(cycle, null, 1));
  log('cycle', cycle.map((c) => `${c.n}:${((c.textureBytes ?? 0) / 1048576).toFixed(0)}MB`).join(' '));
  // 3. the cost of one draw, at the tile's size and the body view's, for a male and a female preset
  const frames = [];
  for (const n of [P0, Math.min(P1, P0 + 1)]) {
    const d = draws.find((x) => x.n === n);
    if (!d?.model) continue;
    const m = mount({ model: d.model, modelState: 'ready', view: 'body', yaw: 0 }, []);
    await m.ready;
    await m.view.debug.drawn();
    // the body view first (the view's own camera), then the tile camera (kept until the next view change); with the
    // look's three lights, without its back light, then with it again (so a GPU that warms up shows)
    for (const lights of ['look', 'noBack', 'look']) {
      if (lights === 'noBack') m.view.debug.setLook({ back: { ...LOOK.back, intensity: 0 } });
      else m.view.debug.setLook({});
      for (const [label, w, h, cam] of [['body', 480, 640, null], ['tile', TILE[0], TILE[1], tileCam], ['tile2x', TILE[0] * 2, TILE[1] * 2, tileCam]]) {
        hostOf(w, h);
        m.view.resize(w, h, 1);
        if (cam) m.view.debug.setCamera(cam);
        await m.view.debug.drawn();
        await sleep(400);
        frames.push({ n, label, lights, directional: m.view.debug.scene.children.filter((o) => o.isDirectionalLight).length, size: [w, h], ...timeDraws(m.view, 60) });
      }
    }
    // idle: no draws of its own once settled; hidden: none at all (the performance floor)
    await sleep(300);
    const f0 = m.view.debug.stats().frames;
    await sleep(1500);
    const idle = m.view.debug.stats().frames - f0;
    m.view.active(false);
    m.view.update({ model: d.model, modelState: 'ready', view: 'face', yaw: 0.5 });
    const f1 = m.view.debug.stats().frames;
    await sleep(1000);
    const hidden = m.view.debug.stats().frames - f1;
    m.view.active(true);
    frames.push({ n, label: 'idle', idleDrawsIn1500ms: idle, hiddenDrawsIn1000ms: hidden });
    m.view.dispose();
  }
  await post(`/result/${TAG}-frames.json`, JSON.stringify(frames, null, 1));
  log('frames', frames.map((f) => (f.label === 'idle' ? `idle ${f.idleDrawsIn1500ms}/${f.hiddenDrawsIn1000ms}` : `${f.n}:${f.label}:${f.lights} ${f.mean}ms`)).join(' '));
  await post('/done', '{}');
}
main().catch(async (e) => { log('ERROR', e?.stack ?? e); await post('/done', JSON.stringify({ error: String(e?.stack ?? e) })); });

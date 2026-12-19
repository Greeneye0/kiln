// SPDX-License-Identifier: MIT
// The fidelity test's scores (tests/char3d-real.spec.ts, PC only): the character view's picture of a creator preset
// against the game's own picture of it (the preset tile, `looks/preset/<id>.webp` of the editor art, 256x368). Plain
// arrays in, numbers out: no DOM and no three.js, so the page and the unit test (unit/char3d-fidelity.test.ts) run the
// same code (the WebKitGTK harness, tests/char3d/webkit, too). Pictures are RGBA bytes, top row first, sRGB.
//
// Scores, over the character (the union of our silhouette and the tile's):
//   - colour: CIELAB delta E (1976) of 8x8 px cells' mean colours (linear-light means), averaged over the cells the
//     character covers at least half of. It reads colour and brightness at a few centimetres, not texture detail or a
//     pixel's shift. 0 is the same; about 2 is just visible side by side; the lighting's gap was ~10.
//   - ssim: the structural similarity of the luma (Gaussian window, sigma 1.5, the usual constants), averaged over the
//     character's pixels: shading, shapes and edges. 1 is the same.
//   - iou: the silhouettes' overlap (framing and pose), and the signed mean L*, a*, b* differences (ours - game: +L
//     lighter, +a redder, +b yellower), which say which way a look is off.

export const TILE = [256, 368];

const lin = new Float64Array(256);
for (let i = 0; i < 256; i++) { const c = i / 255; lin[i] = c <= 0.04045 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4); }
/** sRGB byte -> linear light, by table. */
export const toLinear = (b) => lin[b];

/** Linear sRGB (0..1) -> CIELAB (D65). */
export function linearToLab(r, g, b) {
  const x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / 0.95047;
  const y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
  const z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / 1.08883;
  const f = (t) => (t > 216 / 24389 ? Math.cbrt(t) : (24389 / 27 * t + 16) / 116);
  const fx = f(x), fy = f(y), fz = f(z);
  return [116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz)];
}

/** A drawing buffer read with readPixels (bottom row first) -> top row first. */
export function flipRows(px, w, h) {
  const out = new Uint8ClampedArray(w * h * 4), row = w * 4;
  for (let y = 0; y < h; y++) out.set(px.subarray ? px.subarray((h - 1 - y) * row, (h - y) * row) : px.slice((h - 1 - y) * row, (h - y) * row), y * row);
  return out;
}

/** An RGBA picture at k times the size -> the size, each pixel the mean of its k x k (the game's tiles are smooth: a
 *  render at twice the size, averaged down, stands in for its anti-aliasing). */
export function downsample(px, w, h, k = 2) {
  const W = Math.floor(w / k), H = Math.floor(h / k), out = new Uint8ClampedArray(W * H * 4), n = k * k;
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
    for (let c = 0; c < 4; c++) {
      let s = 0;
      for (let dy = 0; dy < k; dy++) for (let dx = 0; dx < k; dx++) s += px[((y * k + dy) * w + x * k + dx) * 4 + c];
      out[(y * W + x) * 4 + c] = Math.round(s / n);
    }
  }
  return out;
}

/** A mask at k times the size -> the size: a pixel is in when at least half of its k x k are. */
export function downsampleMask(m, w, h, k = 2) {
  const W = Math.floor(w / k), H = Math.floor(h / k), out = new Uint8Array(W * H), half = (k * k) / 2;
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
    let s = 0;
    for (let dy = 0; dy < k; dy++) for (let dx = 0; dx < k; dx++) s += m[(y * k + dy) * w + x * k + dx] ? 1 : 0;
    out[y * W + x] = s >= half ? 1 : 0;
  }
  return out;
}

/** 4-connected components of the pixels where `on(i)`: {label: Int32Array (-1 off), sizes, border: touches the edge,
 *  sums: [r, g, b] byte sums per component (of `px`, when given)}. */
function components(w, h, on, px = null) {
  const label = new Int32Array(w * h).fill(-1), sizes = [], border = [], sums = [];
  const stack = new Int32Array(w * h);
  for (let s0 = 0; s0 < w * h; s0++) {
    if (!on(s0) || label[s0] >= 0) continue;
    const k = sizes.length;
    let top = 0, n = 0, edge = false;
    const sum = [0, 0, 0];
    stack[top++] = s0; label[s0] = k;
    while (top) {
      const i = stack[--top], x = i % w, y = (i - x) / w;
      n++;
      if (px) { sum[0] += px[i * 4]; sum[1] += px[i * 4 + 1]; sum[2] += px[i * 4 + 2]; }
      if (x === 0 || y === 0 || x === w - 1 || y === h - 1) edge = true;
      if (x > 0 && label[i - 1] < 0 && on(i - 1)) { label[i - 1] = k; stack[top++] = i - 1; }
      if (x < w - 1 && label[i + 1] < 0 && on(i + 1)) { label[i + 1] = k; stack[top++] = i + 1; }
      if (y > 0 && label[i - w] < 0 && on(i - w)) { label[i - w] = k; stack[top++] = i - w; }
      if (y < h - 1 && label[i + w] < 0 && on(i + w)) { label[i + w] = k; stack[top++] = i + w; }
    }
    sizes.push(n); border.push(edge); sums.push(sum);
  }
  return { label, sizes, border, sums };
}

/**
 * The game tile's character, one byte per pixel. The creator's backdrop is a dark navy haze: blue well above red and
 * green, and red no more than green. Over the 25 tiles' edges the haze has b >= 1.25 max(r, g) + ~14 and r - g <= 3; the
 * rule leaves the 14 out as a margin, so a pixel is backdrop when b >= 1.25 max(r, g) and r - g < 4. The character is
 * everything else: warm skin, dark skin, the dark leather top and trousers (red over green), grey or black
 * hair (no blue cast). The old rule (r + g > 1.25 b + 30) lost dark skin and dark tops, so female tiles scored low while
 * their framing matched. Then small holes are filled (the top's purple highlights, the trousers' speckles; a hole as
 * warm as the character, r > 0.7 b, at any size) and specks of haze dropped (under 40 px).
 */
export function tileMask(px, w, h, { hole = 120, speck = 40 } = {}) {
  const raw = new Uint8Array(w * h);
  for (let i = 0; i < w * h; i++) {
    const r = px[i * 4], g = px[i * 4 + 1], b = px[i * 4 + 2];
    raw[i] = r - g >= 4 || b < 1.25 * Math.max(r, g) ? 1 : 0;
  }
  const holes = components(w, h, (i) => !raw[i], px);
  const filled = raw.slice();
  for (let i = 0; i < w * h; i++) {
    const k = holes.label[i];
    if (k < 0 || holes.border[k]) continue;
    const [sr, , sb] = holes.sums[k];
    if (holes.sizes[k] <= hole || sr > 0.7 * sb) filled[i] = 1;
  }
  const blobs = components(w, h, (i) => !!filled[i]);
  for (let i = 0; i < w * h; i++) if (filled[i] && blobs.sizes[blobs.label[i]] < speck) filled[i] = 0;
  return filled;
}

/** Luma (Rec. 709 weights on the sRGB bytes), 0..255. */
function luma(px, n) {
  const y = new Float64Array(n);
  for (let i = 0; i < n; i++) y[i] = 0.2126 * px[i * 4] + 0.7152 * px[i * 4 + 1] + 0.0722 * px[i * 4 + 2];
  return y;
}

/** A separable Gaussian blur (sigma 1.5, 11 taps, edges clamped). */
function blur(src, w, h) {
  const r = 5, k = [];
  let s = 0;
  for (let i = -r; i <= r; i++) { const v = Math.exp(-(i * i) / (2 * 1.5 * 1.5)); k.push(v); s += v; }
  for (let i = 0; i < k.length; i++) k[i] /= s;
  const tmp = new Float64Array(w * h), out = new Float64Array(w * h);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    let a = 0;
    for (let i = -r; i <= r; i++) a += k[i + r] * src[y * w + Math.min(w - 1, Math.max(0, x + i))];
    tmp[y * w + x] = a;
  }
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    let a = 0;
    for (let i = -r; i <= r; i++) a += k[i + r] * tmp[Math.min(h - 1, Math.max(0, y + i)) * w + x];
    out[y * w + x] = a;
  }
  return out;
}

/** The SSIM map of two pictures' luma (Wang et al. 2004: K1 0.01, K2 0.03, L 255). */
export function ssimMap(a, b, w, h) {
  const n = w * h, x = luma(a, n), y = luma(b, n);
  const xx = new Float64Array(n), yy = new Float64Array(n), xy = new Float64Array(n);
  for (let i = 0; i < n; i++) { xx[i] = x[i] * x[i]; yy[i] = y[i] * y[i]; xy[i] = x[i] * y[i]; }
  const mx = blur(x, w, h), my = blur(y, w, h), sxx = blur(xx, w, h), syy = blur(yy, w, h), sxy = blur(xy, w, h);
  const C1 = (0.01 * 255) ** 2, C2 = (0.03 * 255) ** 2, out = new Float64Array(n);
  for (let i = 0; i < n; i++) {
    const vx = sxx[i] - mx[i] * mx[i], vy = syy[i] - my[i] * my[i], cv = sxy[i] - mx[i] * my[i];
    out[i] = ((2 * mx[i] * my[i] + C1) * (2 * cv + C2)) / ((mx[i] * mx[i] + my[i] * my[i] + C1) * (vx + vy + C2));
  }
  return out;
}

/**
 * Our picture against the game's, both w x h RGBA (top row first), with their character masks. Returns {colour, ssim,
 * iou, dL, da, db, cells, pixels} (see the file's header).
 */
export function compare(ours, game, oursMask, gameMask, w, h, { cell = 8 } = {}) {
  const n = w * h, region = new Uint8Array(n);
  let inter = 0, union = 0;
  for (let i = 0; i < n; i++) {
    const a = oursMask[i] ? 1 : 0, b = gameMask[i] ? 1 : 0;
    region[i] = a | b; union += a | b; inter += a & b;
  }
  // colour, over cells
  let de = 0, cells = 0, dL = 0, da = 0, db = 0;
  for (let cy = 0; cy + cell <= h; cy += cell) for (let cx = 0; cx + cell <= w; cx += cell) {
    const A = [0, 0, 0], B = [0, 0, 0];
    let m = 0;
    for (let y = cy; y < cy + cell; y++) for (let x = cx; x < cx + cell; x++) {
      const i = y * w + x;
      if (!region[i]) continue;
      for (let c = 0; c < 3; c++) { A[c] += lin[ours[i * 4 + c]]; B[c] += lin[game[i * 4 + c]]; }
      m++;
    }
    if (m * 2 < cell * cell) continue;
    const la = linearToLab(A[0] / m, A[1] / m, A[2] / m), lb = linearToLab(B[0] / m, B[1] / m, B[2] / m);
    de += Math.hypot(la[0] - lb[0], la[1] - lb[1], la[2] - lb[2]);
    dL += la[0] - lb[0]; da += la[1] - lb[1]; db += la[2] - lb[2];
    cells++;
  }
  // structure, over pixels
  const map = ssimMap(ours, game, w, h);
  let ss = 0;
  for (let i = 0; i < n; i++) if (region[i]) ss += map[i];
  const r = (v) => Math.round(v * 1e4) / 1e4;
  return {
    colour: r(cells ? de / cells : 0), ssim: r(union ? ss / union : 0), iou: r(union ? inter / union : 0),
    dL: r(cells ? dL / cells : 0), da: r(cells ? da / cells : 0), db: r(cells ? db / cells : 0), cells, pixels: union,
  };
}

/** A tile that is a row short (the game has one at 256x367) -> w x h, its last row repeated. */
export function padTo(px, w, h, W, H) {
  if (w === W && h === H) return px;
  const out = new Uint8ClampedArray(W * H * 4);
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
    const sy = Math.min(h - 1, y), sx = Math.min(w - 1, x);
    for (let c = 0; c < 4; c++) out[(y * W + x) * 4 + c] = px[(sy * w + sx) * 4 + c];
  }
  return out;
}

/** Our silhouette from a picture drawn over a green clear with the backdrop and floor hidden: every pixel that is not the
 *  clear (anti-aliased edges count when they are no longer pure green). */
export function silhouette(green, w, h) {
  const m = new Uint8Array(w * h);
  for (let i = 0; i < w * h; i++) m[i] = green[i * 4] > 40 || green[i * 4 + 2] > 40 || green[i * 4 + 1] < 200 ? 1 : 0;
  return m;
}

/**
 * The view's character as drawn, from its debug handle (CharacterView.js `debug`; the one function here that takes the
 * view): the picture, then the silhouette (the same frame drawn again over a green clear, the backdrop and floor hidden),
 * both w x h, top row first. The view's own clear (black) is put back.
 */
export function readCharacter(debug, w, h) {
  const lit = flipRows(Uint8Array.from(debug.readPixels(0, 0, w, h)), w, h);
  const hide = ['backdrop', 'floor'].map((n) => debug.scene.getObjectByName(n)).filter((o) => o && o.visible);
  for (const o of hide) o.visible = false;
  debug.renderer.setClearColor(0x00ff00, 1);
  const green = flipRows(Uint8Array.from(debug.readPixels(0, 0, w, h)), w, h);
  debug.renderer.setClearColor(0x000000, 1);
  for (const o of hide) o.visible = true;
  return { lit, mask: silhouette(green, w, h) };
}

/**
 * One drawing's score: our picture and silhouette (w x h, k times the tile) averaged down by k (the stand-in for the
 * game's anti-aliasing) against the game's tile (tw x th RGBA, padded to w/k x h/k). Returns {score (compare's), ours,
 * oursMask, game, gameMask} at the tile's size.
 */
export function scoreDrawing({ lit, mask, w, h, k = 2, tile, tw, th }) {
  const W = Math.floor(w / k), H = Math.floor(h / k);
  const ours = downsample(lit, w, h, k), oursMask = downsampleMask(mask, w, h, k);
  const game = padTo(tile, tw, th, W, H);
  const gameMask = tileMask(game, W, H);
  return { score: compare(ours, game, oursMask, gameMask, W, H), ours, oursMask, game, gameMask };
}

/**
 * Every score of a full run that is past its limit, as plain lines naming the preset and the score: rows {n, gender?,
 * colour, ssim, iou}. Empty when the run passes. The means name their worst preset too.
 */
export function overLimits(rows, t = THRESHOLDS) {
  const out = [];
  const who = (r) => `preset ${String(r.n).padStart(2, '0')}${r.gender ? ` (${r.gender})` : ''}`;
  for (const r of rows) {
    if (r.colour > t.colourWorst) out.push(`${who(r)}: colour ${r.colour.toFixed(2)} is over the limit ${t.colourWorst}`);
    if (r.ssim < t.ssimWorst) out.push(`${who(r)}: SSIM ${r.ssim.toFixed(3)} is under the limit ${t.ssimWorst}`);
    if (r.iou < t.iouWorst) out.push(`${who(r)}: outline IoU ${r.iou.toFixed(3)} is under the limit ${t.iouWorst}`);
  }
  if (!rows.length) return out;
  const mean = (k) => rows.reduce((s, r) => s + r[k], 0) / rows.length;
  const worst = (k, sign) => rows.reduce((a, r) => (sign * r[k] > sign * a[k] ? r : a));
  const c = mean('colour'), s = mean('ssim');
  if (c > t.colourMean) { const w = worst('colour', 1); out.push(`colour mean over ${rows.length} presets ${c.toFixed(3)} is over the limit ${t.colourMean} (worst ${who(w)}: ${w.colour.toFixed(2)})`); }
  if (s < t.ssimMean) { const w = worst('ssim', -1); out.push(`SSIM mean over ${rows.length} presets ${s.toFixed(4)} is under the limit ${t.ssimMean} (worst ${who(w)}: ${w.ssim.toFixed(3)})`); }
  return out;
}

/** The fidelity test's thresholds: tests/char3d-real.spec.ts asserts them on a full run of stage.js's LOOK. Measured with
 *  lane 6's look (12-19, SwiftShader on the PC): colour 15.28 mean, 18.67 worst; SSIM 0.418 mean, 0.316 worst; IoU 0.80
 *  worst. The margins absorb renderer noise, not a worse look (before lane 6's lights: colour 16.94 / 20.47, SSIM
 *  0.404 / 0.304, which fail them). Checked (review, 12-19): SwiftShader gives the same scores run after run; WebKitGTK
 *  on the PC's NVIDIA and AMD GPUs and on llvmpipe, KTX2 and WebP each, scores colour 15.280-15.302 / 18.68-18.75, SSIM
 *  0.418-0.430 / 0.3156-0.3224, IoU worst 0.7998-0.8000: every one passes, and none is worse than SwiftShader by more
 *  than 0.022 / 0.08 colour, 0.0005 SSIM or 0.0002 IoU, well inside the margins (0.32 / 0.53, 0.008 / 0.006, 0.01). */
export const THRESHOLDS = { colourMean: 15.6, colourWorst: 19.2, ssimMean: 0.41, ssimWorst: 0.31, iouWorst: 0.79 };

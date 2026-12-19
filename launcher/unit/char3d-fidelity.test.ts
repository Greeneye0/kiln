// The fidelity test's scores (tests/char3d/fidelity.js) on synthetic pictures: the tile mask against the creator's
// backdrop, the colour and SSIM scores, and the small picture helpers. The real 25-preset run is PC only
// (tests/char3d-real.spec.ts); these run anywhere.
import { expect, test } from "bun:test";
// @ts-ignore: browser module
import * as F from "../tests/char3d/fidelity.js";

type RGB = [number, number, number];

/** A w x h RGBA picture filled by `at(x, y)`. */
function picture(w: number, h: number, at: (x: number, y: number) => RGB): Uint8ClampedArray {
  const px = new Uint8ClampedArray(w * h * 4);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    const [r, g, b] = at(x, y);
    px.set([r, g, b, 255], (y * w + x) * 4);
  }
  return px;
}

const NAVY: RGB = [14, 16, 42];  // the creator's backdrop: blue well above red and green
const inBox = (x: number, y: number, x0: number, y0: number, x1: number, y1: number) => x >= x0 && x < x1 && y >= y0 && y < y1;
const count = (m: ArrayLike<number>) => Array.from(m).reduce((s, v) => s + (v ? 1 : 0), 0);

test("tile mask: warm, dark and grey characters are in; the navy backdrop is out", () => {
  const w = 64, h = 64;
  // dark skin (r over g), a dark top (red over green, low), grey hair (no blue cast) and warm skin, on the backdrop
  const px = picture(w, h, (x, y) => {
    if (inBox(x, y, 8, 8, 24, 24)) return [40, 18, 12];
    if (inBox(x, y, 24, 8, 40, 24)) return [30, 24, 26];
    if (inBox(x, y, 40, 8, 56, 24)) return [90, 90, 92];
    if (inBox(x, y, 8, 32, 56, 56)) return [200, 140, 110];
    return NAVY;
  });
  const m = F.tileMask(px, w, h);
  expect(m[12 * w + 12]).toBe(1);
  expect(m[12 * w + 30]).toBe(1);
  expect(m[12 * w + 44]).toBe(1);
  expect(m[40 * w + 30]).toBe(1);
  expect(m[2 * w + 2]).toBe(0);
  expect(m[60 * w + 60]).toBe(0);
  expect(count(m)).toBe(3 * 16 * 16 + 48 * 24);
});

test("tile mask: small holes fill, warm holes fill at any size, haze specks drop", () => {
  const w = 80, h = 80;
  const px = picture(w, h, (x, y) => {
    if (inBox(x, y, 20, 20, 25, 25)) return NAVY;            // a 25 px hole in the character: filled
    if (inBox(x, y, 40, 15, 70, 40)) return [60, 58, 80];     // a 750 px purple highlight, out by colour (r - g < 4,
                                                              // b >= 1.25 max(r, g)) but warm (r > 0.7 b): filled
    if (inBox(x, y, 10, 10, 75, 75)) return [150, 100, 80];
    if (inBox(x, y, 1, 1, 5, 5)) return [120, 90, 70];        // a 16 px warm speck in the haze: dropped
    return NAVY;
  });
  const m = F.tileMask(px, w, h);
  expect(m[22 * w + 22]).toBe(1);
  expect(m[20 * w + 50]).toBe(1);
  expect(m[2 * w + 2]).toBe(0);
  expect(count(m)).toBe(65 * 65);
  // a cold, big hole (more than the hole size, r <= 0.7 b) stays a hole: the gap between an arm and the body
  const px3 = picture(w, h, (x, y) => (inBox(x, y, 30, 30, 50, 50) ? NAVY : inBox(x, y, 10, 10, 75, 75) ? [150, 100, 80] : NAVY));
  const m3 = F.tileMask(px3, w, h);
  expect(m3[40 * w + 40]).toBe(0);
  expect(count(m3)).toBe(65 * 65 - 20 * 20);
});

test("compare: the same picture scores colour 0, ssim 1, iou 1", () => {
  const w = 48, h = 64;
  const px = picture(w, h, (x, y) => (inBox(x, y, 8, 8, 40, 56) ? [((x * 7) % 200) + 30, (y * 3) % 180 + 20, 90] : NAVY));
  const m = new Uint8Array(w * h);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) m[y * w + x] = inBox(x, y, 8, 8, 40, 56) ? 1 : 0;
  const s = F.compare(px, px, m, m, w, h);
  expect(s.colour).toBe(0);
  expect(s.ssim).toBe(1);
  expect(s.iou).toBe(1);
  expect(s.dL).toBe(0);
  expect(s.pixels).toBe(32 * 48);
  expect(s.cells).toBe(4 * 6);
});

test("compare: colour is the CIELAB delta E of the cells' linear means, signed L* a* b* say which way", () => {
  const w = 16, h = 16;
  const grey = picture(w, h, () => [128, 128, 128]);
  const light = picture(w, h, () => [160, 128, 128]);  // redder and lighter
  const all = new Uint8Array(w * h).fill(1);
  const s = F.compare(light, grey, all, all, w, h);
  const a = F.linearToLab(F.toLinear(160), F.toLinear(128), F.toLinear(128));
  const b = F.linearToLab(F.toLinear(128), F.toLinear(128), F.toLinear(128));
  const want = Math.hypot(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
  expect(Math.abs(s.colour - want)).toBeLessThan(1e-3);
  expect(s.dL).toBeGreaterThan(0);
  expect(s.da).toBeGreaterThan(0);
  expect(s.cells).toBe(4);
  // CIELAB of white and of mid grey
  const white = F.linearToLab(1, 1, 1);
  expect(Math.abs(white[0] - 100)).toBeLessThan(1e-3);
  expect(Math.abs(white[1])).toBeLessThan(1e-2);
  expect(Math.abs(white[2])).toBeLessThan(1e-2);
  expect(Math.abs(F.linearToLab(0.18, 0.18, 0.18)[0] - 49.5)).toBeLessThan(0.1);
});

test("compare: ssim drops with structure, a cell under half covered is not scored, iou counts overlap", () => {
  const w = 32, h = 32;
  const stripes = picture(w, h, (x) => (x % 4 < 2 ? [200, 200, 200] : [40, 40, 40]));
  const flat = picture(w, h, () => [120, 120, 120]);
  const all = new Uint8Array(w * h).fill(1);
  const s = F.compare(flat, stripes, all, all, w, h);
  expect(s.ssim).toBeLessThan(0.1);
  // our mask is the left half, the game's the left three quarters: iou 2/3; the cells over x 16..23 are scored once
  const ours = new Uint8Array(w * h), game = new Uint8Array(w * h);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) { ours[y * w + x] = x < 16 ? 1 : 0; game[y * w + x] = x < 24 ? 1 : 0; }
  const t = F.compare(stripes, stripes, ours, game, w, h);
  expect(Math.abs(t.iou - 2 / 3)).toBeLessThan(1e-4);
  expect(t.cells).toBe(3 * 4);
  expect(t.pixels).toBe(24 * 32);
  // a 3 px strip: every cell under half covered, so none is scored
  const strip = new Uint8Array(w * h);
  for (let y = 0; y < h; y++) for (let x = 0; x < 3; x++) strip[y * w + x] = 1;
  expect(F.compare(stripes, stripes, strip, strip, w, h).cells).toBe(0);
});

test("ssimMap of a picture with itself is 1 everywhere", () => {
  const w = 20, h = 20;
  const px = picture(w, h, (x, y) => [(x * 13) % 256, (y * 29) % 256, ((x + y) * 7) % 256]);
  const map = F.ssimMap(px, px, w, h);
  for (const v of map) expect(Math.abs(v - 1)).toBeLessThan(1e-9);
});

test("picture helpers: flipRows, downsample, downsampleMask, padTo", () => {
  const w = 4, h = 2;
  const px = picture(w, h, (x, y) => [x * 10, y * 100, 0]);
  const f = F.flipRows(px, w, h);
  expect(f[1]).toBe(100);       // the first pixel now comes from the bottom row
  expect(f[(1 * w) * 4 + 1]).toBe(0);
  const d = F.downsample(px, w, h, 2);
  expect(d.length).toBe(2 * 1 * 4);
  expect(d[0]).toBe(5);          // mean of x 0 and 10
  expect(d[1]).toBe(50);         // mean of y 0 and 100
  expect(d[4]).toBe(25);         // mean of x 20 and 30
  const m = new Uint8Array([1, 0, 0, 0, 1, 0, 0, 0]);   // 4 x 2: left block 2 of 4 on, right block none
  expect(Array.from(F.downsampleMask(m, 4, 2, 2))).toEqual([1, 0]);
  const tile = picture(2, 2, (x, y) => [x * 50, y * 50 + 1, 7]);
  const p = F.padTo(tile, 2, 2, 2, 3);
  expect(p.length).toBe(2 * 3 * 4);
  expect(p[(2 * 2 + 1) * 4 + 1]).toBe(51);   // the new last row repeats row 1
  expect(F.padTo(tile, 2, 2, 2, 2)).toBe(tile);
});

// ---- known answers: published values, not this file's own maths ----

test("CIELAB: the sRGB primaries and mid grey give their published D65 values", () => {
  // Bruce Lindbloom's sRGB -> Lab (D65, 2 degrees): red, green, blue; mid grey 128 is L* 53.585
  const near = (got: number[], want: number[], tol: number) => got.forEach((v, i) => expect(Math.abs(v - want[i])).toBeLessThan(tol));
  const lab = (r: number, g: number, b: number) => F.linearToLab(F.toLinear(r), F.toLinear(g), F.toLinear(b));
  near(lab(255, 0, 0), [53.2408, 80.0925, 67.2032], 2e-3);
  near(lab(0, 255, 0), [87.7347, -86.1827, 83.1793], 2e-3);
  near(lab(0, 0, 255), [32.2970, 79.1875, -107.8602], 2e-3);
  near(lab(128, 128, 128), [53.585, 0, 0], 2e-3);
  expect(Math.abs(F.toLinear(128) - 0.2158605)).toBeLessThan(1e-6);  // the sRGB curve at 128
});

test("compare: flat red against flat blue scores their published delta E, 176.314, with the signed L* a* b*", () => {
  const w = 16, h = 16, all = new Uint8Array(w * h).fill(1);
  const s = F.compare(picture(w, h, () => [255, 0, 0]), picture(w, h, () => [0, 0, 255]), all, all, w, h);
  // hypot(53.2408 - 32.2970, 80.0925 - 79.1875, 67.2032 + 107.8602)
  expect(Math.abs(s.colour - 176.314)).toBeLessThan(2e-3);
  expect(Math.abs(s.dL - 20.9438)).toBeLessThan(2e-3);
  expect(Math.abs(s.da - 0.905)).toBeLessThan(2e-3);
  expect(Math.abs(s.db - 175.0634)).toBeLessThan(2e-3);
  expect(s.cells).toBe(4);
});

test("ssim: two flat greys score the luminance term alone, (2xy + C1) / (x^2 + y^2 + C1), C1 = (0.01 * 255)^2", () => {
  const w = 24, h = 24, all = new Uint8Array(w * h).fill(1);
  const flat = (v: number) => picture(w, h, () => [v, v, v]);  // luma of a grey is the grey (Rec. 709 weights sum to 1)
  expect(F.compare(flat(100), flat(150), all, all, w, h).ssim).toBe(0.9231);   // 30006.5025 / 32506.5025
  expect(F.compare(flat(60), flat(200), all, all, w, h).ssim).toBe(0.5505);    // 24006.5025 / 43606.5025
});

test("tile mask: the backdrop rule's edges (b >= 1.25 max(r, g) and r - g < 4 is backdrop)", () => {
  const w = 40, h = 40;
  const at = (rgb: RGB) => F.tileMask(picture(w, h, (x, y) => (inBox(x, y, 0, 0, 40, 20) ? rgb : NAVY)), w, h)[10 * w + 20];
  expect(at([40, 40, 50])).toBe(0);   // b = 1.25 max(r, g) exactly, r = g: backdrop
  expect(at([40, 40, 49])).toBe(1);   // just under: the character (grey hair)
  expect(at([43, 40, 60])).toBe(0);   // r - g = 3: still backdrop
  expect(at([44, 40, 60])).toBe(1);   // r - g = 4: the character (dark skin, a dark top)
});

test("silhouette and scoreDrawing: a drawing at twice the tile, averaged down, against the same character on a tile a row short", () => {
  const CH: RGB = [150, 100, 80];
  // ours: 32 x 48 (2x), the character x 8..24, y 8..40; the silhouette pass has it over pure green
  const lit = picture(32, 48, (x, y) => (inBox(x, y, 8, 8, 24, 40) ? CH : NAVY));
  const green = picture(32, 48, (x, y) => (inBox(x, y, 8, 8, 24, 40) ? CH : [0, 255, 0]));
  const mask = F.silhouette(green, 32, 48);
  expect(count(mask)).toBe(16 * 32);
  expect(F.silhouette(picture(1, 1, () => [30, 230, 20]), 1, 1)[0]).toBe(0);   // near the clear: not ours
  expect(F.silhouette(picture(1, 1, () => [90, 200, 30]), 1, 1)[0]).toBe(1);   // an anti-aliased edge: ours
  // the game: 16 x 23 (one row short), the same character x 4..12, y 4..20
  const tile = picture(16, 23, (x, y) => (inBox(x, y, 4, 4, 12, 20) ? CH : NAVY));
  const r = F.scoreDrawing({ lit, mask, w: 32, h: 48, k: 2, tile, tw: 16, th: 23 });
  expect(r.game.length).toBe(16 * 24 * 4);
  expect(r.score).toMatchObject({ colour: 0, ssim: 1, iou: 1, pixels: 8 * 16, cells: 2 });
  // the game's character one tile pixel lower: 8 x 15 of 8 x 17 shared
  const low = picture(16, 23, (x, y) => (inBox(x, y, 4, 5, 12, 21) ? CH : NAVY));
  expect(F.scoreDrawing({ lit, mask, w: 32, h: 48, k: 2, tile: low, tw: 16, th: 23 }).score.iou).toBe(Math.round((15 / 17) * 1e4) / 1e4);
});

test("overLimits: every preset and mean past a limit, named with its score; none when the run passes", () => {
  const T = { colourMean: 15, colourWorst: 18, ssimMean: 0.4, ssimWorst: 0.3, iouWorst: 0.8 };
  const ok = [{ n: 1, gender: "male", colour: 14, ssim: 0.45, iou: 0.9 }, { n: 2, gender: "female", colour: 15.5, ssim: 0.39, iou: 0.85 }];
  expect(F.overLimits(ok, T)).toEqual([]);
  const bad = [{ n: 1, gender: "male", colour: 14, ssim: 0.45, iou: 0.9 }, { n: 25, gender: "female", colour: 18.5, ssim: 0.29, iou: 0.79 }];
  expect(F.overLimits(bad, T)).toEqual([
    "preset 25 (female): colour 18.50 is over the limit 18",
    "preset 25 (female): SSIM 0.290 is under the limit 0.3",
    "preset 25 (female): outline IoU 0.790 is under the limit 0.8",
    "colour mean over 2 presets 16.250 is over the limit 15 (worst preset 25 (female): 18.50)",
    "SSIM mean over 2 presets 0.3700 is under the limit 0.4 (worst preset 25 (female): 0.290)",
  ]);
  expect(F.overLimits([], T)).toEqual([]);
  // the shipped limits are the default
  expect(F.overLimits([{ n: 3, colour: F.THRESHOLDS.colourWorst + 0.01, ssim: 1, iou: 1 }])[0]).toBe(`preset 03: colour ${(F.THRESHOLDS.colourWorst + 0.01).toFixed(2)} is over the limit ${F.THRESHOLDS.colourWorst}`);
});

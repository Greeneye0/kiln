// The character view's maths (src/editor/kiln/char3d/maths.js) against the game shader's formulas (study REPORT.md 3.6)
// written out here independently, the creator cameras, and the still pose's skinning.
import { expect, test } from "bun:test";
// @ts-ignore: browser module
import * as M from "../src/editor/kiln/char3d/maths.js";

const close = (a: number[], b: number[], eps = 1e-6) => {
  expect(a.length).toBe(b.length);
  a.forEach((v, i) => expect(Math.abs(v - b[i])).toBeLessThan(eps));
};

test("tint: albedo *= saturate(1 - sum m) + sum(colour * m), per enabled bit", () => {
  const albedo = [0.9, 0.85, 0.8];
  const colours = [[0.95, 0.6, 0.42], [0.2, 0.1, 0.05], [0.1, 0.35, 0.8]];
  // no bits, or masks of 0: the albedo stays
  close(M.tintAlbedo(albedo, [1, 1, 1], colours, 0), albedo);
  close(M.tintAlbedo(albedo, [0, 0, 0], colours, 7), albedo);
  // a full skin mask: albedo x skin colour
  close(M.tintAlbedo(albedo, [1, 0, 0], colours, 1), albedo.map((a, i) => a * colours[0][i]));
  // a half mask blends halfway towards albedo x colour
  close(M.tintAlbedo(albedo, [0.5, 0, 0], colours, 1), albedo.map((a, i) => a * (0.5 + 0.5 * colours[0][i])));
  // two layers: skin 0.4 and eyebrows 0.3 (bits 1 + 2); the iris mask is ignored without bit 4
  const want = albedo.map((a, i) => a * (Math.min(1, Math.max(0, 1 - 0.7)) + 0.4 * colours[0][i] + 0.3 * colours[1][i]));
  close(M.tintAlbedo(albedo, [0.4, 0.3, 0.9], colours, 3), want);
  // masks over 1 in sum: saturate keeps the factor at 0 (the colours alone)
  close(M.tintAlbedo(albedo, [0.8, 0.8, 0], colours, 3), albedo.map((a, i) => a * (0.8 * colours[0][i] + 0.8 * colours[1][i])));
  // the iris only (bit 4)
  close(M.tintAlbedo(albedo, [1, 1, 0.6], colours, 4), albedo.map((a, i) => a * (0.4 + 0.6 * colours[2][i])));
});

test("the creator colours go into the instance as RGBA8 bytes (linear packing by default)", () => {
  close(M.tintBytes([0.9577, 0.6095, 0.4211]), [244, 155, 107].map((b) => b / 255));
  close(M.tintBytes(null), [1, 1, 1]);
  close(M.tintBytes([2, -1, 0.5]), [1, 0, 128 / 255]);
  // the other readings the fidelity test can try
  close(M.tintBytes([0.5, 0.5, 0.5], "srgb"), Array(3).fill(Math.round(M.linearToSrgb(0.5) * 255) / 255));
  close(M.tintBytes([0.5, 0.5, 0.5], "decode"), Array(3).fill(Math.round(M.srgbToLinear(0.5) * 255) / 255));
});

test("vertex colour swizzle: 0 rgb, 1..4 one channel, else none", () => {
  const c = [0.1, 0.2, 0.3, 0.4];
  close(M.vertexColourFactor(c, 0), [0.1, 0.2, 0.3]);
  close(M.vertexColourFactor(c, 1), [0.1, 0.1, 0.1]);
  close(M.vertexColourFactor(c, 4), [0.4, 0.4, 0.4]);
  close(M.vertexColourFactor(c, 255), [1, 1, 1]);
  close(M.vertexColourFactor(c, 5), [1, 1, 1]);
});

test("gradient: the albedo's red is the coordinate into the 256x1 gradient, sampled linearly with clamped edges", () => {
  const rows = Array.from({ length: 256 }, (_, i) => [i / 255, 1 - i / 255, 0.5]);
  close(M.sampleGradient(rows, 0), rows[0]);
  close(M.sampleGradient(rows, 1), rows[255]);
  close(M.sampleGradient(rows, 0.5), [0.5, 0.5, 0.5], 1e-3);
  close(M.sampleGradient(rows, (10 + 0.5) / 256), rows[10]);  // a texel centre is that texel
  close(M.sampleGradient(rows, (10 + 1) / 256), rows[10].map((v, k) => (v + rows[11][k]) / 2));  // between two centres
  expect(M.gradientCoord([1.4, 0, 0])).toBe(1);
  expect(M.gradientCoord([-0.2, 0, 0])).toBe(0);
  // the hair path: grey albedo x vertex colour (swizzle 0) -> coordinate -> gradient
  const out = M.shadeAlbedo({ albedo: [0.4, 0.4, 0.4], vertexColour: [0.5, 0.5, 0.5, 1], swizzle: 0, gradient: rows });
  close(out, M.sampleGradient(rows, 0.2));
});

test("alpha: discard below 0.5; hashed alpha keeps 2a of the samples between 0.05 and 0.5", () => {
  expect(M.alphaTestKeeps(0.5)).toBe(true);
  expect(M.alphaTestKeeps(0.49)).toBe(false);
  expect(M.alphaTestKeeps(0.9, 0.5)).toBe(false);  // alpha x (1 - transparency)
  expect(M.hashedCoverage(0.04)).toBe(0);
  expect(M.hashedCoverage(0.5)).toBe(1);
  expect(M.hashedCoverage(0.9)).toBe(1);
  expect(M.hashedCoverage(0.25)).toBeCloseTo(0.5, 9);
  // the coverage is the share of hash values the game's test keeps (threshold 0.5 * clamp(h, 0.1, 1))
  for (const a of [0.03, 0.05, 0.1, 0.2, 0.33, 0.45, 0.6]) {
    const n = 100000;
    let kept = 0;
    for (let i = 0; i < n; i++) if (M.hashedKeeps(a, (i + 0.5) / n)) kept++;
    expect(Math.abs(kept / n - M.hashedCoverage(a))).toBeLessThan(1e-3);
  }
});

test("reflectance -> specularIntensity (F0 = 0.16 r^2; three's F0 at ior 1.5 is 0.04 x intensity)", () => {
  expect(M.reflectanceToSpecularIntensity(0.5)).toBeCloseTo(1, 9);
  expect(M.reflectanceToSpecularIntensity(0.497)).toBeCloseTo(4 * 0.497 * 0.497, 9);
  expect(M.reflectanceToSpecularIntensity(0)).toBe(0);
});

test("creator cameras: the yaw sign -1, x mirrored, the panel centred, zoom and height", () => {
  // the spike's camera for presetView-like numbers: yaw 148, pitch 2, distance 2.2, lookAt y 1.47
  const v = { lookAt: { x: -1.1, y: 1.47, z: 0.3 }, distance: 2.2, pitch: 2, yaw: 148, fov: 30 };
  const c = M.creatorCamera(v, { centre: false });
  const yaw = (-148 * Math.PI) / 180, pitch = (2 * Math.PI) / 180;
  const fwd = [Math.sin(yaw) * Math.cos(pitch), -Math.sin(pitch), Math.cos(yaw) * Math.cos(pitch)];
  const game = [-1.1 - fwd[0] * 2.2, 1.47 - fwd[1] * 2.2, 0.3 - fwd[2] * 2.2];
  close(c.position, [-game[0], game[1], game[2]]);
  close(c.target, [1.1, 1.47, 0.3]);
  expect(c.fov).toBeCloseTo(30, 9);
  // the camera is in front of the character (+z) and above its lookAt (pitch 2)
  expect(c.position[2]).toBeGreaterThan(0);
  expect(c.position[1]).toBeGreaterThan(1.47);
  // centred: lookAt x and z dropped
  close(M.creatorCamera(v).target, [0, 1.47, 0]);
  // zoom scales the distance
  const d = (p: number[], t: number[]) => Math.hypot(p[0] - t[0], p[1] - t[1], p[2] - t[2]);
  const z = M.creatorCamera(v, { zoom: 0.5 });
  expect(d(z.position, z.target)).toBeCloseTo(1.1, 9);
  // a taller body: the body view steps back and looks higher; a head view follows the head
  const tall = M.creatorCamera(v, { height: 1.2 });
  expect(d(tall.position, tall.target)).toBeCloseTo(2.2 * 1.2, 9);
  const head = { lookAt: { x: 0, y: 1.6, z: 0 }, distance: 3.8, pitch: -8.1, yaw: 159.5, fov: 12 };
  expect(M.creatorCamera(head, { height: 1.2 }).target[1]).toBeCloseTo(1.92, 9);
  expect(M.creatorCamera(head, { height: 0.9 }).target[1]).toBeCloseTo(1.44, 9);
  // the tile camera: fov narrowed by TILE_ZOOM (tan of the half angle), the camera moved by TILE_LIFT (same direction)
  const tile = M.tileCamera(v);
  expect(Math.tan((tile.fov * Math.PI) / 360)).toBeCloseTo(Math.tan((30 * Math.PI) / 360) / M.TILE_ZOOM, 9);
  const plain = M.creatorCamera(v);
  close(tile.position, plain.position.map((x: number, i: number) => x + (i === 1 ? M.TILE_LIFT : 0)));
  close(tile.target, plain.target.map((x: number, i: number) => x + (i === 1 ? M.TILE_LIFT : 0)));
});

test("zoom limits and the camera glide", () => {
  expect(M.clampZoom(0.1)).toBe(M.ZOOM_MIN);
  expect(M.clampZoom(9)).toBe(M.ZOOM_MAX);
  expect(M.clampZoom(Number.NaN)).toBe(1);
  const a = { position: [0, 0, 0], target: [0, 1, 0], fov: 30 }, b = { position: [2, 2, 2], target: [0, 2, 0], fov: 12 };
  close(M.mixCamera(a, b, 0).position, a.position);
  close(M.mixCamera(a, b, 1).position, b.position);
  expect(M.mixCamera(a, b, 0.5).fov).toBeCloseTo(21, 9);
});

test("matrices: compose, invert, mirror (S M S) and the Matrix43 layout", () => {
  const q = [0, Math.sin(0.3), 0, Math.cos(0.3)];
  const m = M.compose([1, 2, 3], q, [2, 2, 2]);
  close(M.mul(m, M.invertAffine(m)), M.identity());
  // mirroring twice is the identity; a mirrored translation has its x negated
  close(M.mirrorMatrix(M.mirrorMatrix(m)), m);
  close(M.mirrorMatrix(M.compose([1, 2, 3])).slice(12, 15), [-1, 2, 3]);
  // Matrix43: columns x, y, z, then the translation
  close(M.matrix43([1, 0, 0, 0, 1, 0, 0, 0, 1, 4, 5, 6]), M.compose([4, 5, 6]));
});

test("the still pose's skin matrices: local, global and skin forms agree, and the arm hangs down", () => {
  const parents = [-1, 0, 1, 1];
  const at = [[0, 0, 0], [0, 1, 0], [0, 1.5, 0], [0.3, 1.35, 0]];
  const inverseBind = at.map((p) => M.invertAffine(M.compose(p)));
  const rz = [0, 0, Math.sin(-Math.PI / 4), Math.cos(-Math.PI / 4)];  // -90 degrees about z
  const local = at.map((p, i) => {
    const par = parents[i] < 0 ? [0, 0, 0] : at[parents[i]];
    return { t: p.map((v, k) => v - par[k]), r: i === 3 ? rz : [0, 0, 0, 1], s: [1, 1, 1] };
  });
  const skin = M.skinMatrices({ parents, inverseBind }, { local });
  // the spine, head and root keep the bind pose
  for (const i of [0, 1, 2]) close(skin[i], M.identity());
  // the arm turns about the shoulder: (0.9, 1.35, 0) at the hand goes to (0.3, 0.75, 0)
  close(M.skinPoint([0.9, 1.35, 0], [3, 0, 0, 0], [1, 0, 0, 0], skin), [0.3, 0.75, 0]);
  close(M.skinPoint([0.3, 1.35, 0], [3, 0, 0, 0], [1, 0, 0, 0], skin), [0.3, 1.35, 0]);
  // a vertex half on the arm, half on the spine lands halfway
  close(M.skinPoint([0.9, 1.35, 0], [3, 1, 0, 0], [0.5, 0.5, 0, 0], skin), [0.6, 1.05, 0]);
  // the same pose given as globals, or as skin matrices
  let g: number[][] = [];
  local.forEach((j, i) => { const l = M.compose(j.t, j.r, j.s); g[i] = parents[i] < 0 ? l : M.mul(g[parents[i]], l); });
  M.skinMatrices({ parents, inverseBind }, { global: g }).forEach((m: number[], i: number) => close(m, skin[i]));
  M.skinMatrices({ parents, inverseBind }, { skin }).forEach((m: number[], i: number) => close(m, skin[i]));
  // no pose: the bind pose
  M.skinMatrices({ parents, inverseBind }, null).forEach((m: number[]) => close(m, M.identity()));
  // a parent after its child is refused
  expect(() => M.skinMatrices({ parents: [1, -1], inverseBind: [M.identity(), M.identity()] }, { local: [{}, {}] })).toThrow();
});

test("half floats", () => {
  expect(M.halfToFloat(0x3c00)).toBe(1);
  expect(M.halfToFloat(0xc000)).toBe(-2);
  expect(M.halfToFloat(0x3800)).toBe(0.5);
  expect(M.halfToFloat(0)).toBe(0);
  expect(M.halfToFloat(0x7c00)).toBe(Infinity);
  expect(M.halfToFloat(0x0001)).toBeCloseTo(5.960464477539063e-8, 15);
});

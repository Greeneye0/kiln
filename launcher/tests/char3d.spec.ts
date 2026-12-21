// The character view (src/editor/kiln/char3d) in Chromium's WebGL2 (SwiftShader, the software GPU: the same on every
// runner), over a SYNTHETIC cube-man (unit/fixtures/char3d/cubeman.ts: lane char3d-art's format 1, the look as lane
// char3d-parts' scene.model) served by the test. No game data here: the real-preset renders and the side-by-sides with
// the game's tiles run on the PC only (tests/char3d-real.spec.ts).
// Checks: the material's GLSL against the shader formulas (pixels vs maths.js), the cube-man drawn (tints, gradient,
// pose, morphs, mirroring), BC textures and their fallback, render on demand (no frames while idle or hidden), zoom
// limits, dispose (no GL objects left), "can't draw here", and the look editor's viewport with the view registered.
// Screenshots of the synthetic scenes: test-results/char3d-shots/.
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import config from "../playwright.config";
import { makeCubeman, COLOURS, GRADIENT_ENDS, MOD_EVIL, MOD_HAT, MOD_SLEEVE, tintOf, type Cubeman } from "../unit/fixtures/char3d/cubeman";
// @ts-ignore: browser module
import * as M from "../src/editor/kiln/char3d/maths.js";

test.use({ launchOptions: { executablePath: config.use?.launchOptions?.executablePath, args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"] } });

const SHOTS = "test-results/char3d-shots";
type Win = Window & { __cv: any; __kit: any; __req: string[] };

async function serve(page: Page, cm: Cubeman, base = "/char3d-fixture/") {
  const seen: string[] = [];
  await page.route(`**${base}**`, (route) => {
    const path = decodeURIComponent(new URL(route.request().url()).pathname).slice(base.length);
    seen.push(path);
    const f = cm.files.get(path);
    if (!f) return route.fulfill({ status: 404, body: "" });  // FORMAT.md: a missing file answers 404
    return route.fulfill({ status: 200, body: Buffer.from(f), contentType: path.endsWith(".json") ? "application/json" : path.endsWith(".png") ? "image/png" : "application/octet-stream" });
  });
  return seen;
}
async function bare(page: Page) {
  await page.goto("/tests/char3d/page.html");
  await page.evaluate(async () => { (window as unknown as Win).__kit = await import(/* @vite-ignore */ "/tests/char3d/kit.js"); });
}
/** Mounts the view on the bare page and waits for its first whole frame. */
async function mount(page: Page, draw: unknown, options: Record<string, unknown> = {}, before = "") {
  return page.evaluate(async ({ draw, options, before }) => {
    const w = window as unknown as Win;
    if (before === "count") w.__kit.countGl();
    if (before === "hideBc") w.__kit.hideBc();
    w.__cv = w.__kit.mountFixture(document.getElementById("host"), { draw, options });
    await w.__cv.ready;
    await new Promise((r) => setTimeout(r, 400));  // the first frame, then quiet
    return w.__cv.view.debug.stats();
  }, { draw, options, before });
}
const stats = (page: Page) => page.evaluate(() => (window as unknown as Win).__cv.view.debug.stats());
const frames = async (page: Page) => (await stats(page)).frames as number;
const settle = (page: Page, ms = 400) => page.waitForTimeout(ms);
/** Waits until the view has the look it was last given on its stage (the view's own signal: a fixed wait loses to a slow
 *  fetch), then for the frame that look asked for (the view draws it at the next animation frame, before this one's). */
const drawn = (page: Page) => page.evaluate(async () => {
  await (window as unknown as Win).__cv.view.debug.drawn();
  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
});
/** Waits for two animation frames: a frame the view asked for (a turn, a shown view) has been drawn by then. */
const painted = (page: Page) => page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
/** The pixel bytes where a point of the character shows (debug: one synchronous frame, then the read). */
const pixelAt = (page: Page, p: number[]) => page.evaluate((p) => {
  const d = (window as unknown as Win).__cv.view.debug;
  const [x, y] = d.project(p);
  return d.readPixels(x, y) as number[];
}, p);
const lin255 = (v: number[]) => v.map((x) => Math.round(Math.min(1, Math.max(0, x)) * 255));
const near = (got: number[], want: number[], eps = 3) => {
  for (let i = 0; i < want.length; i++) expect(Math.abs(got[i] - want[i]), `channel ${i}: ${got} vs ${want}`).toBeLessThanOrEqual(eps);
};
const srgbRow = (b: number[]) => b.map((x) => M.srgbToLinear(x / 255));
const shot = async (page: Page, name: string) => {
  mkdirSync(SHOTS, { recursive: true });
  await page.locator("#host canvas").screenshot({ path: `${SHOTS}/${name}.png` });
};

test("the material's GLSL gives the shader formulas' colours (tint, swizzle, gradient, flat colour, alpha, normal)", async ({ page }) => {
  await bare(page);
  const skin = M.tintBytes(COLOURS.skin), brows = M.tintBytes(COLOURS.eyebrows), eyes = M.tintBytes(COLOURS.eyes);
  const tints = [skin, brows, eyes];
  const pbr = { renderFlags: [], pbrFlags: [], tintBits: 0, constantReflectance: 0.5, multiplyAlbedoVertexColorChannelSwizzle: 255, texCoordScaling: [1, 1], anisotropyStrength: 0, maps: {} };
  const ramp = Array.from({ length: 256 }, (_, i) => GRADIENT_ENDS.dark.map((d, k) => Math.round(d + (GRADIENT_ENDS.light[k] - d) * (i / 255))));
  const cases = [
    { name: "skin, half mask", desc: { ...pbr, tintBits: 1 }, albedo: [230, 220, 210, 255], masks: [128, 0, 0], tints },
    { name: "skin + eyebrows", desc: { ...pbr, tintBits: 3 }, albedo: [240, 236, 230, 255], masks: [102, 77, 255], tints },
    { name: "iris only", desc: { ...pbr, tintBits: 4 }, albedo: [250, 250, 250, 255], masks: [255, 255, 200], tints },
    { name: "hair gradient", desc: { ...pbr, pbrFlags: ["EnableGradientMap"], multiplyAlbedoVertexColorChannelSwizzle: 0 }, albedo: [128, 128, 128, 255], vertexColour: [0.8, 0.8, 0.8, 1], gradient: ramp },
    { name: "swizzle y", desc: { ...pbr, multiplyAlbedoVertexColorChannelSwizzle: 2 }, albedo: [200, 180, 160, 255], vertexColour: [0.9, 0.3, 0.6, 1] },
    { name: "flat colour", desc: { ...pbr, pbrFlags: ["EnableGradientMap"] }, albedo: [255, 255, 255, 255], flat: [0.5, 0.25, 0.1] },
    { name: "alpha test drops", desc: { ...pbr, renderFlags: ["AlphaTested"] }, albedo: [255, 255, 255, 120], clear: [0, 1, 0] },
    { name: "alpha test keeps", desc: { ...pbr, renderFlags: ["AlphaTested"] }, albedo: [255, 255, 255, 130], clear: [0, 1, 0] },
    { name: "hashed edge blended", desc: { ...pbr, renderFlags: ["AlphaTested", "HashedAlpha"] }, albedo: [255, 255, 255, 64], pass: "blend" },
    { name: "hashed solid not in the blend pass", desc: { ...pbr, renderFlags: ["AlphaTested", "HashedAlpha"] }, albedo: [255, 255, 255, 200], pass: "blend", clear: [0, 1, 0] },
    { name: "hashed too thin", desc: { ...pbr, renderFlags: ["AlphaTested", "HashedAlpha"] }, albedo: [255, 255, 255, 10], pass: "blend", clear: [0, 1, 0] },
    { name: "vertex alpha", desc: { ...pbr, renderFlags: ["AlphaTested"], pbrFlags: ["MultiplyAlphaByVertexAlpha"], multiplyAlbedoVertexColorChannelSwizzle: 0 }, albedo: [255, 255, 255, 255], vertexColour: [1, 1, 1, 0.5], debug: "alpha" },
    { name: "two-channel normal", desc: { ...pbr }, albedo: [255, 255, 255, 255], normal: [128, 128, 0, 255], debug: "normal" },
  ];
  const got: number[][] = await page.evaluate((cases) => (window as unknown as Win).__kit.probeMaterial(cases), cases);
  const a = (c: (typeof cases)[number]) => srgbRow(c.albedo.slice(0, 3));
  const m = (c: (typeof cases)[number]) => (c.masks ?? [0, 0, 0]).map((x) => x / 255);
  const want: Record<string, number[]> = {
    "skin, half mask": lin255(M.shadeAlbedo({ albedo: a(cases[0]), masks: m(cases[0]), colours: tints, bits: 1 })),
    "skin + eyebrows": lin255(M.shadeAlbedo({ albedo: a(cases[1]), masks: m(cases[1]), colours: tints, bits: 3 })),
    "iris only": lin255(M.shadeAlbedo({ albedo: a(cases[2]), masks: m(cases[2]), colours: tints, bits: 4 })),
    "hair gradient": lin255(M.shadeAlbedo({ albedo: a(cases[3]), vertexColour: [0.8, 0.8, 0.8, 1], swizzle: 0, gradient: ramp.map(srgbRow) })),
    "swizzle y": lin255(M.shadeAlbedo({ albedo: a(cases[4]), vertexColour: [0.9, 0.3, 0.6, 1], swizzle: 2 })),
    "flat colour": lin255(M.shadeAlbedo({ albedo: [1, 1, 1], flat: [0.5, 0.25, 0.1] })),
    "alpha test drops": [0, 255, 0],
    "alpha test keeps": [255, 255, 255],
    "hashed edge blended": lin255([1, 1, 1].map(() => M.hashedCoverage(64 / 255))),
    "hashed solid not in the blend pass": [0, 255, 0],
    "hashed too thin": [0, 255, 0],
    "vertex alpha": [128, 128, 128],
    // a flat normal map (xy = 0): z rebuilt to 1, the square faces the camera: (0, 0, 1) * 0.5 + 0.5
    "two-channel normal": [128, 128, 255],
  };
  cases.forEach((c, i) => {
    near(got[i].slice(0, 3), want[c.name], c.name === "hair gradient" ? 4 : 3);
  });
  // the gradient case really lands inside the ramp, not on an end
  expect(got[3][0]).toBeGreaterThan(lin255(srgbRow(GRADIENT_ENDS.dark))[0] + 10);
});

test("the cube-man is drawn: tints on the body and face, the iris, the pose's arm on the mirrored side, the views", async ({ page }) => {
  const cm = makeCubeman();
  await serve(page, cm);
  await bare(page);
  const st = await mount(page, cm.draw());
  expect(st.ready).toBe(true);
  expect(st.parts.map((p: { slot: string }) => p.slot).sort()).toEqual(["beard", "chest", "hair", "head", "lowerLegs", "upperArms"]);
  expect(st.frames).toBeGreaterThanOrEqual(1);
  // the head's two vertex groups (face, eyes); the hair's one group in two submeshes (cap, card), each drawn in two
  // passes (solid, then the thin edges blended)
  expect(st.parts.find((p: { slot: string }) => p.slot === "head").meshes).toEqual(["head:cube_face_tint:opaque", "head:cube_teeth_eyes:opaque"]);
  expect(st.parts.find((p: { slot: string }) => p.slot === "hair").meshes).toEqual(["hair:cube_hairstyle:opaque", "hair:cube_hairstyle:blend", "hair:cube_hairstyle:opaque", "hair:cube_hairstyle:blend"]);
  await shot(page, "cubeman-body");
  // lit: the chest is skin-coloured (warm: r > g > b), not the backdrop
  const lit = (await pixelAt(page, [0, 1.0, 0.15]))!;
  expect(lit[0]).toBeGreaterThan(lit[1]);
  expect(lit[1]).toBeGreaterThan(lit[2]);
  // the albedo after the material rules, before lighting: the shader formulas over the fixture's texels
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("albedo"));
  const skinAlbedo = srgbRow([242, 232, 224]);
  const skin = M.tintBytes(COLOURS.skin), brows = M.tintBytes(COLOURS.eyebrows), eyes = M.tintBytes(COLOURS.eyes);
  near((await pixelAt(page, [0, 1.0, 0.15]))!, lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], [skin, brows, eyes], 1)));
  // the chest's bottom quarter is the underwear: the skin mask is 0 there (mask rows 6 and 7)
  near((await pixelAt(page, [0, 0.73, 0.15]))!, lin255(skinAlbedo));
  // the face: eyebrows on top, skin below; the iris in the eyes
  near((await pixelAt(page, [0, 1.745, 0.15]))!, lin255(M.tintAlbedo(skinAlbedo, [0, 1, 0], [skin, brows, eyes], 3)));
  near((await pixelAt(page, [0, 1.6, 0.15]))!, lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], [skin, brows, eyes], 3)));
  near((await pixelAt(page, [0.07, 1.65, 0.165]))!, lin255(M.tintAlbedo([1, 1, 1], [0, 0, 1], [skin, brows, eyes], 4)), 4);
  await shot(page, "cubeman-albedo");
  // the arm hangs down on the view's +x side (the screen's right: the camera is in front), skinned by the still pose
  const pts = await page.evaluate(() => {
    const d = (window as unknown as Win).__cv.view.debug;
    return { hand: d.skinnedPoint("upperArms", 1), shoulder: d.project([0.3, 1.35, 0]), middle: d.project([0, 1.35, 0]) };
  });
  near(pts.hand.map((v: number) => v * 1000), [225, 750, 75], 1);
  expect(pts.shoulder[0]).toBeGreaterThan(pts.middle[0]);
  near((await pixelAt(page, [0.3, 0.9, 0.08]))!, lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], [skin, brows, eyes], 1)));
  // the legs as body (skin-tinted), then as the starter trousers (tint 'item'): their own texture, never the skin colour
  const legSkin = lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], [skin, brows, eyes], 1));
  expect(Math.abs(legSkin[1] - lin255(skinAlbedo)[1])).toBeGreaterThan(20);
  near((await pixelAt(page, [0.13, 0.33, 0.1]))!, legSkin);
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ clothes: true }));
  await drawn(page);
  near((await pixelAt(page, [0.13, 0.33, 0.1]))!, lin255(skinAlbedo));
  near((await pixelAt(page, [0, 1.0, 0.15]))!, lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], [skin, brows, eyes], 1)));
  const legs = await page.evaluate(() => (window as unknown as Win).__cv.view.debug.stats().parts.find((p: { slot: string }) => p.slot === "lowerLegs"));
  expect(legs.meshes).toEqual(["lowerLegs:cube_body_tint:opaque"]);
  // the item's own colours when the look carries them (FORMAT.md items[].tints, bytes/255 like the instance's)
  const own = [[60, 90, 200], [255, 255, 255], [255, 255, 255]];
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ clothes: true, legTints: own }));
  await drawn(page);
  near((await pixelAt(page, [0.13, 0.33, 0.1]))!, lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], own.map((t) => t.map((b) => b / 255)), 1)));
  near((await pixelAt(page, [0, 1.0, 0.15]))!, lin255(M.tintAlbedo(skinAlbedo, [1, 0, 0], [skin, brows, eyes], 1)));
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw());
  await drawn(page);
  // the normals face the camera on the chest (debug normal: view space, z towards the viewer)
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("normal"));
  const n = (await pixelAt(page, [0, 1.0, 0.15]))!;
  expect(n[2]).toBeGreaterThan(220);
  await shot(page, "cubeman-normals");
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug(null));
  for (const v of ["head", "eyes"]) {
    await page.evaluate((v) => (window as unknown as Win).__cv.set({ view: v }), v);
    await settle(page, 700);
    await shot(page, `cubeman-${v}`);
  }
  expect((await stats(page)).view).toBe("eyes");
});

test("the hair and beard colours come from their gradients; morphs, gender and size follow the draw", async ({ page }) => {
  const cm = makeCubeman();
  await serve(page, cm);
  await bare(page);
  await mount(page, cm.draw());
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("albedo"));
  // the hair box's front at texel column 1 (u = 1.5 / 8: grey 112, alpha 1): grey x vertex colour (230 / 255) is the
  // coordinate into the hair gradient (dark brown -> copper)
  const ramp = Array.from({ length: 256 }, (_, i) => srgbRow(GRADIENT_ENDS.dark.map((d, k) => Math.round(d + (GRADIENT_ENDS.light[k] - d) * (i / 255)))));
  const hairPx = (await pixelAt(page, [-0.17 + 0.34 * (1.5 / 8), 1.8, 0.15]))!;
  near(hairPx, lin255(M.sampleGradient(ramp, M.srgbToLinear(112 / 255) * (230 / 255))), 5);
  // the beard (the same hair material) reads its own gradient (ash): a cool grey, b >= r
  const beardPx = (await pixelAt(page, [-0.12 + 0.24 * (1.5 / 8), 1.5, 0.17]))!;
  expect(beardPx[2]).toBeGreaterThanOrEqual(beardPx[0]);
  // morphs: Female on the chest, Jaw03 on the beard; the female still pose
  const before = await stats(page);
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ gender: "female", jaw: true }));
  await drawn(page);
  const after = await stats(page);
  expect(after.textures.builds).toBe(before.textures.builds);  // nothing rebuilt
  const m = await page.evaluate(() => ({ chest: (window as unknown as Win).__cv.view.debug.morphs("chest"), beard: (window as unknown as Win).__cv.view.debug.morphs("beard"),
    hand: (window as unknown as Win).__cv.view.debug.skinnedPoint("upperArms", 1) }));
  expect(m.chest).toEqual([{ Female: 1 }]);
  expect(m.beard[0]).toEqual({ Jaw03: 1 });
  // the female pose: -80 degrees, the hand a little out from the body
  const ang = (-80 * Math.PI) / 180;
  near(m.hand.map((v: number) => v * 1000), [0.3 + 0.6 * Math.cos(ang) - -0.075 * Math.sin(ang), 1.35 + 0.6 * Math.sin(ang) + -0.075 * Math.cos(ang), 0.075].map((v) => v * 1000), 1);
  // a body size: the body scales from the feet; the body view steps back for a taller one
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: { ...d, shape: { height: 1.2, width: 1.1 }, scale: [1.1, 1.2, 1.1] } }), cm.draw());
  await drawn(page);
  const sized = await stats(page);
  expect(sized.shape).toEqual({ height: 1.2, width: 1.1 });
  expect(await page.evaluate(() => (window as unknown as Win).__cv.view.debug.scene.getObjectByName("body").scale.toArray()))
    .toEqual([1.2, 1.2, 1.2]);
  const dist = (c: { position: number[]; target: number[] }) => Math.hypot(...c.position.map((v, i) => v - c.target[i]));
  expect(dist(sized.camera)).toBeCloseTo(dist(before.camera) * 1.2, 4);
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug(null));
  await shot(page, "cubeman-female-tall");
});

test("a colour pick or a turn draws one frame; a hairstyle builds once and comes back from the pool", async ({ page }) => {
  const cm = makeCubeman();
  const seen = await serve(page, cm);
  await bare(page);
  const st0 = await mount(page, cm.draw());
  const lit0 = (await pixelAt(page, [0, 1.0, 0.15]))!;
  const f0 = await frames(page);
  const d = cm.draw();
  d.colors = { ...d.colors, skin: { ...d.colors.skin, bytes: tintOf([0.4, 0.25, 0.15]) } };
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), d);
  await drawn(page);
  const st1 = await stats(page);
  expect(st1.frames).toBe(f0 + 1);
  expect(st1.textures.builds).toBe(st0.textures.builds);
  const lit1 = (await pixelAt(page, [0, 1.0, 0.15]))!;
  expect(lit1[0]).toBeLessThan(lit0[0]);  // a darker skin
  // a hairstyle: one build and its files; back to the first one: from the pool, no file read again
  const reqs = seen.length;
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ hair: "hair2" }));
  await drawn(page);
  expect((await stats(page)).textures.builds).toBe(st0.textures.builds + 1);
  expect(seen.slice(reqs)).toEqual(["geo/hair2.bin"]);
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw());
  await drawn(page);
  const st3 = await stats(page);
  expect(st3.textures.builds).toBe(st0.textures.builds + 2);
  expect(seen.length).toBe(reqs + 1);  // the first hair's geometry, material and textures were still in the pool
  expect(st3.parts.find((p: { slot: string }) => p.slot === "hair").model).toBe("hair");
  // no beard: the slot goes, and nothing else is rebuilt
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ beard: false }));
  await drawn(page);
  expect((await stats(page)).parts.map((p: { slot: string }) => p.slot)).not.toContain("beard");
  // idle textures within a byte budget (options.idleTextureBytes): with none, the head's own textures go with it (read
  // again when it comes back); within the default, they stay
  const noHead = cm.draw();
  noHead.parts = noHead.parts.filter((p: { slot: string }) => p.slot !== "head");
  for (const [budget, again] of [[null, []], [0, ["tex/eyes-albedo.png", "tex/eyes-tint2.png", "tex/face-tint0.png", "tex/face-tint1.png"]]] as const) {
    await page.evaluate(() => (window as unknown as Win).__cv.view.dispose());
    await mount(page, cm.draw(), budget === null ? {} : { idleTextureBytes: budget });
    await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), noHead);
    await drawn(page);
    const n = seen.length;
    await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw());
    await drawn(page);
    expect(seen.slice(n).filter((p) => p.startsWith("tex/")).sort(), `budget ${budget}`).toEqual(again);
    expect((await stats(page)).parts.map((p: { slot: string }) => p.slot)).toContain("head");
  }
});

test("render on demand: no frames while idle or hidden; a turn is one frame; a view change glides and stops", async ({ page }) => {
  const cm = makeCubeman();
  await serve(page, cm);
  await bare(page);
  await mount(page, cm.draw());
  const f0 = await frames(page);
  await page.waitForTimeout(1500);
  expect(await frames(page)).toBe(f0);
  // a turn (the editor's drag): exactly one frame
  await page.evaluate(() => (window as unknown as Win).__cv.set({ yaw: 0.6 }));
  await painted(page);
  expect(await frames(page)).toBe(f0 + 1);
  expect((await stats(page)).yaw).toBeCloseTo(0.6, 6);
  // the creator's head view: the camera glides from where it was (no jump) to the head view over its frames, then stops.
  // Read from the view's glide, not by counting frames in a fixed time: a slow runner draws a 320 ms glide in one frame.
  const g = await page.evaluate(() => {
    const v = (window as unknown as Win).__cv.view;
    const from = v.debug.stats().camera;
    (window as unknown as Win).__cv.set({ view: "head" });
    const st = v.debug.stats();
    return { from, camera: st.camera, glide: st.glide };
  });
  expect(g.camera).toEqual(g.from);
  expect(g.glide?.ms).toBe(320);
  await expect.poll(async () => (await stats(page)).glide, { timeout: 10000 }).toBeNull();
  await painted(page);
  const f1 = await frames(page);
  expect(f1).toBeGreaterThan(f0 + 1);
  const end = (await stats(page)).camera;
  for (const k of ["position", "target"] as const) near(end[k].map((v: number) => v * 1e4), g.glide!.to[k].map((v: number) => v * 1e4), 1);
  await page.waitForTimeout(1000);
  expect(await frames(page)).toBe(f1);
  // hidden (off screen or the window minimised): nothing draws, even on changes; shown again: one frame
  await page.evaluate(() => (window as unknown as Win).__cv.view.active(false));
  await page.evaluate(() => (window as unknown as Win).__cv.set({ yaw: 1.2 }));
  await page.evaluate(() => (window as unknown as Win).__cv.set({ view: "body" }));
  await page.waitForTimeout(800);
  expect(await frames(page)).toBe(f1);
  await page.evaluate(() => (window as unknown as Win).__cv.view.active(true));
  await page.waitForTimeout(900);
  const f2 = await frames(page);
  expect(f2).toBeGreaterThan(f1);
  await page.waitForTimeout(1000);
  expect(await frames(page)).toBe(f2);
  // reduced motion: a view change jumps (one frame)
  await page.evaluate(() => (window as unknown as Win).__cv.view.dispose());
  const st = await page.evaluate(async (draw) => {
    const w = window as unknown as Win;
    w.__cv = w.__kit.mountFixture(document.getElementById("host"), { draw, options: { reducedMotion: true } });
    await w.__cv.ready;
    await new Promise((r) => setTimeout(r, 400));
    const a = w.__cv.view.debug.stats().frames;
    w.__cv.set({ view: "eyes" });
    const glide = w.__cv.view.debug.stats().glide;
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
    await new Promise((r) => setTimeout(r, 300));
    return { a, b: w.__cv.view.debug.stats().frames, glide };
  }, cm.draw());
  expect(st.glide).toBeNull();
  expect(st.b).toBe(st.a + 1);
});

test("zoom: the wheel zooms between the limits and a view change resets it; a compact view does not zoom", async ({ page }) => {
  const cm = makeCubeman();
  await serve(page, cm);
  await bare(page);
  await mount(page, cm.draw());
  const box = (await page.locator("#host").boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  for (let i = 0; i < 12; i++) await page.mouse.wheel(0, -200);
  await settle(page, 200);
  expect((await stats(page)).zoom).toBeCloseTo(M.ZOOM_MIN, 6);
  await shot(page, "cubeman-zoomed-in");
  for (let i = 0; i < 30; i++) await page.mouse.wheel(0, 200);
  await settle(page, 200);
  expect((await stats(page)).zoom).toBeCloseTo(M.ZOOM_MAX, 6);
  await page.evaluate(() => (window as unknown as Win).__cv.set({ view: "head" }));
  await settle(page, 200);
  expect((await stats(page)).zoom).toBe(1);
  await page.evaluate(() => { const w = window as unknown as Win; w.__cv.view.dispose(); });
  await mount(page, cm.draw(), { compact: true });
  await page.mouse.wheel(0, -400);
  await settle(page, 200);
  expect((await stats(page)).zoom).toBe(1);
});

test("dispose frees every GPU object the view made, and the canvas", async ({ page }) => {
  const cm = makeCubeman({ bc: true });
  await serve(page, cm);
  await bare(page);
  // three's own context-lifetime objects (any WebGLRenderer makes them; they go with the context): the baseline
  const baseline: Record<string, number> = await page.evaluate(() => (window as unknown as Win).__kit.bareLeftovers());
  const pre: Record<string, number> = await page.evaluate(() => ({ ...(window as unknown as Win).__kit.countGl() }));
  const st = await mount(page, cm.draw(), {}, "count");
  expect(st.programs).toBeGreaterThan(0);
  // swap a hairstyle and a colour so pooled and released resources exist too
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ hair: "hair2", gender: "female" }));
  await drawn(page);
  const out = await page.evaluate(() => {
    const w = window as unknown as Win;
    const v = w.__cv.view;
    const during = { ...w.__kit.countGl() };
    v.dispose();
    return { during, after: { ...w.__kit.countGl() }, leftover: v.debug.leftover, canvases: document.querySelectorAll("#host canvas").length };
  });
  test.info().annotations.push({ type: "gl", description: `three's own leftovers ${JSON.stringify(baseline)}; during ${JSON.stringify(out.during)}; after ${JSON.stringify(out.after)}` });
  expect(out.during.Texture - pre.Texture).toBeGreaterThan(0);
  expect(out.during.Buffer - pre.Buffer).toBeGreaterThan(0);
  expect(out.during.Program - pre.Program).toBeGreaterThan(0);
  expect(out.leftover).toEqual({ geometries: 0, textures: 0 });
  for (const [k, n] of Object.entries(out.after as Record<string, number>)) expect(n - (pre[k] ?? 0), `${k} left alive`).toBeLessThanOrEqual(baseline[k] ?? 0);
  expect(out.canvases).toBe(0);
});

test("BC textures go to the GPU as they are when it takes them; without the extensions the pictures are used", async ({ page }) => {
  const cm = makeCubeman({ bc: true });
  const seen = await serve(page, cm);
  await bare(page);
  const st = await mount(page, cm.draw());
  const all = st.gpu.bc.s3tc && st.gpu.bc.rgtc && st.gpu.bc.bptc;
  if (all) {
    expect(st.textures.bc).toBe(4);
    expect(seen.filter((p) => p.endsWith(".ktx2")).sort()).toEqual(["tex/body-tint0.ktx2", "tex/flat-normal.ktx2", "tex/params.ktx2", "tex/skin-albedo.ktx2"]);
  } else {
    expect(st.textures.bc).toBe(0);
  }
  // the same albedo either way (the BC7 block holds the same skin colour)
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("albedo"));
  const skin = M.tintBytes(COLOURS.skin);
  near((await pixelAt(page, [0, 1.0, 0.15]))!, lin255(M.tintAlbedo(srgbRow([242, 232, 224]), [1, 0, 0], [skin, [1, 1, 1], [1, 1, 1]], 1)), 4);
  test.info().annotations.push({ type: "gpu", description: `${st.gpu.renderer}; BC: ${JSON.stringify(st.gpu.bc)}` });
  // a GPU without the BC extensions: only the RGBA pictures are read
  const page2 = await page.context().newPage();
  const seen2 = await serve(page2, cm);
  await bare(page2);
  const st2 = await mount(page2, cm.draw(), {}, "hideBc");
  expect(st2.gpu.bc).toEqual({ s3tc: false, s3tcSrgb: false, rgtc: false, bptc: false });
  expect(st2.textures.bc).toBe(0);
  expect(seen2.filter((p) => p.endsWith(".ktx2"))).toEqual([]);
  await page2.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("albedo"));
  near((await pixelAt(page2, [0, 1.0, 0.15]))!, lin255(M.tintAlbedo(srgbRow([242, 232, 224]), [1, 0, 0], [skin, [1, 1, 1], [1, 1, 1]], 1)), 4);
  // the debug switch (`textures: 'fallback'`; in a dev build localStorage kiln.char3d.textures = 'fallback'): the
  // pictures on a GPU that takes BC too, the probe's answer kept
  const page3 = await page.context().newPage();
  const seen3 = await serve(page3, cm);
  await bare(page3);
  const st3 = await mount(page3, cm.draw(), { textures: "fallback" });
  expect(st3.gpu.forced).toBe("fallback");
  expect(st3.gpu.probed).toEqual(st.gpu.bc);
  expect(st3.gpu.bc).toEqual({ s3tc: false, s3tcSrgb: false, rgtc: false, bptc: false });
  expect(st3.textures.bc).toBe(0);
  expect(seen3.filter((p) => p.endsWith(".ktx2"))).toEqual([]);
  await page3.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("albedo"));
  near((await pixelAt(page3, [0, 1.0, 0.15]))!, lin255(M.tintAlbedo(srgbRow([242, 232, 224]), [1, 0, 0], [skin, [1, 1, 1], [1, 1, 1]], 1)), 4);
  // the dev build's switch (the test server is a dev build) reaches the view through the editor's renderer
  const viaDev = await page3.evaluate(async (draw) => {
    const w = window as unknown as Win;
    w.__cv.view.dispose();
    localStorage.setItem("kiln.char3d.textures", "fallback");
    const m = await import(/* @vite-ignore */ "/src/editor/kiln/char3d/index.js");
    const r = m.characterViewRenderer({ art: m.artSource({ base: "/char3d-fixture/", editor: "/char3d-fixture/" }) });
    localStorage.removeItem("kiln.char3d.textures");
    const host = document.getElementById("host")!;
    let done: (v: unknown) => void;
    const ready = new Promise((res) => { done = res; });
    const inst = r.mount(host, { model: draw, modelState: "ready", view: "body", yaw: 0 }, { compact: false, reducedMotion: false, ready: () => done("ready"), fail: (e: Error) => done(e.message) });
    inst.resize(host.clientWidth, host.clientHeight, 1);
    const how = await ready;
    const gpu = inst.debug?.stats().gpu;
    inst.dispose();
    return { how, forced: gpu?.forced ?? null };
  }, cm.draw());
  expect(viaDev).toEqual({ how: "ready", forced: "fallback" });
  expect(seen3.filter((p) => p.endsWith(".ktx2"))).toEqual([]);
});

test("can't draw here: no WebGL2, broken art or a context that stays lost hand the stage back to the stand-in", async ({ page }) => {
  const cm = makeCubeman();
  await serve(page, cm);
  await bare(page);
  // no WebGL2: mount throws before it takes anything
  const noGl = await page.evaluate(async (draw) => {
    const w = window as unknown as Win;
    const get = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, k: string, ...a: unknown[]) { return k === "webgl2" ? null : (get as any).call(this, k, ...a); } as any;
    try { w.__kit.mountFixture(document.getElementById("host"), { draw }); return "mounted"; } catch (e) { return (e as Error).message; } finally { HTMLCanvasElement.prototype.getContext = get; }
  }, cm.draw());
  expect(noGl).toMatch(/can't draw here/);
  expect(await page.locator("#host canvas").count()).toBe(0);
  // art that is missing (kiln-asset answers 404): the first draw fails (ctx.fail), with the reason
  await page.route("**/nothing-here/**", (route) => route.fulfill({ status: 404, body: "" }));
  const missing = await page.evaluate(async (draw) => {
    const w = window as unknown as Win;
    const cv = w.__kit.mountFixture(document.getElementById("host"), { draw, base: "/nothing-here/" });
    try { await cv.ready; return "ready"; } catch (e) { cv.view.dispose(); return (e as Error).message; }
  }, cm.draw());
  expect(missing).toMatch(/404|answered/);
  // a draw whose parts are all unknown
  const unknown = await page.evaluate(async () => {
    const w = window as unknown as Win;
    const cv = w.__kit.mountFixture(document.getElementById("host"), { draw: { gender: "male", parts: [{ slot: "head", model: { kind: "game", key: "nope" }, morphs: [] }], colors: {} } });
    try { await cv.ready; return "ready"; } catch (e) { cv.view.dispose(); return (e as Error).message; }
  });
  expect(unknown).toMatch(/can't draw here: none of this look's parts/);
  // a context lost after the first frame that does not come back within lostWaitMs: hidden at once, then ctx.fail
  await mount(page, cm.draw(), { lostWaitMs: 400 });
  const lost = await page.evaluate(async () => {
    const w = window as unknown as Win;
    const c = document.querySelector("#host canvas") as HTMLCanvasElement;
    (c.getContext("webgl2") as WebGL2RenderingContext).getExtension("WEBGL_lose_context")!.loseContext();
    await new Promise((r) => setTimeout(r, 100));
    const early = { log: [...w.__cv.log], hidden: c.style.visibility, lost: w.__cv.view.debug.stats().lost };
    await new Promise((r) => setTimeout(r, 600));
    return { early, log: w.__cv.log };
  });
  expect(lost.early).toEqual({ log: ["ready"], hidden: "hidden", lost: true });
  expect(lost.log).toContain("fail: the WebGL context was lost and did not come back");
});

test("a lost WebGL context that comes back: the character is drawn again from the art, with no timer left", async ({ page }) => {
  const cm = makeCubeman({ bc: true });
  await serve(page, cm);
  await bare(page);
  await mount(page, cm.draw({ gltf: true }), { lostWaitMs: 5000 });
  await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug("albedo"));
  const before = (await pixelAt(page, [0, 1.0, 0.15]))!;
  const out = await page.evaluate(async () => {
    const w = window as unknown as Win;
    const c = document.querySelector("#host canvas") as HTMLCanvasElement;
    const ext = (c.getContext("webgl2") as WebGL2RenderingContext).getExtension("WEBGL_lose_context")!;
    ext.loseContext();
    await new Promise((r) => setTimeout(r, 150));
    const f0 = w.__cv.view.debug.stats().frames;
    w.__cv.set({ yaw: 30 });  // nothing is drawn while it is lost
    await new Promise((r) => setTimeout(r, 150));
    const whileLost = { frames: w.__cv.view.debug.stats().frames - f0, lost: w.__cv.view.debug.stats().lost, hidden: c.style.visibility };
    ext.restoreContext();
    for (let i = 0; i < 100 && !(w.__cv.view.debug.stats().restored === 1 && w.__cv.view.debug.stats().ready); i++) await new Promise((r) => setTimeout(r, 50));
    await new Promise((r) => setTimeout(r, 300));
    const st = w.__cv.view.debug.stats();
    return { whileLost, restored: st.restored, ready: st.ready, lost: st.lost, parts: st.parts.map((p: { slot: string }) => p.slot).sort(), shown: c.style.visibility, log: w.__cv.log };
  });
  expect(out.whileLost).toEqual({ frames: 0, lost: true, hidden: "hidden" });
  expect(out).toMatchObject({ restored: 1, ready: true, lost: false, shown: "", log: ["ready", "ready"] });
  expect(out.parts).toEqual(["armourHead", "beard", "chest", "hair", "head", "lowerLegs", "upperArms"]);
  await page.evaluate(() => (window as unknown as Win).__cv.set({ yaw: 0 }));
  await settle(page, 300);
  near((await pixelAt(page, [0, 1.0, 0.15]))!, before);
  // the wait's timer went with the restore: no failure later
  await settle(page, 600);
  expect(await page.evaluate(() => (window as unknown as Win).__cv.log)).toEqual(["ready", "ready"]);
  await shot(page, "cubeman-restored");
});

test("scene.model: the stand-in stays while it loads, 'none' fails", async ({ page }) => {
  const cm = makeCubeman();
  const seen = await serve(page, cm);
  await bare(page);
  // loading: no index read, no failure, no frame; then the look arrives and the first frame is drawn
  const loading = await page.evaluate(async () => {
    const w = window as unknown as Win;
    w.__cv = w.__kit.mountFixture(document.getElementById("host"), { scene: { model: null, modelState: "loading" } });
    let done = "waiting";
    w.__cv.ready.then(() => { done = "ready"; }, (e: Error) => { done = `fail: ${e.message}`; });
    await new Promise((r) => setTimeout(r, 600));
    return { done, frames: w.__cv.view.debug.stats().frames };
  });
  expect(loading).toEqual({ done: "waiting", frames: 0 });
  expect(seen).toEqual([]);
  const later = await page.evaluate(async (d) => {
    const w = window as unknown as Win;
    w.__cv.set({ model: d, modelState: "ready" });
    await w.__cv.ready;
    await new Promise((r) => setTimeout(r, 300));
    const st = w.__cv.view.debug.stats();
    w.__cv.view.dispose();
    return { frames: st.frames, parts: st.parts.length };
  }, cm.draw());
  expect(later.frames).toBeGreaterThanOrEqual(1);
  expect(later.parts).toBe(6);
  // 'none' (no character art, or another major format): ctx.fail, so the editor keeps its stand-in
  const none = await page.evaluate(async () => {
    const w = window as unknown as Win;
    const cv = w.__kit.mountFixture(document.getElementById("host"), { scene: { model: null, modelState: "none" } });
    try { await cv.ready; return "ready"; } catch (e) { cv.view.dispose(); return (e as Error).message; }
  });
  expect(none).toMatch(/can't draw here: there is no character art/);
});

test("mod models (glTF): a rigid hat on its joint with its morph, a skinned sleeve in the still pose, read from the mod's folder only", async ({ page }) => {
  const cm = makeCubeman();
  const seen = await serve(page, cm);
  const requests: string[] = [];
  page.on("request", (r) => requests.push(r.url()));
  await bare(page);
  const st = await mount(page, cm.draw({ gltf: true, modArm: true }));
  const part = (slot: string) => st.parts.find((p: { slot: string }) => p.slot === slot);
  expect(part("armourHead")).toMatchObject({ kind: "gltf", model: `mod:${MOD_HAT.url}`, meshes: ["armourHead:mod:hat"] });
  expect(part("upperArms")).toMatchObject({ kind: "gltf", model: `mod:${MOD_SLEEVE.url}`, meshes: ["upperArms:mod:sleeve"] });
  expect(st.reports).toEqual([]);
  // the files read: the models and the files they name, inside their mod's folder, and nothing else outside the art
  expect(seen.filter((p) => p.startsWith("modded/")).sort()).toEqual([MOD_HAT.url, "modded/looks/sleeves/models/bin/sleeve.bin", MOD_SLEEVE.url, "modded/looks/sleeves/tex/white.png"].sort());
  const origin = new URL(page.url()).origin;
  expect(requests.filter((u) => !u.startsWith(`${origin}/`) && !/^(blob|data):/.test(u))).toEqual([]);
  await shot(page, "cubeman-mod-parts");
  // the hat: its origin on the head joint (j2, at 1.5 m), the box 0.38 m above; the glTF's own material (green)
  const hat = (await page.evaluate(() => (window as unknown as Win).__cv.view.debug.skinnedPoint("armourHead", 0))) as number[];
  expect(Math.abs(hat[1] - (1.5 + MOD_HAT.lift)) <= 0.05 + 1e-4).toBe(true);
  const green = (await pixelAt(page, [0, 1.5 + MOD_HAT.lift, 0.181]))!;
  expect(green[1]).toBeGreaterThan(green[0] + 30);
  expect(green[1]).toBeGreaterThan(green[2] + 30);
  // the sleeve, skinned on the arm joint (j3_Arm -> joint 3): every vertex is a corner of its box turned -90 degrees
  // about z at the shoulder (the male still pose), as the game's arm is
  const pts = (await page.evaluate(() => Array.from({ length: 24 }, (_, i) => (window as unknown as Win).__cv.view.debug.skinnedPoint("upperArms", i)))) as number[][];
  for (const p of pts) {
    const bind = [0.3 + (1.35 - p[1]), 1.35 + (p[0] - 0.3), p[2]];
    for (let k = 0; k < 3; k++) expect(Math.abs(Math.abs(bind[k] - MOD_SLEEVE.centre[k]) - MOD_SLEEVE.size[k] / 2), `vertex ${p} axis ${k}`).toBeLessThan(1e-4);
  }
  const red = (await pixelAt(page, [0.3, 0.95, MOD_SLEEVE.size[2] / 2 + 0.001]))!;
  expect(red[0]).toBeGreaterThan(red[1] + 30);
  expect(red[0]).toBeGreaterThan(red[2] + 30);
  // the female look: the hat's "female" target (any case) lifts it 0.05 m; nothing is read again
  const n0 = seen.length;
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ gltf: true, modArm: true, gender: "female" }));
  await drawn(page);
  const after = await page.evaluate(() => ({ hat: (window as unknown as Win).__cv.view.debug.skinnedPoint("armourHead", 0), morphs: (window as unknown as Win).__cv.view.debug.morphs("armourHead") }));
  near(after.hat.map((v: number) => v * 1e4), [hat[0], hat[1] + MOD_HAT.morph, hat[2]].map((v) => v * 1e4), 1);
  expect(after.morphs).toEqual([{ Female: 1 }]);  // the target's name in the game's spelling
  expect(seen.length).toBe(n0);
  // a dispose frees the mod models too
  const leftover = await page.evaluate(() => { const v = (window as unknown as Win).__cv.view; v.dispose(); return v.debug.leftover; });
  expect(leftover).toEqual({ geometries: 0, textures: 0 });
});

test("a part that can't be drawn gives way to the game's part and is reported; the rest of the character is drawn", async ({ page }) => {
  const cm = makeCubeman();
  const seen = await serve(page, cm);
  // the mod loader's chunk arrives late (a busy runner's first fetch of it took longer than a fixed wait on win1): what is
  // read is the look once drawn, however long that takes
  await page.route("**/char3d/gltf.js*", async (route) => { await new Promise((r) => setTimeout(r, 1500)); await route.continue(); });
  const requests: string[] = [];
  page.on("request", (r) => requests.push(r.url()));
  const msgs: string[] = [];
  page.on("console", (m) => msgs.push(m.text()));
  await bare(page);
  await mount(page, cm.draw());
  const slotOf = (st: any, slot: string) => st.parts.find((p: { slot: string }) => p.slot === slot);
  // mod hairstyles that name files they may not read: refused before any fetch, the preset's hair drawn instead
  for (let i = 0; i < MOD_EVIL.length; i++) {
    const url = `modded/looks/evil/m${i}.gltf`;
    await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ modHair: url }));
    await drawn(page);
    const st = await stats(page);
    expect(slotOf(st, "hair"), url).toMatchObject({ kind: "game", model: "hair", source: "preset" });
    expect(st.parts.length).toBe(6);
    const r = st.reports.find((x: { slot: string }) => x.slot === "hair");
    expect(r?.why ?? "", url).toMatch(/refused/);
    expect(r?.drawn).toMatch(/^model hair \(preset VC_Hair_Cube\)/);
  }
  expect(seen.filter((p) => p.startsWith("modded/"))).toEqual(MOD_EVIL.map((_, i) => `modded/looks/evil/m${i}.gltf`));
  expect(requests.filter((u) => /127\.0\.0\.1:9|^file:|etc\/passwd|hats\/hat\.glb/.test(u))).toEqual([]);
  expect(requests.filter((u) => !u.startsWith(`${new URL(page.url()).origin}/`) && !/^(blob|data):/.test(u))).toEqual([]);
  expect(msgs.join("\n")).toMatch(/Character view: hair: .* not drawn \(.*refused\); drawing the game's model hair/);
  // a mod sleeve bound to another pose than the skeleton's (the cook refuses it): the preset's arm
  await page.evaluate((d) => (window as unknown as Win).__cv.set({ model: d }), cm.draw({ modArm: "off" }));
  await drawn(page);
  let st = await stats(page);
  expect(slotOf(st, "upperArms")).toMatchObject({ kind: "game", model: "arm", source: "preset" });
  expect(st.reports.find((x: { slot: string }) => x.slot === "upperArms")?.why).toMatch(/not where the character's skeleton has it/);
  // a game model whose file is missing (404) or broken: the preset's part; a broken picture: the material without it;
  // a missing gradient: the hair drawn without it; every one reported, the view drawn
  cm.files.delete("geo/hair2.bin");
  cm.files.set("geo/arm.bin", new Uint8Array([1, 2, 3]));
  cm.files.set("tex/hair-albedo.png", new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1, 2, 3]));
  cm.files.delete("grad/c-ash.png");
  await page.evaluate(() => (window as unknown as Win).__cv.view.dispose());
  st = await mount(page, cm.draw({ hair: "hair2" }));
  expect(slotOf(st, "hair")).toMatchObject({ kind: "game", model: "hair", source: "preset" });
  expect(slotOf(st, "upperArms")).toBeUndefined();  // the preset's arm is that same broken file: nothing there
  expect(st.parts.length).toBe(5);
  const why = Object.fromEntries(st.reports.map((r: { slot: string; part: string; why: string }) => [`${r.slot} ${r.part}`, r.why]));
  expect(Object.keys(why).sort()).toEqual(["beard beard colour gradient grad/c-ash.png", "beard material cube_hairstyle", "hair model hair2", "hair material cube_hairstyle", "upperArms model arm"].sort());
  expect(why["hair model hair2"]).toMatch(/404|answered/);
  expect(why["hair material cube_hairstyle"]).toMatch(/albedo map/);
  expect(st.uniforms.beardMode).toBe(0);
  expect(st.ready).toBe(true);
  // a fallback always says where its part came from (the look, the game's own item or the preset); no look was dropped
  for (const r of st.reports) if (/^(mod )?model /.test(r.part) && r.drawn) expect(r.drawn, `${r.slot} ${r.part}`).toMatch(/^model \S+ \((look|game|preset)\b/);
  expect(msgs.join("\n")).not.toMatch(/could not be drawn; keeping the last one/);
  await shot(page, "cubeman-fallbacks");
});

test("in the look editor: the stand-in until the first frame, then the 3D view; the view buttons and turning; a failure brings the stand-in back", async ({ page }) => {
  const cm = makeCubeman();
  await serve(page, cm);
  await page.goto("/#/editor");
  await expect(page.locator(".k-page-title")).toContainText("Aldric", { timeout: 15000 });
  await page.evaluate(async (draw) => {
    const m = await import(/* @vite-ignore */ "/src/editor/kiln/char3d/index.js");
    (window as unknown as { __off: () => void }).__off = m.registerCharacterView({ art: m.artSource({ base: "/char3d-fixture/" }), resolve: () => draw });
  }, cm.draw());
  await page.getByRole("tab", { name: "Appearance", exact: true }).click();
  const view = page.getByTestId("look-viewport");
  await expect(view).toHaveAttribute("data-renderer", "character-3d");
  // the canvas comes once three.js and the art are loaded: past the default 10 s on a load-capped mac1 (load 34/15)
  await expect(view.locator("canvas.ke-c3d")).toHaveCount(1, { timeout: 30000 });
  // the stand-in goes once the character's first whole frame is drawn
  await expect(view.locator(".ke-lv-svg")).toHaveCount(0, { timeout: 20000 });
  const fr = () => view.locator("canvas.ke-c3d").evaluate((c) => Number((c as HTMLCanvasElement).dataset.frames));
  await page.waitForTimeout(500);
  const f0 = await fr();
  expect(f0).toBeGreaterThanOrEqual(1);
  await page.waitForTimeout(1000);
  expect(await fr()).toBe(f0);
  mkdirSync(SHOTS, { recursive: true });
  await view.screenshot({ path: `${SHOTS}/editor-body.png` });
  // the creator's head view: a glide
  await view.getByRole("radio", { name: "Head" }).click();
  await page.waitForTimeout(800);
  expect(await fr()).toBeGreaterThan(f0 + 1);
  await view.screenshot({ path: `${SHOTS}/editor-head.png` });
  // turning with the keyboard (the stage is a slider): one frame each
  const f1 = await fr();
  const stage = view.getByRole("slider", { name: "Character preview" });
  await stage.focus();
  await page.keyboard.press("ArrowRight");
  await page.waitForTimeout(300);
  expect(await fr()).toBe(f1 + 1);
  // a context lost for good (it does not come back within the view's wait): the stand-in comes back for this viewport
  await view.locator("canvas.ke-c3d").evaluate((c) => (c as HTMLCanvasElement).getContext("webgl2")!.getExtension("WEBGL_lose_context")!.loseContext());
  await expect(view).toHaveAttribute("data-renderer", "placeholder", { timeout: 10000 });
  await expect(view.locator(".ke-lv-svg")).toHaveCount(1);
  await expect(view.locator("canvas.ke-c3d")).toHaveCount(0);
  await page.evaluate(() => (window as unknown as { __off: () => void }).__off());
});

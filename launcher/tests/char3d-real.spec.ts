// PC ONLY: the character view over the study's REAL extracted looks (dev33/out/char-preview-study/spike/assets/pNN, the
// spike's single-look layout) next to the game's own preset tiles. Game data never leaves the PC and is never committed:
// this spec skips unless KILN_CHAR3D_SPIKE (the spike folder) and KILN_CHAR3D_OUT (where the renders go, on the PC) are
// set, and runs through `tools/run exec <wt> --need local-fs` (dev33/out/char3d-renderer/REPORT.md has the command).
//  - per preset: the tile camera fitted to the game's tile (silhouette overlap over a zoom x lift grid), the skin and
//    backdrop colours against the tile's, the creator's three views in a launcher-sized panel, collarbone close-ups in
//    the debug modes (the study's seam); <preset>-metrics.json and PNGs.
//  - with KILN_CHAR3D_SEARCH=1, one lighting search against the three tiles at once (exposure, tone mapping, key colour,
//    strength and place, ambient, environment, rim) on the colour of 16 px cells where both show the character (so the
//    shading's direction and contrast count, not only the mean): search.json and <preset>-tile-search.png.
//  - with KILN_CHAR3D_ART (lane char3d-art's real character-assets/) and KILN_CHAR3D_DRAWS (every creator preset's
//    scene.model from lane char3d-parts' resolver, real/draws.ts): each of the 25 presets drawn from the format-1 art with
//    the tile camera next to its tile: art-<nn>.png and art-<nn>.json.
import { expect, test, type Page } from "@playwright/test";
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import { join, resolve, sep } from "node:path";
import config from "../playwright.config";
// @ts-ignore: browser modules
import * as M from "../src/editor/kiln/char3d/maths.js";
// @ts-ignore
import * as F from "../src/editor/kiln/char3d/format.js";
// @ts-ignore: the fidelity test's scores (plain JS, also loaded in the page)
import * as FID from "./char3d/fidelity.js";

const SPIKE = process.env.KILN_CHAR3D_SPIKE ?? "";
const OUT = process.env.KILN_CHAR3D_OUT ?? "";
const LOOK = process.env.KILN_CHAR3D_LOOK ? JSON.parse(process.env.KILN_CHAR3D_LOOK) : null;  // stage.js LOOK overrides
const PRESETS: [string, string][] = [["p01", "preset01-Male_01"], ["p02", "preset02-Female_01"], ["p05", "preset05-Male_03"]];
const TILE = [256, 368];  // the game's preset tile
const BANDS: [string, number, number][] = [["head", 0, 0.28], ["chest", 0.28, 0.6]];

test.skip(!OUT, "real character art: PC only (KILN_CHAR3D_OUT and the art's paths); game data never leaves the PC");
test.use({ launchOptions: { executablePath: config.use?.launchOptions?.executablePath, args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"] } });
test.describe.configure({ timeout: 600_000 });

type Win = Window & { __cv: any; __kit: any; __tile: Uint8ClampedArray };
type Cam = { position: number[]; target: number[]; fov: number };

/** Opens the bare page over preset `p`'s art and the game's tile; returns presetView and the tile's character mask. */
async function open(page: Page, p: string, tile: string) {
  const root = resolve(SPIKE, "assets", p);
  await page.route(`**/real-art/${p}/**`, (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).split(`/real-art/${p}/`)[1] ?? "";
    const file = resolve(root, rel);
    if (!file.startsWith(root + sep) || !existsSync(file)) return route.fulfill({ status: 404, body: "" });
    return route.fulfill({ status: 200, body: readFileSync(file), contentType: file.endsWith(".json") ? "application/json" : file.endsWith(".png") ? "image/png" : "application/octet-stream" });
  });
  await page.route("**/real-tile.png", (route) => route.fulfill({ status: 200, body: readFileSync(join(SPIKE, "game-previews", `${tile}.png`)), contentType: "image/png" }));
  const scene = JSON.parse(readFileSync(join(root, "scene.json"), "utf8"));
  const presetView = F.viewOf(scene.views.characterCustomizationPregame.presetView);
  await page.goto("/tests/char3d/page.html");
  await page.evaluate(async () => { (window as unknown as Win).__kit = await import(/* @vite-ignore */ "/tests/char3d/kit.js"); });
  // the game tile's character: not the misty blue backdrop (r + g well above b)
  const tileMask: number[] = await page.evaluate(async ([w, h]) => {
    const img = new Image(); img.src = "/real-tile.png"; await img.decode();
    const c = document.createElement("canvas"); c.width = w; c.height = h;
    const g = c.getContext("2d")!; g.drawImage(img, 0, 0, w, h);
    const d = g.getImageData(0, 0, w, h).data;
    (window as unknown as Win).__tile = d;
    const m = new Array(w * h);
    for (let i = 0; i < w * h; i++) m[i] = d[i * 4] + d[i * 4 + 1] > 1.25 * d[i * 4 + 2] + 30 ? 1 : 0;
    return m;
  }, TILE);
  const t0 = Date.now();
  await page.evaluate(async ({ p, look }) => {
    const w = window as unknown as Win;
    w.__cv = w.__kit.mountFixture(document.getElementById("host"), { base: `/real-art/${p}/`, index: "scene.json", scene: { model: null, modelState: "ready" }, options: look ? { look } : {} });
    await w.__cv.ready;
  }, { p, look: LOOK });
  return { presetView, tileMask, firstFrameMs: Date.now() - t0 };
}

/** Sizes the host and the view's drawing buffer (device pixels = CSS pixels here). */
const size = (page: Page, w: number, h: number) => page.evaluate(([w, h]) => {
  const host = document.getElementById("host")!;
  host.style.width = `${w}px`; host.style.height = `${h}px`;
  (window as unknown as Win).__cv.view.resize(w, h, 1);
}, [w, h]);
const setCamera = (page: Page, c: Cam) => page.evaluate((c) => (window as unknown as Win).__cv.view.debug.setCamera(c), c);

/** The character's mask (backdrop and floor hidden, a green clear), one byte per pixel, top row first. */
const mask = (page: Page): Promise<number[]> => page.evaluate(() => {
  const d = (window as unknown as Win).__cv.view.debug;
  const hide = ["backdrop", "floor"].map((n) => d.scene.getObjectByName(n)).filter(Boolean);
  for (const o of hide) o.visible = false;
  const [w, h] = d.size();
  d.renderer.setClearColor(0x00ff00, 1);
  const px = d.readPixels(0, 0, w, h);
  d.renderer.setClearColor(0x000000, 1);
  for (const o of hide) o.visible = true;
  const m = new Array(w * h);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    const i = ((h - 1 - y) * w + x) * 4;
    m[y * w + x] = px[i] > 40 || px[i + 2] > 40 || px[i + 1] < 200 ? 1 : 0;
  }
  return m;
});

/** Mean colours (sRGB bytes) of ours and the tile's in each band: the character where both show it, and the backdrop
 *  where neither does. */
const colours = (page: Page, ours: number[], tileMask: number[]) => page.evaluate(([w, h, ours, tileMask, bands]) => {
  const d = (window as unknown as Win).__cv.view.debug;
  const px = d.readPixels(0, 0, w, h);
  const t = (window as unknown as Win).__tile;
  const mean = (y0: number, y1: number, keep: (i: number) => boolean) => {
    const a = [0, 0, 0], b = [0, 0, 0];
    let n = 0;
    for (let y = Math.round(h * y0); y < Math.round(h * y1); y++) for (let x = 0; x < w; x++) {
      const i = y * w + x;
      if (!keep(i)) continue;
      const j = ((h - 1 - y) * w + x) * 4;
      for (let k = 0; k < 3; k++) { a[k] += px[j + k]; b[k] += t[i * 4 + k]; }
      n++;
    }
    return { n, ours: a.map((v) => Math.round(v / Math.max(1, n))), game: b.map((v) => Math.round(v / Math.max(1, n))) };
  };
  const out: Record<string, unknown> = {};
  for (const [name, y0, y1] of bands) out[name] = mean(y0, y1, (i) => !!(ours[i] && tileMask[i]));
  for (const [name, y0, y1] of [["backdropTop", 0, 0.3], ["backdropMiddle", 0.3, 0.7], ["backdropBottom", 0.7, 1]] as [string, number, number][]) out[name] = mean(y0, y1, (i) => !ours[i] && !tileMask[i]);
  return out;
}, [TILE[0], TILE[1], ours, tileMask, BANDS] as const);
const colourError = (c: Record<string, { ours: number[]; game: number[] }>) =>
  BANDS.reduce((s, [b]) => s + c[b].ours.reduce((t, v, k) => t + Math.abs(v - c[b].game[k]), 0) / 3, 0) / BANDS.length;

/** The mean colour difference (sRGB bytes) over 16 px cells of the top 70% where both show the character on 80% of the
 *  cell: the shading's place, not only the mean; and the spread (standard deviation) of the cells' brightness in each,
 *  the contrast (a flat render can sit near every cell's mean and still look nothing like the game). */
const cellError = (page: Page, ours: number[], tileMask: number[]) => page.evaluate(([w, h, ours, tileMask]) => {
  const d = (window as unknown as Win).__cv.view.debug;
  const px = d.readPixels(0, 0, w, h);
  const t = (window as unknown as Win).__tile;
  let err = 0, cells = 0;
  const la: number[] = [], lb: number[] = [];
  for (let cy = 0; cy + 16 <= Math.round(h * 0.7); cy += 16) for (let cx = 0; cx + 16 <= w; cx += 16) {
    const a = [0, 0, 0], b = [0, 0, 0];
    let n = 0;
    for (let y = cy; y < cy + 16; y++) for (let x = cx; x < cx + 16; x++) {
      const i = y * w + x;
      if (!ours[i] || !tileMask[i]) continue;
      const j = ((h - 1 - y) * w + x) * 4;
      for (let k = 0; k < 3; k++) { a[k] += px[j + k]; b[k] += t[i * 4 + k]; }
      n++;
    }
    if (n < 205) continue;
    err += (Math.abs(a[0] - b[0]) + Math.abs(a[1] - b[1]) + Math.abs(a[2] - b[2])) / (3 * n);
    la.push((0.2126 * a[0] + 0.7152 * a[1] + 0.0722 * a[2]) / n); lb.push((0.2126 * b[0] + 0.7152 * b[1] + 0.0722 * b[2]) / n);
    cells++;
  }
  const sd = (v: number[]) => { const m = v.reduce((x, y) => x + y, 0) / (v.length || 1); return Math.sqrt(v.reduce((x, y) => x + (y - m) ** 2, 0) / (v.length || 1)); };
  return { cells, error: cells ? err / cells : 0, spread: sd(la), gameSpread: sd(lb) };
}, [TILE[0], TILE[1], ours, tileMask] as const);

/** The best zoom x lift by silhouette overlap with the tile (top 70%: the tile's dark trousers key out with the backdrop). */
async function fitTile(page: Page, presetView: unknown, tileMask: number[], zooms: number[], lifts: number[]) {
  const rows = Math.round(TILE[1] * 0.7);
  const iou = (m: number[]) => {
    let a = 0, b = 0;
    for (let i = 0; i < TILE[0] * rows; i++) { if (m[i] && tileMask[i]) a++; if (m[i] || tileMask[i]) b++; }
    return b ? a / b : 0;
  };
  const tried: { zoom: number; lift: number; iou: number }[] = [];
  const at = async (zoom: number, lift: number) => {
    await setCamera(page, M.tileCamera(presetView, { zoom, lift }));
    const v = { zoom, lift, iou: iou(await mask(page)) };
    tried.push(v);
    return v;
  };
  const atDefault = await at(M.TILE_ZOOM, 0);
  let best = atDefault;
  for (const zoom of zooms) for (const lift of lifts) { const v = await at(zoom, lift); if (v.iou > best.iou) best = v; }
  for (const dz of [-0.02, -0.01, 0.01, 0.02]) for (const dl of [-0.025, 0, 0.025]) {
    const v = await at(+(best.zoom + dz).toFixed(3), +(best.lift + dl).toFixed(3));
    if (v.iou > best.iou) best = v;
  }
  return { best, atDefault, tried: tried.length };
}

test.describe("real presets (PC only)", () => {
  for (const [p, tile] of PRESETS) {
    test(`${p}: the tile camera fitted to ${tile}, colours, the creator's views, the collarbone`, async ({ page }) => {
      test.skip(!SPIKE || !existsSync(join(SPIKE, "assets", p, "scene.json")), `no ${p} in the spike`);
      mkdirSync(OUT, { recursive: true });
      const { presetView, tileMask, firstFrameMs } = await open(page, p, tile);
      await size(page, TILE[0], TILE[1]);
      const fit = await fitTile(page, presetView, tileMask, [0.94, 0.98, 1.02, 1.06, 1.1, 1.16, 1.22, 1.28], [-0.3, -0.25, -0.2, -0.15, -0.1, -0.05, 0, 0.05]);
      const cam = M.tileCamera(presetView, { zoom: fit.best.zoom, lift: fit.best.lift });
      await setCamera(page, cam);
      const ours = await mask(page);
      const c = await colours(page, ours, tileMask);
      const cells = await cellError(page, ours, tileMask);
      // the side-by-side size (twice the tile), lit
      await size(page, TILE[0] * 2, TILE[1] * 2);
      await setCamera(page, cam);
      await page.waitForTimeout(300);
      await page.locator("#host canvas").screenshot({ path: join(OUT, `${p}-tile-fitted.png`) });
      await setCamera(page, M.tileCamera(presetView));
      await page.waitForTimeout(300);
      await page.locator("#host canvas").screenshot({ path: join(OUT, `${p}-tile-default.png`) });
      // the creator's views in a launcher-sized panel
      await size(page, 480, 640);
      for (const v of ["body", "head", "eyes"]) {
        await page.evaluate((v) => (window as unknown as Win).__cv.set({ view: v, yaw: 0 }), v);
        await page.waitForTimeout(700);
        await page.locator("#host canvas").screenshot({ path: join(OUT, `${p}-panel-${v}.png`) });
      }
      // the collarbone, front and close, lit and in the debug modes (the study's seam where the head meets the body)
      const close = { position: [0, 1.43, 0.75], target: [0, 1.42, 0], fov: 30 };
      for (const mode of [null, "normal", "vnormal", "nmap", "albedo", "tint", "params", "uv"]) {
        await page.evaluate(([c, mode]) => { const d = (window as unknown as Win).__cv.view.debug; d.setDebug(mode); d.setCamera(c); }, [close, mode] as const);
        await page.waitForTimeout(300);
        await page.locator("#host canvas").screenshot({ path: join(OUT, `${p}-collarbone-${mode ?? "lit"}.png`) });
      }
      const st = await page.evaluate(() => (window as unknown as Win).__cv.view.debug.stats());
      writeFileSync(join(OUT, `${p}-metrics.json`), JSON.stringify({
        preset: p, tile, firstFrameMs, look: LOOK, gpu: st.gpu.renderer, parts: st.parts.map((x: { slot: string }) => x.slot), programs: st.programs,
        fit, colours: c, colourError: colourError(c as any), cells,
      }, null, 1));
      expect(st.ready).toBe(true);
      expect(fit.best.iou).toBeGreaterThan(0.5);
    });
  }

  test("lighting: one search against the three tiles (tone mapping, exposure, key, ambient, environment)", async ({ browser }) => {
    test.skip(!process.env.KILN_CHAR3D_SEARCH || !SPIKE, "runs when asked: KILN_CHAR3D_SEARCH=1 (and KILN_CHAR3D_SPIKE)");
    mkdirSync(OUT, { recursive: true });
    const views = [];
    for (const [p, tile] of PRESETS) {
      const page = await browser.newPage();
      const o = await open(page, p, tile);
      await size(page, TILE[0], TILE[1]);
      const fit = await fitTile(page, o.presetView, o.tileMask, [0.98, 1.02, 1.06, 1.1], [-0.25, -0.2, -0.15, -0.1]);
      await setCamera(page, M.tileCamera(o.presetView, { zoom: fit.best.zoom, lift: fit.best.lift }));
      views.push({ p, page, tileMask: o.tileMask, ours: await mask(page), fit: fit.best });
    }
    type P = { toneMapping: number; exposure: number; key: string; keyIntensity: number; keyAt: number[]; sky: string; ambient: number; env: number; rim: number };
    const apply = (page: Page, q: P) => page.evaluate((q) => {
      const d = (window as unknown as Win).__cv.view.debug, sc = d.scene;
      d.renderer.toneMapping = q.toneMapping; d.renderer.toneMappingExposure = q.exposure;
      const key = sc.getObjectByName("key"); key.color.set(q.key); key.intensity = q.keyIntensity; key.position.set(...q.keyAt);
      const amb = sc.getObjectByName("ambient"); amb.color.set(q.sky); amb.intensity = q.ambient;
      sc.getObjectByName("rim").intensity = q.rim;
      sc.environmentIntensity = q.env;
    }, q);
    const score = async (q: P) => {
      let e = 0;
      for (const v of views) {
        await apply(v.page, q);
        const c = await cellError(v.page, v.ours, v.tileMask);
        e += c.error + Math.abs(c.spread - c.gameSpread);
      }
      return e / views.length;
    };
    // the start: stage.js LOOK as it is (read from the mounted stage)
    let best: P = await views[0].page.evaluate(() => {
      const d = (window as unknown as Win).__cv.view.debug, sc = d.scene;
      const key = sc.getObjectByName("key"), amb = sc.getObjectByName("ambient");
      return { toneMapping: d.renderer.toneMapping, exposure: d.renderer.toneMappingExposure, key: `#${key.color.getHexString()}`, keyIntensity: key.intensity,
        keyAt: key.position.toArray(), sky: `#${amb.color.getHexString()}`, ambient: amb.intensity, env: sc.environmentIntensity, rim: sc.getObjectByName("rim").intensity };
    });
    const start = await score(best);
    let bestE = start;
    // KILN_CHAR3D_CANDIDATES: score the given looks (a JSON list of the P fields) and draw each, instead of searching
    const cands: P[] | null = process.env.KILN_CHAR3D_CANDIDATES ? JSON.parse(process.env.KILN_CHAR3D_CANDIDATES) : null;
    if (cands) {
      const out = [];
      for (let i = 0; i < cands.length; i++) {
        const q = { ...best, ...cands[i] };
        const per: Record<string, unknown> = {};
        let e = 0;
        for (const v of views) {
          await apply(v.page, q);
          const c = await cellError(v.page, v.ours, v.tileMask);
          e += c.error + Math.abs(c.spread - c.gameSpread);
          per[v.p] = { cells: c, colours: await colours(v.page, v.ours, v.tileMask) };
          await v.page.locator("#host canvas").screenshot({ path: join(OUT, `${v.p}-cand${i}.png`) });
        }
        out.push({ i, look: q, score: +(e / views.length).toFixed(2), per });
      }
      writeFileSync(join(OUT, "candidates.json"), JSON.stringify(out, null, 1));
      for (const v of views) await v.page.close();
      return;
    }
    const grid: Record<keyof P, (string | number | number[])[]> = {
      toneMapping: [4, 7, 6],
      exposure: [0.8, 0.9, 1, 1.1, 1.2, 1.35, 1.5, 1.7, 1.9, 2.2, 2.5],
      key: ["#ffc2ae", "#ffcabb", "#ffd2c8", "#ffd6d6", "#ffdce4", "#fbe0f0", "#ffe8e0", "#fff4ee"],
      keyIntensity: [1.5, 2, 2.5, 3, 3.5, 4.5],
      keyAt: [[-1.4, 2.6, 2.4], [1.4, 2.6, 2.4], [-2.4, 2.0, 1.2], [2.4, 2.0, 1.2], [0, 2.8, 2.8], [-0.8, 1.8, 3]],
      sky: ["#8a74c4", "#9a86d4", "#a898e0", "#b8aee8", "#c4b8f0", "#d0c8f8", "#8090e0", "#a0b0f0"],
      ambient: [0.25, 0.5, 0.9, 1.3, 1.8, 2.4],
      env: [0.2, 0.45, 0.8, 1.2, 1.6],
      rim: [0.3, 0.6, 1.1, 1.6, 2.2],
    };
    const log: { round: number; param: string; value: unknown; error: number }[] = [];
    for (let round = 0; round < 2; round++) {
      for (const k of Object.keys(grid) as (keyof P)[]) {
        for (const val of grid[k]) {
          if (JSON.stringify(val) === JSON.stringify(best[k])) continue;
          const q = { ...best, [k]: val } as P;
          const e = await score(q);
          log.push({ round, param: k, value: val, error: +e.toFixed(2) });
          if (e < bestE) { bestE = e; best = q; }
        }
      }
    }
    const per: Record<string, unknown> = {};
    for (const v of views) {
      await apply(v.page, best);
      per[v.p] = { fit: v.fit, colours: await colours(v.page, v.ours, v.tileMask), cells: await cellError(v.page, v.ours, v.tileMask) };
      await size(v.page, TILE[0] * 2, TILE[1] * 2);
      await setCamera(v.page, M.tileCamera((F.viewOf(JSON.parse(readFileSync(join(SPIKE, "assets", v.p, "scene.json"), "utf8")).views.characterCustomizationPregame.presetView)), { zoom: v.fit.zoom, lift: v.fit.lift }));
      await v.page.waitForTimeout(300);
      await v.page.locator("#host canvas").screenshot({ path: join(OUT, `${v.p}-tile-search.png`) });
      await v.page.close();
    }
    writeFileSync(join(OUT, "search.json"), JSON.stringify({ start: +start.toFixed(2), best, bestError: +bestE.toFixed(2), per, log }, null, 1));
    expect(bestE).toBeLessThanOrEqual(start);
  });

  const ART = process.env.KILN_CHAR3D_ART ?? "";
  const DRAWS = process.env.KILN_CHAR3D_DRAWS ? JSON.parse(readFileSync(process.env.KILN_CHAR3D_DRAWS, "utf8")) as { n: number; id: string; model: any }[] : [];
  for (let n = 1; n <= 25; n++) {
    test(`lane 1's art: creator preset ${n} from format 1 with lane 3's look, next to its tile`, async ({ page }) => {
      const d = DRAWS.find((x) => x.n === n);
      test.skip(!ART || !d?.model || !SPIKE, "needs KILN_CHAR3D_ART, KILN_CHAR3D_DRAWS (tests/char3d/real-draws.ts) and KILN_CHAR3D_SPIKE");
      mkdirSync(OUT, { recursive: true });
      const root = resolve(ART);
      const seen = { ktx2: 0, webp: 0, other: 0 };
      await page.route("**/real-client/**", (route) => {
        const rel = decodeURIComponent(new URL(route.request().url()).pathname).split("/real-client/")[1] ?? "";
        const file = resolve(root, rel);
        if (!file.startsWith(root + sep) || !existsSync(file)) return route.fulfill({ status: 404, body: "" });
        if (rel.endsWith(".ktx2")) seen.ktx2++; else if (rel.endsWith(".webp")) seen.webp++; else seen.other++;
        return route.fulfill({ status: 200, body: readFileSync(file), contentType: rel.endsWith(".json") ? "application/json" : rel.endsWith(".webp") ? "image/webp" : "application/octet-stream" });
      });
      const tiles = readdirSync(join(SPIKE, "game-previews")).filter((f) => f.startsWith(`preset${String(n).padStart(2, "0")}-`));
      if (tiles[0]) await page.route("**/real-tile.png", (route) => route.fulfill({ status: 200, body: readFileSync(join(SPIKE, "game-previews", tiles[0])), contentType: "image/png" }));
      const raw = JSON.parse(readFileSync(join(root, "index.json"), "utf8"));
      const presetView = F.viewOf(raw.views.pregame.presetView);
      await page.goto("/tests/char3d/page.html");
      await page.evaluate(async () => { (window as unknown as Win).__kit = await import(/* @vite-ignore */ "/tests/char3d/kit.js"); });
      const msgs: string[] = [];
      page.on("console", (m) => { if (m.type() === "warning" || m.type() === "error") msgs.push(m.text().slice(0, 300)); });
      const t0 = Date.now();
      await page.evaluate(async ({ model, look }) => {
        const w = window as unknown as Win;
        w.__cv = w.__kit.mountFixture(document.getElementById("host"), { base: "/real-client/", index: "index.json", scene: { model, modelState: "ready" }, options: look ? { look } : {} });
        await w.__cv.ready;
      }, { model: d!.model, look: LOOK });
      const firstFrameMs = Date.now() - t0;
      let fit = null, cells = null;
      if (tiles[0]) {
        const tileMask: number[] = await page.evaluate(async ([w, h]) => {
          const img = new Image(); img.src = "/real-tile.png"; await img.decode();
          const c = document.createElement("canvas"); c.width = w; c.height = h;
          const g = c.getContext("2d")!; g.drawImage(img, 0, 0, w, h);
          const dd = g.getImageData(0, 0, w, h).data;
          (window as unknown as Win).__tile = dd;
          const m = new Array(w * h);
          for (let i = 0; i < w * h; i++) m[i] = dd[i * 4] + dd[i * 4 + 1] > 1.25 * dd[i * 4 + 2] + 30 ? 1 : 0;
          return m;
        }, TILE);
        await size(page, TILE[0], TILE[1]);
        await setCamera(page, M.tileCamera(presetView));
        const ours = await mask(page);
        const rows = Math.round(TILE[1] * 0.7);
        let a = 0, b = 0;
        for (let i = 0; i < TILE[0] * rows; i++) { if (ours[i] && tileMask[i]) a++; if (ours[i] || tileMask[i]) b++; }
        fit = { zoom: M.TILE_ZOOM, lift: M.TILE_LIFT, iou: b ? a / b : 0 };
        cells = await cellError(page, ours, tileMask);
      }
      await size(page, TILE[0] * 2, TILE[1] * 2);
      await setCamera(page, M.tileCamera(presetView));
      await page.waitForTimeout(300);
      const nn = String(n).padStart(2, "0");
      await page.locator("#host canvas").screenshot({ path: join(OUT, `art-${nn}.png`) });
      await size(page, 480, 640);
      await page.evaluate(() => (window as unknown as Win).__cv.set({ view: "body", yaw: 0 }));
      await page.waitForTimeout(500);
      await page.locator("#host canvas").screenshot({ path: join(OUT, `art-${nn}-body.png`) });
      if ([1, 2, 5].includes(n)) {  // the collarbone seam over lane 1's art (KTX2 or WebP, as the GPU takes them)
        const close = { position: [0, 1.43, 0.75], target: [0, 1.42, 0], fov: 30 };
        for (const mode of [null, "normal", "vnormal", "nmap", "uv"]) {
          await page.evaluate(([c, mode]) => { const dd = (window as unknown as Win).__cv.view.debug; dd.setDebug(mode); dd.setCamera(c); }, [close, mode] as const);
          await page.waitForTimeout(300);
          await page.locator("#host canvas").screenshot({ path: join(OUT, `art-${nn}-collarbone-${mode ?? "lit"}.png`) });
        }
        await page.evaluate(() => (window as unknown as Win).__cv.view.debug.setDebug(null));
      }
      const st = await page.evaluate(() => (window as unknown as Win).__cv.view.debug.stats());
      writeFileSync(join(OUT, `art-${nn}.json`), JSON.stringify({
        n, id: d!.id, tile: tiles[0] ?? null, gender: d!.model.gender, firstFrameMs, fit, cells, files: seen, textures: st.textures, gpu: st.gpu,
        parts: st.parts.map((x: { slot: string; meshes: string[] }) => `${x.slot}:${x.meshes.length}`), memory: st.memory, programs: st.programs, warnings: msgs,
      }, null, 1));
      expect(st.ready).toBe(true);
      expect(st.parts.length).toBeGreaterThan(8);
    });
  }
});

// ---- the fidelity test (lane char3d-fidelity) ----
// All 25 creator presets, each drawn as the launcher draws it (lane 1's art, lane 3's resolver: tests/char3d/real-draws.ts,
// the view with stage.js LOOK) from the tile camera (presetView framed as the tiles: maths.js tileCamera), and scored
// against the game's own picture of it: the preset tile of the editor art (looks/preset/<id>.webp, KILN_CHAR3D_TILES).
// Scores (tests/char3d/fidelity.js): colour (delta E of 8 px cells), SSIM, silhouette IoU; thresholds THRESHOLDS, which the
// tuned look passes. Artefacts under KILN_CHAR3D_OUT: side-by-side/NN.png (ours | game), fidelity.json, and with
// KILN_CHAR3D_DEBUGVIEWS (e.g. "albedo,params") the material's debug views, with KILN_CHAR3D_MASKS=1 both masks.
const TILES = process.env.KILN_CHAR3D_TILES ?? "";
const DEBUG_VIEWS = (process.env.KILN_CHAR3D_DEBUGVIEWS ?? "").split(",").filter(Boolean);
const FIDELITY_ONLY = (process.env.KILN_CHAR3D_PRESETS ?? "").split(",").filter(Boolean).map(Number);

type Score = { colour: number; ssim: number; iou: number; dL: number; da: number; db: number; cells: number; pixels: number };

/** Serves lane 1's art (/real-client/...) and the game's tiles (/real-tiles/<id>.webp) from the PC's folders. */
async function serveArt(page: Page, art: string, tiles: string) {
  const root = resolve(art), troot = resolve(tiles);
  const seen = { ktx2: 0, webp: 0, other: 0 };
  await page.route("**/real-client/**", (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).split("/real-client/")[1] ?? "";
    const file = resolve(root, rel);
    if (!file.startsWith(root + sep) || !existsSync(file)) return route.fulfill({ status: 404, body: "" });
    if (rel.endsWith(".ktx2")) seen.ktx2++; else if (rel.endsWith(".webp")) seen.webp++; else seen.other++;
    return route.fulfill({ status: 200, body: readFileSync(file), contentType: rel.endsWith(".json") ? "application/json" : rel.endsWith(".webp") ? "image/webp" : "application/octet-stream" });
  });
  await page.route("**/real-tiles/**", (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).split("/real-tiles/")[1] ?? "";
    const file = resolve(troot, rel);
    if (!file.startsWith(troot + sep) || !existsSync(file)) return route.fulfill({ status: 404, body: "" });
    return route.fulfill({ status: 200, body: readFileSync(file), contentType: "image/webp" });
  });
  await page.goto("/tests/char3d/page.html");
  await page.evaluate(async () => {
    const w = window as any;
    w.__kit = await import(/* @vite-ignore */ "/tests/char3d/kit.js");
    w.__fid = await import(/* @vite-ignore */ "/tests/char3d/fidelity.js");
  });
  return seen;
}

/**
 * In the page: mounts a fresh view over `model`, draws it from `cam` at twice the tile's size, averages it down, and scores
 * it against the tile at `tileUrl`. Returns the score, the side-by-side picture (a PNG data URL), the first frame's time,
 * the view's stats and the asked debug views; the view is disposed after.
 */
const drawAndScore = (page: Page, a: { model: any; cam: Cam; tileUrl: string; look: any; label: string; debugViews: string[]; masks: boolean; keep?: boolean }) =>
  page.evaluate(async ({ model, cam, tileUrl, look, label, debugViews, masks, keep }) => {
    const w = window as any, F = w.__fid;
    const W = 512, H = 736, T = [256, 368];
    const host = document.getElementById("host")!;
    host.style.width = `${W}px`; host.style.height = `${H}px`;
    w.__cv?.view.dispose();
    const t0 = performance.now();
    const cv = w.__kit.mountFixture(host, { base: "/real-client/", index: "index.json", scene: { model, modelState: "ready" }, options: look ? { look } : {} });
    w.__cv = cv;
    await cv.ready;
    const d = cv.view.debug;
    await d.drawn();  // the whole look on the stage (never a fixed wait: a slow fetch outlasts it)
    const firstFrameMs = Math.round(performance.now() - t0);
    cv.view.resize(W, H, 1);
    d.setCamera(cam);
    await d.drawn();
    const t1 = performance.now();
    const lit = F.flipRows(Uint8Array.from(d.readPixels(0, 0, W, H)), W, H);
    const drawMs = Math.round(performance.now() - t1);
    // our silhouette: the backdrop and the floor hidden, a green clear
    const hide = ["backdrop", "floor"].map((n) => d.scene.getObjectByName(n)).filter(Boolean);
    for (const o of hide) o.visible = false;
    d.renderer.setClearColor(0x00ff00, 1);
    const g = F.flipRows(Uint8Array.from(d.readPixels(0, 0, W, H)), W, H);
    d.renderer.setClearColor(0x000000, 1);
    for (const o of hide) o.visible = true;
    const m2 = new Uint8Array(W * H);
    for (let i = 0; i < W * H; i++) m2[i] = g[i * 4] > 40 || g[i * 4 + 2] > 40 || g[i * 4 + 1] < 200 ? 1 : 0;
    const ours = F.downsample(lit, W, H, 2), oursMask = F.downsampleMask(m2, W, H, 2);
    // the game's tile
    const img = new Image(); img.src = tileUrl; await img.decode();
    const c = document.createElement("canvas"); c.width = img.naturalWidth; c.height = img.naturalHeight;
    const cx = c.getContext("2d", { willReadFrequently: true })!; cx.drawImage(img, 0, 0);
    const game = F.padTo(cx.getImageData(0, 0, c.width, c.height).data, c.width, c.height, T[0], T[1]);
    const gameMask = F.tileMask(game, T[0], T[1]);
    const score = F.compare(ours, game, oursMask, gameMask, T[0], T[1]);
    // ours | game, at twice the tile's size, with the scores above
    const picture = (px: Uint8ClampedArray, pw: number, ph: number) => { const k = document.createElement("canvas"); k.width = pw; k.height = ph; k.getContext("2d")!.putImageData(new ImageData(new Uint8ClampedArray(px), pw, ph), 0, 0); return k; };
    const sb = document.createElement("canvas"); sb.width = 2 * W; sb.height = H + 26;
    const sx = sb.getContext("2d")!;
    sx.fillStyle = "#111"; sx.fillRect(0, 0, sb.width, sb.height);
    sx.drawImage(picture(lit, W, H), 0, 26);
    sx.imageSmoothingQuality = "high"; sx.drawImage(img, W, 26, W, Math.round(H * img.naturalHeight / T[1]));
    sx.fillStyle = "#ffd36b"; sx.font = "15px sans-serif";
    sx.fillText(`ours  ${label}`, 8, 18);
    sx.fillText(`game   colour ${score.colour.toFixed(2)}  ssim ${score.ssim.toFixed(3)}  iou ${score.iou.toFixed(3)}`, W + 8, 18);
    const out: Record<string, string> = { sideBySide: sb.toDataURL("image/png") };
    if (masks) {
      const tint = (px: Uint8ClampedArray, m: Uint8Array) => { const o = new Uint8ClampedArray(px); for (let i = 0; i < m.length; i++) if (!m[i]) { o[i * 4] = o[i * 4] / 4; o[i * 4 + 1] = o[i * 4 + 1] / 4 + 90; o[i * 4 + 2] = o[i * 4 + 2] / 4; } return o; };
      const mk = document.createElement("canvas"); mk.width = 2 * T[0]; mk.height = T[1];
      const mx = mk.getContext("2d")!;
      mx.drawImage(picture(tint(ours, oursMask), T[0], T[1]), 0, 0); mx.drawImage(picture(tint(game, gameMask), T[0], T[1]), T[0], 0);
      out.masks = mk.toDataURL("image/png");
    }
    for (const mode of debugViews) {
      d.setDebug(mode);
      out[`debug-${mode}`] = picture(F.flipRows(Uint8Array.from(d.readPixels(0, 0, W, H)), W, H), W, H).toDataURL("image/png");
    }
    d.setDebug(null);
    const st = d.stats();
    const info = { textures: st.textures, memory: st.memory, programs: st.programs, gpu: st.gpu.renderer, parts: st.parts.map((p: any) => `${p.slot}:${p.meshes.length}`), reports: st.reports };
    if (!keep) { cv.view.dispose(); w.__cv = null; }
    return { score, firstFrameMs, drawMs, out, info };
  }, { ...a, keep: !!a.keep });

const png = (dataUrl: string) => Buffer.from(dataUrl.slice(dataUrl.indexOf(",") + 1), "base64");
const mean = (v: number[]) => v.reduce((x, y) => x + y, 0) / (v.length || 1);

test.describe("fidelity (PC only)", () => {
  test("the 25 creator presets against the game's own tiles: colour, SSIM, framing", async ({ page }) => {
    const ART = process.env.KILN_CHAR3D_ART ?? "";
    const DRAWS = process.env.KILN_CHAR3D_DRAWS ? JSON.parse(readFileSync(process.env.KILN_CHAR3D_DRAWS, "utf8")) as { n: number; id: string; gender: string; model: any }[] : [];
    test.skip(!ART || !DRAWS.length || !TILES, "needs KILN_CHAR3D_ART, KILN_CHAR3D_DRAWS (tests/char3d/real-draws.ts) and KILN_CHAR3D_TILES");
    test.setTimeout(3_600_000);
    mkdirSync(join(OUT, "side-by-side"), { recursive: true });
    if (DEBUG_VIEWS.length) mkdirSync(join(OUT, "debug"), { recursive: true });
    if (process.env.KILN_CHAR3D_MASKS) mkdirSync(join(OUT, "masks"), { recursive: true });
    const seen = await serveArt(page, ART, TILES);
    const raw = JSON.parse(readFileSync(join(ART, "index.json"), "utf8"));
    const presetView = F.viewOf(raw.views.pregame.presetView);
    const cam = M.tileCamera(presetView);
    const rows: Record<string, unknown>[] = [];
    for (const d of DRAWS.filter((x) => x.model && (!FIDELITY_ONLY.length || FIDELITY_ONLY.includes(x.n))).sort((a, b) => a.n - b.n)) {
      const nn = String(d.n).padStart(2, "0");
      expect(existsSync(join(TILES, `${d.id}.webp`)), `the game's tile of preset ${d.n} (${d.id})`).toBe(true);
      const r = await drawAndScore(page, { model: d.model, cam, tileUrl: `/real-tiles/${d.id}.webp`, look: LOOK, label: `preset ${nn} (${d.gender})`, debugViews: DEBUG_VIEWS, masks: !!process.env.KILN_CHAR3D_MASKS });
      writeFileSync(join(OUT, "side-by-side", `${nn}.png`), png(r.out.sideBySide));
      if (r.out.masks) writeFileSync(join(OUT, "masks", `${nn}.png`), png(r.out.masks));
      for (const m of DEBUG_VIEWS) writeFileSync(join(OUT, "debug", `${nn}-${m}.png`), png(r.out[`debug-${m}`]));
      rows.push({ n: d.n, id: d.id, gender: d.gender, ...r.score, firstFrameMs: r.firstFrameMs, drawMs: r.drawMs, ...r.info });
      console.log(`preset ${nn} ${d.gender.padEnd(6)} colour ${r.score.colour.toFixed(2)} ssim ${r.score.ssim.toFixed(3)} iou ${r.score.iou.toFixed(3)} dL ${r.score.dL.toFixed(1)} da ${r.score.da.toFixed(1)} db ${r.score.db.toFixed(1)}`);
    }
    const col = rows.map((r) => r.colour as number), ss = rows.map((r) => r.ssim as number), io = rows.map((r) => r.iou as number);
    const summary = {
      presets: rows.length, look: LOOK, files: seen,
      colour: { mean: +mean(col).toFixed(3), worst: Math.max(...col) }, ssim: { mean: +mean(ss).toFixed(4), worst: Math.min(...ss) },
      iou: { mean: +mean(io).toFixed(4), worst: Math.min(...io) },
      female: { colour: +mean(rows.filter((r) => r.gender === "female").map((r) => r.colour as number)).toFixed(3), ssim: +mean(rows.filter((r) => r.gender === "female").map((r) => r.ssim as number)).toFixed(4) },
      male: { colour: +mean(rows.filter((r) => r.gender === "male").map((r) => r.colour as number)).toFixed(3), ssim: +mean(rows.filter((r) => r.gender === "male").map((r) => r.ssim as number)).toFixed(4) },
      thresholds: FID.THRESHOLDS,
    };
    writeFileSync(join(OUT, "fidelity.json"), JSON.stringify({ summary, rows }, null, 1));
    console.log(`fidelity: colour mean ${summary.colour.mean} worst ${summary.colour.worst}; ssim mean ${summary.ssim.mean} worst ${summary.ssim.worst}; iou mean ${summary.iou.mean} worst ${summary.iou.worst}`);
    expect(rows.length).toBe(FIDELITY_ONLY.length || 25);
    if (!FIDELITY_ONLY.length && !LOOK) {  // the shipped look, all 25: the thresholds it was tuned to
      const T = FID.THRESHOLDS;
      for (const r of rows) {
        expect(r.colour as number, `preset ${r.n} colour`).toBeLessThanOrEqual(T.colourWorst);
        expect(r.ssim as number, `preset ${r.n} ssim`).toBeGreaterThanOrEqual(T.ssimWorst);
        expect(r.iou as number, `preset ${r.n} iou`).toBeGreaterThanOrEqual(T.iouWorst);
      }
      expect(summary.colour.mean).toBeLessThanOrEqual(T.colourMean);
      expect(summary.ssim.mean).toBeGreaterThanOrEqual(T.ssimMean);
    }
  });
});

// The lighting search's input (KILN_CHAR3D_BASIS: a JSON list of {name, patch} LOOK overrides, each one light alone):
// per preset, the character drawn once per light into a linear float target from the tile camera, plus the game's tile,
// its mask and our tone-mapped picture under the current LOOK. Light adds up, so out/char3d-fidelity's search
// (tools/search.py) scores any mix of these lights' colours and strengths, the exposure and the tone curve without
// drawing again, then the fidelity test above draws the chosen look for real. Raw float32 / uint8 files, PC only.
test.describe("lighting basis (PC only)", () => {
  test("each light alone over the 25 creator presets, linear", async ({ page }) => {
    const ART = process.env.KILN_CHAR3D_ART ?? "";
    const BASIS = process.env.KILN_CHAR3D_BASIS ? JSON.parse(readFileSync(process.env.KILN_CHAR3D_BASIS, "utf8")) as { name: string; patch: any }[] : [];
    const DRAWS = process.env.KILN_CHAR3D_DRAWS ? JSON.parse(readFileSync(process.env.KILN_CHAR3D_DRAWS, "utf8")) as { n: number; id: string; gender: string; model: any }[] : [];
    test.skip(!ART || !DRAWS.length || !TILES || !BASIS.length, "runs when asked: KILN_CHAR3D_BASIS (with the fidelity test's inputs)");
    test.setTimeout(7_200_000);
    await serveArt(page, ART, TILES);
    const raw = JSON.parse(readFileSync(join(ART, "index.json"), "utf8"));
    const cam = M.tileCamera(F.viewOf(raw.views.pregame.presetView));
    for (const d of DRAWS.filter((x) => x.model && (!FIDELITY_ONLY.length || FIDELITY_ONLY.includes(x.n))).sort((a, b) => a.n - b.n)) {
      const nn = String(d.n).padStart(2, "0"), dir = join(OUT, "basis", nn);
      mkdirSync(dir, { recursive: true });
      const r = await drawAndScore(page, { model: d.model, cam, tileUrl: `/real-tiles/${d.id}.webp`, look: LOOK, label: nn, debugViews: [], masks: false, keep: true });
      // the tile, its mask and our picture (top row first, 256 x 368), from the page's fidelity module
      const fixed = await page.evaluate(async ({ tileUrl }) => {
        const w = window as any, F = w.__fid, d = w.__cv.view.debug;
        const img = new Image(); img.src = tileUrl; await img.decode();
        const c = document.createElement("canvas"); c.width = img.naturalWidth; c.height = img.naturalHeight;
        const cx = c.getContext("2d", { willReadFrequently: true })!; cx.drawImage(img, 0, 0);
        const game = F.padTo(cx.getImageData(0, 0, c.width, c.height).data, c.width, c.height, 256, 368);
        const ours = F.downsample(F.flipRows(Uint8Array.from(d.readPixels(0, 0, 512, 736)), 512, 736), 512, 736, 2);
        const b64 = (u8: Uint8Array) => { let s = ""; for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode(...u8.subarray(i, i + 0x8000)); return btoa(s); };
        return { game: b64(new Uint8Array(game.buffer)), mask: b64(F.tileMask(game, 256, 368)), ours: b64(new Uint8Array(ours.buffer)) };
      }, { tileUrl: `/real-tiles/${d.id}.webp` });
      writeFileSync(join(dir, "game.u8"), Buffer.from(fixed.game, "base64"));
      writeFileSync(join(dir, "gamemask.u8"), Buffer.from(fixed.mask, "base64"));
      writeFileSync(join(dir, "ours.u8"), Buffer.from(fixed.ours, "base64"));
      for (const b of BASIS) {
        const f32 = await page.evaluate(({ patch }) => {
          const w = window as any, d = w.__cv.view.debug;
          d.setLook(patch);
          const px: Float32Array = w.__kit.renderLinear(d, 512, 736, 2);
          const u8 = new Uint8Array(px.buffer);
          let s = ""; for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode(...u8.subarray(i, i + 0x8000));
          return btoa(s);
        }, { patch: b.patch });
        writeFileSync(join(dir, `${b.name}.f32`), Buffer.from(f32, "base64"));
      }
      await page.evaluate(() => { const w = window as any; w.__cv.view.dispose(); w.__cv = null; });
      writeFileSync(join(dir, "meta.json"), JSON.stringify({ n: d.n, id: d.id, gender: d.gender, size: [256, 368], score: r.score, bases: BASIS.map((b) => b.name), look: LOOK }));
      console.log(`basis ${nn}: ${BASIS.length} lights`);
    }
  });
});

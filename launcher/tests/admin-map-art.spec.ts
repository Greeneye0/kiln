// The admin map's own art from the host's asset API where the host has none (0.2.0-dev.33.18; src/admin/map/artSource.ts,
// AdminHost.mapArtRoot): a Kilnwarden on a rented server, a launcher without the game.
//   - no map art and a host that makes none (canExtract: false): the relief, the tiles, the markers, their icons and
//     texts come from the host's root at the server's game build; tiles only as the view needs them (and none once the
//     relief covers them); every file at that build's URL; never a font;
//   - the host's own art always wins: the hosted art is never asked;
//   - a build the API has no art for goes to the one it has: the page draws that and says so in one short line;
//   - a host that makes its own art (the launcher with the game) is waited for ("Preparing map art…"), nothing hosted
//     is downloaded;
//   - the API not answering: one short line with "Retry", which draws the hosted art once the API answers again;
//   - hosted pictures (tiles, panel icons) go without cookies (anonymous CORS) and without a referrer.
// Synthetic art only (flat PNG and SVG pictures, a gzip of zero heights, made here): no game art, no game fonts. The
// asset API is the test's own (page.route), never the network: every request to it is answered here. Playwright does
// not route the request a fulfilled redirect leads to, so the API's redirect to another build is played by the page's
// fetch (an init script asks the build the API would redirect to, as the browser does after a 302); the redirect itself
// is services/asset-api's test, the pinning unit/admin-map-art.test.ts's.
// SHOTS_DIR set: a screenshot before (no art, a host that makes none and has no hosted root: what such a host showed
// until now) and after (the hosted art) goes there.
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";
import { deflateSync, gzipSync } from "node:zlib";
import { kapServer } from "./fixtures/kapServer";

const MAP = "/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/map";
const LOAD = { timeout: 30_000 };
const API = "https://assets.kiln.nexus/v1/";
const BUILD = "1326332";
const CORS = { "Access-Control-Allow-Origin": "*", "Access-Control-Expose-Headers": "ETag, Kiln-Asset-Build, Kiln-Asset-Fallback" };
const ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40"><rect x="3" y="3" width="34" height="34" fill="#ffc75f" stroke="#27190d" stroke-width="3"/></svg>';
/** A hosted tile: one flat colour the test can tell from the local art's. */
const HOSTED_TILE = '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"><rect width="256" height="256" fill="#2f5d73"/></svg>';
const LOCAL_TILE = '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"><rect width="256" height="256" fill="#302d26"/></svg>';

// ------------------------------------------------------------------------------------------- synthetic relief data
const CRC = (() => {
  const t = new Int32Array(256);
  for (let n = 0; n < 256; n++) { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; t[n] = c; }
  return t;
})();
function crc32(b: Buffer): number {
  let c = -1;
  for (const x of b) c = CRC[(c ^ x) & 0xff]! ^ (c >>> 8);
  return (c ^ -1) >>> 0;
}
function chunk(type: string, data: Buffer): Buffer {
  const head = Buffer.alloc(4);
  head.writeUInt32BE(data.length);
  const body = Buffer.concat([Buffer.from(type, "ascii"), data]);
  const crc = Buffer.alloc(4);
  crc.writeUInt32BE(crc32(body));
  return Buffer.concat([head, body, crc]);
}
/** A flat PNG (grey or RGB, 8 bits), `size` square: the relief's detail (1024², grey) and Shroud (512², RG) tiles. */
function png(size: number, value: number[]): Buffer {
  const ch = value.length;
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(size, 0);
  ihdr.writeUInt32BE(size, 4);
  ihdr[8] = 8;
  ihdr[9] = ch === 1 ? 0 : 2;
  const row = Buffer.alloc(1 + size * ch);
  for (let i = 0; i < size; i++) for (let c = 0; c < ch; c++) row[1 + i * ch + c] = value[c]!;
  const raw = Buffer.concat(Array.from({ length: size }, () => row));
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", ihdr), chunk("IDAT", deflateSync(raw)), chunk("IEND", Buffer.alloc(0))]);
}
const DETAIL = png(1024, [128]);
const FOG = png(512, [0, 0, 0]);
/** gpu/base.bin: the gzip of 1280² u16 heights (all at 1/4 of the range). */
const BASE = gzipSync(Buffer.alloc(1280 * 1280 * 2, 0x40));

const MARKERS = {
  format: 1, source: "game", build: BUILD, lang: "en-US", langs: [{ code: "en-US", name: "English" }, { code: "de-DE", name: "Deutsch" }], world: 10240,
  cats: [{ id: "chests-gold", group: "Chests", label: "Gold Chests", icon: "g-icon_chest-gold.webp", on: true, count: 1 }],
  points: [[0, 5120, 5120, 50, "A hosted chest", "", 20, ""]],
  labels: [["Hosted highlands", 5120, 5270, 1]],
};

/** The test's asset API: the map art at BUILD only (a request at any other build is a 404 here; the redirect is played
 *  by fetchRedirects). Every request is kept as "METHOD /path". */
async function assetApi(page: Page, asked: string[]) {
  await page.route(`${API}**`, (route) => {
    const req = route.request();
    const url = new URL(req.url());
    asked.push(`${req.method()} ${url.pathname}`);
    const m = new RegExp(`^/v1/map-art/${BUILD}/(.+)$`).exec(url.pathname);
    const headers = { ...CORS, "Kiln-Asset-Build": BUILD, "Cache-Control": "public, max-age=31536000, immutable" };
    if (!m) return route.fulfill({ status: 404, headers: CORS, contentType: "application/json", body: '{"error":"not_found"}' });
    const file = m[1]!;
    if (file === "gpu/base.bin") return route.fulfill({ headers, contentType: "application/octet-stream", body: BASE });
    if (/^gpu\/d\/\d_\d\.webp$/.test(file)) return route.fulfill({ headers, contentType: "image/png", body: DETAIL });
    if (/^gpu\/f\/\d_\d\.webp$/.test(file)) return route.fulfill({ headers, contentType: "image/png", body: FOG });
    if (/^tiles\/\d\/\d+_\d+\.webp$/.test(file)) return route.fulfill({ headers, contentType: "image/svg+xml", body: HOSTED_TILE });
    if (/^i\/g-[\w.-]+\.webp$/.test(file)) return route.fulfill({ headers, contentType: "image/svg+xml", body: ICON });
    if (file === "game/markers.json") return route.fulfill({ headers, json: MARKERS });
    if (file === "game/lang/de-DE.json") return route.fulfill({ headers, json: { cats: ["Goldtruhen"], points: ["Eine Truhe"], labels: ["Hochland"] } });
    return route.fulfill({ status: 404, headers, contentType: "application/json", body: '{"error":"no_asset"}' });
  });
}

/** No local map art (the host's own root answers nothing), or the local art (`local`: tiles in another colour). */
async function localArt(page: Page, local: boolean, asked: string[] = []) {
  await page.route("**/assets-local/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    asked.push(path);
    if (!local) return route.fulfill({ status: 404, body: "" });
    if (path.endsWith("/game/markers.json")) return route.fulfill({ json: { ...MARKERS, build: "1287369", points: [[0, 5120, 5120, 50, "A local chest", "", 20, ""]] } });
    if (path.endsWith(".json")) return route.fulfill({ status: 404, body: "" });
    return route.fulfill({ contentType: "image/svg+xml", body: path.includes("/tiles/") ? LOCAL_TILE : ICON });
  });
}

/** The map open at the world's centre on the Markers tab. `host`: the art root the host gives and whether it makes the
 *  art itself; `webgl`: false turns the relief off (tiles only); `redirect`: [asked build, the build the API redirects
 *  it to]: the page's fetch is answered as after the API's 302. */
async function open(page: Page, host: { root?: string; canExtract: boolean } | null, opts: { webgl?: boolean; redirect?: [string, string] } = {}) {
  await page.addInitScript(({ host, webgl, redirect, API }) => {
    const w = window as unknown as Record<string, unknown>;
    w.__kilnHarnessHost = host ? { mapArtRoot: () => host.root, useArtStatus: () => ({ map: false, extracted: null, canExtract: host.canExtract }) } : {};
    if (!webgl) {
      const get = HTMLCanvasElement.prototype.getContext;
      HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, ...args: unknown[]) {
        return args[0] === "webgl2" ? null : Reflect.apply(get, this, args);
      } as typeof get;
    }
    if (redirect) {
      // the browser follows the API's 302 itself: fetch answers with the response of the build it leads to (its url)
      const asked: string[] = (w.__redirected = []) as string[];
      const real = window.fetch.bind(window);
      const from = `${API}map-art/${redirect[0]}/`, to = `${API}map-art/${redirect[1]}/`;
      window.fetch = ((input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
        if (url.startsWith(from)) { asked.push(url); return real(to + url.slice(from.length), init); }
        return real(input, init);
      }) as typeof fetch;
    }
    localStorage.setItem("kiln.admin.map.v1", JSON.stringify({ view: { x: 5120, z: 5120, zoom: 5 }, tab: "layers", side: true }));
  }, { host, webgl: opts.webgl ?? false, redirect: opts.redirect ?? null, API });
  await kapServer(page, (world) => { world.tick = () => undefined; });
  await page.goto(MAP);
}

/** The map's tiles shown now: their URLs, once each has loaded. */
async function loadedTiles(page: Page): Promise<string[]> {
  return page.evaluate(() => [...document.querySelectorAll<HTMLImageElement>(".ka-map img.leaflet-tile")].filter((i) => i.complete && i.naturalWidth > 0).map((i) => i.src));
}

const isFont = (p: string) => /\/fonts\/|\.(otf|ttf|ttc|woff2?|eot)$/i.test(p);
const shots = process.env.SHOTS_DIR;

test("no map art: the hosted relief, tiles, markers and icons at the server's build, tiles by view, never a font", async ({ page }) => {
  const asked: string[] = [];
  await localArt(page, false);
  await assetApi(page, asked);
  if (shots) {
    // before: what such a host showed until now (no art, makes none, no hosted root): a plain background
    mkdirSync(shots, { recursive: true });
    const before = await page.context().newPage();
    await localArt(before, false);
    await open(before, { canExtract: false });
    await expect(before.locator(".ka-map-area .k-banner")).toBeVisible(LOAD);
    await before.waitForTimeout(500);
    await before.screenshot({ path: join(shots, "map-art-before-no-art.png") });
    await before.close();
  }
  const webgl = await page.evaluate(() => !!document.createElement("canvas").getContext("webgl2")).catch(() => false);
  await open(page, { root: `${API}map-art/${BUILD}/`, canExtract: false }, { webgl: true });
  const map = page.locator(".ka-map");
  // the markers and their icon, from the hosted art; the Markers tab says where they came from
  const line = page.locator("[data-art-source]");
  await expect(line).toHaveAttribute("data-art-source", "api", LOAD);
  await expect(line).toHaveText(`Map art and markers from Kiln's asset API (game build ${BUILD}).`);
  await expect(page.locator(".ka-map-panel")).toContainText("Gold Chests");
  const icon = page.locator(".ka-map-panel img[src$='/i/g-icon_chest-gold.webp']").first();
  await expect(icon).toHaveAttribute("src", `${API}map-art/${BUILD}/i/g-icon_chest-gold.webp`);
  // without cookies or a referrer
  await expect(icon).toHaveAttribute("crossorigin", "anonymous");
  await expect(icon).toHaveAttribute("referrerpolicy", "no-referrer");
  await expect(page.locator(".ka-place.t1")).toHaveText("Hosted highlands");
  // no banner over the map: it has its art; no fallback line: the build asked is hosted
  await expect(page.locator(".ka-map-area .k-banner")).toHaveCount(0);
  await expect(page.locator("[data-art-fallback]")).toHaveCount(0);
  if (webgl) {
    // the relief: every height and Shroud tile, from the build's own URLs; once it is drawn, the tiles under it go
    await expect(map).toHaveAttribute("data-relief", "ready", LOAD);
    const relief = asked.filter((a) => a.includes("/gpu/"));
    expect(relief).toContain(`GET /v1/map-art/${BUILD}/gpu/base.bin`);
    expect(relief.filter((a) => a.includes("/gpu/d/")).length).toBeGreaterThanOrEqual(100);
    expect(relief.filter((a) => a.includes("/gpu/f/")).length).toBeGreaterThanOrEqual(100);
    await expect.poll(async () => (await loadedTiles(page)).length, LOAD).toBe(0);
  } else {
    test.info().annotations.push({ type: "relief", description: "no WebGL2 on this runner: tiles only" });
  }
  console.log(`map-art: relief ${webgl ? "drawn (WebGL2)" : "not drawn (no WebGL2 here): tiles only"}`);
  const tiles = asked.filter((a) => a.includes("/tiles/"));
  // tiles by view: zoom 5 at the centre asks a few of zoom 3's 100, none of the other zooms'
  expect(tiles.length).toBeGreaterThan(0);
  expect(tiles.length).toBeLessThan(30);
  expect(tiles.every((a) => a.startsWith(`GET /v1/map-art/${BUILD}/tiles/3/`))).toBe(true);
  // every request at the build's own URL (immutable), none at `latest`, none for a font
  expect(asked.every((a) => a.includes(`/v1/map-art/${BUILD}/`))).toBe(true);
  expect(asked.some(isFont)).toBe(false);
  if (!webgl) {
    await expect.poll(async () => (await loadedTiles(page)).length, LOAD).toBeGreaterThan(0);
    expect((await loadedTiles(page)).every((u) => u.startsWith(`${API}map-art/${BUILD}/tiles/3/`))).toBe(true);
  }
  // the game's texts in another language, from the hosted art too
  await page.locator(".ka-map-panel label", { hasText: "Names in" }).locator("select").selectOption("de-DE");
  await expect(page.locator(".ka-map-panel")).toContainText("Goldtruhen");
  expect(asked).toContain(`GET /v1/map-art/${BUILD}/game/lang/de-DE.json`);
  if (shots) await page.screenshot({ path: join(shots, "map-art-after-hosted.png") });
});

test("the host's own map art always wins: the hosted art is never asked", async ({ page }) => {
  const asked: string[] = [];
  const local: string[] = [];
  await localArt(page, true, local);
  await assetApi(page, asked);
  await open(page, { root: `${API}map-art/${BUILD}/`, canExtract: false });
  const line = page.locator("[data-art-source]");
  await expect(line).toHaveAttribute("data-art-source", "local", LOAD);
  await expect(line).toHaveText("Markers from your game's data (build 1287369).");
  await expect(page.locator(".ka-map-panel")).toContainText("Gold Chests");
  await expect.poll(async () => (await loadedTiles(page)).length, LOAD).toBeGreaterThan(0);
  expect((await loadedTiles(page)).every((u) => u.includes("/assets-local/map/tiles/"))).toBe(true);
  await page.waitForTimeout(500);
  expect(asked.filter((a) => a.includes("/map-art/"))).toEqual([]);
  expect(local.some(isFont)).toBe(false);
});

test("a build the API has no art for: the build it has, said in one short line", async ({ page }) => {
  const asked: string[] = [];
  await localArt(page, false);
  await assetApi(page, asked);
  await open(page, { root: `${API}map-art/1330000/`, canExtract: false }, { redirect: ["1330000", BUILD] });
  const note = page.locator("[data-art-fallback]");
  await expect(note).toHaveAttribute("data-art-fallback", "1330000", LOAD);
  await expect(note).toHaveAttribute("data-art-build", BUILD);
  await expect(note).toHaveText(`No map art for this server's game build (1330000) yet: showing build ${BUILD}.`);
  await expect(page.locator("[data-art-source]")).toHaveText(`Map art and markers from Kiln's asset API (game build ${BUILD}).`);
  await expect.poll(async () => (await loadedTiles(page)).length, LOAD).toBeGreaterThan(0);
  // hosted tiles without cookies (anonymous CORS) or a referrer
  const tile = page.locator(".ka-map img.leaflet-tile").first();
  await expect(tile).toHaveAttribute("crossorigin", "anonymous");
  await expect(tile).toHaveAttribute("referrerpolicy", "no-referrer");
  // the probe was the only request at the build asked (once per mount: React's StrictMode mounts twice in a dev build);
  // everything after went to the build it landed on
  const redirected = await page.evaluate(() => (window as unknown as { __redirected: string[] }).__redirected);
  expect([...new Set(redirected)]).toEqual([`${API}map-art/1330000/gpu/d/0_0.webp`]);
  expect(asked.length).toBeGreaterThan(0);
  expect(asked.every((a) => a.includes(`/v1/map-art/${BUILD}/`))).toBe(true);
  // the line sits in the map's corner, inside the map, clear of the zoom buttons
  const area = await page.locator(".ka-map-area").boundingBox();
  const box = await note.boundingBox();
  expect(box && area && box.x + box.width <= area.x + area.width && box.y + box.height <= area.y + area.height).toBe(true);
});

test("a host that makes its own art is waited for: nothing hosted is downloaded", async ({ page }) => {
  const asked: string[] = [];
  await localArt(page, false);
  await assetApi(page, asked);
  await open(page, { root: `${API}map-art/${BUILD}/`, canExtract: true });
  await expect(page.locator(".ka-map-area .k-banner")).toContainText("Preparing map art…", LOAD);
  await page.waitForTimeout(800);
  expect(asked).toEqual([]);
  await expect(page.locator("[data-art-source]")).toHaveCount(0);
});

test("the hosted art unreachable: a plain background and one line with Retry, which draws the art once the API answers", async ({ page }) => {
  await localArt(page, false);
  const asked: string[] = [];
  const failed: string[] = [];
  await page.route(`${API}**`, (route) => { failed.push(route.request().url()); return route.abort("internetdisconnected"); });
  await open(page, { root: `${API}map-art/${BUILD}/`, canExtract: false });
  await page.getByRole("tab", { name: "Markers", exact: true }).click();
  await expect(page.locator(".ka-map-panel")).toContainText("No map data yet", LOAD);
  await expect(page.locator("[data-art-fallback]")).toHaveCount(0);
  await expect(page.locator(".ka-map")).not.toHaveAttribute("data-relief", /.+/);
  const line = page.locator("[data-art-problem='unreachable']");
  await expect(line).toHaveText(/The map art did not come from Kiln's asset API\. Check the connection, then try again\./);
  // only the probe was tried (once per mount: StrictMode mounts twice in a dev build), and nothing asks again on its own
  const tried = failed.length;
  expect([...new Set(failed)]).toEqual([`${API}map-art/${BUILD}/gpu/d/0_0.webp`]);
  await page.waitForTimeout(800);
  expect(failed.length).toBe(tried);
  // the API answers again (this route is the newer one: it answers from now on): Retry probes once more and draws the
  // hosted art
  await assetApi(page, asked);
  await line.getByRole("button", { name: "Retry" }).click();
  await expect(page.locator("[data-art-source]")).toHaveText(`Map art and markers from Kiln's asset API (game build ${BUILD}).`, LOAD);
  await expect(line).toHaveCount(0);
  expect(asked).toContain(`HEAD /v1/map-art/${BUILD}/gpu/d/0_0.webp`);
});

// Live, after the upload and the worker's deploy (skipped otherwise: MAP_ART_LIVE=1 and SHOTS_DIR): the real hosted art
// of build 1326332 from assets.kiln.nexus, nothing mocked but the host's own (missing) art. Its pictures are the lane's
// before/after, taken on the PC (its fonts); the fallback is the worker's own redirect of a build it has no pack for.
test("live: the hosted art from assets.kiln.nexus, before and after, and a build without a pack", async ({ page }) => {
  test.skip(!process.env.MAP_ART_LIVE || !shots, "live check: MAP_ART_LIVE=1 and SHOTS_DIR, after the upload and the deploy");
  test.setTimeout(180_000);
  mkdirSync(shots!, { recursive: true });
  const asked: string[] = [];
  page.context().on("request", (r) => { if (r.url().startsWith(API)) asked.push(`${r.method()} ${new URL(r.url()).pathname}`); });
  await localArt(page, false);
  // before: no art, a host that makes none and has no hosted root (what such a host showed until now)
  const before = await page.context().newPage();
  await localArt(before, false);
  await open(before, { canExtract: false }, { webgl: true });
  await expect(before.locator(".ka-map-area .k-banner")).toBeVisible(LOAD);
  await before.waitForTimeout(1000);
  await before.screenshot({ path: join(shots!, "map-art-live-before.png") });
  await before.close();
  // after: the hosted art at the build
  await open(page, { root: `${API}map-art/${BUILD}/`, canExtract: false }, { webgl: true });
  await expect(page.locator("[data-art-source]")).toHaveText(`Map art and markers from Kiln's asset API (game build ${BUILD}).`, LOAD);
  await expect(page.locator(".ka-map")).toHaveAttribute("data-relief", "ready", { timeout: 120_000 });
  await expect(page.locator("[data-art-fallback]")).toHaveCount(0);
  await page.waitForTimeout(1500);
  await page.screenshot({ path: join(shots!, "map-art-live-after.png") });
  // a build the API has no pack for: the worker redirects to its newest, the map says so
  const fallback = await page.context().newPage();
  await localArt(fallback, false);
  await open(fallback, { root: `${API}map-art/1330000/`, canExtract: false }, { webgl: true });
  await expect(fallback.locator("[data-art-fallback]")).toHaveText(`No map art for this server's game build (1330000) yet: showing build ${BUILD}.`, LOAD);
  await expect(fallback.locator(".ka-map")).toHaveAttribute("data-relief", "ready", { timeout: 120_000 });
  await fallback.waitForTimeout(1500);
  await fallback.screenshot({ path: join(shots!, "map-art-live-fallback.png") });
  // never a font; after the probe (once per mount: StrictMode mounts twice in a dev build) every file at the build's URL
  expect(asked.some(isFont)).toBe(false);
  expect([...new Set(asked.filter((a) => !a.includes(`/v1/map-art/${BUILD}/`)))]).toEqual(["HEAD /v1/map-art/1330000/gpu/d/0_0.webp"]);
});

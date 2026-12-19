// PC ONLY: the look editors' 3D character over the REAL character art (lane char3d-art's extraction of the owner's
// client, `character-assets/`), in the browser mock's save editor (Classic and HD looks) and the Deck's. Game data never
// leaves the PC and is never committed: this spec skips unless KILN_CHAR3D_ART (the art folder) and KILN_CHAR3D_SHOTS
// (where the shots go, on the PC) are set, and runs through `tools/run exec <wt> --need local-fs`
// (dev33/out/char3d-integrate/REPORT.md has the command). Shots: <look>-<view>.png (the viewport), <look>-page.png (the
// whole editor), <look>.json (the view's stats: parts, reports, textures, first-frame time).
import { expect, test, type Page } from "@playwright/test";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join, resolve, sep } from "node:path";
import config from "../playwright.config";

const ART = process.env.KILN_CHAR3D_ART ?? "";
const SHOTS = process.env.KILN_CHAR3D_SHOTS ?? "";

test.skip(!ART || !SHOTS, "real character art: PC only (KILN_CHAR3D_ART, KILN_CHAR3D_SHOTS); game data never leaves the PC");
test.use({ launchOptions: { executablePath: config.use?.launchOptions?.executablePath, args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"] } });
test.describe.configure({ timeout: 300_000 });

type Host = HTMLElement & { __char3d?: { debug: any } };

async function serveReal(page: Page) {
  const root = resolve(ART);
  await page.route("**/assets-local/character/**", (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^.*\/assets-local\/character\//, "");
    const file = resolve(root, rel);
    if (!file.startsWith(root + sep) || !existsSync(file)) return route.fulfill({ status: 404, body: "" });
    const type = file.endsWith(".json") ? "application/json" : file.endsWith(".webp") ? "image/webp" : file.endsWith(".png") ? "image/png" : "application/octet-stream";
    return route.fulfill({ status: 200, body: readFileSync(file), contentType: type });
  });
}
const view = (page: Page) => page.getByTestId("look-viewport").first();
const stats = (page: Page) => page.evaluate(() => (document.querySelector(".ke-lv-host") as Host).__char3d!.debug.stats());
const drawn = (page: Page) => page.evaluate(async () => {
  await (document.querySelector(".ke-lv-host") as Host).__char3d!.debug.drawn();
  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
});
// the camera's glide to a tab's view is over (no fixed sleeps), then one more frame
async function still(page: Page) {
  await expect.poll(async () => (await stats(page)).glide, { timeout: 10000 }).toBeNull();
  await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
}
async function drawing(page: Page) {
  await expect(view(page)).toHaveAttribute("data-renderer", "character-3d", { timeout: 60000 });
  await expect.poll(() => page.evaluate(() => !!(document.querySelector(".ke-lv-host") as Host | null)?.__char3d?.debug), { timeout: 120000 }).toBe(true);
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(0, { timeout: 120000 });
  await drawn(page);
}

for (const [look, url, deck] of [
  ["classic", "/?charArt=ready#/editor", false],
  ["hd", "/?charArt=ready&lookChoice=new#/editor", false],
  ["deck", "/?ui=deck&charArt=ready#/deck/editor", true],
] as const) {
  test(`real art: ${look}`, async ({ page }) => {
    mkdirSync(SHOTS, { recursive: true });
    await serveReal(page);
    if (deck) await page.setViewportSize({ width: 1280, height: 800 });  // the Deck's screen
    await page.goto(url);
    await expect(page.locator(deck ? ".dke-name" : ".k-page-title")).toContainText("Aldric", { timeout: 30000 });
    const t0 = Date.now();
    await (deck ? page.locator('[data-deck-id="ed-tab-look"]') : page.getByRole("tab", { name: "Appearance", exact: true })).click();
    await drawing(page);
    const firstFrameMs = Date.now() - t0;
    await view(page).screenshot({ path: join(SHOTS, `${look}-body.png`) });
    await page.screenshot({ path: join(SHOTS, `${look}-page.png`) });
    const body = await stats(page);
    await page.locator('[data-look-tab="hair"]').first().click();
    await expect.poll(async () => (await stats(page)).view, { timeout: 10000 }).toBe("head");
    await still(page);
    await view(page).screenshot({ path: join(SHOTS, `${look}-head.png`) });
    await page.locator('[data-look-tab="eyes"]').first().click();
    await expect.poll(async () => (await stats(page)).view, { timeout: 10000 }).toBe("eyes");
    await still(page);
    await view(page).screenshot({ path: join(SHOTS, `${look}-eyes.png`) });
    // a pick: Preset 02 (female)
    await page.locator('[data-look-tab="body"]').first().click();
    await page.locator('.ke-lg[data-look-field="preset"]').first().getByRole("button", { name: "Preset 02", exact: true }).click();
    await drawn(page);
    await still(page);
    await view(page).screenshot({ path: join(SHOTS, `${look}-preset02.png`) });
    const after = await stats(page);
    writeFileSync(join(SHOTS, `${look}.json`), JSON.stringify({ firstFrameMs, body: { parts: body.parts, reports: body.reports, textures: body.textures, gpu: body.gpu, memory: body.memory },
      preset02: { parts: after.parts, reports: after.reports, textures: after.textures, memory: after.memory } }, null, 1));
    expect(body.parts.length).toBeGreaterThan(5);
  });
}

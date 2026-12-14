// Synthetic map art only: no extracted game images, fonts, or player data in these goldens.
import { expect, test, type Page } from "@playwright/test";
import { kapServer } from "./fixtures/kapServer";
import { READABILITY_KEY } from "../src/admin/map/readability";

const MAP = "/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/map";
const ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40"><path d="M20 2L36 17 20 38 4 17Z" fill="#ffc75f" stroke="#27190d" stroke-width="3"/><circle cx="20" cy="17" r="5" fill="#392415"/></svg>';
const TILE = '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"><rect width="256" height="256" fill="#302d26"/><path d="M0 70Q80 15 170 95T256 180M0 180Q100 110 200 210T256 240" fill="none" stroke="#4b483a" stroke-width="15"/><path d="M0 120Q120 70 160 140T256 200" fill="none" stroke="#253a3c" stroke-width="10"/></svg>';

async function setup(page: Page, host: "launcher" | "kilnwarden" = "kilnwarden", cluster = false, ringed = false) {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.addInitScript((kind) => {
    (window as unknown as Record<string, unknown>).__kilnHarnessHost = { kind };
    // The relief is not under test. Use the tiled synthetic art, not a WebGL terrain data set.
    const get = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, ...args: unknown[]) {
      return args[0] === "webgl2" ? null : Reflect.apply(get, this, args);
    } as typeof get;
    if (!localStorage.getItem("kiln.admin.map.v1")) localStorage.setItem("kiln.admin.map.v1", JSON.stringify({ view: { x: 5120, z: 5120, zoom: 4.5 }, tab: "layers", side: true }));
  }, host);
  await page.route("**/assets-local/map/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("markers.json")) return route.fulfill({ json: {
      cats: [{ id: "test", group: "Test places", label: "Landmarks", icon: "test.svg", on: true, count: 1 }],
      points: [[0, 5120, 5120, 50, "Test landmark", "", 0, ringed ? "test.svg" : ""]],
      labels: [["Test highlands", 5120, 5270, 1], ["Willow valley", 5350, 4920, 2]],
    } });
    if (path.endsWith("find.json")) return route.fulfill({ json: { spawns: {}, gather: {}, ore: {}, chests: {}, drops: {} } });
    return route.fulfill({ contentType: "image/svg+xml", body: path.includes("/tiles/") ? TILE : ICON });
  });
  await kapServer(page, (world) => {
    world.tick = () => undefined;
    if (cluster) world.players.forEach((p, i) => {
      p.pos = { x: 5120, y: 50, z: 5120 };
      p.name = `Test player with a long name ${i + 1}`;
    });
  });
  await page.goto(MAP);
  await expect(page.locator(".ka-place.t1")).toBeVisible();
  await page.evaluate(() => document.fonts.ready);
}

async function chooseLarge(page: Page) {
  await page.getByRole("radiogroup", { name: "Label text size", exact: true }).getByRole("radio", { name: "Large", exact: true }).click();
  await page.getByRole("radiogroup", { name: "Icon size", exact: true }).getByRole("radio", { name: "Large", exact: true }).click();
  await page.getByRole("radiogroup", { name: "Label font", exact: true }).getByRole("radio", { name: "System", exact: true }).click();
  await expect(page.locator(".ka-map")).toHaveAttribute("data-label-font", "system");
}

for (const width of [1440, 390]) {
  test(`large text, large icons and system font at ${width}px`, async ({ page }) => {
    test.skip(process.platform !== "linux", "the goldens are Linux renders");
    await page.setViewportSize({ width, height: width === 1440 ? 900 : 844 });
    await setup(page);
    await chooseLarge(page);
    const text = page.locator(".ka-place.t1 span");
    await expect(text).toHaveCSS("font-size", "20.8px");
    await expect(text).toHaveCSS("font-family", /system-ui/);
    const controls = page.locator(".ka-map-readability");
    await controls.scrollIntoViewIfNeeded();
    await page.mouse.move(0, 0);
    // the "System" choice is drawn in the runner's own system-ui font (another one on hz1 than on the PC, ~900 px apart):
    // masked, so the golden holds the panel's look and not the machine's font
    await expect(controls).toHaveScreenshot(`map-readability-controls-${width}.png`, { animations: "disabled", mask: [controls.locator(".ka-map-font-system")] });
    // A phone puts the panel away to leave room for the map; desktop shows it alongside the larger labels.
    if (width === 390) await page.locator(".ka-map-sidetoggle").click();
    await page.mouse.move(0, 0);
    await expect(page.locator(".ka-map-root")).toHaveScreenshot(`map-readability-large-${width}.png`, { animations: "disabled", maxDiffPixelRatio: 0.01 });
    expect(await page.evaluate((key) => JSON.parse(localStorage.getItem(key)!), READABILITY_KEY)).toEqual({ labelSize: "l", iconSize: "l", font: "system" });
    await page.reload();
    await expect(page.locator(".ka-map")).toHaveAttribute("data-label-size", "l");
    await expect(page.locator(".ka-place.t1 span")).toHaveCSS("font-family", /system-ui/);
  });
}

test("canvas hover and click bounds scale immediately, including after zoom and reload", async ({ page }) => {
  await setup(page, "launcher");
  await page.locator(".ka-map-sidetoggle").click();
  const offsetPoint = async (dx: number) => {
    const b = (await page.locator(".ka-map").boundingBox())!;
    return { x: b.x + b.width / 2 + dx, y: b.y + b.height / 2 };
  };
  // At zoom 4.5 M's radius is 14.25 + 2 tolerance. This point is outside it, but inside L's 18.525 + 2.
  let p = await offsetPoint(18);
  await page.mouse.click(p.x, p.y);
  await expect(page.locator(".ka-map-mh b")).toHaveText("This spot");
  await page.keyboard.press("Escape");
  await page.locator(".ka-map-sidetoggle").click();
  await chooseLarge(page);
  await page.locator(".ka-map-sidetoggle").click();
  p = await offsetPoint(18);
  await page.mouse.move(p.x, p.y);
  await expect(page.locator(".ka-tip b")).toHaveText("Test landmark");
  await page.mouse.click(p.x, p.y);
  await expect(page.locator(".ka-map-mh b")).toHaveText("Test landmark");
  await page.reload();
  await expect(page.locator(".ka-map")).toHaveAttribute("data-icon-size", "l");
  p = await offsetPoint(18);
  await page.mouse.click(p.x, p.y);
  await expect(page.locator(".ka-map-mh b")).toHaveText("Test landmark");
  await page.keyboard.press("Escape");
  await page.getByTitle("Zoom in", { exact: true }).click();
  p = await offsetPoint(21); // zoom 5: radius 20.15 + 2
  await page.mouse.click(p.x, p.y);
  await expect(page.locator(".ka-map-mh b")).toHaveText("Test landmark");
});

test("live marker boxes follow icon size; text size is independent; defaults restore", async ({ page }) => {
  await setup(page);
  const altar = page.locator(".ka-altar").first();
  await expect(altar).toHaveCSS("width", "20px");
  await chooseLarge(page);
  await expect(altar).toHaveCSS("width", "26px");
  await expect(altar.locator("svg")).toHaveCSS("width", "26px");
  await expect(altar.locator("span")).toHaveCSS("font-size", "18.2px");
  const text = page.getByRole("radiogroup", { name: "Label text size", exact: true });
  await text.getByRole("radio", { name: "Medium", exact: true }).click();
  await expect(altar).toHaveCSS("width", "26px");
  await expect(altar.locator("span")).toHaveCSS("font-size", "14px");
  await page.getByRole("radiogroup", { name: "Icon size", exact: true }).getByRole("radio", { name: "Medium", exact: true }).click();
  await page.getByRole("radiogroup", { name: "Label font", exact: true }).getByRole("radio", { name: "Original", exact: true }).click();
  await expect(altar).toHaveCSS("width", "20px");
  await expect(page.locator(".ka-place.t1 span")).toHaveCSS("font-size", "16px");
  await expect(page.locator(".ka-map")).not.toHaveAttribute("data-label-font");
});


test("nearby player labels do not overlap with extra-large system lettering, even after a state push", async ({ page }) => {
  await setup(page, "kilnwarden", true);
  await chooseLarge(page);
  await page.getByRole("radiogroup", { name: "Label text size", exact: true }).getByRole("radio", { name: "Extra large", exact: true }).click();
  const separated = () => page.locator(".ka-player > span").evaluateAll((labels) => {
    const rects = labels.map((l) => l.getBoundingClientRect());
    return rects.length >= 2 && rects.every((a, i) => rects.slice(i + 1).every((b) => a.bottom <= b.top || b.bottom <= a.top || a.right <= b.left || b.right <= a.left));
  });
  await expect.poll(separated).toBe(true);
  await page.waitForTimeout(1100); // the fixture's next state push re-creates no overlapping labels
  expect(await separated()).toBe(true);
  expect(await page.locator(".ka-player").first().evaluate((el) => el.getBoundingClientRect().width)).toBeCloseTo(20.8, 1);
});

test("size choices support arrow-key selection", async ({ page }) => {
  await setup(page);
  const group = page.getByRole("radiogroup", { name: "Label text size", exact: true });
  // each step is named by its visible word (no aria-label on a plain span, which ARIA does not allow)
  await expect(group.getByRole("radio")).toHaveCount(4);
  await expect(group.getByRole("radio").nth(3)).toHaveAccessibleName("Extra large");
  await expect(page.locator(".ka-map-readability [role=radio] [aria-label]")).toHaveCount(0);
  await group.getByRole("radio", { name: "Medium", exact: true }).focus();
  await page.keyboard.press("ArrowRight");
  await expect(group.getByRole("radio", { name: "Large", exact: true })).toBeChecked();
  await page.keyboard.press("ArrowLeft");
  await expect(page.locator(".ka-map")).not.toHaveAttribute("data-label-size");
});

test("without map art the controls still show their icons and a bad saved setting falls back on its own", async ({ page }) => {
  await page.addInitScript((key) => {
    localStorage.setItem(key, '{"labelSize":"huge","iconSize":"xl","font":"system"}');
    localStorage.setItem("kiln.admin.map.v1", JSON.stringify({ tab: "layers" }));
  }, READABILITY_KEY);
  await page.route("**/assets-local/map/**", (route) => route.fulfill({ status: 404 }));
  await kapServer(page, (w) => { w.tick = () => undefined; });
  await page.goto(MAP);
  await expect(page.getByRole("radiogroup", { name: "Label text size", exact: true }).getByRole("radio", { name: "Medium", exact: true })).toBeChecked();
  const sizes = page.getByRole("radiogroup", { name: "Icon size", exact: true });
  await expect(sizes.getByRole("radio", { name: "Extra large", exact: true })).toBeChecked();
  await expect(sizes.locator("svg")).toHaveCount(4);
  await expect(page.locator(".ka-map")).not.toHaveAttribute("data-label-size");
  await expect(page.locator(".ka-altar").first()).toHaveCSS("width", "32px");
  await chooseLarge(page);
  await expect(page.locator(".ka-altar").first()).toHaveCSS("width", "26px");
});

test("at the default size an item marker's hit area is the shipped one (icon radius + 2 px), ring or not", async ({ page }) => {
  // zoom 7: the icon is 40 px (radius 20), so the hit disk is 22 px; 23 px out is the map, 21 px out the marker
  await page.addInitScript(() => localStorage.setItem("kiln.admin.map.v1", JSON.stringify({ view: { x: 5120, z: 5120, zoom: 7 }, tab: "layers", side: true })));
  await setup(page, "kilnwarden", false, true);
  await expect(page.locator(".ka-map")).not.toHaveAttribute("data-icon-size");
  await page.locator(".ka-map-sidetoggle").click();
  const b = (await page.locator(".ka-map").boundingBox())!;
  await page.mouse.click(b.x + b.width / 2 + 23, b.y + b.height / 2);
  await expect(page.locator(".ka-map-mh b")).toHaveText("This spot");
  await page.keyboard.press("Escape");
  await page.mouse.click(b.x + b.width / 2 + 21, b.y + b.height / 2);
  await expect(page.locator(".ka-map-mh b")).toHaveText("Test landmark");
});

test("the map pick dialog works with large settings: a scaled player box is a click target there", async ({ page }) => {
  await page.addInitScript((key) => localStorage.setItem(key, JSON.stringify({ labelSize: "xl", iconSize: "xl", font: "system" })), READABILITY_KEY);
  await page.addInitScript(() => { (window as unknown as Record<string, unknown>).__kilnHarnessHost = { kind: "kilnwarden" }; });
  await kapServer(page, (world) => { world.tick = () => undefined; });
  await page.goto("/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/zones");
  await page.getByRole("button", { name: "Pick on the map" }).click({ timeout: 30_000 });
  const dialog = page.getByRole("dialog", { name: /Pick a spot on the map/ });
  await expect(dialog.locator(".ka-map")).toHaveAttribute("data-icon-size", "xl", { timeout: 30_000 });
  const player = dialog.locator(".ka-player").first();
  await expect.poll(async () => (await player.boundingBox())?.width ?? 0, { timeout: 30_000 }).toBeCloseTo(25.6, 1);
  await page.waitForTimeout(500); // the dialog's fade in
  const p = (await player.boundingBox())!;
  // inside the 25.6 px box but outside the shipped 16 px one
  await page.mouse.click(p.x + p.width - 3, p.y + p.height / 2);
  await dialog.locator(".ka-map-menu").getByText("Use this spot", { exact: true }).click({ timeout: 30_000 });
  await expect(dialog).toBeHidden();
  await expect(page.locator("input[aria-label=x]")).not.toHaveValue("");
});


test("the outer ring of a large item marker is clickable too", async ({ page }) => {
  await setup(page, "kilnwarden", false, true);
  await chooseLarge(page);
  await page.locator(".ka-map-sidetoggle").click();
  const b = (await page.locator(".ka-map").boundingBox())!;
  // Zoom 4.5: icon radius 18.525; its ring reaches 20.3775 + stroke. Beyond the icon-only hit disk.
  await page.mouse.click(b.x + b.width / 2 + 22, b.y + b.height / 2);
  await expect(page.locator(".ka-map-mh b")).toHaveText("Test landmark");
});

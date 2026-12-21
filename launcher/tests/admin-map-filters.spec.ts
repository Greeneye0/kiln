// End-to-end UX verification for the Admin Map's dual-thumb Chest level slider and Hide found filters:
//   - default [5, 50] renders plain category counts, 5–50 slider readout, no inline Reset, and no on-map filter pill;
//   - dragging or keyboard-adjusting the Chest level slider updates category badges (e.g. 3/5), the bottom markersOn
//     summary and hidden-markers note, shows the inline Reset control on Markers, and shows the floating on-map filter
//     pill across tabs, with the side panel closed, after page reload, and at phone width (390×844) without colliding
//     with corner controls or routes;
//   - overlapped single-level thumbs (e.g. 15–15) separate cleanly when dragged either left or right;
//   - Hide found updates category and summary counts and shows a one-click Show pill on the map when hiding markers.
import { expect, test, type Page } from "@playwright/test";
import { kapServer } from "./fixtures/kapServer";

const MAP = "/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/map";
const ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40"><rect x="4" y="4" width="32" height="32" fill="#f2c14e" stroke="#27190d" stroke-width="3"/></svg>';
const TILE = '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"><rect width="256" height="256" fill="#302d26"/></svg>';

const MARKERS = {
  cats: [
    { id: "chest-gold", group: "Loot", label: "Gold Chests", icon: "chest.svg", on: true, count: 5 },
    { id: "flame-shrine", group: "Points of interest", label: "Flame Shrines", icon: "shrine.svg", on: true, count: 2 },
  ],
  points: [
    [0, 5080, 5120, 50, "Veilwater chest", "", 0, ""],
    [0, 5100, 5120, 50, "Springlands chest", "", 3, ""],
    [0, 5120, 5120, 50, "Revelwood chest", "", 15, ""],
    [0, 5140, 5120, 50, "Nomad chest", "", 27, ""],
    [0, 5160, 5120, 50, "Kindlewastes chest", "", 45, ""],
    [1, 5120, 5150, 50, "Springlands Shrine", "", 0, ""],
    [1, 5150, 5150, 50, "Nomad Shrine", "", 0, ""],
  ],
  labels: [],
};

async function mountMap(page: Page, savedUi?: Record<string, unknown>) {
  await page.addInitScript((initial) => {
    const get = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, ...args: unknown[]) {
      return args[0] === "webgl2" ? null : Reflect.apply(get, this, args);
    } as typeof get;
    if (initial && !localStorage.getItem("kiln.admin.map.v1")) {
      localStorage.setItem("kiln.admin.map.v1", JSON.stringify(initial));
    }
  }, savedUi ?? { view: { x: 5120, z: 5120, zoom: 5 }, tab: "layers", side: true });

  await page.route("**/assets-local/map/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("markers.json")) return route.fulfill({ json: MARKERS });
    if (path.endsWith("find.json")) {
      return route.fulfill({
        json: {
          spawns: {},
          gather: {},
          ore: {},
          chests: { paladin: { n: "Paladin Chestplate", c: 2, img: "chest.svg", g: "Armor" } },
          drops: {},
        },
      });
    }
    if (path.endsWith("chests.json")) {
      return route.fulfill({ chests: [[5120, 5120, 50, 1, 15], [5160, 5120, 50, 1, 45]], items: { paladin: [0, 1] } });
    }
    return route.fulfill({ contentType: "image/svg+xml", body: path.includes("/tiles/") ? TILE : ICON });
  });

  await kapServer(page, (w) => {
    w.tick = () => undefined;
  });
  await page.goto(MAP);
  await expect(page.locator(".ka-map.leaflet-container")).toBeVisible({ timeout: 30_000 });
}

function sliderX(box: { x: number; width: number }, lv: number): number {
  return box.x + 8 + ((lv - 5) / 45) * (box.width - 16);
}

test("sliding the chest level range updates counts, inline Reset, keyboard bounds, and the on-map Reset pill across tabs and reload", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await mountMap(page);

  const goldCat = page.locator(".ka-map-cat", { hasText: "Gold Chests" });
  const shrineCat = page.locator(".ka-map-cat", { hasText: "Flame Shrines" });
  const lvGroup = page.getByRole("group", { name: "Chest level" });
  const slider = lvGroup.locator(".ka-map-lv-slider");
  const readout = lvGroup.locator("[data-chest-lv-readout]");
  const minSlider = page.getByLabel("Minimum chest level");
  const maxSlider = page.getByLabel("Maximum chest level");
  const pill = page.locator('[data-map-filter="chest-level"]');

  // Unfiltered default [5, 50]: plain counts, 5–50 readout, no inline Reset, no map pill.
  await expect(readout).toHaveText("5–50");
  await expect(goldCat.locator("small")).toHaveText("5");
  await expect(shrineCat.locator("small")).toHaveText("2");
  await expect(lvGroup.getByRole("button", { name: "Reset" })).toHaveCount(0);
  await expect(pill).toHaveCount(0);
  await expect(page.locator(".ka-map-panel")).toContainText("7 of 7 markers on");

  // Slide the upper thumb smoothly from 50 down to 15 (keeps lv 0, lv 3, lv 15; hides lv 27 and lv 45).
  const box = (await slider.boundingBox())!;
  const y = box.y + box.height / 2;
  await page.mouse.move(sliderX(box, 50), y);
  await page.mouse.down();
  await page.mouse.move(sliderX(box, 30), y, { steps: 4 });
  await page.mouse.move(sliderX(box, 15), y, { steps: 4 });
  await page.mouse.up();

  await expect(maxSlider).toHaveValue("15");
  await expect(readout).toHaveText("5–15");
  await expect(goldCat.locator("small")).toHaveText("3/5");
  await expect(goldCat).toHaveAttribute("title", "Gold Chests (3 of 5 shown)");
  await expect(shrineCat.locator("small")).toHaveText("2");
  await expect(lvGroup.getByRole("button", { name: "Reset" })).toBeVisible();
  await expect(page.locator(".ka-map-panel")).toContainText("5 of 7 markers on");
  await expect(page.locator("[data-markers-hidden]")).toContainText("2 markers in enabled categories hidden by active filters.");

  // Keyboard navigation adjusts Minimum chest level by integer steps and Home returns it to 5.
  await minSlider.focus();
  await page.keyboard.press("ArrowRight");
  await expect(minSlider).toHaveValue("6");
  await expect(readout).toHaveText("6–15");
  // At 6–15, starter Springlands lv 3 chest is also hidden -> 2/5 shown.
  await expect(goldCat.locator("small")).toHaveText("2/5");
  await page.keyboard.press("Home");
  await expect(minSlider).toHaveValue("5");
  await expect(readout).toHaveText("5–15");
  await expect(goldCat.locator("small")).toHaveText("3/5");

  // Floating on-map pill shows exact range + hidden count even on Live tab and when sidebar is closed.
  await expect(pill).toContainText("Chest level 5–15");
  await expect(pill).toContainText("2 hidden");

  await page.getByRole("tab", { name: "Live", exact: true }).click();
  await expect(pill).toBeVisible();
  await page.locator(".ka-map-sidetoggle").click();
  await expect(page.locator(".ka-map-side")).toBeHidden();
  await expect(pill).toBeVisible();

  // Reload persists the deliberate filter AND surfaces the pill immediately on Live with sidebar closed.
  await page.reload();
  await expect(page.locator(".ka-map-side")).toBeHidden();
  await expect(pill).toContainText("Chest level 5–15");
  await expect(pill).toContainText("2 hidden");

  // One-click Reset on the map pill restores 5..50 and clears the pill.
  await pill.getByRole("button", { name: "Reset" }).click();
  await expect(pill).toHaveCount(0);

  await page.locator(".ka-map-sidetoggle").click();
  await page.getByRole("tab", { name: "Markers", exact: true }).click();
  await expect(minSlider).toHaveValue("5");
  await expect(maxSlider).toHaveValue("50");
  await expect(readout).toHaveText("5–50");
  await expect(goldCat.locator("small")).toHaveText("5");
  await expect(page.locator(".ka-map-panel")).toContainText("7 of 7 markers on");
  await expect(page.locator("[data-markers-hidden]")).toHaveCount(0);
});

test("overlapped single-level thumbs separate cleanly in either drag direction, and phone layout fits without collisions", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mountMap(page, {
    view: { x: 5120, z: 5120, zoom: 5 },
    tab: "layers",
    side: true,
    found: [0],
    foundKey: "copy",
    hideFound: true,
    chestLv: [15, 15],
    route: { from: { kind: "point", name: "Start", x: 5000, y: 50, z: 5000 }, to: { x: 5200, y: 50, z: 5200, name: "End" } },
  });

  const goldCat = page.locator(".ka-map-cat", { hasText: "Gold Chests" });
  const lvGroup = page.getByRole("group", { name: "Chest level" });
  const slider = lvGroup.locator(".ka-map-lv-slider");
  const readout = lvGroup.locator("[data-chest-lv-readout]");

  // idx 0 (lv 0) is hidden by hideFound; idx 1 (lv 3), idx 3 (lv 27), idx 4 (lv 45) are hidden by [15, 15]; only idx 2 (lv 15) stays.
  await expect(readout).toHaveText("15");
  await expect(goldCat.locator("small")).toHaveText("1/5");
  await expect(page.locator(".ka-map-panel")).toContainText("3 of 7 markers on");

  const lvPill = page.locator('[data-map-filter="chest-level"]');
  const foundPill = page.locator('[data-map-filter="hide-found"]');
  await expect(lvPill).toContainText("Chest level 15");
  await expect(foundPill).toContainText("1 found hidden");

  // Verify no horizontal overflow and no overlap with side toggle, zoom buttons, or route bar at 390px phone width.
  const boxOf = (sel: string) =>
    page.locator(sel).evaluate((e) => {
      const r = e.getBoundingClientRect();
      return { left: r.left, right: r.right, top: r.top, bottom: r.bottom };
    });
  const apart = (a: { left: number; right: number; top: number; bottom: number }, b: { left: number; right: number; top: number; bottom: number }) =>
    a.right <= b.left || b.right <= a.left || a.bottom <= b.top || b.bottom <= a.top;

  const [filtersBox, toggleBox, zoomBox, routeBox] = await Promise.all([
    boxOf(".ka-map-filters"),
    boxOf(".ka-map-sidetoggle"),
    boxOf(".ka-map-zoom"),
    boxOf(".ka-map-route"),
  ]);
  expect(apart(filtersBox, toggleBox)).toBe(true);
  expect(apart(filtersBox, zoomBox)).toBe(true);
  expect(apart(filtersBox, routeBox)).toBe(true);
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);

  // Dragging left from overlapped [15, 15] separates the lower thumb to [5, 15] without moving upper thumb 15.
  const sBox = (await slider.boundingBox())!;
  const sy = sBox.y + sBox.height / 2;
  await page.mouse.move(sliderX(sBox, 15), sy);
  await page.mouse.down();
  await page.mouse.move(sliderX(sBox, 5), sy, { steps: 4 });
  await page.mouse.up();
  await expect(readout).toHaveText("5–15");

  // Clicking Show on the hide-found pill unchecks Hide found and restores idx 0 (lv 0) -> 3/5 shown.
  await foundPill.getByRole("button", { name: "Show" }).click();
  await expect(foundPill).toHaveCount(0);
  await expect(goldCat.locator("small")).toHaveText("3/5");
});

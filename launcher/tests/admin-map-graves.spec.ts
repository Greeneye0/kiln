// The admin map's Graves layer (0.2.0-dev.33.17, peter's request: on a 7-player server real deaths flood the map), in the
// launcher (mock mode) and in a plain page as Kilnwarden hosts the pages (src/admin/harness with the fake KAP/1 server
// of fixtures/kapServer.ts, whose state pushes carry the server's last deaths, MockWorld.graveDeaths):
//   - "Show graves on the map" in the Live tab: the graves leave the map and come back, the waypoints stay, and the
//     choice is kept for the server across a reload;
//   - "Clear graves": asks first; the graves go, the waypoints stay; the server's last deaths, sent again with every
//     push and after a reload, do not bring them back; a death after the clear shows.
// The rules themselves (per server, the clear's time, a clear before the first push): unit/admin-map-graves.test.ts.
import { expect, test, type Page } from "@playwright/test";
import { kapServer } from "./fixtures/kapServer";

const HARNESS = "/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/map";
const LOAD = { timeout: 30_000 };
const HISTORY = "kiln.admin.history.v1.lab";
// away from the fixture's players, altars and zones
const WAYPOINT = { name: "Graves test cairn", pos: { x: 7000, y: 60, z: 7000 }, at: 1764000000 };
const OLD_GRAVES = [
  { key: "4101|10005", entity: 4101, name: "Brannoc", pos: { x: 2500, y: 50, z: 6000 }, at: 1764000100 },
  { key: "4102|11000", entity: 4102, name: "Ysolde", pos: { x: 3000, y: 50, z: 6200 }, at: 1764000200 },
];

/** The history this browser keeps for the server: a waypoint (and graves), written once, not again on a reload. */
async function seedHistory(page: Page, graves: typeof OLD_GRAVES) {
  await page.addInitScript(([key, h]) => { if (!localStorage.getItem(key)) localStorage.setItem(key, JSON.stringify(h)); }, [HISTORY, { waypoints: [WAYPOINT], graves }] as const);
}
/** What the history says once it is written (400 ms after a change). */
const stored = (page: Page) => page.evaluate((key) => JSON.parse(localStorage.getItem(key) ?? "{}") as { gravesHidden?: boolean; gravesClearedAt?: number; waypoints?: unknown[] }, HISTORY);

async function mapReady(page: Page) {
  await expect(page.locator(".ka-map.leaflet-container")).toBeVisible(LOAD);
  await expect(page.locator(".ka-wp", { hasText: WAYPOINT.name })).toBeVisible(LOAD);
}

const section = (page: Page) => page.getByTestId("map-graves");
const toggle = (page: Page) => section(page).getByLabel("Show graves on the map");

/** Clear graves: the question first (cancelled once), then confirmed. */
async function clearAll(page: Page, count: number) {
  const ask = async () => {
    await section(page).getByRole("button", { name: "Clear graves", exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Clear the graves?", exact: true });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText(`This removes ${count} graves from this server's map. Tombstones in the game are not touched. You can't undo this. Waypoints and the rest of the history stay, and new deaths still show.`);
    return dialog;
  };
  let dialog = await ask();
  await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.locator(".ka-grave")).toHaveCount(count);
  dialog = await ask();
  await dialog.getByRole("button", { name: "Clear graves", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.locator(".k-toast", { hasText: "Graves cleared" })).toBeVisible();
}

test("in the launcher: the Graves layer's switch is kept for the server, and Clear graves leaves the waypoints", async ({ page }) => {
  await seedHistory(page, OLD_GRAVES);
  await page.goto("/#/servers/lab/admin/map");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await mapReady(page);
  await expect(page.locator(".ka-grave")).toHaveCount(2);
  await expect(section(page).locator("h3 small")).toHaveText("2");

  // off: the graves leave the map (and the Live tab's list), the waypoint stays; kept across a reload
  await toggle(page).uncheck();
  await expect(page.locator(".ka-grave")).toHaveCount(0);
  await expect(section(page).locator("h3 small")).toHaveText("off");
  await expect(section(page).getByRole("button", { name: "Show", exact: true })).toHaveCount(0);
  await expect(page.locator(".ka-wp", { hasText: WAYPOINT.name })).toBeVisible();
  await expect.poll(async () => (await stored(page)).gravesHidden).toBe(true);
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await mapReady(page);
  await expect(toggle(page)).not.toBeChecked();
  await expect(page.locator(".ka-grave")).toHaveCount(0);
  await toggle(page).check();
  await expect(page.locator(".ka-grave")).toHaveCount(2);
  await expect(section(page).getByRole("button", { name: "Show", exact: true })).toHaveCount(2);

  // Clear graves: asks, then the graves go and the waypoint stays, also after a reload
  await clearAll(page, 2);
  await expect(page.locator(".ka-grave")).toHaveCount(0);
  await expect(section(page)).toContainText("No new graves since they were cleared.");
  await expect(section(page).getByRole("button", { name: "Clear graves", exact: true })).toHaveCount(0);
  await expect(page.locator(".ka-wp", { hasText: WAYPOINT.name })).toBeVisible();
  await expect.poll(async () => typeof (await stored(page)).gravesClearedAt).toBe("number");
  expect((await stored(page)).waypoints).toHaveLength(1);
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await mapReady(page);
  await expect(toggle(page)).toBeChecked();
  await page.waitForTimeout(1500); // a few state pushes
  await expect(page.locator(".ka-grave")).toHaveCount(0);
});

test("as Kilnwarden hosts the pages: the server's last deaths do not bring cleared graves back, and a new death shows", async ({ page }) => {
  // the server's own list (Kiln.Admin's last 50 health-polling deaths), sent with every state push (each second)
  const serverDeaths = [
    { entity: 4101, pos: { x: 2500, y: 50, z: 6000 }, clock: 1000.5 },
    { entity: 4102, pos: { x: 3000, y: 50, z: 6200 }, clock: 1100 },
    { entity: 4101, pos: { x: 3500, y: 50, z: 6400 }, clock: 1200 },
  ];
  await seedHistory(page, []);
  await kapServer(page, (w) => { w.graveDeaths = serverDeaths; });
  await page.goto(HARNESS);
  await mapReady(page);
  await expect(page.locator(".ka-grave")).toHaveCount(3, LOAD);
  await expect(section(page).locator("h3 small")).toHaveText("3");

  // the switch works here too
  await toggle(page).uncheck();
  await expect(page.locator(".ka-grave")).toHaveCount(0);
  await toggle(page).check();
  await expect(page.locator(".ka-grave")).toHaveCount(3);

  await clearAll(page, 3);
  await expect(page.locator(".ka-grave")).toHaveCount(0);
  await expect(page.locator(".ka-wp", { hasText: WAYPOINT.name })).toBeVisible();
  // the server keeps sending the same three: they stay cleared
  await page.waitForTimeout(2500);
  await expect(page.locator(".ka-grave")).toHaveCount(0);

  // a death after the clear shows (the cleared three are still in the server's list)
  serverDeaths.push({ entity: 4102, pos: { x: 5000, y: 50, z: 6600 }, clock: 1300 });
  await expect(page.locator(".ka-grave")).toHaveCount(1, LOAD);
  await expect(section(page).locator("h3 small")).toHaveText("1");
  await expect(section(page)).toContainText("Ysolde");

  // a reload (a new connection; the server's list has all four): only the new one
  await page.reload();
  await mapReady(page);
  await expect(page.locator(".ka-grave")).toHaveCount(1, LOAD);
  await page.waitForTimeout(2500);
  await expect(page.locator(".ka-grave")).toHaveCount(1);
  await expect(page.locator(".ka-wp", { hasText: WAYPOINT.name })).toBeVisible();
});

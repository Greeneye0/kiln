// The admin map's "Find & filter" never draws an invisible marker, and gets its data from the host's asset API where
// the map art has none (0.2.0-dev.33.18; src/admin/map/finder.ts, AdminHost.mapFinderRoot / mapFinderIconsRoot):
//   - the front desk's case: the four finder files dropped into map/data/ without any icon (no i-, p-, g-icon_chest-
//     pictures): the panel shows each entry's dot instead of a broken picture, and the map draws the spawns' and the
//     chests' dots (pixels of their colours on the map's canvas) where it drew nothing before;
//   - no map art at all (a rented server's Kilnwarden, a launcher without the game): the Find tab reads the host's API
//     (data and icons at the build the host names) and draws its icons; an icon the API lacks is a dot;
//   - an icon that failed is not asked again when its row mounts again (the tab switched away and back);
//   - a host that learns its roots after the page opened (Kilnwarden reads its owner's setting after the sign-in) is
//     picked up; an API that does not answer (offline) says so, and "Retry" loads it once it answers;
//   - a waypoint without the art's icon is a gold dot on the map, not a broken picture.
// Synthetic data and pictures only: no game art. The asset API is the test's own (page.route), never the network: every
// request to it is answered here, and nothing asks `latest` (Playwright does not route the request a fulfilled redirect
// leads to, so the redirect to a concrete build and its pinning are unit/admin-map-finder.test.ts's).
import { expect, test, type Page, type Request } from "@playwright/test";
import { kapServer } from "./fixtures/kapServer";

const MAP = "/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/map";
const LOAD = { timeout: 30_000 };
const API = "https://assets.kiln.nexus/v1/";
const CORS = { "Access-Control-Allow-Origin": "*" };
/** A 40 px icon in one flat colour (#ffc75f) with a dark edge. */
const ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40"><rect x="3" y="3" width="34" height="34" fill="#ffc75f" stroke="#27190d" stroke-width="3"/></svg>';
const TILE = '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"><rect width="256" height="256" fill="#302d26"/></svg>';

const FIND = {
  spawns: {
    wolf: { n: "Test wolf", c: 2, img: "p-creature-wolf.webp", o: [0, 2] },
    ghost: { n: "Test ghost", c: 1, img: "p-creature-ghost.webp", o: [2, 1] },
  },
  gather: {}, ore: {},
  chests: { sword: { n: "Test sword", c: 1, img: "i-test-sword.webp", g: "Weapons" } },
  drops: {},
};
/** pts.bin: (x*6, z*6) as little-endian u16 pairs; the wolves just west of the view's centre (5120, 5120), the ghost east. */
function pts(): Buffer {
  const q = [5100, 5120, 5090, 5135, 5150, 5120].map((v) => v * 6);
  const b = Buffer.alloc(q.length * 2);
  q.forEach((v, i) => b.writeUInt16LE(v, i * 2));
  return b;
}
const CHESTS = { chests: [[5120, 5100, 50, 1, 20]], items: { sword: [0] } };

/** The map open at the world's centre with a tab (Find) and these finders shown; the relief off (synthetic tiles).
 *  `host`: the asset API roots the host gives; `late`: none until the test sets window.__finderRoots. */
async function open(page: Page, finders: { kind: string; slug: string }[], host?: { data: string; icons: string }, opts: { late?: boolean; tab?: string } = {}) {
  await page.addInitScript(({ finders, host, late, tab }) => {
    const w = window as unknown as Record<string, unknown>;
    const roots = () => (late ? (w.__finderRoots as { data: string; icons: string } | undefined) : host);
    w.__kilnHarnessHost = host || late ? { mapFinderRoot: () => roots()?.data, mapFinderIconsRoot: () => roots()?.icons } : {};
    const get = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, ...args: unknown[]) {
      return args[0] === "webgl2" ? null : Reflect.apply(get, this, args);
    } as typeof get;
    localStorage.setItem("kiln.admin.map.v1", JSON.stringify({ view: { x: 5120, z: 5120, zoom: 5 }, tab, side: true, finders, chestLv: [5, 50] }));
  }, { finders, host, late: !!opts.late, tab: opts.tab ?? "find" });
  await kapServer(page, (world) => { world.tick = () => undefined; });
  await page.goto(MAP);
}

/** Pixels on the map's canvases within a few steps of one colour (a dot's or an icon's fill). */
function pixels(page: Page, hex: string): Promise<number> {
  return page.evaluate((hex) => {
    const [R, G, B] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16));
    let n = 0;
    for (const c of document.querySelectorAll<HTMLCanvasElement>(".ka-map canvas")) {
      const ctx = c.getContext("2d");
      if (!ctx || !c.width || !c.height) continue;
      const d = ctx.getImageData(0, 0, c.width, c.height).data;
      for (let i = 0; i < d.length; i += 4) if (d[i + 3] > 200 && Math.abs(d[i] - R) < 10 && Math.abs(d[i + 1] - G) < 10 && Math.abs(d[i + 2] - B) < 10) n++;
    }
    return n;
  }, hex);
}

test("the four finder files without icons: dots in the panel and on the map, never an invisible marker", async ({ page }) => {
  // map art with its relief probe and tiles, markers (none), and the dropped finder files; no icon at all
  const icons: string[] = [];
  await page.route("**/assets-local/map/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.includes("/map/i/")) icons.push(path);
    if (path.endsWith("/markers.json")) return route.fulfill({ json: { cats: [], points: [], labels: [] } });
    if (path.endsWith("/data/find.json")) return route.fulfill({ json: FIND });
    if (path.endsWith("/data/pts.bin")) return route.fulfill({ contentType: "application/octet-stream", body: pts() });
    if (path.endsWith("/data/chests.json")) return route.fulfill({ json: CHESTS });
    if (path.includes("/map/i/")) return route.fulfill({ status: 404, body: "" });
    return route.fulfill({ contentType: "image/svg+xml", body: TILE });
  });
  await open(page, [{ kind: "spawns", slug: "wolf" }, { kind: "chests", slug: "sword" }]);
  const mine = page.locator(".ka-map-mine");
  await expect(mine).toContainText("Test wolf", LOAD);
  // the panel: the entries' dots in their colours, no broken picture
  await expect(mine.locator(".ka-dot[data-icon-fallback]")).toHaveCount(2);
  await expect(mine.locator("img")).toHaveCount(0);
  await expect(page.locator("[data-find-source]")).toHaveAttribute("data-find-source", "art");
  // the map: the wolves' dots (the spawns' red) and the gold chest's dot, where their icons did not load
  await expect.poll(() => pixels(page, "#e0533a"), LOAD).toBeGreaterThan(20);
  await expect.poll(() => pixels(page, "#f2c14e"), LOAD).toBeGreaterThan(10);
  // the icons that failed are not asked again when the panel's rows mount again (the tab away and back)
  const finderIcons = () => icons.filter((p) => /\/(p-creature-|i-test-|g-icon_chest-|p-chest-)/.test(p)).length;
  expect(icons.some((p) => p.endsWith("/p-creature-wolf.webp"))).toBe(true);
  const before = finderIcons();
  await page.getByRole("tab", { name: "Live" }).click();
  await page.getByRole("tab", { name: "Find & filter" }).click();
  await expect(mine.locator(".ka-dot[data-icon-fallback]")).toHaveCount(2);
  await page.waitForTimeout(500);
  expect(finderIcons()).toBe(before);
});

/** The test's asset API at build 1287369 (the wolf's icon and the chests' pins, not the ghost's); `down()`: every
 *  request fails as offline. Each request asked is kept as "METHOD /path". */
async function assetApi(page: Page, asked: string[], down: () => boolean = () => false) {
  await page.route(`${API}**`, (route) => {
    const req: Request = route.request();
    const url = new URL(req.url());
    asked.push(`${req.method()} ${url.pathname}`);
    if (down()) return route.abort("internetdisconnected");
    const m = /^\/v1\/(map-finder|map-finder-icons)\/1287369\/(.+)$/.exec(url.pathname);
    if (!m) return route.fulfill({ status: 404, headers: CORS, body: "" });
    const [, kind, file] = m;
    if (kind === "map-finder") {
      if (file === "find.json") return route.fulfill({ headers: CORS, json: FIND });
      if (file === "pts.bin") return route.fulfill({ headers: CORS, contentType: "application/octet-stream", body: pts() });
      if (file === "chests.json") return route.fulfill({ headers: CORS, json: CHESTS });
    }
    // the API has the wolf's icon and the chests' pins, not the ghost's
    if (kind === "map-finder-icons" && /^(p-creature-wolf|p-chest-gold)\.webp$/.test(file)) return route.fulfill({ headers: CORS, contentType: "image/svg+xml", body: ICON });
    return route.fulfill({ status: 404, headers: CORS, body: "" });
  });
}
const AT_BUILD = { data: `${API}map-finder/1287369/`, icons: `${API}map-finder-icons/1287369/` };

test("no map art: the Find tab reads the host's asset API at its build and draws its icons", async ({ page }) => {
  const asked: string[] = [];
  await page.route("**/assets-local/**", (route) => route.fulfill({ status: 404, body: "" }));
  await assetApi(page, asked);
  await open(page, [{ kind: "spawns", slug: "wolf" }, { kind: "spawns", slug: "ghost" }], { data: `${API}map-finder/1287369/`, icons: `${API}map-finder-icons/1287369/` });
  const mine = page.locator(".ka-map-mine");
  await expect(mine).toContainText("Test ghost", LOAD);
  await expect(page.locator("[data-find-source]")).toHaveAttribute("data-find-source", "api");
  // the wolf's icon from the pinned build; the ghost's (not in the API) as its dot
  await expect(mine.locator("img")).toHaveCount(1);
  await expect(mine.locator("img")).toHaveAttribute("src", `${API}map-finder-icons/1287369/p-creature-wolf.webp`);
  await expect(mine.locator(".ka-dot[data-icon-fallback]")).toHaveCount(1);
  // the map: the wolves' icons (their fill) and the ghost's dot
  await expect.poll(() => pixels(page, "#ffc75f"), LOAD).toBeGreaterThan(40);
  await expect.poll(() => pixels(page, "#e0533a"), LOAD).toBeGreaterThan(10);
  // the data and the icons from the host's build: find.json, one HEAD to pin the icons' base, pts.bin
  expect(asked.filter((a) => a.includes("/latest/"))).toEqual([]);
  expect(asked).toContain("GET /v1/map-finder/1287369/find.json");
  expect(asked).toContain("HEAD /v1/map-finder-icons/1287369/p-creature-wolf.webp");
  expect(asked).toContain("GET /v1/map-finder/1287369/pts.bin");
});

test("a host without the asset API and no map art: the Find tab says the data is missing (not loading forever)", async ({ page }) => {
  await page.route("**/assets-local/**", (route) => route.fulfill({ status: 404, body: "" }));
  // a waypoint: without the art's waypoint icon the map draws its gold dot, not a broken picture
  await page.addInitScript(() => localStorage.setItem("kiln.admin.history.v1.lab", JSON.stringify({ waypoints: [{ name: "Finder test cairn", pos: { x: 5120, y: 50, z: 5120 }, at: 1764000000 }] })));
  await open(page, []);
  await expect(page.locator(".ka-map-panel")).toContainText("The finder's data", LOAD);
  await expect(page.locator("[data-find-problem]")).toHaveAttribute("data-find-problem", "missing");
  const wp = page.locator(".ka-wp", { hasText: "Finder test cairn" });
  await expect(wp.locator(".ka-wp-dot")).toBeVisible(LOAD);
  await expect(wp.locator("img")).toHaveCount(0);
});

test("a host that gives its roots after the page opened (Kilnwarden after the sign-in): the Find tab picks them up", async ({ page }) => {
  const asked: string[] = [];
  await page.route("**/assets-local/**", (route) => route.fulfill({ status: 404, body: "" }));
  await assetApi(page, asked);
  await open(page, [{ kind: "spawns", slug: "wolf" }], undefined, { late: true, tab: "live" });
  await expect(page.getByRole("tab", { name: "Live" })).toHaveClass(/on/, LOAD);
  await page.getByRole("tab", { name: "Find & filter" }).click();
  await expect(page.locator("[data-find-problem]")).toHaveAttribute("data-find-problem", "missing", LOAD);
  // the host's setting arrives: the next render reads the roots and loads the finder from the API
  await page.evaluate((roots) => { (window as unknown as Record<string, unknown>).__finderRoots = roots; }, AT_BUILD);
  await page.getByRole("tab", { name: "Live" }).click();
  await page.getByRole("tab", { name: "Find & filter" }).click();
  await expect(page.locator("[data-find-source]")).toHaveAttribute("data-find-source", "api", LOAD);
  await expect(page.locator(".ka-map-mine")).toContainText("Test wolf");
  expect(asked).toContain("GET /v1/map-finder/1287369/find.json");
});

test("offline: the Find tab says the asset API did not answer, and Retry loads it once it does", async ({ page }) => {
  const asked: string[] = [];
  let offline = true;
  await page.route("**/assets-local/**", (route) => route.fulfill({ status: 404, body: "" }));
  await assetApi(page, asked, () => offline);
  await open(page, [{ kind: "spawns", slug: "wolf" }], AT_BUILD);
  const problem = page.locator("[data-find-problem]");
  await expect(problem).toHaveAttribute("data-find-problem", "unreachable", LOAD);
  await expect(problem).toContainText("Kiln's asset API");
  const tries = asked.filter((a) => a.endsWith("/find.json")).length;
  // nothing keeps asking while it is down
  await page.waitForTimeout(1000);
  expect(asked.filter((a) => a.endsWith("/find.json")).length).toBe(tries);
  offline = false;
  await problem.getByRole("button", { name: "Retry" }).click();
  await expect(page.locator("[data-find-source]")).toHaveAttribute("data-find-source", "api", LOAD);
  await expect(page.locator(".ka-map-mine img")).toHaveAttribute("src", `${API}map-finder-icons/1287369/p-creature-wolf.webp`);
  await expect.poll(() => pixels(page, "#ffc75f"), LOAD).toBeGreaterThan(20);
});

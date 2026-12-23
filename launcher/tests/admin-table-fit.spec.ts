// The phone minimum (31.35: every admin table is at least 560 px wide on a phone and scrolls sideways in its own box) and
// its per-table opt-out (.ka-table-fit, dev.32): the combat tally, made to fit a phone with its narrow column set, shows
// all its columns at 390 px and 360 px, and at 320 px (too narrow for them) it scrolls as one, its rows under their
// heads; a normal wide table (the Combat page's Deaths) still scrolls in its box.
// In a small window and a language with long words the tables with row buttons (Spawners, Places, Bases, the locked
// objects, Raids, Teams) keep every button whole and every column under its head, and scroll sideways as one.
import { expect, test, type Locator, type Page } from "@playwright/test";
import { kapServer } from "./fixtures/kapServer";
import { installProtect } from "./fixtures/protectMock";

const HARNESS = (hash: string) => `/src/admin/harness/index.html?kap=ws://kap.test/kap#/servers/lab/admin/${hash}`;
const LOAD = { timeout: 30_000 };

test.use({ viewport: { width: 390, height: 844 } });

async function kilnwardenHost(page: Page) {
  await page.addInitScript(() => { (window as unknown as { __kilnHarnessHost: unknown }).__kilnHarnessHost = { kind: "kilnwarden" }; });
}

/** The table's box and what it holds: its width on screen, its content's width, and its column heads' right edges. */
const measure = (table: Locator) => table.evaluate((el) => {
  const box = el.getBoundingClientRect();
  const heads = [...el.querySelectorAll('[role="columnheader"]')].map((h) => h.getBoundingClientRect());
  return { left: box.left, right: box.right, client: el.clientWidth, scroll: el.scrollWidth, heads: heads.map((h) => ({ left: h.left, right: h.right })) };
});

test("a phone: the combat tally shows every column; a wide table still scrolls in its own box", async ({ page }) => {
  await kilnwardenHost(page);
  await kapServer(page);
  await page.goto(HARNESS("combat"));
  await page.getByRole("tab", { name: "Tally" }).click(LOAD);
  const tally = page.getByRole("table", { name: "Combat tally" });
  await expect(tally.getByText("Brannoc")).toBeVisible(LOAD);
  // the narrow column set: Player, Dealt, Kills, Deaths, all inside the table's box and the window
  await expect(tally.getByRole("columnheader")).toHaveCount(4);
  const t = await measure(tally);
  expect(t.scroll, "the tally does not scroll sideways").toBeLessThanOrEqual(t.client + 1);
  expect(t.right).toBeLessThanOrEqual(390);
  for (const h of t.heads) {
    expect(h.left).toBeGreaterThanOrEqual(t.left - 1);
    expect(h.right, "a column head clipped by the table's box").toBeLessThanOrEqual(t.right + 1);
  }
  // the page itself does not scroll sideways either
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);

  // a normal table keeps the 560 px minimum and scrolls in its box
  await page.getByRole("tab", { name: "Tools" }).click();
  const deaths = page.getByRole("table", { name: "Deaths" });
  await expect(deaths).toBeVisible(LOAD);
  const d = await measure(deaths);
  expect(d.right).toBeLessThanOrEqual(390);
  expect(d.scroll, "the Deaths table is wider than its box").toBeGreaterThanOrEqual(560);
  expect(d.scroll).toBeGreaterThan(d.client);
  expect(await deaths.evaluate((el) => getComputedStyle(el).overflowX)).toBe("auto");
});

test("a 360 px phone fits the tally; a narrower one scrolls it as one, its rows under their heads", async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 700 });
  await kilnwardenHost(page);
  await kapServer(page);
  await page.goto(HARNESS("combat"));
  await page.getByRole("tab", { name: "Tally" }).click(LOAD);
  const tally = page.getByRole("table", { name: "Combat tally" });
  await expect(tally.getByText("Brannoc")).toBeVisible(LOAD);
  const parts = () => tally.evaluate((el) => {
    const head = el.querySelector(".k-table-head") as HTMLElement, body = el.querySelector(".k-table-scroll") as HTMLElement;
    const lastHead = [...head.querySelectorAll('[role="columnheader"]')].pop()!.getBoundingClientRect().right;
    const lastCell = [...body.querySelector('[role="row"]')!.querySelectorAll('[role="cell"]')].pop()!.getBoundingClientRect().right;
    return { client: el.clientWidth, scroll: el.scrollWidth, head: head.getBoundingClientRect().width, headClient: head.clientWidth,
      headScroll: head.scrollWidth, body: body.getBoundingClientRect().width, bodyClient: body.clientWidth, bodyScroll: body.scrollWidth, bodyRight: body.getBoundingClientRect().right, lastHead, lastCell };
  });
  // 360 px (a common phone): the four columns fit its 336 px box, nothing to scroll
  const fits = await parts();
  expect(fits.scroll, "the tally does not scroll sideways at 360 px").toBeLessThanOrEqual(fits.client + 1);
  expect(fits.lastCell).toBeLessThanOrEqual(fits.bodyRight + 1);
  // 320 px: the four columns need more than its 296 px box, so the table scrolls sideways in it
  await page.setViewportSize({ width: 320, height: 700 });
  await expect.poll(() => tally.evaluate((el) => el.clientWidth)).toBeLessThan(300);
  const m = await parts();
  expect(m.scroll, "the tally is wider than its box").toBeGreaterThan(m.client);
  // its head and its rows are one width, and neither scrolls on its own (the rows would slide out from under their heads)
  expect(Math.abs(m.body - m.head), "the head and the rows are one width").toBeLessThanOrEqual(1);
  expect(m.headScroll, "the head's columns fit the head").toBeLessThanOrEqual(m.headClient + 1);
  expect(m.bodyScroll, "the rows do not scroll sideways on their own").toBeLessThanOrEqual(m.bodyClient + 1);
  // scrolled to its end, the last column's cells are under its head and not clipped by the rows' box
  await tally.evaluate((el) => { el.scrollLeft = el.scrollWidth; });
  const end = await parts();
  expect(Math.abs(end.lastCell - end.lastHead), "the last cells line up with their head").toBeLessThanOrEqual(1);
  expect(end.lastCell, "the last cells are inside the rows' box").toBeLessThanOrEqual(end.bodyRight + 1);
});

/** What is wrong with a table's columns: a cell that is not under its head, a button its cell cuts, rows that scroll by themselves. */
const faults = (table: Locator) => table.evaluate((el) => {
  const out: string[] = [];
  const [head, ...rows] = [...el.querySelectorAll('[role="row"]')].map((r) => [...r.children] as HTMLElement[]);
  rows.forEach((cells, r) => cells.forEach((cell, c) => {
    const a = cell.getBoundingClientRect(), b = head[c].getBoundingClientRect();
    // a cell at its column's right edge is as wide as its content: one of its edges is the column's
    if (Math.min(Math.abs(a.left - b.left), Math.abs(a.right - b.right)) > 1) out.push(`row ${r} column ${c}: ${a.left}..${a.right} under ${b.left}..${b.right}`);
    for (const button of cell.querySelectorAll("button")) {
      const at = button.getBoundingClientRect();
      if (at.left < a.left - 1 || at.right > a.right + 1 || button.scrollWidth > button.clientWidth + 1) out.push(`row ${r}: "${button.textContent}" is cut`);
    }
  }));
  const body = el.querySelector(".k-table-scroll, .ka-bases-body")!;
  if (body.scrollWidth > body.clientWidth + 1) out.push(`the rows scroll by themselves: ${body.scrollWidth} in ${body.clientWidth}`);
  return out;
});

for (const [which, count] of [["spawners", 2], ["bases", 2], ["raids", 3], ["teams", 2]] as const) {
  test(`${which} in German at 1024 px: whole buttons, columns under their heads, scrolling as one`, async ({ page }) => {
    await page.setViewportSize({ width: 1024, height: 640 });
    await page.addInitScript(() => {
      Object.defineProperty(navigator, "languages", { get: () => ["de", "en"] });
      (window as unknown as { __kilnHarnessProtect: boolean }).__kilnHarnessProtect = true;
    });
    await kilnwardenHost(page);
    await kapServer(page, (world) => {
      if (which === "bases" || which === "teams") {
        installProtect(world);
        return;
      }
      const what = (world as unknown as { fx: { creatures: { template: string }[] } }).fx.creatures[0].template;
      if (which === "raids") {
        world.run("groups_set", { name: "Wolf pack", lines: [{ what, count: 3, loot: "game" }] });
        world.run("raids_set", { name: "Night raid", group: "Wolf pack", place: "Ember Gate", onlyWhenOccupied: true, warnSeconds: 30, enabled: true });
        world.run("raid_launch", { group: "Wolf pack", place: "Ember Gate" });
        return;
      }
      // more than the table shows at once
      for (let i = 1; i <= 15; i++) world.run("spawners_set", { name: `Wolves at gate ${i}`, what, x: 10240, y: 512, z: 10240, count: 3, respawnSeconds: 300, radius: 64, spread: 4, enabled: true });
    });
    await page.goto(HARNESS(which));
    await page.waitForFunction(() => document.documentElement.lang === "de", undefined, LOAD);
    const tables = page.getByRole("table");
    await expect(tables).toHaveCount(count, LOAD);
    const first = tables.first();
    for (const table of await tables.all()) {
      await expect(table.getByRole("cell").first()).toBeVisible(LOAD);
      await expect.poll(() => faults(table)).toEqual([]);
    }
    if (which === "raids") {
      // a launch that runs: the button turns busy, the table does not move
      const launch = tables.nth(1).getByRole("row").nth(1).getByRole("button").first();
      const [idle, busy] = await launch.evaluate((el) => {
        const width = () => el.getBoundingClientRect().width;
        const before = width();
        el.setAttribute("aria-busy", "true");
        el.insertAdjacentHTML("afterbegin", '<span class="k-spin"></span>');
        const during = width();
        el.firstElementChild!.remove();
        el.removeAttribute("aria-busy");
        return [before, during];
      });
      expect(busy).toBe(idle);
    }
    // the teams table may fit its box at this width: nothing to scroll to
    if (which === "teams") return;
    // the last button of a row lies outside the box until it has the focus
    const button = first.getByRole("row").nth(1).getByRole("button").last();
    const place = () => first.evaluate((el) => ({ scrolled: el.scrollLeft, right: el.getBoundingClientRect().right }));
    const right = async () => (await button.boundingBox())!.x + (await button.boundingBox())!.width;
    expect(await right()).toBeGreaterThan((await place()).right);
    await button.focus();
    expect((await place()).scrolled).toBeGreaterThan(0);
    expect(await right()).toBeLessThanOrEqual((await place()).right + 1);
    expect(await faults(first), "scrolled, the head is still over the rows").toEqual([]);
    if (which === "spawners") {
      const body = first.locator(".k-table-scroll");
      await body.evaluate((el) => { el.scrollTop = el.scrollHeight; });
      await expect(first.getByRole("row", { name: /Wolves at gate 15/ })).toBeVisible();
      expect(await faults(first)).toEqual([]);
    }
  });
}

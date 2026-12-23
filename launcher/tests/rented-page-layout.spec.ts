// A rented server's page, laid out (peter, #support 1583658787175268392; 0.2.0-dev.33.18). Two things broke on it:
// - the server's mods were a bare list (bullets, the pick box, drag grip and switch over the mod's name, its "···" menu
//   on a line of its own) where the Library beside it, and the Mods page of a server on this PC, show card rows;
// - the page stopped at the window's bottom edge: its body had no scroll container under the page's overflow: hidden,
//   so whatever did not fit (the pack code's sections, the "not in the pack" banner, Reset world) could not be reached.
// Peter's server: two mods put there by hand (Kilnwarden and kiln-admin), Hearth Dusk, a 2560 x 1369 window.
//   bun x playwright test tests/rented-page-layout.spec.ts
// KILN_SHOTS=<dir> also writes the page's screenshots there (the lane's before/after; skipped otherwise).
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

const PETER = { width: 2560, height: 1369 };
const SMALL = { width: 1280, height: 720 };

const BY_HAND = [
  { id: "kilnwarden", version: "0.3.3", folder: "kilnwarden", enabled: true, source: null, clients: null, state: null, kind: "kiln" },
  { id: "kiln-admin", version: "0.2.0", folder: "kiln-admin", enabled: true, source: null, clients: null, state: null, kind: "kiln" },
];
/** (review) A mod put there by hand whose id and version are longer than its row. */
const LONG = { id: "kiln-an-extremely-long-mod-identifier-that-keeps-going-and-going-and-going-v2", version: "12.345.6789-beta.42+build.20261218",
  folder: "kiln-long", enabled: false, source: null, clients: null, state: null, kind: "kiln" };

/** A rented server linked as "Mycelia" (its certificate trusted), with peter's two mods put there by hand (or `mods`). */
async function mycelia(page: Page, mods: Record<string, unknown>[] = BY_HAND) {
  await page.goto("/?look=new#/servers");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.getByTestId("rented-open").click();
  const d = page.getByRole("dialog", { name: "Link a rented server" });
  await d.getByTestId("rented-name").fill("Mycelia");
  await d.getByTestId("rented-protocol").selectOption("ftps-explicit");
  await d.getByTestId("rented-host").fill("203.0.113.7");
  await d.getByTestId("rented-user").fill("u123");
  await d.getByTestId("rented-password").fill("hunter2");
  await d.getByTestId("rented-link").click();
  await expect(d.getByTestId("rented-fingerprint")).toBeVisible();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
  await page.evaluate((m) => (window as unknown as { __kilnMock: { rented: { setMods: (id: string, m: unknown[]) => void } } }).__kilnMock.rented.setMods("mycelia", m), mods);
  await page.getByTestId("rented-refresh").click();
  await expect(page.locator("li[data-folder=kilnwarden]")).toBeVisible();
  await expect(page.locator("li[data-folder=kiln-admin]")).toBeVisible();
  await expect(page.getByTestId("players-pack")).toBeVisible();
}

type Box = { x: number; y: number; width: number; height: number };
const box = async (l: Locator): Promise<Box> => {
  const b = await l.boundingBox();
  expect(b, "the element has a box").not.toBeNull();
  return b!;
};
const overlaps = (a: Box, b: Box) => a.x < b.x + b.width - 0.5 && b.x < a.x + a.width - 0.5 && a.y < b.y + b.height - 0.5 && b.y < a.y + a.height - 0.5;

/** A mouse wheel turned down over the page's body (near its top left, clear of the Library's own list) as far as it
 *  goes: what peter did. (A script's scrollIntoView would also move a box with overflow: hidden; a wheel does not.) */
async function wheelDown(page: Page, testid = "rented-server") {
  const at = await box(page.locator(`[data-testid=${testid}] .k-server-page`));
  await page.mouse.move(at.x + 24, at.y + 30);
  for (let i = 0; i < 25; i++) await page.mouse.wheel(0, 500);
}

/** The page's last card, wheeled to: wholly in the window, and hit at its top and bottom edges (nothing clips it). */
async function lastCardReachable(page: Page, testid = "rented-server") {
  const last = page.locator(`[data-testid=${testid}] .k-server-page > :last-child`);
  await expect.poll(async () => {
    await wheelDown(page, testid);
    return last.evaluate((el) => Math.round(el.getBoundingClientRect().bottom) <= window.innerHeight);
  }, { message: "the wheel brings the last card's bottom edge into the window" }).toBe(true);
  const seen = await last.evaluate((el) => {
    const r = el.getBoundingClientRect();
    const hit = (y: number) => { const at = document.elementFromPoint(r.left + 12, y); return !!at && el.contains(at); };
    return { top: r.top, topHit: hit(r.top + 3), bottomHit: hit(r.bottom - 3) };
  });
  expect(seen.top).toBeGreaterThanOrEqual(0);
  expect(seen.topHit, "the last card's top edge is not clipped").toBe(true);
  expect(seen.bottomHit, "the last card's bottom edge is not clipped").toBe(true);
}

test("a rented server's mods are card rows: no bullets, the pick box, grip and switch beside the name, the menu on the row", async ({ page }) => {
  await page.setViewportSize(PETER);
  await mycelia(page);
  const list = page.getByRole("list", { name: "Server mods" });
  expect(await list.evaluate((el) => getComputedStyle(el).listStyleType)).toBe("none");
  for (const folder of ["kilnwarden", "kiln-admin"]) {
    const row = list.locator(`li[data-folder=${folder}]`);
    const look = await row.evaluate((el) => ({ display: getComputedStyle(el).display, list: getComputedStyle(el).listStyleType }));
    expect(look.display, `${folder}: a flex row, not a list item`).toBe("flex");
    expect(look.list).toBe("none");
    const r = await box(row);
    const name = await box(row.locator("strong"));
    await expect(row.getByRole("switch", { name: `${folder} on or off` })).toHaveCount(1);
    const sw = await box(row.locator(".k-toggle-track"));
    const menu = await box(row.getByRole("button", { name: `More for ${folder}` }));
    // one row: the switch, the name and the menu side by side inside it (the menu was on a line of its own under it)
    for (const [what, b] of [["switch", sw], ["name", name], ["menu", menu]] as const) {
      expect(b.y, `${folder}: the ${what} is inside its row`).toBeGreaterThanOrEqual(r.y - 0.5);
      expect(b.y + b.height, `${folder}: the ${what} is inside its row`).toBeLessThanOrEqual(r.y + r.height + 0.5);
    }
    expect(Math.abs((menu.y + menu.height / 2) - (name.y + name.height / 2)), `${folder}: the menu is on the name's line`).toBeLessThan(12);
    expect(overlaps(sw, name), `${folder}: the switch is beside the name, not over it`).toBe(false);
    expect(sw.x + sw.width).toBeLessThanOrEqual(name.x);
    if (folder === "kilnwarden") {
      const pick = await box(row.getByRole("checkbox", { name: "Pick kilnwarden" }));
      expect(overlaps(pick, sw), "the pick box is beside the switch, not over it").toBe(false);
      expect(overlaps(pick, name)).toBe(false);
      expect(pick.x + pick.width).toBeLessThanOrEqual(sw.x);
    }
  }
  // the backups list: card rows too, "Put back" on its row's line (a change keeps a backup: switch Kilnwarden off)
  await list.getByRole("switch", { name: "kilnwarden on or off" }).click({ force: true });
  await page.getByTestId("rented-write").click();
  const putBack = page.getByRole("button", { name: "Put back" }).first();
  await expect(putBack).toBeVisible();
  const backup = page.locator("li.k-list-item", { has: page.getByRole("button", { name: "Put back" }) }).first();
  expect(await backup.evaluate((el) => [getComputedStyle(el).display, getComputedStyle(el.parentElement!).listStyleType])).toEqual(["flex", "none"]);
  const [title, put] = [await box(backup.locator("strong")), await box(putBack)];
  expect(Math.abs((put.y + put.height / 2) - (title.y + title.height / 2)), "Put back is on the backup's line").toBeLessThan(12);
});

test("a long mod id ends in \u2026 on its row: one line, its grip beside it, clear of Remove (1280 x 720)", async ({ page }) => {
  await page.setViewportSize(SMALL);
  await mycelia(page, [...BY_HAND, LONG]);
  const row = page.locator("li[data-folder=kiln-long]");
  const name = row.locator("strong");
  await expect(name).toHaveAttribute("title", LONG.id);
  expect(await name.evaluate((el) => el.scrollWidth > el.clientWidth), "the id is cut, not wrapped").toBe(true);
  const [n, grip, remove] = [await box(name), await box(row.locator(".k-drag-grip")), await box(row.getByTestId("rented-remove-kiln-long"))];
  expect(n.height, "the id is one line").toBeLessThan(30);
  expect(Math.abs((grip.y + grip.height / 2) - (n.y + n.height / 2)), "the grip is on the id's line (it was alone above it)").toBeLessThan(6);
  expect(n.x + n.width, "the id stops before Remove").toBeLessThanOrEqual(remove.x);
  // the switch keeps its size beside the name block (a long name squeezed it, the grip and version over its end)
  const [track, block] = [await box(row.locator(".k-toggle-track")), await box(row.locator(".k-rented-mod-name"))];
  expect(track.width, "the switch keeps its width").toBeGreaterThanOrEqual(35.5);
  expect(track.x + track.width, "the name block starts after the switch").toBeLessThanOrEqual(block.x);
});

for (const [label, size] of [["a small window (1280 x 720)", SMALL], ["peter's window (2560 x 1369)", PETER]] as const) {
  test(`the page scrolls to its last card in ${label}`, async ({ page }) => {
    await page.setViewportSize(size);
    await mycelia(page);
    // the "not in the pack" banner and Reset world under it were past the window's edge with no way to scroll there
    await expect(page.getByTestId("players-pack")).toContainText("not in the pack");
    await lastCardReachable(page);
    // the head stays: the page's body scrolls under it
    await expect(page.getByTestId("rented-refresh")).toBeInViewport();
  });
}

// a control-port server's page is built the same way (one page, no section tabs) and was cut off the same way
test("a control-port server's page scrolls to its last card too (1280 x 720)", async ({ page }) => {
  await page.setViewportSize(SMALL);
  await page.goto("/?look=new#/servers");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.getByTestId("control-open").click();
  const d = page.getByRole("dialog", { name: "Link a remote Kiln server" });
  await d.getByTestId("control-host").fill("srv1.example.com:15637");
  await d.getByTestId("control-user").fill("owner");
  await d.getByTestId("control-password").fill("s3cret-pass-word");
  await d.getByTestId("control-connect").click();
  await expect(d.getByTestId("control-pin")).toContainText("sha256//");
  await d.getByTestId("control-link").click();
  await expect(page.getByTestId("control-status")).toBeVisible();
  await lastCardReachable(page, "control-server");
});

test("empty Kiln card renders no empty body band or stray bottom divider", async ({ page }) => {
  await page.setViewportSize(SMALL);
  await mycelia(page);
  const kilnCard = page.locator(".k-card", { has: page.getByRole("heading", { name: "Kiln", exact: true }) }).first();
  await expect(kilnCard).toBeVisible();
  await expect(kilnCard.locator(".k-card-body")).toHaveCount(0);
  const head = await kilnCard.locator(".k-card-head").evaluate((el) => {
    const s = getComputedStyle(el);
    return { borderBottomWidth: s.borderBottomWidth, paddingBottom: s.paddingBottom, marginBottom: s.marginBottom };
  });
  expect(head).toEqual({ borderBottomWidth: "0px", paddingBottom: "0px", marginBottom: "0px" });
});

test("rented plan dialog lists changes as styled rows without bullets", async ({ page }) => {
  await page.setViewportSize(SMALL);
  await mycelia(page);
  const list = page.getByRole("list", { name: "Server mods" });
  await list.getByRole("switch", { name: "kilnwarden on or off" }).click({ force: true });
  const changes = page.locator("[data-testid=rented-plan] ul.k-rented-changes");
  await expect(changes).toBeVisible();
  const ulStyle = await changes.evaluate((el) => {
    const s = getComputedStyle(el);
    return { listStyleType: s.listStyleType, paddingLeft: s.paddingLeft };
  });
  expect(ulStyle).toEqual({ listStyleType: "none", paddingLeft: "0px" });
  const rowStyle = await changes.locator("> li").first().evaluate((el) => {
    const s = getComputedStyle(el);
    return { display: s.display, listStyleType: s.listStyleType };
  });
  expect(rowStyle).toEqual({ display: "flex", listStyleType: "none" });
});

for (const [label, size] of [
  ["1080p at 200% scaling (960 x 540)", { width: 960, height: 540 }],
  ["1280 x 800 at 200% zoom (640 x 400)", { width: 640, height: 400 }],
] as const) {
  test(`small scaled viewport ${label} does not clip .k-app on Play or rented server`, async ({ page }) => {
    await page.setViewportSize(size);
    for (const look of ["new", "classic"] as const) {
      await page.goto(`/?look=${look}#/`);
      await page.locator(".k-splash").waitFor({ state: "detached" });
      const app = await page.locator(".k-app").evaluate((el) => {
        const r = el.getBoundingClientRect();
        return { right: Math.round(r.right), bottom: Math.round(r.bottom), vw: window.innerWidth, vh: window.innerHeight };
      });
      expect(app.right, `${look} Play .k-app right fits viewport`).toBeLessThanOrEqual(app.vw);
      expect(app.bottom, `${look} Play .k-app bottom fits viewport`).toBeLessThanOrEqual(app.vh);
      if (look === "new") {
        // Play's command card must keep its intrinsic height when stacked to one column at narrow scaled viewports.
        const cmd = await box(page.locator(".k-d6-command"));
        const playBtn = await box(page.locator(".k-d6-play"));
        expect(cmd.height, `${label} .k-d6-command does not collapse`).toBeGreaterThan(150);
        expect(playBtn.y + playBtn.height, `${label} Play button stays inside .k-d6-command`).toBeLessThanOrEqual(cmd.y + cmd.height + 1);
      }
    }
    await mycelia(page);
    const app = await page.locator(".k-app").evaluate((el) => {
      const r = el.getBoundingClientRect();
      return { right: Math.round(r.right), bottom: Math.round(r.bottom), vw: window.innerWidth, vh: window.innerHeight };
    });
    expect(app.right, "rented server .k-app right fits viewport").toBeLessThanOrEqual(app.vw);
    expect(app.bottom, "rented server .k-app bottom fits viewport").toBeLessThanOrEqual(app.vh);
    await lastCardReachable(page);
  });
}

test("screenshots of the page (KILN_SHOTS)", async ({ page }) => {
  const dir = process.env.KILN_SHOTS;
  test.skip(!dir, "KILN_SHOTS=<dir> writes the lane's screenshots");
  mkdirSync(dir!, { recursive: true });
  for (const [name, size] of [["peter-2560x1369", PETER], ["small-1280x720", SMALL]] as const) {
    await page.setViewportSize(size);
    if (name.startsWith("peter")) await mycelia(page);
    await page.locator("[data-testid=rented-server], [data-testid=rented-server] .k-server-page").evaluateAll((els) => els.forEach((el) => el.scrollTo(0, 0)));
    await page.screenshot({ path: join(dir!, `${name}-top.png`) });
    await wheelDown(page);
    await page.waitForTimeout(600);
    await page.screenshot({ path: join(dir!, `${name}-bottom.png`) });
  }
});

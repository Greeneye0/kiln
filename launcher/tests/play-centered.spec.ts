// Play sits centred under the arch (0.2.0-dev.33.18, owner: "the play button isn't centered and it's driving me crazy").
// The launch row was Play's bar and its ⋯ button side by side, so the bar and its word sat ~30 px left of the arch's
// centre line, the profile row and the card. Now the bar is the row's whole width with ⋯ as its right-hand segment, and
// the word ("▶ Play", or "Running · 0:05") is centred on the whole bar, never under ⋯. Measured at 1024 x 640 (the
// smallest window), 1280 x 720 and 2560 x 1369, plain and running. ⋯ covers the bar's right end, its rim too: a click on
// its very edge opens the menu and never starts the game.
//   bun x playwright test tests/play-centered.spec.ts   (SHOTS_DIR=... keeps screenshots, Hearth Dusk and Classic)
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

const SHOTS = process.env.SHOTS_DIR;

type Box = { x: number; y: number; width: number; height: number };
const mid = (b: Box) => b.x + b.width / 2;
const union = (a: Box, b: Box): Box => {
  const x = Math.min(a.x, b.x), y = Math.min(a.y, b.y);
  return { x, y, width: Math.max(a.x + a.width, b.x + b.width) - x, height: Math.max(a.y + a.height, b.y + b.height) - y };
};

type Mock = Record<string, (...args: unknown[]) => unknown>;
const mock = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const);

async function open(page: Page, look: "new" | "classic" = "new") {
  await page.goto(`/?look=${look}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
}

const play = (page: Page) => page.getByTestId("newlook-play-btn");
const more = (page: Page) => page.locator(".k-d6-launch-more");

/** The word on Play: its label, with the glyph in front of it when it shows (the plain "▶ Play"). */
async function wordBox(page: Page): Promise<Box> {
  const label = (await play(page).locator(".k-d6-play-label").boundingBox())!;
  const glyph = play(page).locator(".k-play-glyph");
  return (await glyph.count()) ? union(label, (await glyph.boundingBox())!) : label;
}

async function expectCentred(page: Page) {
  const arch = (await page.locator(".k-d6-command .k-d6-arch").boundingBox())!;
  const profiles = (await page.locator(".k-d6-command .k-d6-profiles").boundingBox())!;
  const bar = (await play(page).boundingBox())!;
  const word = await wordBox(page);
  const dots = (await more(page).boundingBox())!;
  // the arch, the profile row and the card share one centre line; Play's word and its bar sit on it
  expect(Math.abs(mid(word) - mid(arch)), `word ${mid(word)} vs arch ${mid(arch)}`).toBeLessThanOrEqual(1);
  expect(Math.abs(mid(bar) - mid(profiles)), `bar ${mid(bar)} vs profiles ${mid(profiles)}`).toBeLessThanOrEqual(1);
  // one bar: as wide as the profile row, ⋯ its right-hand segment covering the bar's right end (top, right and bottom,
  // its rim included: a click on ⋯'s edge is ⋯'s), the word clear of ⋯
  expect(Math.abs(bar.width - profiles.width)).toBeLessThanOrEqual(1);
  expect(dots.x).toBeGreaterThan(bar.x + bar.width / 2);
  for (const [a, b] of [[dots.y, bar.y], [bar.x + bar.width, dots.x + dots.width], [bar.y + bar.height, dots.y + dots.height]]) {
    expect(Math.abs(a - b)).toBeLessThanOrEqual(0.5);
  }
  expect(word.x + word.width).toBeLessThanOrEqual(dots.x);
}

/** What a click at (x, y) lands on: "play", "more" or "none". */
const hit = (page: Page, x: number, y: number) => page.evaluate(([x, y]) => {
  const el = document.elementFromPoint(x, y);
  return el?.closest(".k-d6-play") ? "play" : el?.closest(".k-d6-launch-more") ? "more" : "none";
}, [x, y] as const);

async function shot(page: Page, name: string) {
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: `${SHOTS}/${name}.png` });
  // the arch and the launch row, close up
  const card = page.locator(".k-d6-command");
  if (await card.count()) {
    const arch = (await card.locator(".k-d6-arch").boundingBox())!;
    const row = (await page.locator(".k-d6-command .k-d6-profiles").boundingBox())!;
    const box = (await card.boundingBox())!;
    await page.screenshot({ path: `${SHOTS}/${name}-crop.png`, clip: { x: box.x, y: arch.y, width: box.width, height: row.y + row.height - arch.y + 8 } });
  } else {
    const hero = page.locator(".k-hero");
    if (await hero.count()) await hero.screenshot({ path: `${SHOTS}/${name}-crop.png` });
  }
}

// 1024 x 640: the smallest window (tauri.conf.json), the narrow card's slimmer ⋯
for (const [w, h] of [[1024, 640], [1280, 720], [2560, 1369]] as const) {
  test(`${w} x ${h}: Play's word and bar are centred under the arch, plain and running`, async ({ page }) => {
    await page.setViewportSize({ width: w, height: h });
    await open(page);
    await expect(play(page)).toBeEnabled();
    await expect(play(page)).toHaveClass(/\bplain\b/);
    await expectCentred(page);

    // running: the longer word ("Running · 0:05") stays on the centre line and clear of ⋯
    await mock(page, "externalStart", "client-steam", Date.now() - 65_000);
    await expect(play(page)).toHaveClass(/\brunning\b/, { timeout: 15_000 });
    await expect(play(page).locator(".k-d6-play-label")).toContainText(/\d:\d\d/);
    await expectCentred(page);
  });
}

test("both parts take the keyboard with a visible ring; a long running word is cut before ⋯", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 720 });
  await open(page);
  await expect(play(page)).toBeEnabled();
  // Tab reaches Play, then ⋯; each draws its own focus ring
  await play(page).focus();
  await expect(play(page)).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(more(page)).toBeFocused();
  const ring = await more(page).evaluate((el) => {
    const cs = getComputedStyle(el);
    return { style: cs.outlineStyle, width: parseFloat(cs.outlineWidth) };
  });
  expect(ring.style).not.toBe("none");
  expect(ring.width).toBeGreaterThan(0);
  // the menu opens from the segment and Escape brings focus back to it
  await page.keyboard.press("Enter");
  await expect(page.getByRole("menu")).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(page.getByRole("menu")).toHaveCount(0);
  await expect(more(page)).toBeFocused();

  await mock(page, "externalStart", "client-steam", Date.now() - 65_000);
  await expect(play(page)).toHaveClass(/\brunning\b/, { timeout: 15_000 });
  // a translation's long word: cut with an ellipsis, still centred, never under ⋯
  const label = play(page).locator(".k-d6-play-label");
  await label.evaluate((el) => {
    el.textContent = "Läuft gerade mit allen Mods und dem Profil des Servers · 1:05:00 ".repeat(2);
  });
  expect(await label.evaluate((el) => el.scrollWidth > el.clientWidth)).toBe(true);
  expect(await label.evaluate((el) => getComputedStyle(el).textOverflow)).toBe("ellipsis");
  const word = (await label.boundingBox())!;
  const dots = (await more(page).boundingBox())!;
  const bar = (await play(page).boundingBox())!;
  expect(word.x + word.width).toBeLessThanOrEqual(dots.x);
  expect(Math.abs(mid(word) - mid(bar))).toBeLessThanOrEqual(1);
});

test("a click anywhere on ⋯, its very edge too, opens the menu and never starts the game", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 720 });
  await open(page);
  await expect(play(page)).toBeEnabled();
  const bar = (await play(page).boundingBox())!;
  const dots = (await more(page).boundingBox())!;
  // every whole pixel from the seam out past the bar's right edge, and from above the bar to below it through ⋯: never
  // Play (the bar's 1 px rim round ⋯ is ⋯'s; its edges may sit between pixels, so the outermost one may be no one's)
  const midY = Math.round(bar.y + bar.height / 2), dotsX = Math.round(dots.x + dots.width / 2);
  const across: number[] = [], down: number[] = [];
  for (let x = Math.ceil(dots.x); x <= Math.ceil(bar.x + bar.width) + 1; x++) across.push(x);
  for (let y = Math.floor(bar.y) - 1; y <= Math.ceil(bar.y + bar.height) + 1; y++) down.push(y);
  const acrossHits = await Promise.all(across.map((x) => hit(page, x, midY)));
  const downHits = await Promise.all(down.map((y) => hit(page, dotsX, y)));
  expect(acrossHits).not.toContain("play");
  expect(downHits).not.toContain("play");
  expect(acrossHits.filter((h) => h === "more").length).toBeGreaterThanOrEqual(Math.floor(dots.width) - 1);
  expect(downHits.filter((h) => h === "more").length).toBeGreaterThanOrEqual(Math.floor(bar.height) - 1);
  // a little left of the seam is Play's (the seam's own pixel may go either way)
  expect(await hit(page, Math.floor(dots.x) - 3, midY)).toBe("play");
  // ⋯'s outermost pixels: right, top and bottom
  const right = across[acrossHits.lastIndexOf("more")], top = down[downHits.indexOf("more")], bottom = down[downHits.lastIndexOf("more")];
  // pressing ⋯ does not press Play (the bellows sink the row only for Play) and the click opens the menu
  for (const [x, y] of [[right, midY], [dotsX, bottom], [dotsX, top], [dotsX, midY]]) {
    await page.mouse.move(x, y);
    await page.mouse.down();
    expect(await page.evaluate(() => getComputedStyle(document.querySelector(".k-d6-launch")!).transform)).toBe("none");
    await page.mouse.up();
    await expect(page.getByRole("menu")).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(page.getByRole("menu")).toHaveCount(0);
  }
  await expect(play(page)).toHaveClass(/\bplain\b/);
  expect(await mock(page, "gameRunning")).toBe(false);
  // the menu opens from the bar's own right edge
  await more(page).click();
  const menu = (await page.getByRole("menu").boundingBox())!;
  expect(Math.abs(menu.x + menu.width - (bar.x + bar.width))).toBeLessThanOrEqual(0.5);
});

test("1024 x 640: the word keeps the room it had beside the old separate ⋯ button", async ({ page }) => {
  // the old row: Play's bar was the row's width less ⋯ (52 px) and the gap (8 px), with 22 px padding and a 1 px rim on
  // each side: the row less 106 px for the word. The narrow card's slimmer ⋯ keeps that (the UI face is the system's, so
  // this is measured as room, not as a given word fitting)
  await page.setViewportSize({ width: 1024, height: 640 });
  await open(page);
  await expect(play(page)).toBeEnabled();
  await mock(page, "externalStart", "client-steam", Date.now() - 65_000);
  await expect(play(page)).toHaveClass(/\brunning\b/, { timeout: 15_000 });
  const row = (await page.locator(".k-d6-command .k-d6-profiles").boundingBox())!;
  const room = await play(page).evaluate((el) => {
    const cs = getComputedStyle(el);
    return el.getBoundingClientRect().width - parseFloat(cs.paddingLeft) - parseFloat(cs.paddingRight) - parseFloat(cs.borderLeftWidth) - parseFloat(cs.borderRightWidth);
  });
  expect(room).toBeGreaterThanOrEqual(row.width - 106 - 0.5);
  await expectCentred(page);
});

// Before/after pictures for the review (SHOTS_DIR only): plain, running, the ⋯ menu open (Hearth Dusk), in Hearth Dusk
// and Classic.
for (const look of ["new", "classic"] as const) {
  test(`${look === "new" ? "Hearth Dusk" : "Classic"} pictures at 1280 x 720`, async ({ page }) => {
    test.skip(!SHOTS, "SHOTS_DIR only");
    await page.setViewportSize({ width: 1280, height: 720 });
    await open(page, look);
    const name = look === "new" ? "hd" : "classic";
    await page.mouse.move(0, 0);
    await page.waitForTimeout(600);
    await shot(page, `${name}-plain`);
    // Classic has no ⋯ beside its Play (its "just once" links are on the page): only Hearth Dusk's menu
    if (look === "new") {
      await more(page).click();
      await expect(page.getByRole("menu")).toBeVisible();
      await page.waitForTimeout(400);
      await shot(page, `${name}-menu`);
      await page.keyboard.press("Escape");
    }
    if (look === "new") {
      // keyboard focus on each part (the pointer away: ⋯ is not left hovered from the menu's click)
      await page.mouse.move(0, 0);
      await page.waitForTimeout(300);
      await play(page).focus();
      await shot(page, `${name}-focus-play`);
      await page.keyboard.press("Tab");
      await shot(page, `${name}-focus-more`);
      await page.locator("body").click({ position: { x: 2, y: 2 } });
      // hovered: the bar (the hearth's light on it, the sheen), then the segment
      await play(page).hover({ position: { x: 40, y: 20 } });
      await page.waitForTimeout(500);
      await shot(page, `${name}-hover-play`);
      await more(page).hover();
      await page.waitForTimeout(300);
      await shot(page, `${name}-hover-more`);
    }
    if (look === "new") {
      // starting (the boot list over the bar), then running with its clock
      await page.mouse.move(0, 0);
      await play(page).click();
      await expect(play(page)).toHaveClass(/\bstarting\b/, { timeout: 15_000 });
      await page.mouse.move(0, 0);
      await page.waitForTimeout(700);
      await shot(page, `${name}-starting`);
      await expect(play(page).locator(".k-d6-play-label")).toContainText(/\d:\d\d/, { timeout: 60_000 });
    } else {
      await mock(page, "externalStart", "client-steam", Date.now() - 65_000);
      await page.waitForTimeout(3000);
    }
    await page.mouse.move(0, 0);
    await page.waitForTimeout(1500);
    await shot(page, `${name}-running`);
  });
}

test("Hearth Dusk pictures at 1024 x 640 (the short-window bar)", async ({ page }) => {
  test.skip(!SHOTS, "SHOTS_DIR only");
  await page.setViewportSize({ width: 1024, height: 640 });
  await open(page);
  await page.mouse.move(0, 0);
  await page.waitForTimeout(600);
  await shot(page, "hd-1024x640-plain");
});

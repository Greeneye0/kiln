// A short window keeps the mod list on Play (Somamint, 30.4, Steam Deck in desktop mode under KDE: about 720 px tall).
// The OptiScaler note and ShroudForge's own-loader notice above the list left it no rows and no scroll. Now each
// notice folds to its title line (Hide / Show, remembered across starts) and the list keeps three rows while the
// column scrolls. Hearth Dusk, the default look since 33.12, keeps a 1024 x 640 window whole too: the header steps down
// (wordmark, shortcut, state word, Play's word) instead of scrolling, and the hearth gives the list its room.
//   bun x playwright test tests/play-short-window.spec.ts   (SHOTS_DIR=... keeps screenshots)
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync, readFileSync } from "node:fs";

const SHOTS = process.env.SHOTS_DIR;
const shot = async (page: Page, name: string) => {
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: `${SHOTS}/${name}.png` });
};

test.use({ viewport: { width: 1280, height: 720 } });

const OPTI = "OptiScaler's own menu is off; Kiln's overlay draws next to it. FSR and XeSS come from OptiScaler while it is in the game folder, and Kiln's upscaler steps aside.";

async function open(page: Page) {
  await page.goto("/?sfSelf=started#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate((text) => (window as unknown as { __kilnMock: { setGraphicsTools: (t: unknown[]) => void } }).__kilnMock
    .setGraphicsTools([{ engine: "optiscaler", file: "dxgi.dll", text, kilnOverlay: true }]), OPTI);
}

test("with both notices the list still shows rows, and each notice folds and stays folded", async ({ page }) => {
  await open(page);
  const opti = page.locator(".k-banner").filter({ hasText: "OptiScaler" });
  const sf = page.locator(".k-banner").filter({ hasText: "ShroudForge's own loader is installed" });
  await expect(opti).toContainText(OPTI);
  await expect(sf).toContainText("(dbghelp.dll)");
  const list = page.locator(".k-mods-list");
  // three rows at least, even with both notices open
  expect((await list.boundingBox())!.height).toBeGreaterThanOrEqual(120);
  await list.scrollIntoViewIfNeeded();
  await expect(list.locator(".k-mod").first()).toBeInViewport();
  // nothing of the list runs over the facts under it
  const listBox = (await page.locator(".k-mods").boundingBox())!;
  const facts = page.locator(".k-hero-facts");
  if (await facts.count()) expect((await facts.boundingBox())!.y).toBeGreaterThanOrEqual(listBox.y + listBox.height - 1);
  await shot(page, "play-720-open");
  // fold both: their titles stay, their text goes, the column needs less room (the list keeps its rows)
  const hero = page.locator(".k-hero");
  const tall = () => hero.evaluate((el) => el.scrollHeight);
  const before = await tall();
  await opti.getByRole("button", { name: "Hide" }).click();
  await sf.getByRole("button", { name: "Hide" }).click();
  await expect(opti).not.toContainText(OPTI);
  await expect(sf).not.toContainText("Profile switches still update copies Kiln manages.");
  await expect(opti.getByRole("button", { name: "Show" })).toHaveAttribute("aria-expanded", "false");
  expect(await tall()).toBeLessThan(before);
  expect((await list.boundingBox())!.height).toBeGreaterThanOrEqual(120);
  await shot(page, "play-720-folded");
  // remembered after a restart of the page
  await open(page);
  await expect(page.locator(".k-banner").filter({ hasText: "OptiScaler" }).getByRole("button", { name: "Show" })).toBeVisible();
  await expect(page.locator(".k-banner").filter({ hasText: "ShroudForge's own loader is installed" })).not.toContainText("Profile switches still update copies Kiln manages.");
  // Show opens it again
  await page.locator(".k-banner").filter({ hasText: "OptiScaler" }).getByRole("button", { name: "Show" }).click();
  await expect(page.locator(".k-banner").filter({ hasText: "OptiScaler" })).toContainText(OPTI);
});

const look = (page: Page) => page.locator("html").getAttribute("data-look");
const rowsIn = (page: Page) => page.evaluate(() => {
  const list = document.querySelector(".k-mods-list")!.getBoundingClientRect();
  return [...document.querySelectorAll(".k-mods-list .k-mod")]
    .filter((li) => { const b = li.getBoundingClientRect(); return b.height > 0 && b.top >= list.top - 1 && b.bottom <= list.bottom + 1 && b.bottom <= innerHeight; }).length;
});

test.describe("Hearth Dusk in a 1024 x 640 window", () => {
  test.use({ viewport: { width: 1024, height: 640 } });

  test("the header steps down instead of scrolling, and Play keeps its name", async ({ page }) => {
    await page.goto("/?look=new&sfSelf=started#/saves");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    expect(await look(page)).toBe("new");
    const nav = page.locator(".k-nav");
    await expect(nav.getByRole("link", { name: "Saves" })).toBeVisible();
    expect(await nav.getAttribute("data-scroll")).toBeNull();
    expect(await nav.evaluate((el) => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
    await expect(page.locator(".k-nl-wordmark")).toBeHidden();
    await expect(page.locator(".k-nl-find kbd")).toBeHidden();
    // Play is its icon here, and still says "Play" to a screen reader
    const play = page.locator(".k-nl-head-play");
    await expect(play).toBeVisible();
    expect((await play.boundingBox())!.width).toBeLessThanOrEqual(40);
    await expect(play).toHaveAccessibleName(/\S/);
    // logo | links | right side, in a row, nothing over anything, nothing past the edge
    const [logo, links, right] = await Promise.all([".k-logo", ".k-nav", ".k-head-right"].map(async (sel) => (await page.locator(sel).first().boundingBox())!));
    expect(logo.x + logo.width).toBeLessThanOrEqual(links.x);
    expect(links.x + links.width).toBeLessThanOrEqual(right.x);
    expect(right.x + right.width).toBeLessThanOrEqual(1024);
    await shot(page, "hd-1024-saves");
    // a roomy window gets the wordmark and the shortcut back
    await page.setViewportSize({ width: 1280, height: 720 });
    await expect(page.locator(".k-nl-wordmark")).toBeVisible();
    await expect(page.locator(".k-nl-find kbd")).toBeVisible();
  });

  test("the header's state dot says its words on hover, and Tools opens whole inside the window", async ({ page }) => {
    await page.goto("/?look=new&sfSelf=started#/saves");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    // at 1100 px or less the state is a dot: its title carries the words, always
    const state = page.getByTestId("head-state");
    const words = ((await state.textContent()) ?? "").trim();
    expect(words).not.toBe("");
    expect(await state.getAttribute("title")).toContain(words);
    // Tools: right-aligned under its button, measured as drawn
    const trigger = page.getByTestId("newlook-tools-btn");
    const menu = page.getByTestId("newlook-tools-menu");
    const inside = async () => {
      // measured at rest (it pops in)
      await menu.evaluate((e) => Promise.all(e.getAnimations().map((x) => x.finished)));
      const m = (await menu.boundingBox())!;
      expect(m.x).toBeGreaterThanOrEqual(12 - 0.5);
      expect(m.x + m.width).toBeLessThanOrEqual(1024 - 12 + 0.5);
      return m;
    };
    await trigger.click();
    await expect(menu).toBeVisible();
    const m = await inside();
    const wrap = (await page.locator(".k-nl-tools-wrap").boundingBox())!;
    expect(Math.abs(m.x + m.width - (wrap.x + wrap.width))).toBeLessThanOrEqual(1);
    await page.keyboard.press("Escape");
    await expect(menu).toHaveCount(0);
    // a menu wider than the room left of the button (a long translation) is moved in, not cut off at either edge
    await page.addStyleTag({ content: ".k-nl-tools-menu { min-width: 900px !important; max-width: none !important; }" });
    await trigger.click();
    await expect(menu).toBeVisible();
    expect((await inside()).width).toBeGreaterThanOrEqual(899);
  });

  test("the hearth stays short and the list keeps its rows, with both notices too", async ({ page }) => {
    await page.goto("/?look=new&sfSelf=started#/");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    expect(await look(page)).toBe("new");
    await expect(page.locator(".k-mods-list .k-mod").first()).toBeVisible();
    expect((await page.locator(".k-d6-hero").boundingBox())!.height).toBeLessThanOrEqual(640 * 0.28 + 1);
    expect(await rowsIn(page)).toBeGreaterThanOrEqual(2);
    const shell = page.locator(".k-d6-shell");
    expect(await shell.evaluate((el) => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
    await page.evaluate((text) => (window as unknown as { __kilnMock: { setGraphicsTools: (t: unknown[]) => void } }).__kilnMock
      .setGraphicsTools([{ engine: "optiscaler", file: "dxgi.dll", text, kilnOverlay: true }]), OPTI);
    await expect(page.locator(".k-banner").filter({ hasText: "OptiScaler" })).toBeVisible();
    await shell.evaluate((el) => el.scrollTo(0, el.scrollHeight));
    expect(await rowsIn(page)).toBeGreaterThanOrEqual(1);
    await shot(page, "hd-1024-play-notices");
  });

  test("Saves: Back up now on top, and no size runs into its action (R13)", async ({ page }) => {
    await page.goto("/?look=new#/saves");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const backup = page.getByTestId("saves-header-backup-btn");
    await expect(backup).toBeVisible();
    const table = page.getByRole("table", { name: "Worlds & characters" });
    await expect(table).toBeVisible();
    expect((await backup.boundingBox())!.y).toBeLessThan((await table.boundingBox())!.y);
    const m = await table.evaluate((el) => {
      const row = el.querySelector(".k-table-row")!;
      const cells = [...row.querySelectorAll('[role="cell"]')];
      const size = cells[cells.length - 2], act = cells[cells.length - 1];
      const num = (size.querySelector(".k-num") ?? size).getBoundingClientRect();
      const buttons = [...act.querySelectorAll("button")].map((b) => b.getBoundingClientRect());
      return { edges: cells.map((c) => [c.getBoundingClientRect().left, c.getBoundingClientRect().right]), numRight: num.right, buttons: buttons.map((b) => [b.left, b.right]), over: el.scrollWidth - el.clientWidth };
    });
    expect(m.over).toBeLessThanOrEqual(1);
    for (let i = 0; i < m.edges.length - 1; i++) expect(m.edges[i][1]).toBeLessThanOrEqual(m.edges[i + 1][0] + 0.5);
    expect(m.numRight).toBeLessThan(m.buttons[0][0] - 4);
    expect(m.buttons[0][1]).toBeLessThanOrEqual(m.buttons[1][0] + 0.5);
    await shot(page, "hd-1024-saves-table");
  });
});

test("a player who never chose gets Hearth Dusk; the picker keeps Classic, by click or by arrow key", async ({ page }) => {
  await page.goto("/?lookChoice=none#/settings");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  expect(await look(page)).toBe("new");
  expect(await page.evaluate(() => localStorage.getItem("kiln.newLook"))).toBeNull();
  const picker = page.getByRole("radiogroup", { name: "Look", exact: true });
  const dusk = picker.getByRole("radio", { name: /Hearth Dusk/ });
  const classic = picker.getByRole("radio", { name: /Classic Hearth/ });
  await expect(dusk).toHaveAttribute("aria-checked", "true");
  await expect(classic).toHaveAttribute("aria-checked", "false");
  await classic.click();
  await expect(classic).toHaveAttribute("aria-checked", "true");
  await expect.poll(() => look(page)).toBeNull();
  // the choice is a saved Classic now, not "never chose": the default does not take it back
  expect(await page.evaluate(() => localStorage.getItem("kiln.newLook"))).toBe("0");
  await classic.focus();
  await page.keyboard.press("ArrowLeft");
  await expect.poll(() => look(page)).toBe("new");
  await expect(picker.getByRole("radio", { name: /Hearth Dusk/ })).toHaveAttribute("aria-checked", "true");
  expect(await page.evaluate(() => localStorage.getItem("kiln.newLook"))).toBe("1");
});

test("Play welcomes a player who never chose once: Keep it stays on the default, Use Classic saves Classic", async ({ page }) => {
  await page.goto("/?lookChoice=none#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  expect(await look(page)).toBe("new");
  const card = page.getByTestId("new-look-welcome");
  await expect(card).toBeVisible();
  await expect(card.getByRole("heading", { name: "Kiln has a new look." })).toBeVisible();
  await card.getByRole("button", { name: "Keep it" }).click();
  await expect(card).toHaveCount(0);
  // answered, but no choice is written: the look keeps following the release default
  expect(await look(page)).toBe("new");
  expect(await page.evaluate(() => localStorage.getItem("kiln.newLook"))).toBeNull();
  // answered for good: leaving Play and coming back does not bring it back
  await page.evaluate(() => { location.hash = "#/settings"; });
  await expect(page.getByRole("radiogroup", { name: "Look", exact: true })).toBeVisible();
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(page.locator(".k-d6-command")).toBeVisible();
  await expect(card).toHaveCount(0);
  // a reload starts a fresh mock that never answered; Use Classic is an explicit, kept Classic
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(card).toBeVisible();
  await card.getByRole("button", { name: "Use Classic" }).click();
  await expect.poll(() => look(page)).toBeNull();
  await expect(page.getByTestId("new-look-welcome")).toHaveCount(0);
  expect(await page.evaluate(() => localStorage.getItem("kiln.newLook"))).toBe("0");
});

test("the welcome card is never shown to a player who chose a look or to a ?look= preview", async ({ page }) => {
  await page.goto("/?lookChoice=new#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  expect(await look(page)).toBe("new");
  await expect(page.locator(".k-d6-command")).toBeVisible();
  await expect(page.getByTestId("new-look-welcome")).toHaveCount(0);
  await page.goto("/?lookChoice=none&look=new#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-d6-command")).toBeVisible();
  await expect(page.getByTestId("new-look-welcome")).toHaveCount(0);
});

test("Hearth Dusk keeps failed and canceled steps apart by shape (R8)", async ({ page }) => {
  // the step gallery with Hearth Dusk's stylesheet on top, its pips in the Play card's boot list (.k-d6-boot)
  await page.goto("/tests/fixtures/steps-gallery/index.html");
  await expect(page.locator("[data-shot=pips] .g-pips .k-step")).toHaveCount(5);
  await page.addStyleTag({ content: readFileSync(new URL("../src/theme/newLook.css", import.meta.url), "utf8") });
  await page.evaluate(() => {
    document.documentElement.dataset.look = "new";
    document.querySelector("[data-shot=pips] .g-pips")!.classList.add("k-d6-boot");
  });
  const pips = page.locator("[data-shot=pips] .g-pips .k-step");
  const shapes = await pips.evaluateAll((els) => els.map((el) => {
    const w = el.getBoundingClientRect().width, fill = el.querySelector("i")!.getBoundingClientRect().width;
    const mark = getComputedStyle(el, "::before");
    return `${Math.round((fill / w) * 100) / 100} ${mark.content === "none" || mark.content === "normal" ? "none" : mark.backgroundImage !== "none" ? "cross" : "dash"}`;
  }));
  expect(await pips.first().evaluate((el) => el.getBoundingClientRect().width)).toBeGreaterThanOrEqual(36);
  // pending, active, done, failed, canceled
  expect(shapes[3]).toBe("1 cross");
  expect(shapes[4]).toBe("0 dash");
  expect(new Set(shapes).size).toBe(5);
});

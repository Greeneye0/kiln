// A mod's folder entries (0.2.0-dev.32.37, HTR; src/pages/mods/openFolder.ts): "Open folder" is the mod's own folder in the
// game, where its settings and ini files are, when it has one; "Open library copy" is always there (its tooltip says when
// the mod has no folder of its own in the game); "Open game folder" for the mods that write files next to enshrouded.exe
// (ShroudForge, EML, native).
// Browser mock only: the seeded launcher (src/api/mock.ts) has "Ember run" active in the Steam game, with Better Chests
// (ShroudForge, on), Loot Tables X (EML, off), Creative Mode (native) and New Items (Kiln, which runs from the Library).
import { expect, test, type Page } from "@playwright/test";

type Mock = { openedPaths: () => string[] };
const GAME = "/home/player/.local/share/Steam/steamapps/common/Enshrouded";

async function desktop(page: Page, route = "/") {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: Mock }).__kilnMock);
}
const opened = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: Mock }).__kilnMock.openedPaths());
const list = (page: Page) => page.locator(".k-hero").getByRole("list", { name: "Mods" });
const row = (page: Page, name: string) => list(page).getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });
/** The row's More menu, opened (the main list's rows each have one). */
async function menuOf(page: Page, name: string) {
  const r = row(page, name);
  await r.getByRole("button", { name: `More for ${name}` }).click();
  const menu = page.getByRole("menu");
  await menu.waitFor();
  return menu;
}
const item = (menu: ReturnType<Page["getByRole"]>, name: string) => menu.getByRole("menuitem", { name, exact: true });

test("a ShroudForge mod installed in the game: Open folder opens its folder there, the Library copy and the game folder are the other items", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "Better Chests")).toBeVisible({ timeout: 10_000 });
  const menu = await menuOf(page, "Better Chests");
  await expect(item(menu, "Open folder")).toHaveAttribute("title", /own folder in the game/);
  await expect(item(menu, "Open library copy")).toHaveAttribute("title", /as it was added/);
  await expect(item(menu, "Open game folder")).toHaveAttribute("title", /enshrouded\.exe/);

  await item(menu, "Open folder").click();
  await expect.poll(() => opened(page)).toEqual([`${GAME}/mods/better-chests`]);

  await (await menuOf(page, "Better Chests")).getByRole("menuitem", { name: "Open library copy", exact: true }).click();
  await expect.poll(async () => (await opened(page)).length).toBe(2);
  const lib = (await opened(page))[1];
  expect(lib).not.toBe(`${GAME}/mods/better-chests`);
  expect(lib).toContain("better-chests");

  await (await menuOf(page, "Better Chests")).getByRole("menuitem", { name: "Open game folder", exact: true }).click();
  await expect.poll(async () => (await opened(page)).at(-1)).toBe(GAME);
});

test("a mod with no folder of its own in the game has Open library copy only, and its tooltip says why", async ({ page }) => {
  await desktop(page);
  // a Kiln mod runs from the Library (Z mode): nothing is installed in the game folder
  const kiln = await menuOf(page, "New Items");
  await expect(item(kiln, "Open library copy")).toHaveAttribute("title", /Library's copy.*not installed in a folder of its own/);
  await expect(item(kiln, "Open folder")).toHaveCount(0);
  await expect(item(kiln, "Open game folder")).toHaveCount(0);
  await item(kiln, "Open library copy").click();
  await expect.poll(async () => (await opened(page)).length).toBe(1);
  expect((await opened(page))[0]).toContain("new-items");
  expect((await opened(page))[0]).not.toContain(GAME);
  // a native mod: the same, and it may write files next to the exe
  const native = await menuOf(page, "Creative Mode");
  await expect(item(native, "Open library copy")).toHaveAttribute("title", /not installed in a folder of its own/);
  await expect(item(native, "Open folder")).toHaveCount(0);
  await expect(item(native, "Open game folder")).toBeVisible();
  await page.keyboard.press("Escape");
  // an EML mod switched off: not placed in the game, still offers the game folder
  const eml = await menuOf(page, "Loot Tables X");
  await expect(item(eml, "Open library copy")).toHaveAttribute("title", /not installed in a folder of its own/);
  await expect(item(eml, "Open folder")).toHaveCount(0);
  await expect(item(eml, "Open game folder")).toBeVisible();
});

test("the details column has the same three, and they open the same folders", async ({ page }) => {
  await desktop(page);
  await row(page, "Better Chests").locator(".k-mod-name").click();
  const panel = page.getByTestId("mod-details");
  await expect(panel).toBeVisible();
  const folders = panel.getByTestId("mod-details-folders");
  await expect(folders.getByRole("button", { name: "Open folder", exact: true })).toBeVisible();
  await expect(folders.getByRole("button", { name: "Open library copy", exact: true })).toBeVisible();
  await expect(folders.getByRole("button", { name: "Open game folder", exact: true })).toBeVisible();
  await folders.getByRole("button", { name: "Open folder", exact: true }).click();
  await expect.poll(() => opened(page)).toEqual([`${GAME}/mods/better-chests`]);
  await folders.getByRole("button", { name: "Open game folder", exact: true }).click();
  await expect.poll(async () => (await opened(page)).at(-1)).toBe(GAME);

  await folders.getByRole("button", { name: "Open library copy", exact: true }).click();
  await expect.poll(async () => (await opened(page)).length).toBe(3);
  expect((await opened(page))[2]).toContain("better-chests");
  expect((await opened(page))[2]).not.toContain(GAME);

  // a Kiln mod: Open library copy only, its tooltip says why
  await row(page, "New Items").locator(".k-mod-name").click();
  const kiln = page.getByTestId("mod-details").getByTestId("mod-details-folders");
  await expect(kiln.getByRole("button", { name: "Open library copy", exact: true })).toHaveAttribute("title", /not installed in a folder of its own/);
  await expect(kiln.getByRole("button", { name: "Open folder", exact: true })).toHaveCount(0);
  await expect(kiln.getByRole("button", { name: "Open game folder" })).toHaveCount(0);
});

test("a mod found in the game folder opens its own folder there and offers the game folder", async ({ page }) => {
  await desktop(page);
  const menu = await menuOf(page, "Hoarder's Helper");
  await expect(item(menu, "Open folder")).toHaveAttribute("title", /own folder in the game/);
  await expect(item(menu, "Open library copy")).toHaveCount(0);
  await item(menu, "Open folder").click();
  await expect.poll(async () => (await opened(page)).length).toBe(1);
  expect((await opened(page))[0]).toMatch(/mods\/.*Hoarder/i);
});

// Hearth Dusk's details panel keeps the folder entries and a game-folder mod's fix in its More menu, and Open folder has
// its own button beside it: a mod with nothing left for the menu has no More button.
test("Hearth Dusk's details panel has a More button only when its menu has an entry", async ({ page }) => {
  await page.goto("/?look=new#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const actions = page.getByTestId("mod-details").getByTestId("mod-details-actions");
  const more = actions.getByRole("button", { name: /^More for / });
  // the list of this look (not the hero's); a game-folder row and a profile row can have the same name
  const rows = page.locator(".k-d6-load").getByRole("list", { name: "Mods" });
  const named = (css: string, name: string) => rows.locator(css).filter({ has: page.getByText(name, { exact: true }) });
  const folderRow = (name: string) => named("li.found", name);
  const listRow = (name: string) => named("li:not(.found)", name);

  // a drop-in that loads, of a kind that writes nothing next to enshrouded.exe
  await folderRow("Fly Mode").locator(".k-mod-name").click();
  await expect(actions.getByRole("button", { name: "Open folder", exact: true })).toBeVisible();
  await expect(more).toHaveCount(0);

  // a mod of the Library
  await listRow("Better Chests").locator(".k-mod-name").click();
  await more.click();
  await expect(item(page.getByRole("menu"), "Open library copy")).toBeVisible();
  await expect(item(page.getByRole("menu"), "Remove")).toBeVisible();
  await page.keyboard.press("Escape");

  // it goes with the state: a drop-in whose one entry is its fix has no button once that is done
  await folderRow("Better Map").locator(".k-mod-name").click();
  await more.click();
  await item(page.getByRole("menu"), "Load the game-folder Greeneye mods").click();
  await expect(more).toHaveCount(0);
  await expect(actions.getByRole("button", { name: "Open folder", exact: true })).toBeVisible();
});

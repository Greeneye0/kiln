// Settings > Game & Kiln > Games > "Back up saves before Play when mods change" (0.2.0-dev.33.2; AFKpioneer on Nexus 301 uses
// his own backup tool and wants no extra writing). The switch is on by default, saves at once, stays off when the player
// leaves Settings and comes back, and search finds it. Then the start itself in the mock: with the switch off Play asks the
// backend for no copy of the saves (`skipBackup`), with it on Play copies them as before; a backup made by hand is never
// skipped.
//   bun x playwright test tests/save-backup-setting.spec.ts
import { expect, test, type Page } from "@playwright/test";

type Mock = Record<string, (...x: unknown[]) => unknown>;
const mock = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const) as Promise<T>;
const running = (page: Page) => mock<boolean>(page, "gameRunning");
const saved = async (page: Page) => (await mock<string[]>(page, "calls")).filter((c) => c === "app_settings_set").length;
/** The save backups the mock holds for the selected game (the Saves page's list). */
const backups = (page: Page) => page.evaluate(async () => {
  const m = (await import("/src/api/commands.ts")) as unknown as { savesBackups: (g: string) => Promise<{ reason: string; withoutMods?: string }[]> };
  return m.savesBackups("client-steam");
});
const play = (page: Page, mode: string) =>
  page.evaluate((m) => (window as unknown as { __kilnPlay: (m: string) => void }).__kilnPlay(m), mode);

async function open(page: Page, route: string) {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const row = (page: Page) => page.getByTestId("back-up-saves-row");
const sw = (page: Page) => page.locator("#st-back-up-saves");
const flip = (page: Page) => row(page).locator("label.k-toggle").click();

test("the switch is on by default, saves at once, and stays off when Settings is left and opened again", async ({ page }) => {
  await open(page, "/settings/game");
  await expect(row(page)).toBeVisible();
  await expect(row(page)).toContainText("Back up saves before Play when mods change");
  await expect(row(page)).toContainText("Off: Play makes no copy of your saves.");
  await expect(sw(page)).toBeChecked();
  // it sits before the number of copies kept
  const order = await page.locator('[data-setting="defaultGame"], [data-setting="backUpSaves"], [data-setting="savesKeep"]').evaluateAll((els) => els.map((e) => e.getAttribute("data-setting")));
  expect(order).toEqual(["defaultGame", "backUpSaves", "savesKeep"]);

  const before = await saved(page);
  await flip(page);
  await expect(sw(page)).not.toBeChecked();
  await expect.poll(() => saved(page)).toBe(before + 1);
  // More says what Off means
  await row(page).getByRole("button", { name: "More" }).click();
  await expect(row(page)).toContainText("keep a backup of your own");
  // kept: another section and back reads the settings the save filled
  await page.locator('[data-section="advanced"]').first().click();
  await expect(row(page)).toHaveCount(0);
  await page.locator('[data-section="game"]').first().click();
  await expect(sw(page)).not.toBeChecked();
  const read = await page.evaluate(async () => (await import("/src/api/commands.ts") as unknown as { appSettingsGet: () => Promise<{ backUpSaves?: boolean; savesKeep: number }> }).appSettingsGet());
  expect(read.backUpSaves).toBe(false);
  expect(read.savesKeep).toBe(10);
  // and on again
  await flip(page);
  await expect(sw(page)).toBeChecked();
  await expect.poll(() => saved(page)).toBe(before + 2);
});

test("search finds the switch by its words", async ({ page }) => {
  await open(page, "/settings/general");
  await page.keyboard.press("Control+f");
  await page.getByRole("textbox", { name: "Search" }).fill("copy of your saves");
  await expect(row(page)).toBeVisible();
  await expect(sw(page)).toBeChecked();
});

test("switch off: Play copies no saves; the Saves page's own backup still works", async ({ page }) => {
  await open(page, "/settings/game");
  const before = (await backups(page)).length;
  await flip(page);
  await expect(sw(page)).not.toBeChecked();
  await play(page, "vanilla");
  await expect.poll(() => running(page)).toBe(true);
  expect((await backups(page)).length).toBe(before);
  await mock(page, "stopGame");
  // a backup made by hand is not Play's: the switch does not touch it
  const made = await page.evaluate(async () => (await import("/src/api/commands.ts") as unknown as { savesBackup: (g: string, n: string | null) => Promise<{ reason: string }> }).savesBackup("client-steam", "mine"));
  expect(made.reason).toBe("manual");
  expect((await backups(page)).length).toBe(before + 1);
});

test("switch on: Play copies the saves first, as it always has", async ({ page }) => {
  await open(page, "/settings/game");
  await expect(sw(page)).toBeChecked();
  const before = (await backups(page)).length;
  await play(page, "vanilla");
  await expect.poll(() => running(page)).toBe(true);
  const after = await backups(page);
  expect(after.length).toBe(before + 1);
  expect(after[0]).toMatchObject({ reason: "launch", withoutMods: "vanilla" });
  await mock(page, "stopGame");
});

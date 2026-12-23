// The usage counts in the launcher's UI (src-tauri/src/usage_counts.rs): the switch, on by default, and "What was
// last sent", the text of the last message as the backend kept it. Settings > Updates & online > What Kiln sends, and
// the same two rows in the Deck's settings. Mock mode: nothing is sent from here.
import { expect, test, type Page } from "@playwright/test";

const SENT = '{"v":1,"kiln":"1.0.0+beta.2","used":{"hooks":{"items/AttrFind":1},"registries":{"items":2}}}';

const usageCounts = (page: Page) => page.evaluate(async () => (await (await import("/src/api/commands.ts")).appSettingsGet()).usageCounts);
const lastIs = (page: Page, result: string | null) => page.addInitScript((r) => {
  (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = { app_usage_last: Array.from({ length: 20 }, () => ({ result: r })) };
}, result);
async function open(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("Settings: on by default, off and on again; nothing sent yet says so", async ({ page }) => {
  await open(page, "/?mock=1#/settings/online");
  const sends = page.getByRole("region", { name: "What Kiln sends" });
  const toggle = sends.getByRole("switch", { name: "Send which Kiln features are in my mods' code" });
  await expect(toggle).toBeChecked();
  // (the input lies under the switch's track: the keyboard, as a player without a mouse)
  await toggle.press("Space");
  await expect(toggle).not.toBeChecked();
  await expect.poll(() => usageCounts(page)).toBe(false);
  await toggle.press("Space");
  await expect.poll(() => usageCounts(page)).toBe(true);
  await sends.locator('[data-setting="usageLast"]').getByRole("button", { name: "Show" }).click();
  await expect(sends.getByTestId("usage-last")).toHaveText("Nothing has been sent yet.");
});

test("Settings: what was last sent shows the message's own text, and hides again", async ({ page }) => {
  await lastIs(page, SENT);
  await open(page, "/?mock=1#/settings/online");
  const row = page.getByRole("region", { name: "What Kiln sends" }).locator('[data-setting="usageLast"]');
  await expect(page.getByTestId("usage-last")).toHaveCount(0);
  await row.getByRole("button", { name: "Show" }).click();
  await expect(page.getByTestId("usage-last")).toHaveText(SENT);
  // turned off while it shows: gone, as the backend deletes it
  await page.getByRole("switch", { name: "Send which Kiln features are in my mods' code" }).press("Space");
  await expect(page.getByTestId("usage-last")).toHaveText("Nothing has been sent yet.");
  await row.getByRole("button", { name: "Hide" }).click();
  await expect(page.getByTestId("usage-last")).toHaveCount(0);
});

test("Settings search finds the switch by 'privacy'", async ({ page }) => {
  await open(page, "/?mock=1#/settings");
  await page.getByRole("textbox", { name: "Search" }).fill("privacy");
  await expect(page.getByRole("switch", { name: "Send which Kiln features are in my mods' code" })).toBeVisible();
  await expect(page.locator('[data-setting="usageLast"]')).toBeVisible();
});

test.describe("Deck", () => {
  test.use({ viewport: { width: 1280, height: 800 } });

  test("the switch and what was last sent are in the Deck's settings", async ({ page }) => {
    await lastIs(page, SENT);
    await page.goto("/?deck=steamdeck#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await page.evaluate(() => { location.hash = "#/deck/settings"; });
    const sw = page.locator('[data-deck-id="set-usage"]');
    await expect(sw).toContainText("On");
    const last = page.locator('[data-deck-id="set-usage-last"]');
    await last.click();
    const dialog = page.locator('[data-deck-dialog="usage-last"]');
    await expect(page.getByTestId("deck-usage-last")).toHaveText(SENT);
    await expect(dialog).toContainText("does not name your mods");
    await dialog.getByRole("button", { name: "OK" }).click();
    await sw.click();
    await expect(sw).toContainText("Off");
    await expect.poll(() => usageCounts(page)).toBe(false);
    await last.click();
    await expect(page.getByTestId("deck-usage-last")).toHaveText("Nothing has been sent yet.");
  });
});

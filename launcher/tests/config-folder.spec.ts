// "Open config folder" in the Configs window (kiln#349): it opens the folder the listed files are in, the loaded profile's
// or the server's. Browser mock only (src/api/mock.ts: config_open_folder keeps the path the backend would open).
import { expect, test, type Page } from "@playwright/test";

const SHOTS = process.env.KILN_SHOTS_DIR;
const opened = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: { openedPaths: () => string[] } }).__kilnMock.openedPaths());
async function go(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("the loaded profile's config folder opens from its Configs page", async ({ page }) => {
  await go(page, "/mods/configs");
  await expect(page.getByRole("listbox", { name: "Config files" })).toBeVisible();
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/config-folder.png` });
  await page.getByRole("button", { name: "Open config folder" }).click();
  await expect.poll(() => opened(page)).toEqual(["/home/player/.local/share/kiln/profiles/ember-run/config"]);
});

test("a folder that does not open says why", async ({ page }) => {
  await go(page, "/mods/configs");
  await page.evaluate(() => (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock
    .planCommand("config_open_folder", { error: { code: "not_found", message: "No profile 'ember-run'." } }));
  await page.getByRole("button", { name: "Open config folder" }).click();
  // what failed, then why (as the server's Open folder says it)
  await expect(page.getByText("Could not open the folder")).toBeVisible();
  await expect(page.getByText("No profile 'ember-run'.")).toBeVisible();
});

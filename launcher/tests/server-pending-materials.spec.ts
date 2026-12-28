// (1.0.0) New building or terrain materials waiting for the next server start (ServerStatus.pendingMaterials):
// shown on the server page while running with the page's own Restart button beside it; gone when stopped or restarted.
import { expect, test, type Page } from "@playwright/test";

const LOAD = { timeout: 30_000 };

async function openServer(page: Page) {
  await page.goto("/#/servers/lab/overview");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (await page.evaluate(() => location.hash !== "#/servers/lab/overview")) {
    await page.evaluate(() => { location.hash = "#/servers/lab/overview"; });
  }
  await expect(page.getByRole("navigation", { name: "Server", exact: true })).toBeVisible(LOAD);
}

test("server page shows pending materials notice with Restart button, singular/plural, and clears on stop or restart", async ({ page }) => {
  await openServer(page);
  await expect(page.locator("[data-pending-materials]")).toHaveCount(0);

  // 3 waiting materials from Brick Pack
  await page.evaluate(() => {
    (window as unknown as { __kilnMock: { setServer: (o: unknown) => void } }).__kilnMock.setServer({
      running: true,
      pendingMaterials: { count: 3, mods: [{ id: "brick-pack", name: "Brick Pack", count: 3 }] },
    });
  });
  const banner = page.getByRole("status").filter({ has: page.locator("[data-pending-materials]") });
  await expect(banner).toBeVisible();
  await expect(banner).toContainText("Restart needed");
  await expect(banner).toContainText("3 new materials (from Brick Pack) wait for the next start. Until then, players with these mods may not be able to join.");
  const restartBtn = banner.getByRole("button", { name: "Restart", exact: true });
  await expect(restartBtn).toBeEnabled();

  // Singular for 1 material
  await page.evaluate(() => {
    (window as unknown as { __kilnMock: { setServer: (o: unknown) => void } }).__kilnMock.setServer({
      running: true,
      pendingMaterials: { count: 1, mods: [{ id: "brick-pack", name: "Brick Pack", count: 1 }] },
    });
  });
  await expect(banner).toContainText("1 new material (from Brick Pack) waits for the next start. Until then, players with these mods may not be able to join.");

  // Stopped server shows nothing
  await page.evaluate(() => {
    (window as unknown as { __kilnMock: { setServer: (o: unknown) => void } }).__kilnMock.setServer({
      running: false,
      pendingMaterials: { count: 1, mods: [{ id: "brick-pack", name: "Brick Pack", count: 1 }] },
    });
  });
  await expect(page.locator("[data-pending-materials]")).toHaveCount(0);

  // Running again with waiting materials, then clicking Restart clears it once restarted
  await page.evaluate(() => {
    (window as unknown as { __kilnMock: { setServer: (o: unknown) => void } }).__kilnMock.setServer({
      running: true,
      pendingMaterials: { count: 2, mods: [{ id: "brick-pack", name: "Brick Pack", count: 2 }] },
    });
  });
  await expect(banner).toBeVisible();
  await restartBtn.click();
  await expect(page.locator("[data-pending-materials]")).toHaveCount(0, LOAD);
});

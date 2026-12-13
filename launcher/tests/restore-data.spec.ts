import { expect, test } from "@playwright/test";
// "Restore the game's data" is on the Doctor page (0.2.0-dev.33), checked only when the player asks
test("restore data lists files and requires Steam confirmation before moving", async ({ page }) => {
  await page.goto("/?restoreData=1#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const card = page.locator('[data-doctor-section="restore-data"]');
  await card.getByRole("button", { name: "Check the game's data" }).click();
  await card.getByRole("button", { name: "Restore the game's data", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Restore the game's data" });
  await expect(dialog).toContainText("enshrouded_055.dat");
  const move = dialog.getByRole("button", { name: "Move files aside" });
  await expect(move).toBeDisabled();
  await dialog.getByRole("checkbox").check();
  await move.click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Undo move" })).toBeVisible();
  await page.getByRole("button", { name: "Undo move" }).click();
  await expect(page.getByRole("button", { name: "Undo move" })).toHaveCount(0);
});

// The Saves page names a world by the name its player gave it (HTR): in the list, the archive dialog, the archives,
// the slot picker of a restore, and the questions about a backup. The slot number stays beside it.
import { expect, test, type Page } from "@playwright/test";

async function openSaves(page: Page) {
  await page.setViewportSize({ width: 1333, height: 989 });
  await page.goto("/?worldNames#/saves");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("table", { name: "Worlds & characters" })).toContainText("Mega Citadel");
}

test("list, archive, restore and the delete question say the world's own name and its slot", async ({ page }) => {
  await openSaves(page);
  const slots = page.getByRole("table", { name: "Worlds & characters" });
  const farm = slots.getByRole("row").filter({ hasText: "Winter Farm" });
  await expect(farm).toContainText("World slot 2");
  // no name to read: as before
  await expect(slots.getByRole("row").filter({ hasText: "World slot 5" })).toContainText("world4.ksd");

  await farm.getByRole("button", { name: "Archive & free slot" }).click();
  const archive = page.getByRole("dialog", { name: "Archive Winter Farm (World slot 2)" });
  await expect(archive.getByLabel("Archive name")).toHaveValue("Winter Farm (World slot 2)");
  await archive.getByLabel("Archive name").fill("Before winter");
  await archive.getByRole("button", { name: "Archive & free slot" }).click();
  await expect(archive).toHaveCount(0);

  const row = page.getByRole("table", { name: "Save archives" }).getByRole("row").filter({ hasText: "Before winter" });
  await expect(row).toContainText("Winter Farm");
  await row.getByRole("button", { name: "Restore" }).click();
  const restore = page.getByRole("dialog", { name: "Restore Before winter" });
  await restore.getByLabel("Target slot").selectOption({ label: "World slot 1 (occupied: Mega Citadel (world0.ksd))" });
  await expect(restore).toContainText("Slot is currently occupied by Mega Citadel (world0.ksd).");
  await restore.getByRole("button", { name: "Cancel" }).click();

  await row.getByRole("button", { name: "More for Before winter" }).click();
  await page.getByRole("menuitem", { name: "Delete" }).click();
  await expect(page.getByRole("dialog", { name: "Delete archive Before winter?" })).toContainText("Winter Farm (World slot 2)");
});

test("restoring or deleting a backup says which worlds and characters are in it", async ({ page }) => {
  await openSaves(page);
  await page.getByTestId("saves-header-backup-btn").click();
  await page.getByRole("dialog").getByRole("button", { name: "Back up", exact: true }).click();
  const backup = page.getByRole("table", { name: "Save backups" }).getByRole("row").filter({ hasText: "manual" }).first();
  const inside = "In this backup: Mega Citadel (World slot 1), Winter Farm (World slot 2), Mega Citadel (World slot 3), World slot 5, Ember (Character slot 1).";
  await backup.getByRole("button", { name: "Restore" }).click();
  await expect(page.getByTestId("backup-contents")).toHaveText(inside);
  await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
  await backup.getByRole("button", { name: "More" }).click();
  await page.getByRole("menuitem", { name: "Delete" }).click();
  await expect(page.getByTestId("backup-contents")).toHaveText(inside);
});

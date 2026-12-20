// (0.2.0-dev.33.23) Kiln Doctor after a start that loaded a world without things from mods it was saved with: what is missing,
// where Kiln's copy of the world is (or why there is none), and the steps; the copy in the Saves page's list has its own name.
import { expect, test, type Page } from "@playwright/test";

async function doctor(page: Page, query: string) {
  await page.goto(`/?${query}#/doctor`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  return page.getByTestId("doctor-findings").locator('[data-finding="missing-content"]');
}

test("a copied world: the things, the copy's folder and the way back", async ({ page }) => {
  const card = await doctor(page, "doctorMissing=1");
  await expect(card).toContainText("A world was loaded without mod content it was saved with");
  await expect(card).toContainText("Placeable things: chestmod: Big Chest. Items that may have been in its chests: gemmod: Star Gem.");
  await expect(card).toContainText("Kiln copied the world from before that to kiln/backups/new-build/20261220T120000Z-missing-mods.");
  await expect(card.getByRole("listitem")).toHaveCount(4);
  await expect(card.getByRole("listitem").nth(2)).toContainText("safety copy for mod content");
  await expect(card.getByRole("button")).toHaveCount(0);

  await page.goto("/?doctorMissing=1#/saves");
  await expect(page.getByText("Safety copy for mod content", { exact: true })).toBeVisible();  // a badge's first letter is a capital
  await expect(page.getByText("Made before this world was saved without: Big Chest (chestmod)")).toBeVisible();
});

test("a world that could not be copied says why, and to copy the save folder first", async ({ page }) => {
  const card = await doctor(page, "doctorMissing=not-copied");
  await expect(card).toContainText("Kiln could not copy the world first: 1.2 GiB free on the disk.");
  await expect(card).not.toContainText("kiln/backups");
  await expect(card.getByRole("listitem").first()).toContainText("Copy your save folder to a safe place");
});

test("restoring Kiln's copy says first to install the mods, above the button, and only for that copy", async ({ page }) => {
  await page.goto("/?doctorMissing=1#/saves");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const first = "Install the mods this world was saved with before you restore it: a start without them loses their things again.";
  const restore = page.getByRole("button", { name: "Restore", exact: true });
  await page.getByRole("row").filter({ hasText: "safety copy for mod content" }).getByRole("button", { name: "Restore", exact: true }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog.locator(".k-arch-body")).toContainText(first);
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(dialog).toHaveCount(0);
  // any other backup: no such sentence
  await page.getByRole("row").filter({ hasNotText: "safety copy for mod content" }).filter({ has: restore }).first().getByRole("button", { name: "Restore", exact: true }).click();
  await expect(page.getByRole("dialog").locator(".k-arch-body")).not.toContainText(first);
});

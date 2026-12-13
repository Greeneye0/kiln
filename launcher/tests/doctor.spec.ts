// Kiln Doctor (/doctor, pages/DoctorPage.tsx) in mock mode: each fix asks first and lists what changes, runs on Yes,
// and Undo puts back what a Doctor repair changed. Steam's file check opens Steam and waits for it.
import { expect, test, type Page } from "@playwright/test";

const opened = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: { opened: () => string[] } }).__kilnMock.opened());

async function open(page: Page) {
  await page.goto("/#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("heading", { name: "Doctor", exact: true })).toBeVisible();
  return page.getByTestId("doctor-findings");
}

test("a fix asks first, runs on Yes, and Undo puts it back", async ({ page }) => {
  const list = await open(page);
  const chain = list.locator('[data-finding="chain-missing"]');
  await expect(chain).toContainText("Kiln's chain-load list names a file that's gone");
  await expect(chain).toContainText("chain\\chain-loader-dinput8.dll");
  await chain.getByRole("button", { name: /^Fix: / }).click();
  const ask = page.getByRole("dialog");
  await expect(ask.getByRole("list", { name: "What changes" })).toContainText("Switches off the line chain\\chain-loader-dinput8.dll in kiln/chain.ini.");
  await expect(ask).toContainText("You can undo it");
  await ask.getByRole("button", { name: "Fix it" }).click();
  await expect(ask).toBeHidden();
  await expect(chain).toHaveCount(0);
  const rec = page.locator("[data-record]").first();
  await expect(rec).toContainText("Switched off a chain-load line");
  await expect(rec).toContainText("Done");
  await rec.getByRole("button", { name: /^Undo the repair from / }).click();
  const undo = page.getByRole("dialog");
  await expect(undo).toContainText("Switches chain\\chain-loader-dinput8.dll back on in kiln/chain.ini.");
  await undo.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(undo).toBeHidden();
  await expect(list.locator('[data-finding="chain-missing"]')).toBeVisible();
  await expect(page.locator("[data-record]").first()).toContainText("Undone");
  await expect(page.locator("[data-record]").first().getByRole("button")).toHaveCount(0);
});

test("Cancel changes nothing", async ({ page }) => {
  const list = await open(page);
  const loader = list.locator('[data-finding="outside-loader-eml"]');
  await loader.getByRole("button", { name: /^Fix: / }).click();
  const ask = page.getByRole("dialog");
  await expect(ask).toContainText("Moves dbghelp.dll into Kiln Doctor's backups.");
  await ask.getByRole("button", { name: "Cancel" }).click();
  await expect(ask).toBeHidden();
  await expect(loader).toBeVisible();
  await expect(page.locator("[data-record]")).toHaveCount(0);
});

test("Steam's file check opens Steam, waits, and offers no Undo", async ({ page }) => {
  const list = await open(page);
  const data = list.locator('[data-finding="game-data-not-steam"]');
  await expect(data).toContainText("enshrouded.kfc.bak is missing");
  await data.getByRole("button", { name: /^Fix: / }).click();
  const ask = page.getByRole("dialog");
  await expect(ask).toContainText("Steam checks the game's files and downloads the ones that differ.");
  await expect(ask).toContainText("There's nothing to undo");
  await ask.getByRole("button", { name: "Fix it" }).click();
  await expect(ask).toBeHidden();
  expect(await opened(page)).toContain("steam://validate/1203620");
  const rec = page.locator("[data-record]").first();
  await expect(rec).toContainText("Asked Steam to check the game's files");
  await expect(rec).toContainText("Waiting for Steam");
  await expect(rec.getByRole("button")).toHaveCount(0);
});

test("a game without problems says so", async ({ page }) => {
  await page.goto("/?mock=fresh#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("heading", { name: "Doctor", exact: true })).toBeVisible();
  await expect(page.getByText(/Add the game first|found nothing to fix/)).toBeVisible();
});

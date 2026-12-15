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
  await expect(ask.getByRole("button", { name: "Cancel" })).toBeFocused();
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
  await expect(data).toHaveCount(0);
  await expect(list.locator('[data-finding="chain-missing"]').getByRole("button")).toBeDisabled();
  await expect(list).toContainText("Wait for Steam to finish before checking the game data.");
  await page.evaluate(() => (window as unknown as { __kilnMock: { finishDoctorSteam(): void } }).__kilnMock.finishDoctorSteam());
  await page.getByRole("button", { name: "Check again" }).click();
  await expect(rec).toContainText("Done");
  await expect(data).toHaveCount(0);
});

test("a game without problems says so", async ({ page }) => {
  await page.goto("/?mock=doctor-clean#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("heading", { name: "Doctor", exact: true })).toBeVisible();
  await expect(page.getByText(/found nothing to fix/)).toBeVisible();
  await expect(page.getByTestId("doctor-findings").locator("input, textarea")).toHaveCount(0);
});

test("all header controls fit at 1280px with Pack Studio and Community", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  // every tab shown (Settings > General > Tabs): the widest header
  await page.goto("/?tabs=all#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("heading", { name: "Doctor", exact: true })).toBeVisible();
  const nav = page.getByRole("navigation", { name: "Main" });
  await expect(nav.locator('a[href="#/studio"]')).toBeVisible();
  await expect(nav.locator('a[href="#/community"]')).toBeVisible();
  await expect(nav.locator('a[href="#/doctor"]')).toHaveAttribute("aria-current", "page");
  await page.evaluate(async () => { await document.fonts.ready; });
  expect(await nav.evaluate((el) => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
  const right = await page.locator(".k-head-right").evaluate((el) => {
    const rect = el.getBoundingClientRect();
    return { end: Math.ceil(rect.left + el.scrollWidth), available: window.innerWidth - 84 };
  });
  expect(right.end).toBeLessThanOrEqual(right.available + 1);
});

test("a loader can be restored once the game closes", async ({ page }) => {
  const list = await open(page);
  const loader = list.locator('[data-finding="outside-loader-eml"]');
  await loader.getByRole("button").click();
  await page.getByRole("dialog").getByRole("button", { name: "Fix it" }).click();
  await expect(loader).toHaveCount(0);
  const undo = list.getByRole("button", { name: /^Undo the repair/ });
  await expect(undo).toBeEnabled();
  await page.evaluate(() => (window as unknown as { __kilnMock: { externalStart(id: string): void } }).__kilnMock.externalStart("client-steam"));
  await page.getByRole("button", { name: "Check again" }).click();
  await expect(undo).toBeDisabled();
  await page.evaluate(() => (window as unknown as { __kilnMock: { stopGame(): void } }).__kilnMock.stopGame());
  await page.getByRole("button", { name: "Check again" }).click();
  await expect(undo).toBeEnabled();
  await undo.click();
  const ask = page.getByRole("dialog");
  await expect(ask).toContainText("Puts dbghelp.dll back");
  await ask.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(loader).toBeVisible();
});

test("a runtime repair opens the selected game's existing controls", async ({ page }) => {
  await page.goto("/?mock=doctor-runtime#/doctor");
  await page.getByRole("button", { name: "Open Runtime" }).click();
  await expect(page).toHaveURL(/#\/runtime(?:\?|$)/);
  await expect(page.getByRole("dialog")).toHaveCount(0);
});

test("a verified EML repair previews file + OnBoot snapshot, keeps backup path and offers no Undo", async ({ page }) => {
  await page.goto("/?mock=doctor-eml-repair#/doctor");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const list = page.getByTestId("doctor-findings");
  const data = list.locator('[data-finding="game-data-not-steam"]');
  await expect(data).toContainText("One EML file remains after a game update");
  await expect(data).toContainText("More Gliders, Big Bags");
  await expect(data).toContainText("kiln/data/boot-gamedata/0123456789abcdef0123456789abcdef");
  await data.getByRole("button", { name: /^Fix: / }).click();
  const ask = page.getByRole("dialog", { name: "One EML file remains after a game update" });
  await expect(ask).toContainText("Kiln keeps enshrouded.kfc_resources in Doctor's backups, restores it from enshrouded.kfc_resources.bak");
  await expect(ask).toContainText("Moves kiln/data/boot-gamedata/0123456789abcdef0123456789abcdef into Kiln Doctor's backups.");
  await expect(ask).toContainText("There's no Undo for this repair");
  await ask.getByRole("button", { name: "Fix it" }).click();
  await expect(ask).toBeHidden();
  await expect(data).toHaveCount(0);
  const rec = page.locator("[data-record]").first();
  await expect(rec).toContainText("EML game data repair");
  await expect(rec).toContainText("Done");
  await expect(rec).toContainText("/files/enshrouded.kfc_resources");
  await expect(rec.getByRole("button")).toHaveCount(0);
});

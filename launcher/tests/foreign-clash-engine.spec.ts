// Pairs left to their engine (kiln#343) and the Mods page's clash warning. Browser mock (src/api/mockChain.ts):
// `?clash` has Better Chests (ShroudForge) patch bytes Zoom Out (Greeneye) looks for: a warning above the list.
// `?clash=engine` has Air Time and Town Portals, two Greeneye mods from the player's own greeneye/ folders, share one
// game function without a byte in common, both mod.json files saying "kilnSharedFunctions": "engine": no warning, and
// the More menu's "Hidden clash warnings (1)" opens the dialog that lists the pair read only. `?clash=both`: both.
//   bun x playwright test tests/foreign-clash-engine.spec.ts
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, query: string) {
  await page.goto(`/${query}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const rows = (page: Page) => page.locator(".k-hero").getByRole("list", { name: "Mods" }).getByRole("listitem");
const banner = (page: Page) => page.locator("[data-foreign-clash]");
const engineSentence = "Air Time and Town Portals both change the game's menu and on-screen text code (ui/PortalList).";

async function openHidden(page: Page, count: number) {
  await page.locator(".k-mods-more:visible").first().click();
  await page.getByRole("menuitem", { name: `Hidden clash warnings (${count})` }).click();
  const dialog = page.getByRole("dialog", { name: "Hidden clash warnings" });
  await expect(dialog).toBeVisible();
  return dialog;
}

test("?clash=engine: no warning above the list; the hidden-warnings dialog lists the pair left to Greeneye", async ({ page }) => {
  await open(page, "?clash=engine");
  await expect(rows(page).first()).toBeVisible({ timeout: 10_000 });
  await expect(banner(page)).toHaveCount(0);
  const dialog = await openHidden(page, 1);
  const engine = dialog.getByTestId("foreign-clash-engine");
  await expect(engine.getByRole("heading", { name: "Left to their engine" })).toBeVisible();
  await expect(engine).toContainText("say the engine that runs these mods keeps them working together");
  await expect(engine.getByTestId("foreign-clash-engine-greeneye:air-time|greeneye:town-portals")).toHaveText(new RegExp(`^${engineSentence.replace(/[.()]/g, "\\$&")}`));
  // read only: nothing marked OK, nothing to show again or clear
  await expect(dialog.getByText("No pairs are currently marked OK.")).toHaveCount(0);
  await expect(dialog.getByRole("button", { name: "Show again" })).toHaveCount(0);
  await expect(dialog.getByTestId("foreign-clash-clear-all")).toHaveCount(0);
  await dialog.getByRole("button", { name: "Done" }).click();
  await expect(dialog).toHaveCount(0);
  await expect(banner(page)).toHaveCount(0);
});

test("?clash still warns above the list, and no hidden warnings until one is marked OK", async ({ page }) => {
  await open(page, "?clash");
  await expect(banner(page)).toBeVisible({ timeout: 10_000 });
  await expect(banner(page)).toContainText("Two mods change the same game code");
  await expect(banner(page)).toContainText("Better Chests changes game code that Zoom Out looks for when it starts");
  await page.locator(".k-mods-more:visible").first().click();
  await expect(page.getByRole("menuitem", { name: /^Hidden clash warnings/ })).toHaveCount(0);
  await page.keyboard.press("Escape");
  await banner(page).getByTestId("foreign-clash-ok").click();
  await expect(banner(page)).toHaveCount(0);
  const dialog = await openHidden(page, 1);
  await expect(dialog).toContainText(/Zoom Out \S+ \+ Better Chests \S+/);
  await expect(dialog.getByTestId("foreign-clash-engine")).toHaveCount(0);
});

test("?clash=both: showing the last marked pair again keeps the dialog open while a pair is left to its engine", async ({ page }) => {
  await open(page, "?clash=both");
  await expect(banner(page)).toBeVisible({ timeout: 10_000 });
  await expect(banner(page)).toContainText("Two mods change the same game code");
  await expect(banner(page)).not.toContainText("Air Time");
  await banner(page).getByTestId("foreign-clash-ok").click();
  await expect(banner(page)).toHaveCount(0);
  const dialog = await openHidden(page, 2);
  await expect(dialog.getByTestId("foreign-clash-engine")).toContainText(engineSentence);
  await dialog.getByRole("button", { name: "Show again" }).click();
  // the marked pair is back above the list; the dialog stays, with the pair left to Greeneye
  await expect(banner(page)).toBeVisible();
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole("button", { name: "Show again" })).toHaveCount(0);
  await expect(dialog.getByTestId("foreign-clash-engine")).toContainText(engineSentence);
  await dialog.getByRole("button", { name: "Done" }).click();
  await expect(dialog).toHaveCount(0);
});

test("optional cleanup keeps versioned dismissals and the engine report across reopen", async ({ page }) => {
  await open(page, "?clash=legacy");
  await expect(rows(page).first()).toBeVisible();
  const dialog = await openHidden(page, 3);
  await expect(dialog).toContainText("air-time.46808.1.dll");
  await dialog.getByRole("button", { name: "Done" }).click();
  await openHidden(page, 3);
  await dialog.getByRole("button", { name: "Remove old .hot dismissals (1)" }).click();
  await expect(dialog.getByTestId("foreign-clash-clean-hot")).toHaveCount(0);
  await expect(dialog).not.toContainText("46808");
  await expect(dialog).toContainText("another 2.0");
  await expect(dialog.getByTestId("foreign-clash-engine")).toContainText(engineSentence);
  await dialog.getByRole("button", { name: "Done" }).click();
  await expect(banner(page)).toHaveCount(0);
  await openHidden(page, 2);
});

// Pairs left to their engine (kiln#343) and the Mods page's clash warning. Browser mock (src/api/mockChain.ts):
// `?clash` has Better Chests (ShroudForge) patch bytes Zoom Out (Greeneye) looks for: a warning above the list.
// `?clash=engine` has Air Time and Town Portals, two Greeneye mods from the player's own greeneye/ folders, share one
// game function without a byte in common, both mod.json files saying "kilnSharedFunctions": "engine": no warning, and
// the More menu's "Hidden clash warnings (1)" opens the dialog that lists the pair read only. `?clash=both`: both.
// `?clash=legacy` (kiln#346): the engine pair, the same pair marked OK by its shadow copies' paths (before
// 0.2.0-dev.33.15) and an unrelated pair marked OK for its versions: the optional "Remove old .hot pairs (1)".
//   bun x playwright test tests/foreign-clash-engine.spec.ts
import { expect, test, type Locator, type Page } from "@playwright/test";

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
  await dialog.getByRole("button", { name: "Remove old .hot pairs (1)" }).click();
  await expect(dialog.getByTestId("foreign-clash-clean-hot")).toHaveCount(0);
  await expect(dialog).not.toContainText("46808");
  await expect(dialog).toContainText("another 2.0");
  await expect(dialog.getByTestId("foreign-clash-engine")).toContainText(engineSentence);
  await dialog.getByRole("button", { name: "Done" }).click();
  await expect(banner(page)).toHaveCount(0);
  await openHidden(page, 2);
});

/** Every one of `buttons` (three) inside `box` from side to side, its whole label shown (a Deck button clips its own
 *  overflow, so a squeezed one would still sit inside the dialog). */
async function inside(box: Locator, buttons: Locator) {
  const b = await box.boundingBox();
  expect(b).not.toBeNull();
  await expect(buttons).toHaveCount(3);
  for (const x of await buttons.all()) {
    const r = await x.boundingBox();
    expect(r).not.toBeNull();
    expect(r!.x).toBeGreaterThanOrEqual(b!.x - 0.5);
    expect(r!.x + r!.width).toBeLessThanOrEqual(b!.x + b!.width + 0.5);
    const clip = await x.evaluate((el) => ({ text: el.textContent, over: el.scrollWidth - el.clientWidth }));
    expect(clip).toEqual({ text: clip.text, over: 0 });
  }
}

test.describe("Steam Deck", () => {
  test.use({ viewport: { width: 1280, height: 800 } });

  test("?clash=legacy: the optional cleanup removes only the old .hot pair; the dialog stays open on the pair left to Greeneye", async ({ page }) => {
    await page.goto("/?deck=steamdeck&clash=legacy#/deck/mods");
    const manage = page.locator('[data-deck-id="foreign-clash-manage"]');
    await expect(manage).toHaveText("Hidden clash warnings (3)", { timeout: 10_000 });
    await manage.click();
    const veil = page.locator('[data-deck-dialog="acknowledged-clashes"]');
    const clean = veil.locator('[data-deck-id="foreign-clash-clean-hot"]');
    await expect(clean).toHaveText("Remove old .hot pairs (1)");
    await expect(veil).toContainText("46808");
    await inside(veil.locator(".deck-dialog"), veil.locator(".deck-dialog-buttons .deck-btn"));
    await clean.click();
    await expect(clean).toHaveCount(0);
    await expect(veil).toBeVisible();
    await expect(veil).not.toContainText("46808");
    await expect(veil).toContainText("another 2.0");
    await expect(veil.locator('[data-foreign-clash-engine-pair="greeneye:air-time|greeneye:town-portals"]')).toHaveCount(1);
    // the D-pad's focus stays in the dialog when the pressed button goes
    await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('[data-deck-dialog="acknowledged-clashes"]'))).toBe(true);
    await veil.locator(".deck-dialog-buttons .deck-btn.primary").click();
    await expect(veil).toHaveCount(0);
    await expect(manage).toHaveText("Hidden clash warnings (2)");
  });
});

// Brazilian Portuguese: the shipped languages' longest three actions (its cleanup label was clipped on Deck without
// the dialog's own button rule in deck.css)
test.describe("pt-BR", () => {
  test.use({ locale: "pt-BR" });

  test("?clash=legacy: the hidden-warnings dialog's three actions stay whole inside it on Desktop and Deck", async ({ page }) => {
    await open(page, "?clash=legacy");
    await page.locator(".k-mods-more:visible").first().click();
    await page.getByRole("menuitem", { name: "Avisos de conflito ocultos (3)" }).click();
    const dialog = page.getByRole("dialog", { name: "Avisos de conflito ocultos" });
    await expect(dialog.getByTestId("foreign-clash-clean-hot")).toHaveText("Remover pares .hot antigos (1)");
    await inside(dialog, dialog.locator(".k-modal-foot .k-btn"));
    await page.setViewportSize({ width: 1280, height: 800 });
    await page.goto("/?deck=steamdeck&clash=legacy#/deck/mods");
    await page.locator('[data-deck-id="foreign-clash-manage"]').click({ timeout: 10_000 });
    const veil = page.locator('[data-deck-dialog="acknowledged-clashes"]');
    await expect(veil.locator('[data-deck-id="foreign-clash-clean-hot"]')).toHaveText("Remover pares .hot antigos (1)");
    await inside(veil.locator(".deck-dialog"), veil.locator(".deck-dialog-buttons .deck-btn"));
  });
});

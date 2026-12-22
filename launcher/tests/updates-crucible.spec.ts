// Updates from Crucible packs for mods with no source of their own (docs/kiln/launcher/crucible.md, "Update checks from
// Crucible packs"; browser mock: src/api/mockUpdates.ts `crucible(id, offer)`). Big Stacks (no source) gets an offer from
// the pack "Ember run" by Emberfox: its notice opens a dialog with the pack, the creator and the credit; Install is the
// one action, and the profile changes only on "Use <version>". (0.2.0-dev.32.37) No second yes only for a pack the
// player installed whose copy names the same authors; otherwise the dialog says why it asks again: other authors,
// nobody named, or a pack found by the public search (whatever names it copies). (0.2.0-dev.33.22) The dialog outlives
// the notice that opened it; its "Use <version>" acts on the mods list as it is then, or is not there.
import { expect, test, type Locator, type Page } from "@playwright/test";

// the Nexus Mods build (`dist=nexus`) shows this notice and dialog from the list; the direct build installs through its
// own window there (updates-install.spec.ts), and keeps this dialog for the server pages
async function desktop(page: Page, query = "") {
  await page.goto(`/?dist=nexus${query ? `&${query.replace(/^\?/, "")}` : ""}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const mock = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnUpdatesMock: Record<string, (...x: unknown[]) => unknown> }).__kilnUpdatesMock[f as string](...(a as unknown[])), [fn, args] as const);
// the main screen's list: Classic's hero, Hearth Dusk's card
const list = (page: Page) => page.locator(".k-hero, .k-d6-load").getByRole("list", { name: "Mods" });
const row = (page: Page, name: string) => list(page).getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });

const cases = [
  { name: "a pack you installed, the same authors", offer: { pack: { installed: true } }, ask: null },
  { name: "other authors", offer: { pack: { installed: true }, otherAuthors: true }, ask: { title: "Other authors", text: "mallory" } },
  { name: "nobody named", offer: { pack: { installed: true }, noAuthors: true }, ask: { title: "Authors not named", text: "names no authors" } },
  { name: "a public pack, not installed", offer: {}, ask: { title: "A pack you haven't installed", text: "this one names ember" } },
];

for (const { name, offer, ask } of cases) {
  test(`a Crucible pack's newer version: where it comes from, then Install (${name}${ask ? ": a second yes" : ""})`, async ({ page }) => {
    await desktop(page);
    await expect(row(page, "New Items")).toContainText("Update 1.1.0", { timeout: 10_000 });
    await mock(page, "crucible", "big-stacks", { version: "0.4.0", ...offer });
    // remembered nothing yet: an offline read shows no notice; "Check for updates" finds it
    await expect(row(page, "Big Stacks")).not.toContainText(/update/i);
    await page.getByRole("button", { name: /^(Check for updates|Checking…)$/ }).click();
    const badge = row(page, "Big Stacks").getByRole("button", { name: /Update 0\.4\.0 for Big Stacks/ });
    await expect(badge).toBeVisible();
    await expect(badge).toHaveAttribute("title", /Crucible pack Ember run by Emberfox/);

    await badge.click();
    const dialog = page.getByRole("dialog", { name: "Update Big Stacks from a Crucible pack" });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText("Ember run");
    await expect(dialog).toContainText("Emberfox");
    await expect(dialog).toContainText("someone else's pack");
    await expect(dialog.getByRole("button", { name: "Where the mod comes from" })).toBeVisible();
    expect(await mock(page, "crucibleInstalls")).toEqual([]);

    await expect(dialog).toContainText(offer.pack?.installed ? "A pack you installed" : "Crucible's public packs");
    await dialog.getByRole("button", { name: "Install 0.4.0" }).click();
    if (ask) {
      const banner = dialog.getByRole("alert").filter({ hasText: ask.title });
      await expect(banner).toBeVisible();
      await expect(banner).toContainText(ask.text);
      await dialog.getByRole("button", { name: "Install anyway" }).click();
    }
    await expect(dialog).toContainText("Big Stacks 0.4.0 is in your Library");
    const installs = await mock(page, "crucibleInstalls") as { acceptAuthors?: boolean; versionId: string }[];
    expect(installs.map((r) => !!r.acceptAuthors)).toEqual(ask ? [false, true] : [false]);
    expect(installs.every((r) => r.versionId === "pv_ember2")).toBe(true);
    // the Library changed, so Kiln checks again and the row's notice goes; the dialog stays until the player is done
    await expect(badge).toHaveCount(0);
    await expect(dialog).toContainText("Big Stacks 0.4.0 is in your Library");
    // the profile keeps 0.3.1 until "Use 0.4.0"
    await expect(row(page, "Big Stacks")).toContainText("0.3.1");
    await dialog.getByRole("button", { name: "Use 0.4.0" }).click();
    await expect(dialog).toBeHidden();
    await expect(row(page, "Big Stacks")).toContainText("0.4.0");
    // the notice that opened it is gone: the focus goes to its mod, not to the page
    await expect(row(page, "Big Stacks").locator("button.k-mod-name")).toBeFocused();
  });
}

/** Big Stacks' offer found, its notice pressed (`where`: the one in the details panel, opened first), and 0.4.0 installed; the notice is gone when this returns. */
async function installed(page: Page, where?: Locator, query = "") {
  await desktop(page, query);
  await expect(row(page, "New Items")).toContainText("Update 1.1.0", { timeout: 10_000 });
  await mock(page, "crucible", "big-stacks", { version: "0.4.0", pack: { installed: true } });
  await page.getByRole("button", { name: /^(Check for updates|Checking…)$/ }).click();
  await expect(row(page, "Big Stacks").getByRole("button", { name: /Update 0\.4\.0 for Big Stacks/ })).toBeVisible();
  if (where) await row(page, "Big Stacks").locator("button.k-mod-name").click();
  const badge = (where ?? row(page, "Big Stacks")).getByRole("button", { name: /Update 0\.4\.0 for Big Stacks/ });
  await badge.click();
  const dialog = page.getByRole("dialog", { name: "Update Big Stacks from a Crucible pack" });
  await dialog.getByRole("button", { name: "Install 0.4.0" }).click();
  await expect(dialog).toContainText("Big Stacks 0.4.0 is in your Library");
  await expect(badge).toHaveCount(0);
  return dialog;
}
const versionIn = (page: Page, profile: string) => page.evaluate(async (id) =>
  (await (await import("/src/api/commands.ts")).profileGet(id)).mods.kiln.find((m) => m.id === "big-stacks")?.version ?? null, profile);

test("another profile loaded while the dialog is open: no Use, and neither profile is changed", async ({ page }) => {
  const dialog = await installed(page);
  const use = dialog.getByRole("button", { name: "Use 0.4.0" });
  await expect(use).toBeVisible();
  // loaded from outside the window (an AI assistant, kiln on the command line)
  await page.evaluate(async () => { await (await import("/src/api/commands.ts")).profileActivate("vanilla-plus", "client-steam"); });
  await expect(use).toHaveCount(0);
  await expect(dialog).toContainText("Switch to it from the mod's menu: Use 0.4.0.");
  await dialog.getByRole("button", { name: "Close" }).click();
  await expect(dialog).toBeHidden();
  expect([await versionIn(page, "ember-run"), await versionIn(page, "vanilla-plus")]).toEqual(["0.3.1", null]);
});

// (Classic shows the notice in the panel's head, Hearth Dusk in a strip under it)
for (const look of ["new", "classic"]) {
  test(`the notice in the details panel offers Use too, and the focus stays in the panel (${look})`, async ({ page }) => {
    const panel = page.getByTestId("mod-details");
    const dialog = await installed(page, panel, `?look=${look}`);
    await dialog.getByRole("button", { name: "Use 0.4.0" }).click();
    await expect(dialog).toBeHidden();
    await expect(panel).toContainText("0.4.0");
    await expect(panel.locator(":focus")).toHaveCount(1);
    expect(await versionIn(page, "ember-run")).toBe("0.4.0");
  });
}

test("a page change closes the dialog, and it stays closed on the way back", async ({ page }) => {
  const dialog = await installed(page);
  await page.evaluate(() => { location.hash = "#/settings"; });
  await expect(dialog).toBeHidden();
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(row(page, "Big Stacks")).toBeVisible();
  await expect(dialog).toBeHidden();
  expect(await versionIn(page, "ember-run")).toBe("0.3.1");
});

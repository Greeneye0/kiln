// The side filter (docs/kiln/launcher/app.md, "The list of every mod"): chips for where a mod runs, from the `side` of
// its manifest: Server, Both, Client, and Unknown for a mod nothing says it of (a mod in the game folder). The main list
// has them under its bar, the server page's Library pane with "Server + Both" too, the Deck's Mods screen above its list.
// Browser mock only: the seeded launcher (src/api/mock.ts) has a Library of 22 mods: 3 for the server (Big Stacks,
// chestsort.dll, private-chests), 10 for both and 9 for the client, and the game folder's mods, which have no side on
// record.
import { expect, test, type Page } from "@playwright/test";

async function desktop(page: Page, route = "/") {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const list = (page: Page) => page.locator(".k-hero").getByRole("list", { name: "Mods" });
const row = (page: Page, name: string) => list(page).getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });
const group = (page: Page) => page.locator(".k-hero").getByRole("radiogroup", { name: "Runs on" });
const chip = (page: Page, name: string) => group(page).getByRole("radio", { name: new RegExp(`^${name}\\b`) });
/** The number on a chip ("Server 3"). */
const count = async (page: Page, name: string) => Number((await chip(page, name).innerText()).replace(/\D+/g, ""));
const SERVER = ["Big Stacks", "chestsort.dll", "private-chests"];

test("the list has a side filter: All, Server, Both, Client and Unknown, each with its count", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await expect(group(page).getByRole("radio")).toHaveText([/^All \d+$/, /^Server 3$/, /^Both 10$/, /^Client 9$/, /^Unknown \d+$/]);
  await expect(chip(page, "All")).toHaveAttribute("aria-checked", "true");
  // what each one means, on hover
  await expect(chip(page, "Server")).toHaveAttribute("title", "Mods that load on the server only.");
  await expect(chip(page, "Both")).toHaveAttribute("title", "Mods that load on the server and in the player's game.");
  await expect(chip(page, "Client")).toHaveAttribute("title", "Mods that load in the player's game only.");
  await expect(chip(page, "Unknown")).toHaveAttribute("title", "Mods whose files do not say where they run.");
  // every mod is in one of them
  expect(await count(page, "All")).toBe((await count(page, "Server")) + (await count(page, "Both")) + (await count(page, "Client")) + (await count(page, "Unknown")));
  expect(await count(page, "All")).toBe(await list(page).getByRole("listitem").count());
});

test("Server, Both and Client each keep only the mods that run there; All brings every mod back", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  // (the game folder is read a moment after the Library: its mods are part of the count)
  await expect(row(page, "Hoarder's Helper")).toBeVisible();
  const all = await list(page).getByRole("listitem").count();

  await chip(page, "Server").click();
  await expect(chip(page, "Server")).toHaveAttribute("aria-checked", "true");
  await expect(list(page).getByRole("listitem")).toHaveCount(3);
  for (const name of SERVER) await expect(row(page, name), name).toBeVisible();
  await expect(row(page, "New Items")).toHaveCount(0);
  await expect(row(page, "Creative Mode")).toHaveCount(0);
  // the filter says how many of the list are shown
  await expect(page.locator(".k-hero .k-mods-find")).toContainText(`3/${all}`);

  await chip(page, "Both").click();
  await expect(list(page).getByRole("listitem")).toHaveCount(10);
  for (const name of ["New Items", "Better Chests", "Lanterns", "Loot Tables X"]) await expect(row(page, name), name).toBeVisible();
  for (const name of [...SERVER, "Creative Mode"]) await expect(row(page, name), name).toHaveCount(0);

  await chip(page, "Client").click();
  await expect(list(page).getByRole("listitem")).toHaveCount(9);
  for (const name of ["Creative Mode", "More Hotbars", "Night Sky", "my-plugin.dll"]) await expect(row(page, name), name).toBeVisible();
  for (const name of [...SERVER, "New Items"]) await expect(row(page, name), name).toHaveCount(0);

  await chip(page, "All").click();
  await expect(list(page).getByRole("listitem")).toHaveCount(all);
  await expect(page.locator(".k-hero .k-mods-find")).not.toContainText("/");
});

test("a mod with no known side stays in the list under All, and Unknown names exactly those", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  // a mod found in the game folder has no side on record
  await expect(row(page, "Hoarder's Helper")).toBeVisible();
  await chip(page, "Unknown").click();
  await expect(row(page, "Hoarder's Helper")).toBeVisible();
  await expect(row(page, "New Items")).toHaveCount(0);
  await expect(row(page, "Big Stacks")).toHaveCount(0);
  await expect(list(page).getByRole("listitem")).toHaveCount(await count(page, "Unknown"));
  // the others do not show it: Server, Both and Client each leave it out
  for (const side of ["Server", "Both", "Client"]) {
    await chip(page, side).click();
    await expect(row(page, "Hoarder's Helper"), side).toHaveCount(0);
  }
  await chip(page, "All").click();
  await expect(row(page, "Hoarder's Helper")).toBeVisible();
});

test("the side filter works with the name filter and the kind, and the chips count what is left of them", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await chip(page, "Server").click();
  await page.locator(".k-hero").getByLabel("Filter", { exact: true }).fill("chest");
  // Better Chests runs on both: only chestsort.dll and private-chests are for the server
  await expect(list(page).getByRole("listitem")).toHaveCount(2);
  await expect(row(page, "chestsort.dll")).toBeVisible();
  await expect(row(page, "private-chests")).toBeVisible();
  await expect(row(page, "Better Chests")).toHaveCount(0);
  await expect(group(page).getByRole("radio")).toHaveText([/^All 3$/, /^Server 2$/, /^Both 1$/, /^Client 0$/, /^Unknown 0$/]);
  await chip(page, "Both").click();
  await expect(row(page, "Better Chests")).toBeVisible();
  await expect(row(page, "chestsort.dll")).toHaveCount(0);

  // the kind and the side together
  await page.locator(".k-hero").getByLabel("Filter", { exact: true }).fill("");
  await page.getByRole("combobox", { name: "Kind" }).selectOption({ label: "Native" });
  await chip(page, "Client").click();
  await expect(list(page).getByRole("listitem")).toHaveCount(4);
  await expect(row(page, "FPS Unlock")).toBeVisible();
  await chip(page, "Server").click();
  await expect(list(page).getByRole("listitem")).toHaveCount(1);
  await expect(list(page).getByText("No mod matches that.")).toBeVisible();
});

test("All on and All off take the rows the side filter shows", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await page.locator(".k-hero .k-mods-bar").getByRole("button", { name: "More list actions" }).click();
  await expect(page.getByRole("menuitem", { name: /^All on \(\d+\)$/ })).toBeVisible();
  await page.keyboard.press("Escape");
  await chip(page, "Server").click();
  await page.locator(".k-hero .k-mods-bar").getByRole("button", { name: "More list actions" }).click();
  await expect(page.getByRole("menuitem", { name: /^Shown on \(\d+\)$/ })).toBeVisible();
  await expect(page.getByRole("menuitem", { name: /^All on \(\d+\)$/ })).toHaveCount(0);
});

test("the arrow keys move along the chips", async ({ page }) => {
  await desktop(page);
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await chip(page, "All").focus();
  await page.keyboard.press("ArrowRight");
  await expect(chip(page, "Server")).toHaveAttribute("aria-checked", "true");
  await expect(list(page).getByRole("listitem")).toHaveCount(3);
  await page.keyboard.press("ArrowRight");
  await expect(chip(page, "Both")).toHaveAttribute("aria-checked", "true");
});

// ---------------------------------------------------------------- the server page's Library pane

const libPane = (page: Page) => page.getByTestId("library-pane");
const libGroup = (page: Page) => libPane(page).getByRole("radiogroup", { name: "Runs on" });
const esc = (s: string) => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
const libChip = (page: Page, name: string) => libGroup(page).getByRole("radio", { name: new RegExp(`^${esc(name)} \\d+$`) });
const libCount = async (page: Page, name: string) => Number((await libChip(page, name).innerText()).replace(/^.*?(\d+)$/s, "$1"));
const libItems = (page: Page) => libPane(page).getByRole("list", { name: "Library mods" }).getByRole("listitem");
const libRow = (page: Page, id: string) => libPane(page).locator(`li[data-entry="${id}"]`);

test("the server page's Library pane: Server + Both keeps what a dedicated server loads, Client what players only need", async ({ page }) => {
  await desktop(page, "/servers/lab/mods");
  // a first start may land elsewhere (as tests/server-mods-panes.spec.ts opens it): go there again
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  if (await page.evaluate(() => location.hash !== "#/servers/lab/mods")) await page.evaluate(() => { location.hash = "#/servers/lab/mods"; });
  await expect(libRow(page, "big-stacks")).toBeVisible({ timeout: 10_000 });
  await expect(libGroup(page).getByRole("radio").first()).toHaveText(/^All \d+$/);
  await expect(libChip(page, "Server + Both")).toHaveAttribute("title", "Mods a dedicated server loads: the ones for the server only and the ones for both.");
  for (const name of ["Server", "Both", "Client"]) await expect(libChip(page, name), name).toBeVisible();
  const total = await libItems(page).count();
  expect(await libCount(page, "All")).toBe(total);
  expect(await libCount(page, "Server + Both")).toBe((await libCount(page, "Server")) + (await libCount(page, "Both")));
  expect(await libCount(page, "Server")).toBe(3);

  await libChip(page, "Server + Both").click();
  await expect(libChip(page, "Server + Both")).toHaveAttribute("aria-checked", "true");
  await expect(libItems(page)).toHaveCount(await libCount(page, "Server + Both"));
  for (const id of ["big-stacks", "new-items", "chestsort", "better-chests"]) await expect(libRow(page, id), id).toBeVisible();
  // the ones a server never needs are gone
  await expect(libRow(page, "more-hotbars")).toHaveCount(0);
  await expect(libPane(page).locator('li[data-state="notNeeded"]')).toHaveCount(0);
  await expect(libPane(page)).toContainText(`${await libCount(page, "Server + Both")} of ${total}`);

  await libChip(page, "Server").click();
  await expect(libItems(page)).toHaveCount(3);
  await expect(libRow(page, "new-items")).toHaveCount(0);

  await libChip(page, "Client").click();
  await expect(libRow(page, "more-hotbars")).toBeVisible();
  await expect(libRow(page, "big-stacks")).toHaveCount(0);
  await expect(libPane(page).locator('li:not([data-state="notNeeded"])')).toHaveCount(0);

  // with the search: the chips count what it leaves
  await libChip(page, "Server + Both").click();
  await libPane(page).getByRole("textbox", { name: "Search the Library" }).fill("chest");
  // chestsort.dll and private-chests for the server, Better Chests for both
  await expect(libItems(page)).toHaveCount(3);
  await expect(libChip(page, "Server")).toHaveText(/^Server 2$/);
  await expect(libChip(page, "Both")).toHaveText(/^Both 1$/);
  await expect(libChip(page, "Server + Both")).toHaveText(/^Server \+ Both 3$/);
  await libGroup(page).getByRole("radio", { name: /^All \d+$/ }).click();
  await libPane(page).getByRole("textbox", { name: "Search the Library" }).fill("");
  await expect(libItems(page)).toHaveCount(total);
});

// ---------------------------------------------------------------- the Deck's Mods screen

test.describe("the Deck's Mods screen", () => {
  test.use({ viewport: { width: 1280, height: 800 } });
  const focused = (page: Page) => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null);
  const pad = async (page: Page, button: string) => {
    for (const pressed of [true, false]) {
      await page.evaluate(([b, p]) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
        .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
    }
    await page.waitForTimeout(60);
  };
  const rows = (page: Page) => page.locator('[data-deck-screen="mods"] .deck-list .deck-row');
  const deckChip = (page: Page, side: string) => page.locator(`[data-deck-screen="mods"] [data-deck-id="side-${side}"]`);

  test("chips above the list keep one side; the first stop is still the first mod, Up reaches the chips", async ({ page }) => {
    await page.goto("/?deck=steamdeck#/deck/mods");
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();
    await expect.poll(() => focused(page)).toBe("mod-emf-beastmaster");
    const group = page.getByRole("group", { name: "Runs on" });
    await expect(group.getByRole("button")).toHaveText([/^All \d+$/, /^Server 3$/, /^Both 10$/, /^Client 9$/, /^Unknown \d+$/]);
    await expect(deckChip(page, "all")).toHaveAttribute("aria-pressed", "true");
    const all = await rows(page).count();

    // Up from the first row lands on a chip; Right walks along them; A keeps that side
    await pad(page, "up");
    await expect.poll(() => focused(page)).toMatch(/^side-/);
    await deckChip(page, "server").focus();
    await pad(page, "a");
    await expect(deckChip(page, "server")).toHaveAttribute("aria-pressed", "true");
    await expect(deckChip(page, "all")).toHaveAttribute("aria-pressed", "false");
    await expect(rows(page)).toHaveCount(3);
    await expect(page.locator('[data-deck-id="mod-kiln-big-stacks"]')).toBeVisible();
    await expect(page.locator('[data-deck-id="mod-kiln-new-items"]')).toHaveCount(0);
    await pad(page, "right");
    expect(await focused(page)).toBe("side-both");
    await pad(page, "a");
    await expect(rows(page)).toHaveCount(10);
    // Down goes back into the list
    await pad(page, "down");
    await expect.poll(() => focused(page)).toMatch(/^mod-/);

    await deckChip(page, "all").focus();
    await pad(page, "a");
    await expect(rows(page)).toHaveCount(all);
  });
});

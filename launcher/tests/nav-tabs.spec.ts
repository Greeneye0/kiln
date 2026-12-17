// The header's tabs in mock mode (src/shell/navTabs.ts; Settings > General > Tabs; docs/kiln/launcher/app.md "Header
// tabs"): Profiles, Catalog, Runtime, Conflicts and Community hidden until the player shows them; a switch hides or
// shows a tab at once and is kept in settings.json `navTabs`; a hidden page still opens from its links (Play's "update
// ready", a deep link, Settings' own list, Settings' "Kiln is not installed", GreenEye support turned off in Logs >
// Engines and on the mod's row) and its tab shows only while it is open; Send to Kiln
// support still works with Community hidden; Show all and Reset to default; "Show the Community page" on (desktop or
// Deck) shows its tab.
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const nav = (page: Page) => page.getByRole("navigation", { name: "Main" });
const tab = (page: Page, name: string) => nav(page).getByRole("link", { name, exact: true });
const headerWords = (page: Page) => nav(page).getByRole("link").evaluateAll((els) => els.map((e) => e.textContent?.trim() ?? ""));
const picker = (page: Page) => page.getByTestId("nav-tabs");
const settings = (page: Page) => page.evaluate(async () => {
  const m = (await import("/src/api/commands.ts")) as unknown as { appSettingsGet: () => Promise<{ navTabs?: Record<string, boolean> }> };
  return (await m.appSettingsGet()).navTabs ?? null;
});

test("by default Profiles, Catalog, Runtime, Conflicts and Community have no tab; the pages still open", async ({ page }) => {
  await open(page, "/?mock=1#/");
  await expect(tab(page, "Logs")).toBeVisible();
  for (const word of ["Play", "Logs", "Doctor", "Saves", "Editor", "Servers"]) await expect(tab(page, word)).toBeVisible();
  for (const word of ["Profiles", "Catalog", "Runtime", "Conflicts"]) await expect(tab(page, word)).toHaveCount(0);
  await expect(nav(page).getByRole("link", { name: /^Community\b/ })).toHaveCount(0);
  // Settings and About stay at the right
  for (const word of ["Settings", "About"]) await expect(page.locator(".k-head-link", { hasText: word })).toBeVisible();
  expect(await settings(page)).toBeNull();
});

test("a switch hides or shows a tab at once, kept as the player's choice; Reset to default and Show all", async ({ page }) => {
  await open(page, "/?mock=1#/settings/general");
  const group = page.getByTestId("tabs-group");
  await expect(group).toBeVisible();
  // every tab is listed, the fixed ones locked
  for (const word of ["Play", "Settings", "About"]) await expect(picker(page).getByRole("switch", { name: word, exact: true })).toBeDisabled();
  await expect(picker(page).getByRole("switch", { name: "Profiles", exact: true })).toHaveAttribute("aria-checked", "false");
  await expect(picker(page).getByRole("switch", { name: "Runtime", exact: true })).toHaveAttribute("aria-checked", "false");
  await expect(picker(page).getByRole("switch", { name: "Logs", exact: true })).toHaveAttribute("aria-checked", "true");
  await expect(group).toContainText("Play, Settings and About always show");
  // the hidden pages can be opened from here
  await expect(page.getByTestId("nav-tabs-hidden")).toContainText("Open a hidden page:");
  await expect(group.getByRole("button", { name: "Reset to default" })).toBeDisabled();

  await picker(page).getByRole("switch", { name: "Runtime", exact: true }).click();
  await expect(tab(page, "Runtime")).toBeVisible();
  await picker(page).getByRole("switch", { name: "Logs", exact: true }).click();
  await expect(tab(page, "Logs")).toHaveCount(0);
  await expect(picker(page).getByRole("switch", { name: "Logs", exact: true })).toHaveAttribute("aria-checked", "false");
  await expect.poll(() => settings(page)).toEqual({ runtime: true, logs: false });
  // (Pack Studio's tab is there while Crucible is on)
  expect((await headerWords(page)).filter((w) => w !== "Studio")).toEqual(["Play", "Runtime", "Doctor", "Saves", "Editor", "Servers"]);

  // Reset: no choice left, the defaults again
  await group.getByRole("button", { name: "Reset to default" }).click();
  await expect(tab(page, "Logs")).toBeVisible();
  await expect(tab(page, "Runtime")).toHaveCount(0);
  await expect.poll(() => settings(page)).toBeNull();

  // Show all: every tab, each a choice of the player's
  await group.getByRole("button", { name: "Show all" }).click();
  for (const word of ["Profiles", "Catalog", "Runtime", "Conflicts"]) await expect(tab(page, word)).toBeVisible();
  await expect(nav(page).getByRole("link", { name: /^Community\b/ })).toBeVisible();
  await expect(group.getByRole("button", { name: "Show all" })).toBeDisabled();
  await expect(page.getByTestId("nav-tabs-hidden")).toHaveCount(0);
  const all = await settings(page);
  for (const id of ["profiles", "catalog", "runtime", "conflicts", "community", "logs"]) expect(all?.[id]).toBe(true);
});

test("Settings finds the tabs by a page's name, and opens a hidden page from its list", async ({ page }) => {
  await open(page, "/?mock=1#/settings/general");
  await page.getByTestId("nav-tabs-hidden").getByRole("button", { name: "Conflicts", exact: true }).click();
  await expect(page).toHaveURL(/#\/conflicts$/);
  // the open page's tab shows while it is open
  await expect(tab(page, "Conflicts")).toHaveAttribute("aria-current", "page");
  await tab(page, "Logs").click();
  await expect(page).toHaveURL(/#\/logs$/);
  await expect(tab(page, "Conflicts")).toHaveCount(0);
});

test("Play's \"update ready\" opens the hidden Runtime page; its tab shows there and goes when the player leaves", async ({ page }) => {
  await open(page, "/?mock=1&upgrade=0.2.0-dev.99#/");
  await expect(tab(page, "Runtime")).toHaveCount(0);
  await page.getByRole("button", { name: "update ready", exact: true }).click();
  await expect(page).toHaveURL(/#\/runtime$/);
  await expect(page.getByRole("table", { name: "Runtime bundles" })).toBeVisible();
  await expect(tab(page, "Runtime")).toHaveAttribute("aria-current", "page");
  await tab(page, "Play").click();
  await expect(page).toHaveURL(/#\/$/);
  await expect(tab(page, "Runtime")).toHaveCount(0);
});

test("a deep link into a hidden page opens it with its tab; the catalog's ?mod= link too", async ({ page }) => {
  await open(page, "/?mock=1#/conflicts");
  await expect(tab(page, "Conflicts")).toHaveAttribute("aria-current", "page");
  await open(page, "/?mock=1#/catalog?mod=301");
  await expect(page).toHaveURL(/#\/catalog\?mod=301$/);
  await expect(tab(page, "Catalog")).toHaveAttribute("aria-current", "page");
});

test("Community hidden by default: Send to Kiln support still works from the Logs page", async ({ page }) => {
  await open(page, "/?mock=1#/logs");
  await expect(nav(page).getByRole("link", { name: /^Community\b/ })).toHaveCount(0);
  const send = page.getByTestId("support-report").getByRole("button", { name: "Send to Kiln support" });
  await expect(send).toBeVisible();
  await send.click();
  await expect(page.getByTestId("kc-write")).toBeVisible();
});

test("a new reply from Kiln support brings the hidden Community tab back with its count", async ({ page }) => {
  await open(page, "/?mock=1&discord=in#/");
  await expect(nav(page).getByRole("link", { name: /^Community\b/ })).toBeVisible();
  await expect(page.getByTestId("nav-community-count")).toHaveText("1");
  // the tab's switch still says hidden: it is back only for the reply
  await open(page, "/?mock=1&discord=in#/settings/general");
  await expect(picker(page).getByRole("switch", { name: "Community", exact: true })).toHaveAttribute("aria-checked", "false");
});

test("turning Show the Community page on shows its tab too", async ({ page }) => {
  await open(page, "/?mock=1&discord=hidden#/settings/online");
  await expect(nav(page).getByRole("link", { name: /^Community\b/ })).toHaveCount(0);
  await page.getByTestId("community-shown").getByRole("switch").click({ force: true });
  await expect(nav(page).getByRole("link", { name: /^Community\b/ })).toBeVisible();
  await expect.poll(() => settings(page)).toEqual({ community: true });
});

test("the Deck's Show the Community page on shows the desktop's Community tab too", async ({ page }) => {
  await page.goto("/?mock=1&deck=steamdeck&discord=hidden#/deck/settings");
  const row = page.locator('[data-deck-id="set-community"]');
  await expect(row).toContainText("Off");
  await row.click();
  await expect(row).toContainText("On");
  await expect.poll(() => settings(page)).toEqual({ community: true });
});

test("Settings' \"Kiln is not installed\" opens the hidden Runtime page", async ({ page }) => {
  await open(page, "/?mock=1#/settings/game");
  // the game without Kiln (the mock's uninstall)
  await page.evaluate(async () => {
    const m = (await import("/src/api/commands.ts")) as unknown as { runtimeUninstall: (id: string) => Promise<string> };
    await m.runtimeUninstall("client-steam");
  });
  const empty = page.locator(".k-empty", { hasText: "Kiln is not installed" }).first();
  await expect(empty).toContainText("Install it on Runtime first.");
  await expect(tab(page, "Runtime")).toHaveCount(0);
  await empty.getByRole("button", { name: "Open Runtime" }).click();
  await expect(page).toHaveURL(/#\/runtime$/);
  await expect(tab(page, "Runtime")).toHaveAttribute("aria-current", "page");
});

test("GreenEye support turned off: Logs > Engines and the Greeneye mod's note open the hidden Runtime page", async ({ page }) => {
  // the mock game's GreenEye part is off (?greeneyeOff); the loaded profile has Zoom Out, a Greeneye mod, on
  await open(page, "/?mock=1&greeneyeOff=1#/logs");
  await expect(tab(page, "Runtime")).toHaveCount(0);
  await page.getByRole("tab", { name: "Engines" }).click();
  const engine = page.getByLabel("Engine plugins").locator('[data-engine="greeneye"]');
  await expect(engine).toContainText("GreenEye support is turned off in Runtime");
  await engine.getByRole("link", { name: "Open Runtime" }).click();
  await expect(page).toHaveURL(/#\/runtime$/);
  await expect(tab(page, "Runtime")).toHaveAttribute("aria-current", "page");

  // Play's list: the mod's note (its tooltip says why) has the same link beside it
  await tab(page, "Play").click();
  await expect(tab(page, "Runtime")).toHaveCount(0);
  const mod = page.locator(".k-hero").getByRole("list", { name: "Mods" }).locator("li:not(.found)")
    .filter({ has: page.getByText("Zoom Out", { exact: true }) });
  await expect(mod).toContainText("GreenEye support is turned off in Runtime");
  await mod.getByRole("link", { name: "Open Runtime" }).click();
  await expect(page).toHaveURL(/#\/runtime$/);
  await expect(tab(page, "Runtime")).toHaveAttribute("aria-current", "page");
});

// Update marks on a server's Mods page (0.2.0-dev.33.2; SirVulpin, Nexus 301: a host should see which server mods have a
// newer version without opening each mod's page). The marks read the main mod list's update result (one check over the
// Library, read offline until "Check for updates"): a mod with a newer version only online gets the main list's notice (a
// link to its page); one whose newer version is in the Library gets Update, which goes through the server's own add
// flow (its asks included); an up-to-date one gets nothing. The Library pane's Update is offered only when its version
// comes after the server's. Browser mock: src/api/mockUpdates.ts (`source`), src/api/mock.ts (addLibraryMod,
// serverMods, rentedMod).
//   bun x playwright test tests/server-mods-updates.spec.ts
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

const SHOTS = process.env.SHOTS_DIR;
const shot = async (l: Locator | Page, name: string) => {
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await l.screenshot({ path: `${SHOTS}/${name}.png` });
};

async function open(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}
const go = (page: Page, route: string) => page.evaluate((r) => { location.hash = `#${r}`; }, route);

type Ref = { kind: string; id: string; version: string; hash: string };
type Mocks = {
  m: { addLibraryMod: (kind: string, m: Record<string, unknown>) => Ref; serverMods: { put: (rows: Record<string, unknown>[]) => void }; rentedMod: (s: string, r: unknown) => void };
  u: { source: (kind: string, id: string, repo: string, version?: string) => void; calls: () => { offline?: boolean }[] };
};
/** Runs `f` with the launcher mock and the update mock (a function's text: it runs in the page). */
const mocks = <T,>(page: Page, f: (x: Mocks) => T) =>
  page.evaluate(`(${f.toString()})({ m: window.__kilnMock, u: window.__kilnUpdatesMock })`) as Promise<T>;

const serverRow = (page: Page, id: string) => page.getByRole("table", { name: "Server mods" }).getByRole("row").filter({ hasText: id });
const libRow = (page: Page, id: string) => page.getByTestId("library-pane").locator(`li[data-entry="${id}"]`);
const toastWith = (page: Page, text: string) => page.locator(".k-toast").filter({ has: page.locator(".k-toast-title", { hasText: text }) });

/** Three server-side mods in the Library with a GitHub source each, on the lab server:
 *    ember-lamps  Library 1.2.0, 1.3.0 published, the server has 1.2.0: newer only online
 *    isle-guard   Library 1.0.0 and 1.1.0 (1.1.0 published), the server has 1.0.0: newer in the Library
 *    tide-clock   Library 2.0.0, 2.0.0 published, the server has 2.0.0: up to date
 *  and old-sail (Library 1.0.0, the server 1.5.0: the Library's is older). */
async function seed(page: Page) {
  await mocks(page, ({ m, u }) => {
    const mod = (id: string, name: string, version: string) => m.addLibraryMod("kiln", { id, name, version, side: "server", clients: "none" });
    const lamps = mod("ember-lamps", "Ember Lamps", "1.2.0");
    const guard = mod("isle-guard", "Isle Guard", "1.0.0");
    mod("isle-guard", "Isle Guard", "1.1.0");
    const tide = mod("tide-clock", "Tide Clock", "2.0.0");
    mod("old-sail", "Old Sail", "1.0.0");
    u.source("kiln", "ember-lamps", "example-org/ember-lamps", "1.3.0");
    u.source("kiln", "isle-guard", "example-org/isle-guard", "1.1.0");
    u.source("kiln", "tide-clock", "example-org/tide-clock", "2.0.0");
    const row = (r: Ref, name: string) => ({ id: r.id, name, version: r.version, folder: r.id, enabled: true, source: r, clients: "none", state: null, kind: "kiln" });
    m.serverMods.put([row(lamps, "Ember Lamps"), row(guard, "Isle Guard"), row(tide, "Tide Clock"),
      { id: "old-sail", name: "Old Sail", version: "1.5.0", folder: "old-sail", enabled: true, source: null, clients: "none", state: null, kind: "kiln" }]);
  });
}

test("a server's Mods page marks the mods with a newer version as the main list does, and Update puts the Library's on", async ({ page }) => {
  await open(page, "/servers");
  await seed(page);
  await go(page, "/servers/lab/mods");

  const lamps = serverRow(page, "ember-lamps");
  const guard = serverRow(page, "isle-guard");
  const tide = serverRow(page, "tide-clock");
  // newer only online: the main list's notice, a link to its page (nothing is downloaded)
  await expect(lamps.locator('[data-update-mark="online"]')).toHaveText("Update 1.3.0");
  await expect(lamps.getByRole("button", { name: "Update 1.3.0 for Ember Lamps: open its page" })).toBeVisible();
  // newer in the Library: Update
  await expect(guard.locator('[data-update-mark="library"]')).toHaveText("Update 1.1.0");
  // up to date, and a mod the Library doesn't have: nothing
  await expect(tide.locator("[data-update-mark]")).toHaveCount(0);
  await expect(serverRow(page, "isle-icons").locator("[data-update-mark]")).toHaveCount(0);
  await expect(serverRow(page, "old-sail").locator("[data-update-mark]")).toHaveCount(0);
  await expect(page.getByTestId("server-updates-count")).toHaveText("2 mods have an update");
  // opening the page asked no provider: only offline reads so far
  expect((await mocks(page, ({ u }) => u.calls())).every((c) => c.offline === true)).toBe(true);

  // the Library pane: Update only where the Library's version comes after the server's
  await expect(libRow(page, "isle-guard")).toHaveAttribute("data-state", "newer");
  await expect(libRow(page, "isle-guard")).toContainText("On the server: 1.0.0");
  await expect(libRow(page, "isle-guard").getByRole("button", { name: "Update Isle Guard to 1.1.0" })).toBeVisible();
  await expect(libRow(page, "old-sail")).toHaveAttribute("data-state", "other");
  await expect(libRow(page, "old-sail")).toContainText("On the server: 1.5.0");
  await expect(libRow(page, "old-sail").getByRole("button", { name: /^(Update|Add)/ })).toHaveCount(0);
  await expect(libRow(page, "tide-clock")).toHaveAttribute("data-state", "same");
  await shot(page, "server-mods-updates");

  // the selected mod's Updates line: what the check knows, and what to do
  const pick = (id: string) => page.getByRole("table", { name: "Server mods" }).getByText(id, { exact: true }).first().click();
  await pick("ember-lamps");
  const aside = page.getByRole("complementary", { name: "Selected mod" });
  await expect(aside.locator('[data-update-line="update"]')).toContainText("Get 1.3.0 into your Library first, then update the server from here.");
  await shot(aside, "server-mods-updates-online");
  await pick("tide-clock");
  await expect(aside.locator('[data-update-line="none"]')).toHaveText("Up to date");
  await pick("isle-icons");
  await expect(aside.locator('[data-update-line="unchecked"]')).toHaveText("Not checked for updates: this mod isn't in your Library.");

  // Update: the server's add flow puts the Library's 1.1.0 on, and the mark goes
  await guard.locator('[data-update-mark="library"]').click();
  await expect(toastWith(page, "Added to Lab server")).toBeVisible();
  await expect(guard).toContainText("1.1.0");
  await expect(guard.locator("[data-update-mark]")).toHaveCount(0);
  await expect(libRow(page, "isle-guard")).toHaveAttribute("data-state", "same");
  await expect(page.getByTestId("server-updates-count")).toHaveText("1 mod has an update");

  // Check for updates: the main list's check (one request per source), the same marks after it
  await page.getByTestId("server-check-updates").click();
  await expect.poll(async () => (await mocks(page, ({ u }) => u.calls())).some((c) => !c.offline)).toBe(true);
  await expect(lamps.locator('[data-update-mark="online"]')).toHaveText("Update 1.3.0");
  await expect(tide.locator("[data-update-mark]")).toHaveCount(0);
});

test("an Update that replaces a copy changing characters when players join asks first, as an add of one does", async ({ page }) => {
  await open(page, "/servers");
  await mocks(page, ({ m }) => {
    const old = m.addLibraryMod("kiln", { id: "hearth-bond", name: "Hearth Bond", version: "1.0.0", side: "server", clients: "none" });
    m.addLibraryMod("kiln", { id: "hearth-bond", name: "Hearth Bond", version: "1.1.0", side: "server", clients: "none" });
    // the server's copy says it changes characters when players join; the new version's manifest no longer does
    m.serverMods.put([{ id: "hearth-bond", name: "Hearth Bond", version: "1.0.0", folder: "hearth-bond", enabled: true, source: old, clients: "none", state: null, kind: "kiln",
      effects: { changesCharacters: "It gives every joining character the host's hearth." } }]);
  });
  await go(page, "/servers/lab/mods");
  const row = serverRow(page, "hearth-bond");
  await row.locator('[data-update-mark="library"]').click();
  const ask = page.getByTestId("mods-ask");
  await expect(ask).toContainText("It gives every joining character the host's hearth.");
  await shot(page.getByRole("dialog"), "server-mods-updates-ask");
  await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
  await expect(row).toContainText("1.0.0");
  await row.locator('[data-update-mark="library"]').click();
  await page.getByTestId("ask-yes").click();
  await expect(row.locator("[data-update-mark]")).toHaveCount(0);
  await expect(row).toContainText("1.1.0");
});

test("a rented server's Mods card shows the same marks, and Update plans the change", async ({ page }) => {
  await open(page, "/servers");
  await page.getByTestId("rented-open").click();
  const d = page.getByRole("dialog", { name: "Link a rented server" });
  await d.getByTestId("rented-name").fill("GTX Ember");
  await d.getByTestId("rented-protocol").selectOption("sftp");
  await d.getByTestId("rented-host").fill("203.0.113.7");
  await d.getByTestId("rented-user").fill("u123");
  await d.getByTestId("rented-password").fill("hunter2");
  await d.getByTestId("rented-link").click();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
  const id = await page.evaluate(() => decodeURIComponent(location.hash.replace(/^#\/servers\//, "").split(/[/?]/)[0]));
  await mocks(page, ({ m, u }) => {
    const guard = m.addLibraryMod("kiln", { id: "isle-guard", name: "Isle Guard", version: "1.0.0", side: "server", clients: "none" });
    m.addLibraryMod("kiln", { id: "isle-guard", name: "Isle Guard", version: "1.1.0", side: "server", clients: "none" });
    const tide = m.addLibraryMod("kiln", { id: "tide-clock", name: "Tide Clock", version: "2.0.0", side: "server", clients: "none" });
    u.source("kiln", "tide-clock", "example-org/tide-clock", "2.0.0");
    const sid = location.hash.replace(/^#\/servers\//, "").split(/[/?]/)[0];
    for (const r of [guard, tide]) m.rentedMod(decodeURIComponent(sid), { id: r.id, version: r.version, folder: r.id, enabled: true, clients: null, state: null, kind: "kiln", source: r });
  });
  // the page reads the server again when it opens
  await go(page, "/servers");
  await go(page, `/servers/${encodeURIComponent(id)}`);
  const guard = page.locator("li[data-folder=isle-guard]");
  await expect(guard.locator('[data-update-mark="library"]')).toHaveText("Update 1.1.0", { timeout: 8000 });
  await expect(page.locator("li[data-folder=tide-clock] [data-update-mark]")).toHaveCount(0);
  await expect(page.getByTestId("server-check-updates")).toBeVisible();
  await shot(page.getByTestId("server-pane"), "rented-mods-updates");
  await guard.locator('[data-update-mark="library"]').click();
  await expect(page.getByTestId("rented-plan")).toContainText("isle-guard");
});

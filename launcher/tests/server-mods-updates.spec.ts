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
  m: {
    addLibraryMod: (kind: string, m: Record<string, unknown>) => Ref; serverMods: { put: (rows: Record<string, unknown>[]) => void; failList: (on: boolean) => void }; rentedMod: (s: string, r: unknown) => void;
    calls: () => string[]; holdTasks: (kind: string, hold: { gate: string } | null) => void; openGate: (name: string) => void;
    planCommand: (cmd: string, plan: { gate?: string }) => void;
  };
  u: { source: (kind: string, id: string, repo: string, version?: string) => void; crucible: (id: string, offer: Record<string, unknown> | null) => void; calls: () => { offline?: boolean }[] };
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
  // (review) the launcher's narrowest window (tauri.conf.json minWidth 1024): the header's four buttons and the marks
  // still fit
  await page.setViewportSize({ width: 1024, height: 860 });
  const head = page.locator(".k-page-head").filter({ has: page.getByTestId("server-check-updates") });
  await expect(page.getByTestId("server-check-updates")).toBeInViewport({ ratio: 1 });
  await expect(head.locator(".k-page-actions button").last()).toBeInViewport({ ratio: 1 });
  expect(await head.evaluate((el) => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(0);
  await expect(lamps.locator('[data-update-mark="online"]')).toBeInViewport({ ratio: 1 });
  await expect(guard.locator('[data-update-mark="library"]')).toBeInViewport({ ratio: 1 });
  await shot(page, "server-mods-updates-narrow");
  await page.setViewportSize({ width: 1360, height: 860 });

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

test("an update from a Crucible pack on a server's page: the dialog stays, offers no profile switch, and the row's Update is next", async ({ page }) => {
  await open(page, "/servers");
  await mocks(page, ({ m, u }) => {
    const lamps = m.addLibraryMod("kiln", { id: "ember-lamps", name: "Ember Lamps", version: "1.2.0", side: "server", clients: "none" });
    m.serverMods.put([{ id: "ember-lamps", name: "Ember Lamps", version: "1.2.0", folder: "ember-lamps", enabled: true, source: lamps, clients: "none", state: null, kind: "kiln" }]);
    u.crucible("ember-lamps", { version: "1.3.0", pack: { installed: true } });
  });
  await go(page, "/servers/lab/mods");
  const lamps = serverRow(page, "ember-lamps");
  await page.getByTestId("server-check-updates").click();
  await lamps.locator('[data-update-mark="online"]').getByRole("button", { name: /Update 1\.3\.0 for Ember Lamps/ }).click();
  const dialog = page.getByRole("dialog", { name: "Update Ember Lamps from a Crucible pack" });
  await dialog.getByRole("button", { name: "Install 1.3.0" }).click();
  await expect(dialog).toContainText("Ember Lamps 1.3.0 is in your Library");
  // the server's row read the new Library; the dialog is still there
  const update = lamps.locator('button[data-update-mark="library"]');
  await expect(update).toHaveText("Update 1.3.0");
  await expect(dialog).toContainText("Ember Lamps 1.3.0 is in your Library");
  await expect(dialog.getByRole("button", { name: "Use 1.3.0" })).toHaveCount(0);
  await dialog.getByRole("button", { name: "Close" }).click();
  await expect(dialog).toBeHidden();
  await expect(update).toBeFocused();
});

test("no wrong Update: a copy put there by hand whose id comes from its name, and versions the check can't order, get no mark", async ({ page }) => {
  await open(page, "/servers");
  await mocks(page, ({ m, u }) => {
    // an engine mod's id is made from its name: the Library's "Hoarders Helper" may be another mod of that name
    m.addLibraryMod("eml", { id: "hoarders-helper", name: "Hoarders Helper", version: "1.2.0", side: "server", clients: "none" });
    // not semantic versions (as text "2.0 beta" sorts after "10.0 beta"), and build metadata, which the check does not order
    m.addLibraryMod("kiln", { id: "drift-wood", name: "Drift Wood", version: "2.0 beta", side: "server", clients: "none" });
    m.addLibraryMod("kiln", { id: "salt-pan", name: "Salt Pan", version: "1.0.0+20261214", side: "server", clients: "none" });
    u.source("kiln", "drift-wood", "example-org/drift-wood", "3.0 beta");
    const row = (id: string, name: string, version: string, kind: string, folder = id) => ({ id, name, version, folder, enabled: true, source: null, clients: "none", state: null, kind });
    m.serverMods.put([row("hoarders-helper", "Hoarders Helper", "1.0.0", "eml", "Hoarders Helper"), row("drift-wood", "Drift Wood", "10.0 beta", "kiln"),
      row("salt-pan", "Salt Pan", "1.0.0+20261201", "kiln")]);
  });
  await go(page, "/servers/lab/mods");
  for (const id of ["hoarders-helper", "drift-wood", "salt-pan"]) {
    await expect(serverRow(page, id)).toBeVisible();
    await expect(serverRow(page, id).locator("[data-update-mark]")).toHaveCount(0);
    await expect(libRow(page, id)).toHaveAttribute("data-state", "other");
    await expect(libRow(page, id).getByRole("button", { name: /^(Update|Add)/ })).toHaveCount(0);
  }
  await expect(page.getByTestId("server-updates-count")).toHaveCount(0);
  const aside = page.getByRole("complementary", { name: "Selected mod" });
  await page.getByRole("table", { name: "Server mods" }).getByText("hoarders-helper", { exact: true }).first().click();
  await expect(aside.locator('[data-update-line="unchecked"]')).toHaveText(
    "Not checked for updates: this copy was put there by hand, so Kiln can't tell if it's the same mod as the one in your Library.");
  // a version the check can't order against the server's copy: never "Up to date"
  await page.getByRole("table", { name: "Server mods" }).getByText("drift-wood", { exact: true }).first().click();
  await expect(aside.locator('[data-update-line="none"]')).toBeVisible();
  await expect(aside.locator('[data-update-line="none"]')).not.toHaveText("Up to date");
});

/** Hearth Bond 1.0.0 on the lab server says it changes characters when players join; the Library's 1.1.0 no longer does.
 *  Isle Guard 1.0.0 is there too, with 1.1.0 in the Library. */
async function seedHearth(page: Page) {
  return mocks(page, ({ m }) => {
    const old = m.addLibraryMod("kiln", { id: "hearth-bond", name: "Hearth Bond", version: "1.0.0", side: "server", clients: "none" });
    const next = m.addLibraryMod("kiln", { id: "hearth-bond", name: "Hearth Bond", version: "1.1.0", side: "server", clients: "none" });
    const guard = m.addLibraryMod("kiln", { id: "isle-guard", name: "Isle Guard", version: "1.0.0", side: "server", clients: "none" });
    m.addLibraryMod("kiln", { id: "isle-guard", name: "Isle Guard", version: "1.1.0", side: "server", clients: "none" });
    m.serverMods.put([{ id: "hearth-bond", name: "Hearth Bond", version: "1.0.0", folder: "hearth-bond", enabled: true, source: old, clients: "none", state: null, kind: "kiln",
      effects: { changesCharacters: "It gives every joining character the host's hearth." } },
    { id: "isle-guard", name: "Isle Guard", version: "1.0.0", folder: "isle-guard", enabled: true, source: guard, clients: "none", state: null, kind: "kiln" }]);
    return next;
  });
}

test("an Update that replaces a copy changing characters when players join asks first, as an add of one does", async ({ page }) => {
  await open(page, "/servers");
  await seedHearth(page);
  await go(page, "/servers/lab/mods");
  const row = serverRow(page, "hearth-bond");
  const guardMark = serverRow(page, "isle-guard").locator('[data-update-mark="library"]');
  await row.locator('[data-update-mark="library"]').click();
  const ask = page.getByTestId("mods-ask");
  await expect(ask).toContainText("It gives every joining character the host's hearth.");
  await shot(page.getByRole("dialog"), "server-mods-updates-ask");
  // (review 2) one change at a time on this server: while it asks, the other marks wait
  await expect(guardMark).toBeDisabled();
  await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
  await expect(row).toContainText("1.0.0");
  // Cancel lets go of the server
  await expect(guardMark).toBeEnabled();
  await row.locator('[data-update-mark="library"]').click();
  await page.getByTestId("ask-yes").click();
  await expect(row.locator("[data-update-mark]")).toHaveCount(0);
  await expect(row).toContainText("1.1.0");
  await expect(guardMark).toBeEnabled();
});

test("(review 2) Match a profile: an update of a copy that changes characters starts unticked and says so, as the Update does", async ({ page }) => {
  await open(page, "/servers");
  const next = await seedHearth(page);
  await page.evaluate((r) => (window as unknown as { __kilnMock: { profileMod: (p: string, r: unknown) => void } }).__kilnMock.profileMod("vanilla-plus", r), next);
  await go(page, "/servers/lab/mods");
  await expect(serverRow(page, "hearth-bond")).toBeVisible();
  await page.getByTestId("match-profile").click();
  await page.getByRole("dialog", { name: "Match a profile on Lab server" }).locator('[data-profile="vanilla-plus"]').click();
  const hearth = page.getByTestId("match-preview").locator('li[data-match="add:hearth-bond"]');
  await expect(hearth).toHaveAttribute("data-default", "off", { timeout: 8000 });
  await expect(hearth.getByRole("switch")).not.toBeChecked();
  await expect(hearth.locator('[data-warn="characters"]')).toContainText("It gives every joining character the host's hearth.");
});

test("(review 3) a dropped newer version of a copy that changes characters says so before Install, as the Update does", async ({ page }) => {
  await open(page, "/servers");
  await seedHearth(page);
  await go(page, "/servers/lab/mods");
  await expect(serverRow(page, "hearth-bond")).toBeVisible();
  // the dropped 1.1.0's manifest no longer says it changes characters; the copy it replaces does
  const dt = await page.evaluateHandle(() => { const d = new DataTransfer(); d.items.add(new File(["x"], "hearth-bond-1.1.0.zip")); return d; });
  const table = page.getByRole("table", { name: "Server mods" });
  await table.dispatchEvent("dragover", { dataTransfer: dt });
  await table.dispatchEvent("drop", { dataTransfer: dt });
  const dialog = page.getByRole("dialog", { name: "Add mods to Lab server" });
  const row = dialog.getByRole("list", { name: "What goes where" }).locator("li").filter({ hasText: "Hearth Bond" });
  await expect(row).toContainText("Update", { timeout: 8000 });
  await expect(row.locator('[data-warn="characters"]')).toContainText("It gives every joining character the host's hearth.");
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(serverRow(page, "hearth-bond")).toContainText("1.0.0");
});

test("(review 3) a drop whose server mods can't be read offers no Install: the replaced copy's ask is never skipped", async ({ page }) => {
  await open(page, "/servers");
  await seedHearth(page);
  await go(page, "/servers/lab/mods");
  await expect(serverRow(page, "hearth-bond")).toBeVisible();
  await mocks(page, ({ m }) => m.serverMods.failList(true));
  const dt = await page.evaluateHandle(() => { const d = new DataTransfer(); d.items.add(new File(["x"], "hearth-bond-1.1.0.zip")); return d; });
  const table = page.getByRole("table", { name: "Server mods" });
  await table.dispatchEvent("dragover", { dataTransfer: dt });
  await table.dispatchEvent("drop", { dataTransfer: dt });
  const dialog = page.getByRole("dialog", { name: "Add mods to Lab server" });
  await expect(dialog).toContainText("permission denied", { timeout: 8000 });
  await expect(dialog.getByRole("list", { name: "What goes where" })).toHaveCount(0);
  await mocks(page, ({ m }) => m.serverMods.failList(false));
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(serverRow(page, "hearth-bond")).toContainText("1.0.0");
});

test("(review 4) Match a profile waits for the server's mods: its button is off until the page has read them", async ({ page }) => {
  await open(page, "/servers");
  const next = await seedHearth(page);
  await page.evaluate((r) => (window as unknown as { __kilnMock: { profileMod: (p: string, r: unknown) => void } }).__kilnMock.profileMod("vanilla-plus", r), next);
  // the page's reads of the server's mods wait until the test lets them through
  await mocks(page, ({ m }) => { for (let i = 0; i < 4; i++) m.planCommand("server_mods", { gate: "mods-list" }); });
  await go(page, "/servers/lab/mods");
  const match = page.getByTestId("match-profile");
  await expect(match).toBeVisible();
  await expect(match).toBeDisabled();
  await page.waitForTimeout(500);
  await expect(match).toBeDisabled();
  await mocks(page, ({ m }) => m.openGate("mods-list"));
  await expect(serverRow(page, "hearth-bond")).toBeVisible();
  await expect(match).toBeEnabled();
  // read: the plan's update of the copy that changes characters starts unticked with its words
  await match.click();
  await page.getByRole("dialog", { name: "Match a profile on Lab server" }).locator('[data-profile="vanilla-plus"]').click();
  const hearth = page.getByTestId("match-preview").locator('li[data-match="add:hearth-bond"]');
  await expect(hearth).toHaveAttribute("data-default", "off", { timeout: 8000 });
  await expect(hearth.locator('[data-warn="characters"]')).toContainText("It gives every joining character the host's hearth.");
});

test("(review 4) a change that needs the server stopped says to wait while another of its flows runs, and asks nothing", async ({ page }) => {
  await open(page, "/servers");
  await mocks(page, ({ m }) => {
    // a native mod's update can't go into a running server: it needs a stop
    const old = m.addLibraryMod("native", { id: "lamp-oil", name: "Lamp Oil", version: "1.0.0", side: "server", clients: "none" });
    m.addLibraryMod("native", { id: "lamp-oil", name: "Lamp Oil", version: "1.1.0", side: "server", clients: "none" });
    m.serverMods.put([{ id: "lamp-oil", name: "Lamp Oil", version: "1.0.0", folder: "lamp-oil", enabled: true, source: old, clients: "none", state: null, kind: "native" }]);
  });
  await go(page, "/servers/lab/mods");
  const update = libRow(page, "lamp-oil").getByRole("button", { name: "Update Lamp Oil to 1.1.0" });
  await expect(update).toBeVisible();
  const count = async (cmd: string) => (await mocks(page, ({ m }) => m.calls())).filter((c) => c === cmd).length;
  // a restart from the server's head, held before its last step: another flow of the server runs
  await mocks(page, ({ m }) => m.holdTasks("server_restart", { gate: "busy-restart" }));
  const restart = page.locator(".k-server-head").getByRole("button", { name: "Restart", exact: true });
  await restart.click();
  await expect.poll(() => count("server_restart")).toBe(1);
  const adds = await count("server_mods_add");
  await update.click();
  await expect(toastWith(page, "Wait for the server's current action to finish.")).toBeVisible();
  // no stop asked in vain, nothing put on
  await expect(page.getByRole("dialog")).toHaveCount(0);
  expect(await count("server_mods_add")).toBe(adds);
  await expect(serverRow(page, "lamp-oil")).toContainText("1.0.0");
  // the restart ends: the same Update asks for the stop
  await mocks(page, ({ m }) => { m.holdTasks("server_restart", null); m.openGate("busy-restart"); });
  await expect(restart).toBeEnabled({ timeout: 20_000 });
  await update.click();
  const stop = page.getByRole("dialog").filter({ hasText: "Stop the server first" });
  await expect(stop).toContainText("Lamp Oil can't change while the server runs.");
  await stop.getByRole("button", { name: "Cancel" }).click();
  expect(await count("server_mods_add")).toBe(adds);
});

/** Links a rented server (SFTP, the mock's) and opens its page; gives its id. */
async function linkRented(page: Page): Promise<string> {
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
  return page.evaluate(() => decodeURIComponent(location.hash.replace(/^#\/servers\//, "").split(/[/?]/)[0]));
}

test("(review 3) a rented server: a dropped version of a copy that changes characters asks before the plan", async ({ page }) => {
  await open(page, "/servers");
  const id = await linkRented(page);
  await mocks(page, ({ m }) => {
    const sid = decodeURIComponent(location.hash.replace(/^#\/servers\//, "").split(/[/?]/)[0]);
    m.rentedMod(sid, { id: "hearth-bond", version: "1.0.0", folder: "hearth-bond", enabled: true, clients: null, state: null, kind: "kiln", source: null,
      effects: { changesCharacters: "It gives every joining character the host's hearth." } });
  });
  // the page reads the server again when it opens
  await go(page, "/servers");
  await go(page, `/servers/${encodeURIComponent(id)}`);
  await expect(page.locator("li[data-folder=hearth-bond]")).toBeVisible({ timeout: 8000 });
  const dt = await page.evaluateHandle(() => { const x = new DataTransfer(); x.items.add(new File(["x"], "hearth-bond.zip")); return x; });
  await page.getByTestId("rented-dropzone").dispatchEvent("dragover", { dataTransfer: dt });
  await page.getByTestId("rented-dropzone").dispatchEvent("drop", { dataTransfer: dt });
  await expect(page.getByTestId("rented-drop").locator("li").filter({ hasText: "hearth-bond" })).toContainText("kiln/mods/hearth-bond");
  await page.getByTestId("rented-drop-next").click();
  const ask = page.getByTestId("mods-ask");
  await expect(ask).toContainText("It gives every joining character the host's hearth.");
  // No plans nothing
  const plans = (await mocks(page, ({ m }) => m.calls())).filter((c) => c === "rented_plan").length;
  await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
  await expect(page.getByTestId("rented-plan")).toHaveCount(0);
  expect((await mocks(page, ({ m }) => m.calls())).filter((c) => c === "rented_plan").length).toBe(plans);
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
  // (review) a double click is one Update: one check, one plan
  const count = async (cmd: string) => (await mocks(page, ({ m }) => m.calls())).filter((c) => c === cmd).length;
  const [checks, plans] = [await count("server_mods_check"), await count("rented_plan")];
  await guard.locator('[data-update-mark="library"]').dblclick();
  await expect(page.getByTestId("rented-plan")).toContainText("isle-guard");
  expect(await count("server_mods_check")).toBe(checks + 1);
  expect(await count("rented_plan")).toBe(plans + 1);
});

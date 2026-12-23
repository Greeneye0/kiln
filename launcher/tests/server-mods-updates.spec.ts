// Update marks on a server's Mods page (0.2.0-dev.33.2; SirVulpin, Nexus 301: a host should see which server mods have a
// newer version without opening each mod's page). The marks read the main mod list's update result (one check over the
// Library, read offline until "Check for updates"): a mod with a newer version only online gets the main list's notice (a
// link to its page); one whose newer version is in the Library gets Update, which goes through the server's own add
// flow (its asks included); an up-to-date one gets nothing. The Library pane's Update is offered only when its version
// comes after the server's. Browser mock: src/api/mockUpdates.ts (`source`), src/api/mock.ts (addLibraryMod,
// serverMods, rentedMod).
// A build that installs mod updates does it here too (from "a build that installs mod updates" down): Update on a row
// and Update all, a restart, half a group, going back, the server's own automatic switch, rented and remote servers.
// Its mock: src/modInstall/mockServer.ts (`__kilnInstallMock.server`). The Nexus Mods build keeps the marks alone.
//   bun x playwright test tests/server-mods-updates.spec.ts
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

const SHOTS = process.env.SHOTS_DIR;
const shot = async (l: Locator | Page, name: string) => {
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await l.screenshot({ path: `${SHOTS}/${name}.png` });
};

/** `query`: the mock's flags; "?dist=nexus" is the build that installs no mod updates. */
async function open(page: Page, route: string, query = "") {
  await page.goto(`/${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}
const go = (page: Page, route: string) => page.evaluate((r) => { location.hash = `#${r}`; }, route);
/** Leaves a server's page and opens `route`, so that it reads the server again. (Of two moves at once a busy page draws
 *  only the last: it would never have closed.) */
async function reopen(page: Page, route: string) {
  await go(page, "/servers");
  await expect(page.getByTestId("rented-open")).toBeVisible();
  await go(page, route);
}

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

test("a server's Mods page of the Nexus Mods build marks the mods with a newer version as the main list does, and Update puts the Library's on", async ({ page }) => {
  await open(page, "/servers", "?dist=nexus");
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
  // nothing that installs one
  await expect(page.getByTestId("server-updates")).toHaveCount(0);
  await expect(page.getByTestId("row-update")).toHaveCount(0);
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

test("an update from a Crucible pack on a server's page of the Nexus Mods build: the dialog stays, offers no profile switch, and the row's Update is next", async ({ page }) => {
  await open(page, "/servers", "?dist=nexus");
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
    await expect(serverRow(page, id).getByTestId("row-update")).toHaveCount(0);
    await expect(libRow(page, id)).toHaveAttribute("data-state", "other");
    await expect(libRow(page, id).getByRole("button", { name: /^(Update|Add)/ })).toHaveCount(0);
  }
  await expect(page.getByTestId("server-updates-count")).toHaveCount(0);
  await expect(page.getByTestId("update-all")).toHaveCount(0);
  const aside = page.getByRole("complementary", { name: "Selected mod" });
  await page.getByRole("table", { name: "Server mods" }).getByText("hoarders-helper", { exact: true }).first().click();
  await expect(aside.locator('[data-update-line="unchecked"]')).toHaveText(
    "Not checked for updates: this copy was put there by hand, so Kiln can't tell if it's the same mod as the one in your Library.");
  // a version the check can't order against the server's copy: never "Up to date"
  await page.getByRole("table", { name: "Server mods" }).getByText("drift-wood", { exact: true }).first().click();
  await expect(aside.getByTestId("details-update")).toBeVisible();
  await expect(aside.getByTestId("row-update")).toHaveCount(0);
  await expect(aside).not.toContainText("Up to date");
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
  await reopen(page, `/servers/${encodeURIComponent(id)}`);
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
  await reopen(page, `/servers/${encodeURIComponent(id)}`);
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

// ---- a build that installs mod updates
const LOOK_DIR = process.env.SHOTS_DIR || join(import.meta.dirname, "..", "..", ".out", "launcher", "server-updates-shots");
test.use({ actionTimeout: 8000 });

interface InstallMock {
  set: (key: string, patch: Record<string, unknown>) => void;
  calls: () => { command: string; args: Record<string, unknown> }[];
  server: { restart: (id: string, notLoaded?: string[], quiet?: string[]) => void; problem: (kind: string | null) => void; settingsDiffer: (on: boolean) => void; added: (on: boolean) => void };
}
type Win = { __kilnInstallMock: InstallMock; __kilnInstallSeed?: unknown; __kilnDailyMs?: number };

const setMod = (page: Page, key: string, patch: Record<string, unknown>) =>
  page.evaluate(([k, p]) => (window as unknown as Win).__kilnInstallMock.set(k as string, p as Record<string, unknown>), [key, patch] as const);
/** Takes the messages away (a failure's stays until dismissed, over the rows under it). */
const quiet = (page: Page) => page.evaluate(async () => {
  const m = (await import("/src/ui/Toast.tsx" as string)) as unknown as { useToasts: { setState: (s: unknown) => void } };
  m.useToasts.setState({ items: [] });
});
/** Isle Guard and Ember Lamps update together, as a mod and what it needs do. */
async function oneGroup(page: Page) {
  await setMod(page, "kiln/isle-guard", { together: ["kiln/ember-lamps"] });
  await setMod(page, "kiln/ember-lamps", { together: ["kiln/isle-guard"] });
}
const asked = (page: Page, command: string) =>
  page.evaluate((c) => (window as unknown as Win).__kilnInstallMock.calls().filter((x) => x.command === c).map((x) => x.args), command);
const trouble = (page: Page, kind: string | null) => page.evaluate((k) => (window as unknown as Win).__kilnInstallMock.server.problem(k), kind);

/** Rows of the server's table whose content leaves them, or that lie over the next (an update takes a second line). */
const spilling = (page: Page) => page.getByTestId("server-pane").evaluate((pane) => {
  const rows = [...pane.querySelectorAll(".k-table-row")].map((row) => ({ row, at: row.getBoundingClientRect() })).sort((a, b) => a.at.top - b.at.top);
  return rows.filter(({ row, at }, i) => (i > 0 && at.top < rows[i - 1].at.bottom - 0.5)
    || [...row.querySelectorAll(".k-table-cell")].some((c) => { const b = c.getBoundingClientRect(); return b.top < at.top - 0.5 || b.bottom > at.bottom + 0.5; }))
    .map(({ row }) => row.textContent);
});

/** The server starts again: what waited is in, except `notLoaded`; of `quiet` it says nothing. The page reads it again
 *  when it opens. */
async function restart(page: Page, server: string, notLoaded: string[] = [], quiet: string[] = []) {
  await page.evaluate(([s, n, q]) => (window as unknown as Win).__kilnInstallMock.server.restart(s, n, q), [server, notLoaded, quiet] as const);
  await reopen(page, `/servers/${server}/mods`);
}

/** The server's copy of a mod is one its players need too. */
const playersNeed = (page: Page, id: string, name: string, version: string) =>
  page.evaluate(([i, n, v]) => (window as unknown as { __kilnMock: { serverMods: { put: (rows: unknown[]) => void } } }).__kilnMock.serverMods.put(
    [{ id: i, name: n, version: v, folder: i, enabled: true, source: { kind: "kiln", id: i, version: v, hash: "1".repeat(64) }, clients: "mod", state: null, kind: "kiln" }]),
  [id, name, version] as const);

/** The seeded mods on `server`'s page, once it has its offers. */
async function mods(page: Page, server = "lab", query = "") {
  await open(page, "/servers", query);
  await seed(page);
  await go(page, `/servers/${server}/mods`);
  await expect(serverRow(page, "isle-guard").getByTestId("row-update")).toHaveText("Update 1.1.0");
}

test("one update on a running server: ready for the next restart, taken back, and after the restart it says it loaded", async ({ page }) => {
  await mods(page);
  const guard = serverRow(page, "isle-guard");
  const strip = page.getByTestId("server-updates");
  // the newer copy in the Library, the newer one online, and nothing for what is up to date or put there by hand
  await expect(serverRow(page, "ember-lamps").getByTestId("row-update")).toHaveText("Update 1.3.0");
  await expect.poll(() => spilling(page)).toEqual([]);
  await expect(serverRow(page, "tide-clock").getByTestId("row-update")).toHaveCount(0);
  await expect(serverRow(page, "old-sail").getByTestId("row-update")).toHaveCount(0);
  await expect(strip.getByTestId("update-all")).toHaveText("Update all (2)");
  // (the button says how many there are: no second line does)
  await expect(page.getByTestId("server-updates-count")).toHaveCount(0);
  await expect(strip.getByTestId("server-auto").getByRole("switch")).not.toBeChecked();
  await expect(strip.getByTestId("what-changed")).toHaveCount(0);

  // one compatible mod nobody else needs: no window
  await guard.getByTestId("row-update").click();
  await expect(toastWith(page, "Ready. Live at the next restart.")).toBeVisible();
  await expect(guard.getByTestId("row-pending")).toContainText("Ready. Live at the next restart.");
  await expect(guard).toContainText("1.0.0");
  const pending = strip.getByTestId("server-pending");
  await expect(pending).toContainText("Isle Guard 1.1.0");
  await expect(strip.getByTestId("update-all")).toHaveText("Update all (1)");

  await pending.getByRole("button", { name: "Take it back" }).click();
  await expect(toastWith(page, "Taken back.")).toBeVisible();
  await expect(pending).toHaveCount(0);
  await expect(guard.getByTestId("row-update")).toHaveText("Update 1.1.0");

  await guard.getByTestId("row-update").click();
  await expect(guard.getByTestId("row-pending")).toBeVisible();
  await restart(page, "lab");
  const report = page.getByTestId("server-report");
  await expect(report).toHaveAttribute("data-state", "done");
  await expect(report).toContainText("Loaded at the last start: Isle Guard 1.1.0");
  await expect(guard).toContainText("1.1.0");
  await expect(guard.getByTestId("row-update")).toHaveCount(0);
  await report.getByRole("button", { name: "OK" }).click();
  await expect(report).toHaveCount(0);

  // What changed, and back from there: a running server goes back at its next restart
  await page.getByTestId("what-changed").click();
  const entry = page.getByTestId("history-window").getByTestId("history-entry").first();
  await expect(entry).toContainText("Isle Guard");
  await entry.getByRole("button", { name: "Undo" }).click();
  await expect(toastWith(page, "Going back at the next restart: Isle Guard")).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(strip.getByTestId("server-pending")).toContainText("Isle Guard 1.0.0");
  await restart(page, "lab");
  await expect(guard).toContainText("1.0.0");
});

test("Update all on a server, with one mod switched off", async ({ page }) => {
  await mods(page);
  await page.getByTestId("update-all").click();
  await expect(page.getByTestId("update-group")).toHaveCount(2);
  await expect(page.getByTestId("update-window")).toContainText("The server keeps running. The update goes live at its next restart.");
  await page.locator(".k-toggle", { has: page.getByRole("switch", { name: "Update Ember Lamps" }) }).click();
  await expect(page.getByTestId("update-go")).toHaveText("Update 1 mod");
  await page.getByTestId("update-go").click();
  const result = page.getByTestId("update-result");
  await expect(result.getByTestId("result-updated")).toContainText("Ready. Live at the next restart.");
  await expect(result).toContainText("Isle Guard 1.1.0");
  await expect(result).not.toContainText("Ember Lamps");
  await expect(result.getByRole("button", { name: "Take it back" })).toBeVisible();
  await page.getByRole("dialog").getByRole("button", { name: "Done" }).click();
  await expect(serverRow(page, "isle-guard").getByTestId("row-pending")).toBeVisible();
  await expect(serverRow(page, "ember-lamps").getByTestId("row-update")).toHaveText("Update 1.3.0");
  await expect.poll(() => spilling(page)).toEqual([]);
  // both wait for the restart: nothing says any more that two have an update
  await serverRow(page, "ember-lamps").getByTestId("row-update").click();
  await expect(serverRow(page, "ember-lamps").getByTestId("row-pending")).toBeVisible();
  await expect(page.getByTestId("update-all")).toHaveCount(0);
  await expect(page.getByTestId("server-updates-count")).toHaveCount(0);
});

test("a server's window says whether a mod fits the server, not the player's game", async ({ page }) => {
  await mods(page);
  await setMod(page, "kiln/isle-guard", { fit: "unknown" });
  await setMod(page, "kiln/ember-lamps", { fit: "unknown" });
  await page.getByTestId("update-all").click();
  const window = page.getByTestId("update-window");
  await expect(page.getByTestId("update-unknown")).toContainText("Kiln can't tell whether 2 of these mods fit this server.");
  await expect(window).toContainText("Kiln can't tell whether Isle Guard 1.1.0 fits this server.");
  await expect(window).not.toContainText("your game");
});

test("a version the server's Kiln is too old for: the row and the window say so, and Update Kiln opens that server", async ({ page }) => {
  await mods(page);
  // (by the versions of Kiln it asks for, without a mod API)
  await setMod(page, "kiln/isle-guard", { why: "needs-newer-kiln", api: null, kiln: "game" });
  await reopen(page, "/servers/lab/mods");
  await serverRow(page, "isle-guard").getByRole("button", { name: "Update Kiln, then the mod" }).click();
  const w = page.getByTestId("kiln-window");
  await expect(w).toContainText("Isle Guard 1.1.0 needs a newer Kiln.");
  await shot(w, "server-needs-newer-kiln");
  await w.getByRole("button", { name: "Update Kiln" }).click();
  await expect(w).toHaveCount(0);
  await expect(page).toHaveURL(/#\/servers\/lab\/overview$/);
  expect(await asked(page, "mod_updates_update")).toEqual([]);
});

test("a mod its players need too: the button says who has to update together, and the automatic run leaves it", async ({ page }) => {
  await page.addInitScript(() => {
    const w = window as unknown as Win;
    w.__kilnInstallSeed = { servers: ["lab"], choices: { "kiln/isle-guard": "automatic", "kiln/ember-lamps": "automatic" } };
    w.__kilnDailyMs = 8000;
  });
  await open(page, "/servers");
  await seed(page);
  await playersNeed(page, "ember-lamps", "Ember Lamps", "1.2.0");
  await go(page, "/servers/lab/mods");
  await expect(page.getByTestId("server-auto").getByRole("switch")).toBeChecked();
  // the run after the daily check: Isle Guard alone, live at the restart like one by hand
  await expect(toastWith(page, "Lab server: 1 mod updated by itself.")).toBeVisible({ timeout: 30_000 });
  await expect(serverRow(page, "isle-guard").getByTestId("row-pending")).toBeVisible();
  const lamps = serverRow(page, "ember-lamps");
  await expect(lamps.getByTestId("row-update")).toHaveText("Update 1.3.0");
  await expect(lamps.getByTestId("row-players")).toHaveText("Players update too");
  await lamps.getByTestId("row-update").click();
  await expect(page.getByTestId("update-window")).toContainText("Servers and players need the same version of Ember Lamps.");
  await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
  await expect(lamps.getByTestId("row-pending")).toHaveCount(0);
});

test("a copy that changes characters when players join is asked about before its update", async ({ page }) => {
  await open(page, "/servers");
  await seedHearth(page);
  await setMod(page, "kiln/hearth-bond", { offer: "1.1.0" });
  await go(page, "/servers/lab/mods");
  const row = serverRow(page, "hearth-bond");
  await row.getByTestId("row-update").click();
  const ask = page.getByTestId("result-ask");
  await expect(ask).toContainText("It gives every joining character the host's hearth.");
  await expect(row.getByTestId("row-pending")).toHaveCount(0);
  await ask.getByRole("button", { name: "Update anyway" }).click();
  await expect(page.getByTestId("result-updated")).toContainText("Ready. Live at the next restart.");
});

test("half a group loads: the page says which mod did not, and takes the whole update back in one press", async ({ page }) => {
  await open(page, "/servers");
  await seed(page);
  await oneGroup(page);
  await go(page, "/servers/lab/mods");
  const guard = serverRow(page, "isle-guard");
  const lamps = serverRow(page, "ember-lamps");
  await guard.getByTestId("row-update").click();
  await expect(page.getByTestId("update-group")).toContainText("Ember Lamps");
  await page.getByTestId("update-go").click();
  await expect(guard.getByTestId("row-pending")).toBeVisible();
  await expect(lamps.getByTestId("row-pending")).toBeVisible();
  await restart(page, "lab", ["ember-lamps"]);
  const report = page.getByTestId("server-report");
  await expect(report).toHaveAttribute("data-state", "half");
  // our sentence in the player's language, and the server's own text as its detail
  await expect(report).toContainText("Only part of the update loaded. These did not: Ember Lamps");
  await expect(report.getByTestId("server-why")).toHaveText("The server says about Ember Lamps: it asks for a newer Kiln");
  await expect(guard).toContainText("1.1.0");
  await expect(lamps).toContainText("1.2.0");
  // looking at What changed does not answer it: the warning and its button stay
  await page.getByTestId("what-changed").click();
  await expect(page.getByTestId("history-entry").first()).toContainText("These did not: Ember Lamps");
  await expect(page.getByTestId("history-entry").first().getByTestId("server-why")).toContainText("it asks for a newer Kiln");
  await page.keyboard.press("Escape");
  await report.getByTestId("server-take-all").click();
  await expect(toastWith(page, "Going back at the next restart:")).toBeVisible();
  await expect(report).toHaveCount(0);
  await restart(page, "lab");
  await expect(guard).toContainText("1.0.0");
  await expect(lamps).toContainText("1.2.0");
});

test("a stopped server takes an update at once; going back asks which settings it should have", async ({ page }) => {
  await mods(page, "hollow-lab", "?servers=3");
  const guard = serverRow(page, "isle-guard");
  await guard.getByTestId("row-update").click();
  await expect(toastWith(page, "Isle Guard is now 1.1.0")).toBeVisible();
  await expect(guard).toContainText("1.1.0");
  await restart(page, "hollow-lab");
  await expect(page.getByTestId("server-report")).toContainText("Loaded at the last start: Isle Guard 1.1.0");

  await page.evaluate(() => (window as unknown as Win).__kilnInstallMock.server.settingsDiffer(true));
  await page.getByRole("table", { name: "Server mods" }).getByText("isle-guard", { exact: true }).first().click();
  await page.getByRole("complementary", { name: "Selected mod" }).getByTestId("details-goback").click();
  const back = page.getByTestId("server-back-window");
  await expect(back).toContainText("The settings changed since the update. Which should the server have?");
  await expect(back.getByRole("radio", { name: "Keep today's settings" })).toBeChecked();
  await back.getByRole("radio", { name: "Use the settings from before" }).click();
  await page.getByTestId("undo-go").click();
  await expect(back).toHaveCount(0);
  await expect(guard).toContainText("1.0.0");
  expect((await asked(page, "mod_updates_server_back")).map((a) => a.settings)).toEqual(["before"]);
});

test("a server that does not answer, is too old, or will not take it: one sentence and what to do", async ({ page }) => {
  await mods(page);
  const guard = serverRow(page, "isle-guard");
  const said = {
    diskFull: "The server's disk is full. Free some space, then try again.",
    rights: "Kiln may not write the server's folder. Check who owns it, then try again.",
    refused: "The server didn't take it: mock: the server's own words",
    tooOld: "This server's Kiln is too old to update while it runs. Stop the server, then update.",
    silent: "The server doesn't answer. Check that it runs and that you can reach it, then try again.",
  };
  for (const [kind, words] of Object.entries(said)) {
    await quiet(page);
    await trouble(page, kind);
    await guard.getByTestId("row-update").click();
    await expect(page.locator(".k-toast").filter({ hasText: words }).last()).toBeVisible();
    await expect(guard.getByTestId("row-pending")).toHaveCount(0);
  }
  // and above the list, when the page is read again
  await reopen(page, "/servers/lab/mods");
  await expect(page.getByTestId("server-problem")).toContainText(said.silent);
  await expect(page.getByTestId("server-problem")).toContainText("mock: the server's own words");
});

test("a running server goes back with today's settings at once; the ones from before need it stopped, and the window says so", async ({ page }) => {
  await mods(page);
  const guard = serverRow(page, "isle-guard");
  await guard.getByTestId("row-update").click();
  await expect(guard.getByTestId("row-pending")).toBeVisible();
  await restart(page, "lab");
  await page.evaluate(() => (window as unknown as Win).__kilnInstallMock.server.settingsDiffer(true));
  await page.getByTestId("what-changed").click();
  await page.getByTestId("history-entry").first().getByRole("button", { name: "Undo" }).click();
  const back = page.getByTestId("server-back-window");
  const before = back.getByRole("radio", { name: "Use the settings from before" });
  await expect(before).toContainText("Stop the server first");
  await before.click();
  await expect(back.getByTestId("settings-stop")).toHaveText("This can only change while the server is stopped. Stop it, then try again.");
  await expect(page.getByTestId("undo-go")).toBeDisabled();
  await back.getByRole("radio", { name: "Keep today's settings" }).click();
  await expect(back.getByTestId("settings-stop")).toHaveCount(0);
  await page.getByTestId("undo-go").click();
  await expect(toastWith(page, "Going back at the next restart: Isle Guard 1.0.0")).toBeVisible();
  expect((await asked(page, "mod_updates_server_back")).map((a) => a.settings)).toEqual(["keep"]);
});

test("the connection breaks in the middle: the page says that a part may be there, and takes it back", async ({ page }) => {
  await mods(page);
  const guard = serverRow(page, "isle-guard");
  await trouble(page, "part");
  await guard.getByTestId("row-update").click();
  await expect(page.getByTestId("update-result")).toContainText("Maybe only part of this update is on the server.");
  await page.getByRole("dialog").getByRole("button", { name: "Done" }).click();
  await trouble(page, null);
  await expect(guard.getByTestId("row-pending")).toContainText("Maybe only part of this is on the server.");
  await expect(page.getByTestId("server-pending")).not.toContainText("Ready.");
  await expect.poll(() => spilling(page)).toEqual([]);
  // (a double click is one)
  await guard.getByTestId("row-pending").getByRole("button", { name: "Take it back" }).dblclick();
  await expect(page.getByTestId("server-pending")).toHaveCount(0);
  expect((await asked(page, "mod_updates_server_back")).length).toBe(1);
});

test("after the start: what did not load at all, and what the server says nothing about", async ({ page }) => {
  await mods(page);
  const guard = serverRow(page, "isle-guard");
  const report = page.getByTestId("server-report");
  await guard.getByTestId("row-update").click();
  await expect(guard.getByTestId("row-pending")).toBeVisible();
  await restart(page, "lab", [], ["isle-guard"]);
  await expect(report).toContainText("Now on the server: Isle Guard 1.1.0. The server doesn't say whether it loaded.");
  await expect(report).not.toContainText("Loaded at the last start");
  await report.getByRole("button", { name: "OK" }).click();
  await serverRow(page, "ember-lamps").getByTestId("row-update").click();
  await expect(serverRow(page, "ember-lamps").getByTestId("row-pending")).toBeVisible();
  await restart(page, "lab", ["ember-lamps"]);
  await expect(report).toContainText("The update did not load: Ember Lamps");
  await expect(report).not.toContainText("Only part");
});

test("an update that brought a mod: What changed lists it, and going back says that it goes again", async ({ page }) => {
  await mods(page);
  await page.evaluate(() => (window as unknown as Win).__kilnInstallMock.server.added(true));
  const guard = serverRow(page, "isle-guard");
  await guard.getByTestId("row-update").click();
  await expect(guard.getByTestId("row-pending")).toBeVisible();
  await restart(page, "lab");
  // asked for from one mod: the window says what else goes
  await page.getByRole("table", { name: "Server mods" }).getByText("isle-guard", { exact: true }).first().click();
  await page.getByRole("complementary", { name: "Selected mod" }).getByTestId("details-goback").click();
  const back = page.getByTestId("server-back-window");
  await expect(back).toContainText("Isle Guard goes back to 1.0.0.");
  await expect(back).toContainText("Removed again, because the update added it: Lamp Oil");
  await expect(back.getByRole("radio")).toHaveCount(0);
  await page.getByTestId("undo-go").click();
  await expect(toastWith(page, "Going back at the next restart: Isle Guard 1.0.0, Lamp Oil")).toBeVisible();
  await page.getByTestId("what-changed").click();
  const entry = page.getByTestId("history-entry").first();
  await expect(entry).toContainText("Isle Guard 1.1.0 → 1.0.0");
  await expect(entry).toContainText("Removed again, because the update added it: Lamp Oil");
  await page.keyboard.press("Escape");
  // (having looked at it while it waited does not use up what the start has to tell)
  await restart(page, "lab");
  await expect(page.getByTestId("server-report")).toContainText("Loaded at the last start: Isle Guard 1.0.0");
});

test("several servers update by themselves: one message for all of them", async ({ page }) => {
  await page.addInitScript(() => {
    const w = window as unknown as Win;
    w.__kilnInstallSeed = { servers: ["ember-isles", "hollow-lab"], choices: { "kiln/isle-guard": "automatic" } };
    w.__kilnDailyMs = 8000;
  });
  await open(page, "/servers", "?servers=3");
  await seed(page);
  await expect(toastWith(page, "Mods updated by themselves on 2 servers.")).toBeVisible({ timeout: 30_000 });
  await expect(page.locator(".k-toast").filter({ hasText: "updated by itself" })).toHaveCount(0);
});

test("200 mods in the smallest window: no row spills, and the keyboard and the right-click menu reach an update", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 640 });
  await open(page, "/servers");
  await seed(page);
  await mocks(page, ({ m }) => m.serverMods.put(Array.from({ length: 196 }, (_, i) => {
    const id = `crowd-${String(i).padStart(3, "0")}`;
    return { id, name: `Crowd ${i}`, version: "1.0.0", folder: id, enabled: true, source: null, clients: "none", state: null, kind: "kiln" };
  })));
  await go(page, "/servers/lab/mods");
  const guard = serverRow(page, "isle-guard");
  await expect(page.getByTestId("update-all")).toHaveText("Update all (2)");
  // the far end of the list and back: every row keeps to its place
  const body = page.getByTestId("server-pane").locator(".k-table-scroll");
  for (const top of [2000, 100_000, 0]) {
    await body.evaluate((el, y) => { el.scrollTop = y; }, top);
    await expect.poll(() => spilling(page)).toEqual([]);
  }
  await expect.poll(async () => {
    if (await guard.count()) return true;
    await body.evaluate((el) => { el.scrollTop += 300; });
    return false;
  }, { timeout: 20_000 }).toBe(true);
  await guard.scrollIntoViewIfNeeded();
  await guard.click({ button: "right" });
  await expect(page.getByRole("menuitem", { name: "What's new" })).toBeVisible();
  await page.keyboard.press("Escape");
  await guard.getByTestId("row-update").focus();
  await page.keyboard.press("Enter");
  await expect(guard.getByTestId("row-pending")).toBeVisible();
  await expect.poll(() => spilling(page)).toEqual([]);
  mkdirSync(LOOK_DIR, { recursive: true });
  await quiet(page);
  await page.screenshot({ path: join(LOOK_DIR, "small-en-200.png") });
});

test("a server over SSH keeps the button and has no automatic switch", async ({ page }) => {
  await mods(page, "frostwood", "?servers=3");
  await expect(page.getByTestId("server-updates").getByTestId("update-all")).toBeVisible();
  await expect(page.getByTestId("server-auto")).toHaveCount(0);
  const guard = serverRow(page, "isle-guard");
  await guard.getByTestId("row-update").click();
  await expect(guard.getByTestId("row-pending")).toBeVisible();

  // going back keeps today's settings there: Kiln says where the ones from before are
  await restart(page, "frostwood");
  await page.evaluate(() => (window as unknown as Win).__kilnInstallMock.server.settingsDiffer(true));
  await page.getByTestId("what-changed").click();
  await page.getByTestId("history-entry").first().getByRole("button", { name: "Undo" }).click();
  const back = page.getByTestId("server-back-window");
  await expect(back).toContainText("Kiln can't put the ones from before on a server on another computer.");
  await expect(back.getByTestId("settings-kept")).toContainText("frostwood.settings");
  await expect(back.getByRole("radio")).toHaveCount(0);
  await page.getByTestId("undo-go").click();
  await expect(toastWith(page, "Going back at the next restart: Isle Guard 1.0.0")).toBeVisible();
});

test("a rented server: Update downloads, the server's own page plans the write, and What changed lists it", async ({ page }) => {
  await open(page, "/servers");
  const id = await linkRented(page);
  await page.evaluate(() => {
    const w = window as unknown as { __kilnMock: Mocks["m"]; __kilnUpdatesMock: Mocks["u"] };
    const sid = decodeURIComponent(location.hash.replace(/^#\/servers\//, "").split(/[/?]/)[0]);
    const old = w.__kilnMock.addLibraryMod("kiln", { id: "isle-guard", name: "Isle Guard", version: "1.0.0", side: "server", clients: "none" });
    w.__kilnMock.addLibraryMod("kiln", { id: "isle-guard", name: "Isle Guard", version: "1.1.0", side: "server", clients: "none" });
    w.__kilnUpdatesMock.source("kiln", "isle-guard", "example-org/isle-guard", "1.1.0");
    w.__kilnMock.rentedMod(sid, { id: "isle-guard", version: "1.0.0", folder: "isle-guard", enabled: true, clients: null, state: null, kind: "kiln", source: old });
  });
  await reopen(page, `/servers/${encodeURIComponent(id)}`);
  const guard = page.locator("li[data-folder=isle-guard]");
  await expect(guard.getByTestId("row-update")).toHaveText("Update 1.1.0", { timeout: 8000 });
  await expect(page.getByTestId("server-auto")).toHaveCount(0);
  mkdirSync(LOOK_DIR, { recursive: true });
  await page.screenshot({ path: join(LOOK_DIR, "dusk-en-09-rented.png"), fullPage: true });
  await guard.getByTestId("row-update").click();
  await expect(page.getByTestId("rented-plan")).toContainText("isle-guard");
  await page.getByTestId("rented-write").click();
  await page.getByTestId("what-changed").click();
  await expect(page.getByTestId("history-entry").first()).toContainText("Isle Guard");
  expect((await asked(page, "mod_updates_server_written")).length).toBe(1);
});

// ---- pictures

/** The language, as Settings sets it (tests/updates-install.spec.ts). */
async function language(page: Page, tag: string) {
  await page.evaluate(async (t) => {
    const api = (await import("/src/api/commands.ts" as string)) as unknown as { appSettingsGet: () => Promise<Record<string, unknown>>; appSettingsSet: (s: unknown) => Promise<unknown> };
    await api.appSettingsSet({ ...(await api.appSettingsGet()), language: t });
    const i18n = (await import("/src/i18n/index.ts" as string)) as unknown as { ensureLanguage: (p: string) => Promise<void>; setLanguage: (p: string) => void };
    await i18n.ensureLanguage(t);
    i18n.setLanguage(t);
    localStorage.setItem("kiln.language", t);
  }, tag);
  await expect.poll(() => page.evaluate(() => document.documentElement.lang)).toBe(tag);
}

for (const look of ["classic", "new"] as const) {
  for (const lang of ["en", "de", "fr", "ru"]) {
    test(`pictures: ${look} look, ${lang}`, async ({ page }) => {
      test.setTimeout(150_000);
      const picture = async (n: string) => {
        mkdirSync(LOOK_DIR, { recursive: true });
        await page.waitForTimeout(450); // windows scale in
        await page.screenshot({ path: join(LOOK_DIR, `${look === "new" ? "dusk" : "classic"}-${lang}-${n}.png`) });
      };
      await open(page, "/servers", `?look=${look}`);
      await language(page, lang);
      await seed(page);
      await oneGroup(page);
      await playersNeed(page, "ember-lamps", "Ember Lamps", "1.2.0");
      await go(page, "/servers/lab/mods");
      // (the table's name is translated: its rows by the mod's id)
      const row = page.getByRole("row").filter({ hasText: "isle-guard" }).first();
      await expect(row.getByTestId("row-update")).toBeVisible({ timeout: 15_000 });
      await expect.poll(() => spilling(page)).toEqual([]);
      await picture("01-list");
      await page.getByTestId("update-all").click();
      await expect(page.getByTestId("update-group").first()).toBeVisible();
      await picture("02-update-all");
      await page.getByTestId("update-go").click();
      await expect(page.getByTestId("result-updated")).toBeVisible();
      await quiet(page);
      await picture("03-ready");
      await page.keyboard.press("Escape");
      await expect(page.getByTestId("server-pending").first()).toBeVisible();
      await quiet(page);
      await expect.poll(() => spilling(page)).toEqual([]);
      await picture("04-waiting");
      await restart(page, "lab", ["ember-lamps"]);
      await expect(page.getByTestId("server-report")).toBeVisible();
      await expect.poll(() => spilling(page)).toEqual([]);
      await picture("05-half");
      await page.getByTestId("what-changed").click();
      await expect(page.getByTestId("history-entry").first()).toBeVisible();
      await picture("06-what-changed");
      await page.keyboard.press("Escape");
      await page.evaluate(() => (window as unknown as Win).__kilnInstallMock.server.settingsDiffer(true));
      await page.getByTestId("server-take-all").click();
      await expect(page.getByTestId("server-back-window")).toBeVisible();
      await picture("07-settings");
      await page.keyboard.press("Escape");
      await trouble(page, "silent");
      await reopen(page, "/servers/lab/mods");
      await expect(page.getByTestId("server-problem")).toBeVisible();
      await picture("08-no-answer");
    });
  }
}

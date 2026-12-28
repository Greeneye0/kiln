// Smoke tests in browser-mock mode: every route renders without console errors, the key flows work (import, switch a
// mod on, the load order of every kind; the mouth follows the game state; typed confirmation in the arch; the grouped
// server list),
// every main page fits 1024×640, and screenshots of the main pages at 1024×640 and 1920×1080 go to
// .out/launcher/shots/ (SHOTS=0 skips them).
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

const SHOTS = join(import.meta.dirname, "..", "..", ".out", "launcher", "shots");

/** The launcher's own routes: must render without console errors. */
const CLIENT_ROUTES = [
  "/", "/profiles", "/mods/order", "/mods/native", "/mods/engines", "/mods/configs", "/runtime", "/logs", "/conflicts", "/saves", "/editor", "/settings", "/about", "/servers",
  // the places before dev.24: they redirect to the new ones
  "/profiles/ember-run/mods", "/profiles/ember-run/native", "/profiles/ember-run/emf", "/profiles/ember-run/configs",
  "/profiles/ember-run/saves", "/library",
];
/** Server and admin routes: rendered inside the shell, checked softly. */
const SERVER_ROUTES = [
  "/servers/lab/overview", "/servers/lab/settings", "/servers/lab/mods", "/servers/lab/configs", "/servers/lab/backups",
  "/servers/lab/logs", "/servers/lab/ticks", "/servers/lab/modpack",
  ...["players", "map", "zones", "items", "spawn", "world", "combat", "permissions", "content", "configs", "mods", "console", "saves", "crashes"]
    .map((p) => `/servers/lab/admin/${p}`),
];

/** Console errors and page errors while `fn` runs (missing optional editor assets are not errors). */
async function collectErrors(page: Page, fn: () => Promise<void>): Promise<string[]> {
  const errors: string[] = [];
  const onConsole = (m: { type(): string; text(): string; location(): { url: string } }) => {
    if (m.type() !== "error") return;
    const url = m.location().url ?? "";
    if (url.includes("/assets-local/") || /Failed to load resource.*assets-local/.test(m.text())) return;
    errors.push(m.text());
  };
  const onError = (e: Error) => errors.push(String(e));
  page.on("console", onConsole);
  page.on("pageerror", onError);
  try { await fn(); } finally { page.off("console", onConsole); page.off("pageerror", onError); }
  return errors;
}

async function open(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  // a goto that only changes the hash can leave the page where it was
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}

async function routeErrors(page: Page, routes: string[]): Promise<Record<string, string[]>> {
  const out: Record<string, string[]> = {};
  await open(page, "/");
  for (const r of routes) {
    const errs = await collectErrors(page, async () => {
      await page.evaluate((h) => { location.hash = h; }, `#${r}`);
      await expect(page.locator(".k-app")).not.toBeEmpty();
      await page.waitForTimeout(300);
    });
    if (await page.getByText("This page failed").count()) errs.push("error boundary: This page failed");
    if (errs.length) out[r] = errs;
  }
  return out;
}

test("every client route renders without console errors", async ({ page }) => {
  expect(await routeErrors(page, CLIENT_ROUTES)).toEqual({});
});

test("server and admin routes render inside the shell", async ({ page }) => {
  const errs = await routeErrors(page, SERVER_ROUTES);
  // the shell survives every one of them (a broken page stays inside the route error boundary)
  await expect(page.locator(".k-head")).toBeVisible();
  for (const r of SERVER_ROUTES) expect.soft(errs[r] ?? [], r).toEqual([]);
});

test("import → switch on → the load order of every kind", async ({ page }) => {
  const errors = await collectErrors(page, async () => {
    // the power user's way: Settings "Switch new mods on" off, a drop joins the list switched off (the default, a drop
    // that is on at once: tests/firstrun.spec.ts)
    await open(page, "/settings/mods");
    await page.getByText("Switch new mods on", { exact: true }).click();
    await expect(page.getByRole("switch", { name: /^Switch new mods on/ })).not.toBeChecked();
    await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play" }).click();
    const hero = page.locator(".k-hero");
    // drop a mod zip on the window (mock mode: the file name stands in for the path)
    const dt = await page.evaluateHandle(() => { const d = new DataTransfer(); d.items.add(new File(["x"], "night-owl-1.2.0.zip")); return d; });
    await hero.dispatchEvent("drop", { dataTransfer: dt });
    await expect(page.locator(".k-toast", { hasText: "Added Night Owl, switched off" })).toBeVisible();
    await expect(hero.getByRole("switch", { name: "Night Owl" })).toHaveAttribute("aria-checked", "false");
    // a pack zip with the mod in a folder inside imports too
    const dt2 = await page.evaluateHandle(() => { const d = new DataTransfer(); d.items.add(new File(["x"], "dawn-lamp-2.0.0-pack.zip")); return d; });
    await hero.dispatchEvent("drop", { dataTransfer: dt2 });
    await expect(hero.getByRole("switch", { name: "Dawn Lamp" })).toHaveAttribute("aria-checked", "false");

    // on: it joins the load order at the main menu; off: it leaves it; on again: back
    await hero.getByRole("switch", { name: "Night Owl" }).click();
    await hero.getByRole("link", { name: "Load order" }).click();
    const menu = page.getByRole("list", { name: "At the main menu" });
    await expect(menu).toContainText("Night Owl");
    const sw = page.getByRole("switch", { name: "Night Owl" });
    await expect(sw).toHaveAttribute("aria-checked", "true");
    await sw.click();
    await expect(menu).not.toContainText("Night Owl");
    await expect(page.getByRole("region", { name: "Off" })).toContainText("Night Owl");
    await page.getByRole("switch", { name: "Night Owl" }).click();
    await expect(menu).toContainText("Night Owl");
    // rejections carry the resolver's reasons
    await expect(page.getByRole("region", { name: "On, but not loading" }).getByText("missing dependency ui-lib ^1.0")).toBeVisible();
    // server side: client-only mods stay out with a reason
    await page.getByRole("radio", { name: "Server" }).click();
    await expect(page.getByText("side 'client': not loaded on a server").first()).toBeVisible();
  });
  expect(errors).toEqual([]);
});

/** A `pub const NAME: &str = "...";` of kiln-manage's profile.rs: the backend's own words, not the mock's copy. */
function rustConst(name: string): string {
  const rust = readFileSync(new URL("../../crates/kiln-manage/src/profile.rs", import.meta.url), "utf8");
  const m = rust.match(new RegExp(`pub const ${name}: &str = "((?:[^"\\\\]|\\\\.)*)";`));
  if (!m) throw new Error(`no ${name} in profile.rs`);
  return m[1].replace(/\\"/g, '"');
}

test("the mock's world sentences are the backend's", () => {
  const mock = readFileSync(new URL("../src/api/mock.ts", import.meta.url), "utf8");
  for (const name of ["WITH_WORLD", "HOSTED_OFF", "WORLD_FAILS"]) expect(mock).toContain(JSON.stringify(rustConst(name)));
});

// Player report (Nexus, 2026-11-11): Loot Leveler and Enemy Leveler (side "server") read "not loaded on a client" here,
// so the player took them for server-only. On a client they start with the player's own world (Kiln.Host StartHosting).
test("a server mod on a client profile starts with the player's own world", async ({ page }) => {
  const errors = await collectErrors(page, async () => {
    await open(page, "/");
    const hero = page.locator(".k-hero");
    const row = hero.getByRole("list", { name: "Mods" }).locator("li").filter({ has: page.getByText("Big Stacks", { exact: true }) });
    await row.getByRole("switch", { name: "Big Stacks" }).click();
    await expect(row.getByText("Starts with your world", { exact: true })).toBeVisible();
    await expect(row.getByText("Starts with your world", { exact: true })).toHaveAttribute("title", rustConst("WITH_WORLD"));
    await expect(page.getByText(/not loaded on a client/)).toHaveCount(0);
    await expect(hero.locator(".k-hero-say")).toHaveText("13 mods on, 14 off. Big Stacks starts with your world. More Hotbars and Night Sky will not run in this game.");
    // the load order puts it with the player's world on a client, and loads it like any other mod on a server
    await hero.getByRole("link", { name: "Load order" }).click();
    await expect(page.getByRole("list", { name: "With your world" })).toContainText("Big Stacks");
    await page.getByRole("radio", { name: "Server" }).click();
    await expect(page.getByRole("list", { name: "When the server world starts" })).toContainText("Big Stacks");
    // kiln.json "mods": {"hosted": false} keeps it off in this game, and both views say so
    await page.evaluate(() => (window as unknown as { __kilnMock: { setKilnJson: (path: string, value: unknown) => void } }).__kilnMock.setKilnJson("mods.hosted", false));
    await open(page, "/");
    await expect(row.getByText("Off in this game", { exact: true })).toHaveAttribute("title", rustConst("HOSTED_OFF"));
    await expect(hero.locator(".k-hero-say")).toHaveText("13 mods on, 14 off. Big Stacks stays off in this game. More Hotbars and Night Sky will not run in this game.");
    await open(page, "/mods/order");
    await page.getByRole("radio", { name: "Client" }).click();
    const out = page.getByRole("region", { name: "On, but not loading" });
    await expect(out).toContainText("Big Stacks");
    await expect(out.getByText(rustConst("HOSTED_OFF"))).toBeVisible();
  });
  expect(errors).toEqual([]);
});

test("the mouth is the Play button and follows the game state", async ({ page }) => {
  await open(page, "/");
  const play = page.locator(".k-door");
  await expect(play).toHaveAccessibleName(/^Play /);
  await expect(play).toBeEnabled();
  await play.click();
  await expect(page.locator(".k-hero").getByText("Waiting for Kiln to boot.")).toBeVisible();
  await expect(page.locator(".k-head-state")).toHaveText(/Starting|Running/);
  await expect(play).toBeDisabled();
  await expect(page.locator(".k-head-state")).toHaveText(/^Running/, { timeout: 8000 });
  await page.evaluate(() => (window as unknown as { __kilnMock: { stopGame: () => void } }).__kilnMock.stopGame());
  await expect(page.locator(".k-head-state")).toHaveText("Stopped");
  await expect(play).toBeEnabled();
  // just once: vanilla warns in the arch first
  await page.getByRole("button", { name: "Vanilla", exact: true }).click();
  const arch = page.getByRole("dialog", { name: "Play vanilla once" });
  await expect(arch.getByText("A character carrying items from a Kiln mod can crash")).toBeVisible();
  await expect(page.locator(".k-arch")).toBeVisible();
  await arch.getByRole("button", { name: "Cancel" }).click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  // no "Another profile" in Just once: profiles are in Settings
  await expect(page.getByRole("button", { name: "Another profile", exact: true })).toHaveCount(0);
  // on a sheet page the mouth is the pilot light: still the Play button, still labelled
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Saves" }).click();
  await expect(play).toHaveClass(/pilot/);
  await expect(play).toHaveAccessibleName(/^Play /);
});

test("while kiln-eml prepares the game data the launch status says how far it is", async ({ page }) => {
  type M = { __kilnMock: { stopGame: () => void; setPreStart: (p: unknown) => void } };
  await open(page, "/");
  await page.evaluate(() => (window as unknown as M).__kilnMock.setPreStart({
    stage: "checking", label: "Checking the game data", doneBytes: 13194139533, totalBytes: 52183056384, filesDone: 12, filesTotal: 55,
    file: "enshrouded_012.dat", quietMs: 0,
    message: "Preparing the game data for EML mods: 12.3 GiB of 48.6 GiB. Only the first start after a game update takes this long.",
  }));
  await page.locator(".k-door").click();
  const hero = page.locator(".k-hero");
  await expect(hero.getByText("Preparing the game data for EML mods: 12.3 GiB of 48.6 GiB.")).toBeVisible();
  await expect(hero.getByText("Only the first start after a game update takes this long.")).toBeVisible();
  await expect(hero.getByText("Waiting for Kiln to boot.")).toHaveCount(0);
  // Kiln boots (boot.json is written): the launch status moves on
  await expect(page.locator(".k-head-state")).toHaveText(/^Running/, { timeout: 8000 });
  await expect(hero.getByText("Preparing the game data for EML mods")).toHaveCount(0);
  await page.evaluate(() => (window as unknown as M).__kilnMock.setPreStart(null));
  await page.evaluate(() => (window as unknown as M).__kilnMock.stopGame());
  await expect(page.locator(".k-head-state")).toHaveText("Stopped");
});

test("while a kiln-mode start prepares its ShroudForge mods the launch status names the step", async ({ page }) => {
  type M = { __kilnMock: { stopGame: () => void; setPreStart: (p: unknown) => void } };
  await open(page, "/");
  await page.evaluate(() => (window as unknown as M).__kilnMock.setPreStart({
    stage: "startup", label: "Preparing ShroudForge mods for Kiln's interpreter", doneBytes: 470810624, totalBytes: 0, filesDone: 0,
    filesTotal: 0, quietMs: 0, step: "verify", stepNumber: 3, steps: 5,
    message: "Preparing ShroudForge mods for Kiln's interpreter: checking the prepared game data (3 of 5).",
  }));
  await page.locator(".k-door").click();
  const hero = page.locator(".k-hero");
  await expect(hero.getByText("Preparing ShroudForge mods for Kiln's interpreter: checking the prepared game data (3 of 5).")).toBeVisible();
  await expect(hero.getByText("Waiting for Kiln to boot.")).toHaveCount(0);
  await page.evaluate(() => (window as unknown as M).__kilnMock.setPreStart(null));
  await page.evaluate(() => (window as unknown as M).__kilnMock.stopGame());
  await expect(page.locator(".k-head-state")).toHaveText("Stopped");
});

test("Without mods when Steam does not load Kiln: No Kiln and the Steam setting, never Starting forever", async ({ page }) => {
  type M = { __kilnMock: { stopGame: () => void; setNoProxy: (on: boolean) => void } };
  await open(page, "/");
  await page.evaluate(() => (window as unknown as M).__kilnMock.setNoProxy(true));
  const state = page.locator(".k-head-state");
  // before any start: the one Steam setting is offered already
  await expect(page.getByText("One Steam setting")).toBeVisible();
  await page.getByRole("button", { name: "Without mods", exact: true }).click();
  // the process runs past the grace with play-once.ini still there: the proxy never ran
  await expect(state).toHaveText(/^No Kiln/, { timeout: 8000 });
  await expect(page.getByText("Kiln is not loading")).toBeVisible();
  await expect(page.getByText("The game started without Kiln", { exact: false })).toBeVisible();
  await expect(page.locator(".k-hero").getByText("Waiting for Kiln to boot.")).toHaveCount(0);
  await expect(page.locator(".k-hero").getByText("Running without Kiln: Steam did not load it this start.")).toBeVisible();
  await page.evaluate(() => (window as unknown as M).__kilnMock.stopGame());
  await page.evaluate(() => (window as unknown as M).__kilnMock.setNoProxy(false));
  await expect(state).toHaveText("Stopped");
});

test("the running clock counts from the game's own start, also when Steam started it", async ({ page }) => {
  type M = { __kilnMock: { stopGame: () => void; startOutside: (secondsAgo: number) => void } };
  await open(page, "/");
  const state = page.locator(".k-head-state");
  await page.locator(".k-door").click();
  await expect(state).toHaveText(/^Running/, { timeout: 8000 });
  await page.evaluate(() => (window as unknown as M).__kilnMock.stopGame());
  await expect(state).toHaveText("Stopped");
  // started from Steam three minutes ago: the clock counts from then, not from this launcher's last launch
  await page.evaluate(() => (window as unknown as M).__kilnMock.startOutside(180));
  await expect(state).toHaveText(/^Running 03:0\d$/, { timeout: 8000 });
  await page.evaluate(() => (window as unknown as M).__kilnMock.stopGame());
  await expect(state).toHaveText("Stopped");
});

test("an install that replaced files changed by hand says they are kept in backups", async ({ page }) => {
  type M = { __kilnMock: { setModified: (files: string[]) => void } };
  await open(page, "/runtime");
  await page.evaluate(() => (window as unknown as M).__kilnMock.setModified(["kiln/kiln-core.dll"]));
  await page.getByRole("row").filter({ hasText: "0.1.9+20261101.a41c2d0" }).getByRole("button", { name: "Roll back" }).click();
  await page.getByRole("dialog", { name: "Install Kiln 0.1.9" }).getByRole("button", { name: "Install" }).click();
  const done = page.locator(".k-toast").filter({ hasText: "Kiln 0.1.9+20261101.a41c2d0 installed" });
  await expect(done).toBeVisible({ timeout: 8000 });
  await expect(done.locator(".k-toast-detail")).toHaveText("1 changed file kept in backups");
});

test("Runtime shows installed versus missing parts; Reinstall adds a missing default part and keeps a turned-off one off", async ({ page }) => {
  // the mock receipt has core and emf; the installed bundle also has eml as a default (an update that kept an old list)
  await open(page, "/runtime");
  const parts = page.getByRole("list", { name: "Parts", exact: true });
  await expect(parts.getByRole("listitem", { name: "core: Installed" })).toBeVisible();
  await expect(parts.getByRole("listitem", { name: "eml: Missing" })).toBeVisible();
  await expect(parts.getByRole("listitem", { name: /^admin/ })).toHaveCount(0); // a server part, not offered to a client
  const banner = page.locator(".k-banner").filter({ hasText: "Parts missing" });
  await expect(banner).toContainText("eml");
  const row = page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" });
  await expect(row.getByRole("button", { name: "Reinstall" })).toBeEnabled();
  await banner.getByRole("button", { name: "Reinstall" }).click();
  const dialog = page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" });
  // no choice: the player's parts stay, the missing default is added
  await expect(dialog.getByRole("switch", { name: /^Keep my parts/ })).toBeChecked();
  const plan = dialog.getByRole("list", { name: "Parts this install puts in" });
  await expect(plan.getByRole("listitem").filter({ hasText: "eml" })).toContainText("Adds");
  await expect(plan.getByRole("listitem").filter({ hasText: "emf" })).toContainText("Keeps");
  await dialog.getByRole("button", { name: "Install" }).click();
  await expect(parts.getByRole("listitem", { name: "eml: Installed" })).toBeVisible({ timeout: 8000 });
  await expect(banner).toHaveCount(0);
  await expect(row.getByRole("button", { name: "Installed" })).toBeDisabled();
  // the player turns emf off (an explicit choice); a later rollback and update keep it off
  await page.getByRole("row").filter({ hasText: "0.1.9+20261101.a41c2d0" }).getByRole("button", { name: "Roll back" }).click();
  const back = page.getByRole("dialog", { name: "Install Kiln 0.1.9" });
  await back.getByText("Keep my parts", { exact: true }).click();
  await expect(back.getByRole("switch", { name: /^Keep my parts/ })).not.toBeChecked();
  await back.getByText("emf", { exact: true }).click();
  await back.getByRole("button", { name: "Install" }).click();
  await expect(parts.getByRole("listitem", { name: "emf: Turned off" })).toBeVisible({ timeout: 8000 });
  await expect(parts.getByRole("listitem", { name: /^eml/ })).toHaveCount(0);
  await page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" }).getByRole("button", { name: "Update" }).click();
  const up = page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" });
  await expect(up.getByRole("switch", { name: /^Keep my parts/ })).toBeChecked();
  await up.getByRole("button", { name: "Install" }).click();
  await expect(parts.getByRole("listitem", { name: "emf: Turned off" })).toBeVisible({ timeout: 8000 });
  await expect(parts.getByRole("listitem", { name: "eml: Installed" })).toBeVisible();
  await expect(page.locator(".k-banner").filter({ hasText: "Parts missing" })).toHaveCount(0);
  await page.getByRole("row").filter({ hasText: "0.1.9+20261101.a41c2d0" }).getByRole("button", { name: "Roll back" }).click();
  await back.getByRole("button", { name: "Install" }).click();
  await expect(parts.getByRole("listitem", { name: "core: Installed" })).toBeVisible({ timeout: 8000 });
  await page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" }).getByRole("button", { name: "Update" }).click();
  await expect(up.getByRole("list", { name: "Parts this install puts in" }).getByRole("listitem").filter({ hasText: "emf" })).toContainText("Off, your choice");
  await up.getByRole("button", { name: "Install" }).click();
  await expect(parts.getByRole("listitem", { name: "emf: Turned off" })).toBeVisible({ timeout: 8000 });
  await expect(parts.getByRole("listitem", { name: "eml: Installed" })).toBeVisible();
});

test("part previews preserve opt-outs across optional bundles and required dependencies", async () => {
  const { deselectedFor, partRows, resolveParts, selectParts } = await import("../src/shell/parts");
  type Bundle = import("../src/api/commands").RuntimeBundle;
  type Receipt = import("../src/api/commands").InstallReceipt;
  const bundle = {
    parts: [
      { name: "core", sides: ["client"], default: true },
      { name: "eml", sides: ["client"], default: false, requires: ["core"] },
      { name: "bridge", sides: ["client"], default: true, requires: ["eml"] },
      { name: "server", sides: ["server"], default: true },
    ],
  } as Bundle;
  const receipt = { side: "client", runtime: { components: ["core"], deselected: ["eml"] } } as Receipt;
  expect(selectParts(bundle, "client", ["bridge"])).toEqual(["bridge", "core", "eml"]);
  expect(deselectedFor(bundle, "client", ["core"], receipt)).toEqual(["bridge", "eml"]);
  expect(deselectedFor(bundle, "client", ["bridge"], receipt)).toEqual([]);
  expect(resolveParts(bundle, "client", receipt)).toEqual(["bridge", "core", "eml"]);
  expect(partRows(bundle, "client", receipt).find((p) => p.name === "eml")?.state).toBe("missing");
  const older = { ...bundle, parts: bundle.parts.filter((p) => p.name !== "bridge") };
  expect(resolveParts(older, "client", { ...receipt, runtime: { ...receipt.runtime, components: ["core", "eml", "bridge"] } })).toEqual(["core"]);
  expect(() => selectParts(bundle, "client", ["server"])).toThrow(/client side/);
});

test("custom parts select their requirements and keep them checked until their dependent is turned off", async ({ page }) => {
  const bundle: import("../src/api/commands").RuntimeBundle = {
    version: "0.2.1+20261107.1111111", kiln: "0.2.1", file: "runtime/test.zip", sha256: "a".repeat(64),
    created: "2026-11-07T12:00:00Z", sides: ["client", "server"], components: ["core", "emf", "eml", "bridge", "sigdb-server"],
    parts: [
      { name: "core", sides: ["client", "server"], default: true },
      { name: "emf", sides: ["client", "server"], default: true, requires: ["core"] },
      { name: "eml", sides: ["client", "server"], default: false, requires: ["core"] },
      { name: "bridge", sides: ["client", "server"], default: false, requires: ["eml"] },
      { name: "sigdb-server", sides: ["server"], default: true, requires: ["core"] },
    ],
  };
  await page.addInitScript((b) => {
    (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = { runtime_list: Array.from({ length: 12 }, () => ({ result: [b] })) };  // one per call: the shell lists runtimes too
  }, bundle);
  await open(page, "/runtime");
  await page.getByRole("row").filter({ hasText: bundle.version }).getByRole("button", { name: "Update" }).click();
  const dialog = page.getByRole("dialog", { name: "Install Kiln 0.2.1" });
  await dialog.getByText("Keep my parts", { exact: true }).click();
  const eml = dialog.getByRole("switch", { name: /^eml/ });
  await expect(eml).not.toBeChecked();
  await dialog.getByText("bridge", { exact: true }).click();
  await expect(eml).toBeChecked();
  await expect(eml).toBeDisabled();
  await expect(dialog.getByText("sigdb-server", { exact: true })).toHaveCount(0);
  await dialog.getByText("bridge", { exact: true }).click();
  await expect(eml).toBeEnabled();
  await dialog.getByText("eml", { exact: true }).click();
  await expect(eml).not.toBeChecked();
});

test("a server without Kiln offers Install Kiln on Overview; one with Kiln offers Update Kiln", async ({ page }) => {
  type M = { __kilnMock: { setServer: (o: { running?: boolean; installed?: string | null }) => void } };
  await open(page, "/servers/lab/overview");
  const more = page.getByRole("button", { name: "More server actions" });
  const banner = page.locator(".k-banner").filter({ hasText: "Kiln isn't installed" });
  // running with Kiln: no banner, the menu updates it
  await expect(page.locator(".k-sov")).toBeVisible();
  await expect(banner).toHaveCount(0);
  await more.click();
  await expect(page.getByRole("menuitem", { name: "Update Kiln…" })).toBeVisible();
  await page.keyboard.press("Escape");
  // stopped, nothing of Kiln in the folder: a title and a button, nothing more
  await page.evaluate(() => (window as unknown as M).__kilnMock.setServer({ running: false, installed: null }));
  await expect(banner).toBeVisible();
  await expect(banner.locator(".k-banner-text")).toHaveCount(0);
  await more.click();
  await expect(page.getByRole("menuitem", { name: "Install Kiln…" })).toBeVisible();
  await page.keyboard.press("Escape");
  await banner.getByRole("button", { name: "Install Kiln" }).click();
  await page.getByRole("dialog", { name: "Install Kiln" }).getByRole("button", { name: "Install" }).click();
  // the result shows in the server's activity panel (a toast only when the server's page is not open)
  const done = page.locator(".k-sact[data-state=done] .k-sact-result");
  await expect(done).toHaveText("Kiln 0.2.0-dev+20261104.0f1ffa6 installed", { timeout: 8000 });
  await expect(done.locator(".k-muted")).toHaveCount(0);
  await expect(banner).toHaveCount(0);
  await more.click();
  await expect(page.getByRole("menuitem", { name: "Update Kiln…" })).toBeVisible();
  await page.keyboard.press("Escape");
  // running without Kiln: installing stops it first and starts it again, said on the banner (servers revamp part 1)
  await page.evaluate(() => (window as unknown as M).__kilnMock.setServer({ running: true, installed: null }));
  await expect(banner.locator(".k-banner-text")).toHaveText("The server is running: installing stops it first and starts it again afterwards.");
  await expect(banner.getByRole("button", { name: "Install Kiln" })).toBeEnabled();
});

test("the loaded profile is chosen in Settings, Profiles", async ({ page }) => {
  await open(page, "/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles" });
  const row = sec.getByRole("listitem").filter({ hasText: "Vanilla plus" });
  await row.getByRole("button", { name: "Load" }).click();
  // the pill moves at once: the mock's activation answers after 1.5 s, like a real one with big mods
  await expect(row.getByText("Loaded", { exact: true })).toBeVisible({ timeout: 500 });
  await expect(page.locator(".k-toast", { hasText: "Vanilla plus is loaded" })).toBeVisible();
  // Play agrees without a reload: one small line names it (it is not the default)
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play" }).click();
  await expect(page.locator(".k-hero").getByRole("link", { name: "Profile: Vanilla plus" })).toBeVisible();
});

test("Last boot counts the mods that failed to load and later errors, and opens the logs", async ({ page }) => {
  // (kiln#344) the `?modsFailed` run: four mods did not start (launch_state.failed), kiln.log has the Kiln mod's own
  // "not loaded" line (that mod's, not one more error) and a service tick that threw twice (one kind of error line)
  await page.goto("/?modsFailed#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const last = page.getByRole("button", { name: /^Last boot: .*4 mods failed, 1 error since start\. Open the logs\.$/ });
  await expect(last).toHaveAttribute("title", /kiln creature brains' threw \(1x\).* \(logged 2 times\)/);
  await expect(last).toBeVisible();
  await last.click();
  // Logs, on Mod Health's issues (the ask leaves the address)
  await expect(page).toHaveURL(/#\/logs$/);
  await expect(page.getByTestId("mod-health-chip")).toHaveText("Mod Health · 5 issues at the last start");
});

test("Runtime orders builds of one version and day by when they were built, not by their git id", async ({ page }) => {
  await open(page, "/runtime");
  // a later build of the installed version and day, whose git id sorts before the installed one's as text
  const dt = await page.evaluateHandle(() => { const d = new DataTransfer(); d.items.add(new File(["x"], "kiln-runtime-0.2.0-dev+20261104.0000aaa.zip")); return d; });
  await page.locator(".k-drop").dispatchEvent("drop", { dataTransfer: dt });
  const table = page.getByRole("table", { name: "Runtime bundles" });
  const later = table.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0000aaa" });
  await expect(later.getByRole("button", { name: "Update" })).toBeVisible();
  await expect(table.getByRole("row").filter({ hasText: "0.1.9+20261101.a41c2d0" }).getByRole("button", { name: "Roll back" })).toBeVisible();
  // newest first
  await expect(table.getByRole("row").nth(1)).toContainText("0.2.0-dev+20261104.0000aaa");
});

test("a runtime change that fails says so on Runtime and on Play until dismissed", async ({ page }) => {
  await open(page, "/");
  // Play names the build, so two dev builds of the same version differ
  await expect(page.locator(".k-hero-facts")).toContainText("0.2.0-dev (20261104)");
  // Runtime has no tab by default (Settings > General > Tabs): its page by its address, the mock's state kept
  await page.evaluate(() => { location.hash = "#/runtime"; });
  await page.getByRole("row").filter({ hasText: "0.1.9+20261101.a41c2d0" }).getByRole("button", { name: "Roll back" }).click();
  const dialog = page.getByRole("dialog", { name: "Install Kiln 0.1.9" });
  // a client is offered only the parts a client can take
  await expect(dialog.getByText("core", { exact: true })).toBeVisible();
  for (const part of ["admin", "samples"]) await expect(dialog.getByText(part, { exact: true })).toHaveCount(0);
  await page.evaluate(() => (window as unknown as { __kilnMock: { failNextInstall: (m: string) => void } }).__kilnMock.failNextInstall("No space left on device"));
  await dialog.getByRole("button", { name: "Install" }).click();
  const failed = page.locator(".k-banner").filter({ hasText: "Rollback to 0.1.9+20261101.a41c2d0 failed" });
  await expect(failed).toContainText("No space left on device", { timeout: 8000 });
  await expect(failed).toContainText("The game keeps Kiln 0.2.0-dev+20261104.0f1ffa6");
  // it stays after leaving the page: Play says it too, next to the version
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play" }).click();
  const onPlay = page.locator(".k-hero-banner .k-banner").filter({ hasText: "Rollback to 0.1.9+20261101.a41c2d0 failed" });
  await expect(onPlay).toContainText("The game still has Kiln 0.2.0-dev+20261104.0f1ffa6.");
  await expect(page.getByRole("button", { name: "update failed" })).toBeVisible();
  await onPlay.getByRole("button", { name: "Dismiss" }).click();
  await expect(onPlay).toHaveCount(0);
  await expect(page.getByRole("button", { name: "update failed" })).toHaveCount(0);
});

test("the fire can be turned off: Play draws the plain button, as without WebGL", async ({ page }) => {
  await open(page, "/");
  const app = page.locator(".k-app");
  await page.waitForTimeout(600);
  const withGl = (await app.getAttribute("data-gl")) !== null; // the headless browser may have no WebGL at all
  await page.locator(".k-head-link", { hasText: "Settings" }).click();
  const fire = page.getByRole("switch", { name: /^Animated fire/ });
  await expect(fire).toBeChecked();
  await page.getByText("Animated fire", { exact: true }).click();
  await expect(fire).not.toBeChecked();
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play" }).click();
  await expect(app).not.toHaveAttribute("data-gl");
  await expect(page.locator(".k-stage-gl")).toBeHidden();
  const play = page.locator(".k-door");
  await expect(play).toBeVisible();
  await expect(play).toHaveAccessibleName(/^Play /);
  // on again: the fire comes back where there is WebGL
  await page.locator(".k-head-link", { hasText: "Settings" }).click();
  await page.getByText("Animated fire", { exact: true }).click();
  await expect(fire).toBeChecked();
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play" }).click();
  if (withGl) await expect(app).toHaveAttribute("data-gl", "1");
});

// 0.2.0-dev.33.4 (with the Deck fire's, b334-deck-flicker): a lost WebGL context used to leave the CSS mouth until the
// launcher restarted; the fire is built again when the driver gives the context back, and draws again
test("the fire is built again when a lost WebGL context comes back", async ({ page }) => {
  await page.addInitScript(() => {
    const w = window as unknown as { __draws: number };
    w.__draws = 0;
    const draw = WebGLRenderingContext.prototype.drawArrays;
    WebGLRenderingContext.prototype.drawArrays = function (this: WebGLRenderingContext, ...a: Parameters<typeof draw>) { w.__draws++; return draw.apply(this, a); };
  });
  await open(page, "/");
  const app = page.locator(".k-app");
  await page.waitForTimeout(600);
  test.skip((await app.getAttribute("data-gl")) === null, "no WebGL in this browser");
  const lose = await page.evaluate(() => {
    const ext = document.querySelector<HTMLCanvasElement>(".k-stage-gl")?.getContext("webgl")?.getExtension("WEBGL_lose_context") ?? null;
    (window as unknown as { __lose: unknown }).__lose = ext;
    return !!ext;
  });
  test.skip(!lose, "no WEBGL_lose_context in this browser");
  type Lose = { loseContext(): void; restoreContext(): void };
  await page.evaluate(() => (window as unknown as { __lose: Lose }).__lose.loseContext());
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await page.evaluate(() => (window as unknown as { __lose: Lose }).__lose.restoreContext());
  await expect(app).toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toBeVisible();
  const draws = () => page.evaluate(() => (window as unknown as { __draws: number }).__draws);
  const n = await draws();
  await expect.poll(draws).toBeGreaterThan(n + 3);
});

test("a refusal shows on Play, with or without a modpack, until dismissed", async ({ page }) => {
  await open(page, "/");
  const refused = page.locator(".k-hero-banner .k-banner").filter({ has: page.locator(".k-banner-title", { hasText: /^Refused$/ }) });
  // the contract example: refused by a server that advertises a modpack
  await expect(refused).toHaveCount(1);
  await expect(refused.getByRole("button", { name: "Get modpack" })).toBeVisible();
  // the game wrote a refusal from a server without a modpack (a lab refusing by the default policy)
  await page.evaluate(() => (window as unknown as { __kilnMock: { setLastServer: (l: unknown) => void } }).__kilnMock.setLastServer({
    format: 1, written: "2026-11-06T05:33:51Z", outcome: "rejected",
    reason: "This server requires mods you do not have: npcsample 0.1.0 (missing), quests-sample 2.0.0 (missing)",
    server: { id: "srv-d09b032bfe63", name: "Kiln lab mylab", address: null, kiln: "0.2.0-dev" }, modpack: null,
    required: [{ id: "net-test", version: "0.1.0", hash: `kdh1:${"3".repeat(64)}`, kind: "kiln" },
      { id: "npcsample", version: "0.1.0", hash: `kdh1:${"b".repeat(64)}`, kind: "kiln" },
      { id: "quests-sample", version: "2.0.0", hash: `kdh1:${"a".repeat(64)}`, kind: "kiln" }],
    truncated: false, missing: ["npcsample", "quests-sample"], history: [],
  }));
  await expect(refused.getByText("Kiln lab mylab: This server requires mods you do not have: npcsample 0.1.0 (missing), quests-sample 2.0.0 (missing)")).toBeVisible();
  await expect(refused.getByRole("button", { name: "Get modpack" })).toHaveCount(0);
  await refused.getByRole("button", { name: "Dismiss" }).click();
  await expect(refused).toHaveCount(0);
  // the next refusal from that server shows again
  await page.evaluate(() => {
    const m = (window as unknown as { __kilnMock: { setLastServer: (l: unknown) => void } }).__kilnMock;
    m.setLastServer({ format: 1, written: "2026-11-06T06:10:00Z", outcome: "rejected", reason: null,
      server: { id: "srv-d09b032bfe63", name: "Kiln lab mylab", address: null, kiln: "0.2.0-dev" }, modpack: null, required: [],
      truncated: false, missing: ["npcsample"], history: [] });
  });
  await expect(refused.getByText("Kiln lab mylab: missing npcsample.")).toBeVisible();
});

test("a refusal for a mod that was off after errors says to restart the game, not to get the mod", async ({ page }) => {
  await open(page, "/");
  const refused = page.locator(".k-hero-banner .k-banner").filter({ has: page.locator(".k-banner-title", { hasText: /^Refused$/ }) });
  const answer = (written: string, more: object) => page.evaluate((l) =>
    (window as unknown as { __kilnMock: { setLastServer: (l: unknown) => void } }).__kilnMock.setLastServer(l), {
    format: 1, written, outcome: "rejected",
    reason: "This server requires mods you do not have: npcsample 0.1.0 (missing)",
    server: { id: "srv-d09b032bfe63", name: "Kiln lab mylab", address: null, kiln: "0.2.0-dev" },
    modpack: { url: "https://example.org/lab.zip", sha256: "c".repeat(64), name: "Lab", version: "1", size: 1024 },
    required: [], truncated: false, missing: [], switchedOff: ["npcsample"], history: [], ...more,
  });
  const off = "Switched off after errors while the game ran: npcsample. Restart the game and join again. The errors are in kiln.log.";
  await answer("2026-12-27T20:44:57Z", {});
  await expect(refused.getByText(`Kiln lab mylab: ${off}`)).toBeVisible();
  await expect(refused.getByText("you do not have")).toHaveCount(0);
  await expect(refused.getByRole("button", { name: "Get modpack" })).toHaveCount(0);
  // Dismissing restart advice must not dismiss the next offer with this very same pack.
  await refused.getByRole("button", { name: "Dismiss" }).click();
  await expect(refused).toHaveCount(0);
  // with one that is really missing: both, and the modpack
  await answer("2026-12-27T20:50:00Z", { missing: ["quests-sample"] });
  await expect(refused.getByText(`Kiln lab mylab: missing quests-sample. ${off}`)).toBeVisible();
  await expect(refused.getByRole("button", { name: "Get modpack" })).toBeVisible();
});

test("a mod built for a newer Kiln than the game has says Update Kiln on Play", async ({ page }) => {
  await open(page, "/");
  const banner = page.locator(".k-hero-banner .k-banner").filter({ has: page.locator(".k-banner-title", { hasText: /^Update Kiln$/ }) });
  await expect(banner).toHaveCount(0);
  await page.evaluate(() => (window as unknown as { __kilnMock: { setNewerMods: (m: unknown) => void } }).__kilnMock.setNewerMods([
    { id: "item-blocks", version: "0.1.1", builtWith: "0.2.0-dev+20261106.0f0a3f6" },
  ]));
  await expect(banner.getByText("item-blocks needs a newer Kiln.")).toBeVisible();
  await banner.getByRole("button", { name: "Update" }).click();
  await expect(page).toHaveURL(/\/runtime/);
});

test("OptiScaler next to the game says what Kiln's overlay does on Play", async ({ page }) => {
  await open(page, "/");
  const banner = page.locator(".k-hero-banner .k-banner").filter({ has: page.locator(".k-banner-title", { hasText: /^OptiScaler is installed/ }) });
  await expect(banner).toHaveCount(0);
  await page.evaluate(() => (window as unknown as { __kilnMock: { setGraphicsTools: (t: unknown) => void } }).__kilnMock.setGraphicsTools([
    { engine: "optiscaler", file: "winmm.dll", kilnOverlay: false, text: "Kiln's in-game overlay steps aside while OptiScaler's own menu is on." },
  ]));
  await expect(banner.locator(".k-banner-title")).toHaveText("OptiScaler is installed (winmm.dll)");
  await expect(banner.getByTestId("graphics-tool-note")).toHaveText("Kiln's in-game overlay steps aside while OptiScaler's own menu is on.");
});

// (0.2.0-dev.31.25, Soligna, Nexus 301) "Draw Kiln's overlay anyway": kiln.json ui.overlay "on" (kiln.ui draws as with
// KILN_UI_OVERLAY=1), offered next to the tools Kiln's overlay steps aside for; off removes the key.
type OverlayMock = { __kilnMock: { kilnJsonValues: () => { ui?: Record<string, unknown> }; setGraphicsStepAside: (t: unknown) => void; setGraphicsTools: (t: unknown) => void } };
const overlayValue = (page: Page) => page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.kilnJsonValues().ui?.overlay);
const overlayShot = async (page: Page, name: string) => {
  if (process.env.SHOTS === "0") return;
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: join(SHOTS, `${name}.png`) });
};

test("NVIDIA Streamline next to the game: Play says Kiln's overlay steps aside and offers to draw it anyway", async ({ page }) => {
  await open(page, "/");
  const banners = page.locator(".k-hero-banner .k-banner");
  const banner = banners.filter({ has: page.locator(".k-banner-title", { hasText: /^NVIDIA Streamline is installed/ }) });
  await expect(banner).toHaveCount(0);
  await expect(page.getByTestId("overlay-anyway")).toHaveCount(0);
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsStepAside([
    { kind: "streamline", file: "Streamline/sl.interposer.dll", frameCap: true, upscaler: true },
  ]));
  await expect(banner.locator(".k-banner-title")).toHaveText("NVIDIA Streamline is installed (Streamline/sl.interposer.dll)");
  await expect(banner.getByTestId("graphics-tool-note")).toHaveText("On its own, Kiln's in-game overlay steps aside next to it: both hook the game's presents, and "
    + "together they crashed the game at start. Kiln's key bindings and the Mods entry then still work; Kiln's windows, HUDs and Mods page don't show.");
  const sw = banner.getByTestId("overlay-anyway");
  await expect(sw).toContainText("Draw Kiln's overlay anyway (may crash at start with frame generation)");
  await expect(sw).toContainText("next to NVIDIA Streamline. If the game then closes at start, switch this off");
  await expect(sw.getByRole("switch")).not.toBeChecked();
  await sw.locator("label.k-toggle").click();
  await expect.poll(() => overlayValue(page)).toBe("on");
  await expect(sw.getByRole("switch")).toBeChecked();
  await overlayShot(page, "overlay-anyway-play");
  await sw.locator("label.k-toggle").click();
  await expect.poll(() => overlayValue(page)).toBeUndefined();
  await expect(sw.getByRole("switch")).not.toBeChecked();
  // OptiScaler stepping aside as well: still one switch, under Streamline's banner, naming both
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsTools([
    { engine: "optiscaler", file: "winmm.dll", kilnOverlay: false, text: "Kiln's in-game overlay steps aside while OptiScaler's own menu is on." },
  ]));
  await expect(page.getByTestId("overlay-anyway")).toHaveCount(1);
  await expect(sw).toContainText("next to NVIDIA Streamline, OptiScaler.");
  // OptiScaler alone: the switch under its banner
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsStepAside([]));
  const opti = banners.filter({ has: page.locator(".k-banner-title", { hasText: /^OptiScaler is installed/ }) });
  await expect(banner).toHaveCount(0);
  await expect(opti.getByTestId("overlay-anyway")).toContainText("next to OptiScaler.");
  // (0.2.0-dev.33.4, Nexus 301) its frame generation set: the switch says it cannot draw there, not that Kiln's overlay shows
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsTools([
    { engine: "optiscaler", file: "winmm.dll", kilnOverlay: false, frameGen: true, text: "Kiln's in-game overlay steps aside while OptiScaler's frame generation is set." },
  ]));
  await expect(opti.getByTestId("overlay-anyway")).toContainText("Next to OptiScaler's frame generation this cannot draw Kiln's overlay");
  await expect(opti.getByTestId("overlay-anyway")).not.toContainText("show next to OptiScaler");
  // its own menu off and no frame generation: Kiln draws next to it, nothing to offer
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsTools([
    { engine: "optiscaler", file: "winmm.dll", kilnOverlay: true, text: "Kiln's in-game overlay draws next to it." },
  ]));
  await expect(opti).toHaveCount(1);
  await expect(page.getByTestId("overlay-anyway")).toHaveCount(0);
});

test("Settings, Graphics: Draw Kiln's overlay anyway writes kiln.json ui.overlay \"on\", and stays while it is on", async ({ page }) => {
  await open(page, "/settings/graphics");
  // the preview's DLSSTweaks: Kiln's overlay does not step aside for it, nothing to offer
  await expect(page.getByTestId("graphics-step-aside")).toHaveCount(1);
  await expect(page.getByTestId("overlay-anyway")).toHaveCount(0);
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsStepAside([
    { kind: "streamline", file: "sl.interposer.dll", frameCap: true, upscaler: true },
  ]));
  // (the readout is the overlay's: next to Streamline it shows only with the switch on, 0.2.0-dev.31.25 review)
  await expect(page.getByTestId("graphics-step-aside")).toHaveText([
    "NVIDIA Streamline is in the game folder (sl.interposer.dll): Kiln's frame cap, DLSS settings and upscaler choice step aside, and so does "
      + "Kiln's overlay: its readout shows only while \"Draw Kiln's overlay anyway\" is on.",
  ]);
  const sw = page.getByTestId("overlay-anyway");
  await expect(sw).toContainText("Draw Kiln's overlay anyway (may crash at start with frame generation)");
  await sw.locator("label.k-toggle").click();
  await expect.poll(() => overlayValue(page)).toBe("on");
  await overlayShot(page, "overlay-anyway-settings-graphics");
  // Streamline gone, the setting still on: the switch stays, so it can be switched off
  await page.evaluate(() => (window as unknown as OverlayMock).__kilnMock.setGraphicsStepAside([]));
  await expect(sw).toContainText("Kiln's overlay draws at every game start, also after one that closed while it was starting. Switch this off to let Kiln decide again.");
  await expect(sw.getByRole("switch")).toBeChecked();
  await sw.locator("label.k-toggle").click();
  await expect.poll(() => overlayValue(page)).toBeUndefined();
  await expect(sw).toHaveCount(0);
  // Advanced, Kiln's file: the same setting, three values
  await open(page, "/settings/advanced");
  await expect(page.locator("#sf-ui-overlay option")).toHaveText(["auto", "off", "on"]);
  await page.locator("#sf-ui-overlay").selectOption("on");
  await expect.poll(() => overlayValue(page)).toBe("on");
});

test("Settings, Graphics edits kiln.json's graphics section and says which tools Kiln steps aside for", async ({ page }) => {
  type Mock = { __kilnMock: { kilnJsonValues: () => { graphics?: Record<string, unknown> }; setGraphicsStepAside: (t: unknown) => void } };
  await open(page, "/settings/graphics");
  const card = page.getByRole("region", { name: "Kiln's graphics tools" });
  await expect(card).toBeVisible();
  for (const key of ["graphics.fpsCap", "graphics.dlssPreset", "graphics.dlssScale", "graphics.dlssRenderScale", "graphics.dlssQualityScale",
    "graphics.dlssBalancedScale", "graphics.dlssPerformanceScale", "graphics.dlssUltraPerformanceScale", "graphics.readout"])
    await expect(card.getByText(key, { exact: true })).toBeVisible();
  // labelled in words, not from the key names ("Fps Cap")
  await expect(card.locator(".k-sform-label label")).toHaveText(["Frame cap", "DLSS render preset", "DLSS render size", "DLSS render scale, every mode",
    "DLSS render scale, Quality", "DLSS render scale, Balanced", "DLSS render scale, Performance", "DLSS render scale, Ultra Performance", "Readout"]);
  await expect(card.getByText(/Fps Cap|Dlss /)).toHaveCount(0);
  // the kiln.json card leaves them to this one
  await expect(page.getByText("graphics.fpsCap", { exact: true })).toHaveCount(1);
  // a change is saved into the game's kiln.json
  await card.locator("#sf-graphics-dlssPreset").selectOption("K");
  await expect.poll(() => page.evaluate(() => (window as unknown as Mock).__kilnMock.kilnJsonValues().graphics?.dlssPreset)).toBe("K");
  await card.locator("label.k-toggle[for=\"sf-graphics-readout\"]").click();
  await expect.poll(() => page.evaluate(() => (window as unknown as Mock).__kilnMock.kilnJsonValues().graphics?.readout)).toBe(true);
  await card.getByRole("button", { name: "Reset DLSS render preset to its default" }).click();
  await expect.poll(() => page.evaluate(() => (window as unknown as Mock).__kilnMock.kilnJsonValues().graphics?.dlssPreset)).toBeUndefined();
  // the preview's DLSSTweaks, then OptiScaler: one line each, at the top of the section
  const lines = page.getByTestId("graphics-step-aside");
  await expect(lines).toHaveText(["DLSSTweaks is installed (dlsstweaks.ini): Kiln's DLSS settings step aside; the frame cap and the readout still work."]);
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setGraphicsStepAside([
    { kind: "optiscaler", file: "dxgi.dll", frameCap: true }, { kind: "nvngx", file: "nvngx.dll", frameCap: false },
  ]));
  await expect(lines).toHaveText([
    "OptiScaler is installed (dxgi.dll): Kiln's frame cap and DLSS settings step aside; the readout still works.",
    "Another DLSS loader is in the game folder (nvngx.dll): Kiln's DLSS settings step aside; the frame cap and the readout still work.",
  ]);
});

test("Settings, kiln.json: the Developer debugging switch writes developer_debugging, off by default", async ({ page }) => {
  type Mock = { __kilnMock: { kilnJsonValues: () => { developer_debugging?: boolean } } };
  // since the Settings redesign (0.2.0-dev.30.8) the rest of kiln.json is in Advanced
  await open(page, "/settings/advanced");
  const row = page.locator("label.k-toggle[for=\"sf-developer-debugging\"]");
  await expect(page.locator("label[for=\"sf-developer-debugging\"]").first()).toHaveText("Developer debugging");
  await expect(page.locator("#sf-developer-debugging")).not.toBeChecked();
  await row.click();
  await expect.poll(() => page.evaluate(() => (window as unknown as Mock).__kilnMock.kilnJsonValues().developer_debugging)).toBe(true);
  await page.getByRole("button", { name: "Reset Developer debugging to its default" }).click();
  await expect.poll(() => page.evaluate(() => (window as unknown as Mock).__kilnMock.kilnJsonValues().developer_debugging)).toBeUndefined();
});

test("destructive actions need the typed word, in the arch", async ({ page }) => {
  // a profile's Delete (Settings, Profiles) keeps its typed word whatever "Type a mod's name to remove it" says
  await open(page, "/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles" });
  await sec.getByRole("button", { name: "Copy this profile…" }).click();
  await page.getByRole("dialog", { name: "Copy this profile" }).getByLabel("Name").fill("Throwaway");
  await page.getByRole("dialog", { name: "Copy this profile" }).getByRole("button", { name: "Save", exact: true }).click();
  const row = sec.getByRole("listitem").filter({ hasText: "Throwaway" });
  await expect(row).toBeVisible();
  await row.getByLabel("More for Throwaway").click();
  await page.getByRole("menuitem", { name: "Delete" }).click();
  const dialog = page.getByRole("dialog");
  await expect(page.locator(".k-arch")).toBeVisible();
  const confirm = dialog.getByRole("button", { name: "Delete" });
  await expect(confirm).toBeDisabled();
  await dialog.getByRole("textbox").fill("throw");
  await expect(confirm).toBeDisabled();
  await dialog.getByRole("textbox").fill("throwaway");
  await confirm.click();
  await expect(sec.getByRole("listitem").filter({ hasText: "Throwaway" })).toHaveCount(0);
});

test("a state push from the Emberwatch Lua mod (empty lists as {}) does not break the server pages", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await expect(page.getByRole("log", { name: "Server console" })).toBeVisible();
  await page.evaluate(() => (window as unknown as { __kilnAdminMock: { luaState: (on: boolean) => void } }).__kilnAdminMock.luaState(true));
  // two pushes (one a second) reach the pages that read the player list
  await page.waitForTimeout(2300);
  await expect(page.getByText("This page failed")).toHaveCount(0);
  await expect(page.getByRole("log", { name: "Server console" })).toBeVisible();
  for (const r of ["permissions", "players", "map", "items", "spawn", "zones", "combat"]) {
    await open(page, `/servers/lab/admin/${r}`);
    await page.waitForTimeout(1200);
    await expect(page.getByText("This page failed"), r).toHaveCount(0);
  }
});

// What a server page shows after a lazily loaded module (the server's layout, a server page, the admin pages): on a
// loaded PC, Vite's dev server can take longer than the default 5 s to serve one, so these waits are for the page's own
// element, capped by this instead.
const LOAD = { timeout: 30_000 };

test("seven section tabs per server, and a section's pages as a second row", async ({ page }) => {
  await open(page, "/servers/lab/admin/players");
  const tabs = page.getByRole("navigation", { name: "Server" });
  await expect(tabs).toBeVisible(LOAD);
  await expect(tabs.getByRole("link")).toHaveText([/^Overview/, /^Console/, /^Players/, /^World/, /^Mods/, /^Backups/, /^Settings/]);
  await expect(tabs.getByRole("link", { name: /^Players/ })).toHaveAttribute("aria-current", "page");
  const sub = page.getByRole("navigation", { name: "Players" });
  await expect(sub.getByRole("link")).toHaveText(["Players", "Server characters", "Permissions", "Combat"]);
  await tabs.getByRole("link", { name: /^World/ }).click();
  await expect(page).toHaveURL(/#\/servers\/lab\/admin\/map$/);
  await page.getByRole("navigation", { name: "World" }).getByRole("link", { name: "Zones" }).click();
  await expect(page).toHaveURL(/#\/servers\/lab\/admin\/zones$/);
  // on a section's other page its tab is still the current one (and the page's own in the second row)
  await expect(tabs.getByRole("link", { name: /^World/ })).toHaveAttribute("aria-current", "page");
  await expect(tabs.locator("[aria-current]")).toHaveCount(1);
  await expect(page.getByRole("navigation", { name: "World" }).getByRole("link", { name: "Zones" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("navigation", { name: "World" }).getByRole("link", { name: "Map" })).not.toHaveAttribute("aria-current", /./);
  await tabs.getByRole("link", { name: /^Backups/ }).click();
  await expect(page).toHaveURL(/#\/servers\/lab\/backups$/);
  // old links still land: the merged admin routes redirect; the console has its own page now
  await open(page, "/servers/lab/admin/console");
  await expect(page).toHaveURL(/#\/servers\/lab\/console$/);
  await expect(page.getByRole("log", { name: "Server console" })).toBeVisible(LOAD);
  await open(page, "/servers/lab/admin/mods");
  await expect(page).toHaveURL(/#\/servers\/lab\/mods$/);
  await open(page, "/servers/lab/ticks");
  await expect(page.getByRole("navigation", { name: "Console" }).getByRole("link", { name: "Tick stats" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("navigation", { name: "Server" }).getByRole("link", { name: /^Console/ })).toHaveAttribute("aria-current", "page");
});

test("schema form edits a config value", async ({ page }) => {
  await open(page, "/mods/configs");
  await expect(page.getByText("Rarity boost")).toBeVisible();
  await expect(page.getByText("restart").first()).toBeVisible();
  await expect(page.getByText("synced").first()).toBeVisible();
  const tier = page.locator("#sf-loot-tier");
  await tier.selectOption("high");
  await expect(page.locator(".k-sform-row.changed", { hasText: "Tier" })).toBeVisible();
  await page.getByRole("radio", { name: "File" }).click();
  await expect(page.getByRole("textbox", { name: "File" })).toHaveValue(/"tier": "high"/);
});

test("every main page fits 1024×640 without a window scrollbar", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 640 });
  for (const r of ["/", "/mods/order", "/mods/native", "/mods/engines", "/runtime", "/logs", "/conflicts", "/saves", "/settings", "/about", "/servers", "/servers/lab/overview", "/servers/lab/admin/items"]) {
    await open(page, r);
    await page.waitForTimeout(400);
    const over = await page.evaluate(() => ({ x: document.documentElement.scrollWidth > innerWidth + 1, y: document.documentElement.scrollHeight > innerHeight + 1 }));
    expect(over, r).toEqual({ x: false, y: false });
    // the header's words stay inside the window
    const right = await page.locator(".k-head-state").evaluate((el) => el.getBoundingClientRect().right);
    expect(right, r).toBeLessThanOrEqual(1024);
  }
});

test("every page reaches all of its content at 1024×640 (nothing cut off without a scrollbar)", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 640 });
  const cut: Record<string, string[]> = {};
  for (const r of [...CLIENT_ROUTES.filter((x) => x !== "/"), ...SERVER_ROUTES]) {
    await open(page, r);
    await page.waitForTimeout(500);
    // text or a control whose nearest clipping ancestor is overflow: hidden and ends above it can never be seen
    const lost = await page.evaluate(() => [...document.querySelectorAll(".k-sheet *")].flatMap((el) => {
      if (el.children.length || !el.textContent?.trim() || el.closest(".k-niche, .leaflet-container, [aria-hidden='true']")) return [];
      const r = el.getBoundingClientRect();
      if (!r.height) return [];
      let a = el.parentElement;
      while (a && getComputedStyle(a).overflowY === "visible") a = a.parentElement;
      if (!a || !["hidden", "clip"].includes(getComputedStyle(a).overflowY)) return [];
      const box = a.getBoundingClientRect();
      return box.height >= 60 && r.bottom > box.bottom + 2 ? [el.textContent.trim().slice(0, 40)] : [];
    }));
    if (lost.length) cut[r] = lost.slice(0, 3);
  }
  expect(cut).toEqual({});
});

test("screenshots of the main pages", async ({ page }) => {
  test.skip(process.env.SHOTS === "0", "SHOTS=0");
  // 34 pages at two sizes with a settle wait each: ~56 s alone on an idle PC, so the default 60 s is not enough
  test.setTimeout(180_000);
  mkdirSync(SHOTS, { recursive: true });
  const shots: [string, string][] = [
    ["play", "/"], ["load-order", "/mods/order"], ["mods-native", "/mods/native"], ["mods-engines", "/mods/engines"],
    ["mods-configs", "/mods/configs"], ["runtime", "/runtime"], ["logs", "/logs"],
    ["saves", "/saves"], ["settings", "/settings"], ["about", "/about"], ["editor", "/editor"], ["servers", "/servers"],
    ["server-overview", "/servers/lab/overview"], ["server-items", "/servers/lab/admin/items"], ["server-map", "/servers/lab/admin/map"],
    ["server-mods", "/servers/lab/mods"], ["server-players", "/servers/lab/admin/players"],
  ];
  for (const [w, h] of [[1024, 640], [1920, 1080]]) {
    await page.goto("about:blank");
    await page.setViewportSize({ width: w, height: h });
    for (const [name, route] of shots) {
      await open(page, route);
      await page.waitForTimeout(name === "editor" ? 2500 : 900);
      await page.screenshot({ path: join(SHOTS, `mock-${name}-${w}x${h}.png`) });
    }
  }
  // a typed confirmation and the tick stats
  await page.setViewportSize({ width: 1280, height: 800 });
  await open(page, "/logs");
  await page.getByRole("tab", { name: "Tick stats" }).click();
  await page.waitForTimeout(500);
  await page.screenshot({ path: join(SHOTS, "mock-logs-ticks.png") });
  await open(page, "/runtime");
  await page.getByRole("button", { name: "Uninstall" }).click();
  await page.waitForTimeout(600);
  await page.screenshot({ path: join(SHOTS, "mock-confirm-danger.png") });
});

test("the uninstall confirmation says what leaves the game folder and what stays", async ({ page }) => {
  // install::uninstall_report: Kiln's unchanged files go and the originals come back; engine_mods::unplace removes the
  // unchanged mod copies placed outside kiln/ and keeps changed ones; archives EML patched are not restored
  await open(page, "/runtime");
  await page.getByRole("button", { name: "Uninstall" }).click();
  const dialog = page.getByRole("dialog", { name: "Uninstall Kiln?" });
  await expect(dialog).toContainText("original dinput8.dll");
  await expect(dialog).toContainText("Unchanged mod copies it placed outside kiln/ go too; changed ones stay and are listed.");
  await expect(dialog).toContainText("kiln/ (configs, data, logs) stays");
  await expect(dialog).toContainText("Game archives EML patched stay patched");
  await expect(dialog).toContainText("switch the EML mods off and start the game once through Kiln");
  // only what is true: another loader's file at an original's name stays (install.rs uninstall_report), and the start
  // through Kiln restores only archives Kiln's EML plugin wrote and that are unchanged (engine_mods::eml_restore_vanilla)
  await expect(dialog).toContainText("unless another loader's file has taken its name since");
  await expect(dialog).toContainText("that restores only archives Kiln's EML plugin wrote and that are unchanged since");
});

// "Locked for players" on a stopped server's Configs page (docs/kiln/server-locked-settings.md): nothing answers
// `config_locks` then, so the launcher builds the page from the server's files (the schema snapshots in kiln/config/.schema
// with their values files, and kiln/config/locked-settings.json) and a switch writes the rules into that file with the
// launcher's own config_set (value tokens only; the file is made when it is missing). "Use my settings" copies the player's
// own client config (their active profile's) to the server with config_copy: a dedicated server never runs a mod's client
// part, so it has no such config until it is given one. Browser mock (src/api/mock.ts config_*, `__kilnMock.addSnapshot` and
// `configValues`); the running server's page over KAP: tests/admin-config-locks.spec.ts.
//   bun x playwright test tests/server-config-locks.spec.ts
import { expect, test, type Page } from "@playwright/test";

const LOAD = { timeout: 30_000 };
const SERVER = { server: "lab" };
const PROFILE = { profile: "ember-run" };

type Mock = {
  setServer: (o: { running: boolean }) => void;
  addSnapshot: (target: unknown, schema: unknown, values: unknown) => void;
  configValues: (target: unknown, file: string) => unknown;
  calls: () => string[];
};
const mock = <A extends unknown[], T>(page: Page, f: (m: Mock, ...a: A) => T, ...args: A) =>
  page.evaluate(`(${f.toString()})(window.__kilnMock, ...${JSON.stringify(args)})`) as Promise<T>;

async function open(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
}
const go = (page: Page, route: string) => page.evaluate((r) => { location.hash = r; }, route);

/** The lab server stopped, on its Configs page's "Locked for players". */
async function stoppedLocks(page: Page) {
  await open(page, "/servers/lab/overview");
  await mock(page, (m) => m.setServer({ running: false }));
  await go(page, "/servers/lab/configs?view=locks");
  await expect(page.getByRole("switch", { name: "Lock all mod settings" })).toBeVisible(LOAD);
}
const lockAll = (page: Page) => page.getByRole("switch", { name: "Lock all mod settings" });
const mod = (page: Page, id: string) => page.locator(`section[data-mod="${id}"]`);
const modSwitch = (page: Page, id: string) => mod(page, id).getByRole("switch").first();
const toastWith = (page: Page, text: string) => page.locator(".k-toast").filter({ has: page.locator(".k-toast-title", { hasText: text }) });
const lockFile = (page: Page) => mock(page, (m) => m.configValues({ server: "lab" }, "locked-settings.json"));

const clientSchema = (file: string, extra: Record<string, unknown> = {}) => ({
  format: 1, source: "kiln", file, valueFormat: "jsonc", id: file.replace(/\.json$/, ""), mod: "new-items", modVersion: "1.0.0", kind: "client",
  written: null, kiln: null, sections: [],
  entries: [
    { path: "showNotice", type: "bool", comment: "Show a notice when a new item drops.", default: true, requiresRestart: false, synced: false, personal: "your own screen" },
    { path: "soundVolume", type: "float", comment: null, default: 0.5, requiresRestart: false, synced: false },
  ],
  ...extra,
});

test("a stopped server: the page is its files, Lock all writes locked-settings.json and the rules stay", async ({ page }) => {
  await stoppedLocks(page);
  await expect(page.getByText("The server is stopped: changes go to its locked-settings file and apply at the next start.")).toBeVisible();
  // the mods of the snapshots (Kiln's configs only, not EMF's beastmaster); the author's [Synced] entry is locked already
  await expect(page.locator("section[data-mod]")).toHaveCount(2);
  await expect(mod(page, "new-items")).toContainText("1 of 6 locked");
  await expect(mod(page, "big-stacks")).toContainText("1 of 5 locked");
  await expect(modSwitch(page, "new-items")).toHaveAttribute("aria-checked", "mixed");
  expect(await lockFile(page)).toBeNull();

  await lockAll(page).click();
  await expect(lockAll(page)).toHaveAttribute("aria-checked", "true", LOAD);
  await expect(toastWith(page, "All mod settings locked")).toBeVisible(LOAD);
  await expect(mod(page, "new-items")).toContainText("6 of 6 locked");
  await expect(mod(page, "big-stacks")).toContainText("5 of 5 locked");
  expect(await lockFile(page)).toEqual({ lockAll: true });

  // one mod open to its players' own choice
  await modSwitch(page, "new-items").click();
  await expect(modSwitch(page, "new-items")).toHaveAttribute("aria-checked", "false", LOAD);
  await expect(mod(page, "new-items")).toContainText("0 of 6 locked");
  expect(await lockFile(page)).toEqual({ lockAll: true, unlock: ["mod:new-items"] });

  // one setting of it locked again: the mod shows the third look, and a click on it locks the whole mod
  await mod(page, "new-items").getByRole("button", { name: "Show the configs of new-items" }).click();
  await mod(page, "new-items").getByRole("button", { name: "Show the settings in new-items" }).click();
  const tier = page.locator('[data-entry="loot.tier"]');
  await tier.getByRole("switch").click();
  await expect(modSwitch(page, "new-items")).toHaveAttribute("aria-checked", "mixed", LOAD);
  expect(await lockFile(page)).toEqual({ lockAll: true, unlock: ["mod:new-items"], lock: ["new-items:loot.tier"] });
  await modSwitch(page, "new-items").click();
  await expect(modSwitch(page, "new-items")).toHaveAttribute("aria-checked", "true", LOAD);
  expect(await lockFile(page)).toEqual({ lockAll: true, unlock: [], lock: [] });

  // the Settings view and back: the page reads the file again
  const view = page.getByRole("radiogroup", { name: "Settings or locked for players" });
  await view.getByRole("radio", { name: "Settings" }).click();
  await expect(page.getByRole("listbox", { name: "Config files" })).toBeVisible(LOAD);
  await view.getByRole("radio", { name: "Locked for players" }).click();
  await expect(lockAll(page)).toHaveAttribute("aria-checked", "true", LOAD);
});

test("a setting the server's file lacks yet is locked by its snapshot alone, and shown as defaults", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await mock(page, (m, s) => { m.setServer({ running: false }); m.addSnapshot({ server: "lab" }, s, null); }, clientSchema("new-items-hud.json"));
  await go(page, "/servers/lab/configs?view=locks");
  await mod(page, "new-items").getByRole("button", { name: "Show the configs of new-items" }).click(LOAD);
  const cfg = page.locator('[data-config="new-items-hud"]');
  await expect(cfg).toContainText("Each player’s own");
  await expect(cfg).toContainText("Defaults: no file on the server yet");
  await expect(cfg).toContainText("0 of 2 locked");
  await lockAll(page).click();
  await expect(cfg).toContainText("2 of 2 locked", LOAD);
});

test("Use my settings: the player's own client config goes to the server, then it can be locked", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await page.evaluate(async () => (await import("/src/api/commands.ts")).profileActivate("ember-run", "client-steam"));
  await mock(page, (m, p, s) => {
    m.setServer({ running: false });
    m.addSnapshot(p, s, { showNotice: false, soundVolume: 0.8 });
  }, PROFILE, clientSchema("new-items-client.json"));
  await go(page, "/servers/lab/configs?view=locks");
  await mod(page, "new-items").getByRole("button", { name: "Show the configs of new-items" }).click(LOAD);
  const missing = page.locator('[data-config="new-items-client"]');
  await expect(missing).toContainText("Not on the server: players keep their own", LOAD);
  expect(await mock(page, (m, t) => m.configValues(t, "new-items-client.json"), SERVER)).toBeNull();

  await missing.getByRole("button", { name: "Use my settings" }).click();
  await expect(toastWith(page, "Copied new-items-client to the server")).toBeVisible(LOAD);
  expect(await mock(page, (m, t) => m.configValues(t, "new-items-client.json"), SERVER)).toEqual({ showNotice: false, soundVolume: 0.8 });
  expect(await mock(page, (m) => m.calls().filter((c) => c === "config_copy"))).toEqual(["config_copy"]);
  // now it is a config of the server's, listed with its settings; the player's own file is untouched
  await expect(missing).toContainText("Each player’s own", LOAD);
  await expect(missing.getByRole("button", { name: "Use my settings" })).toHaveCount(0);
  expect(await mock(page, (m, t) => m.configValues(t, "new-items-client.json"), PROFILE)).toEqual({ showNotice: false, soundVolume: 0.8 });

  await missing.getByRole("button", { name: "Show the settings in new-items-client" }).click();
  const notice = page.locator('[data-entry="showNotice"]');
  await expect(notice).toContainText("The mod’s author: the player’s own choice (your own screen)");
  await notice.getByRole("switch").click();
  await expect(notice.getByRole("switch")).toHaveAttribute("aria-checked", "true", LOAD);
  expect(await lockFile(page)).toEqual({ lock: ["new-items-client:showNotice"] });
});

test("Use my settings on a config the server has only as defaults copies the file; a file the server has stays as it is", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await page.evaluate(async () => (await import("/src/api/commands.ts")).profileActivate("ember-run", "client-steam"));
  await mock(page, (m, p, s) => {
    m.setServer({ running: false });
    m.addSnapshot(p, s, { soundVolume: 0.2 });
    m.addSnapshot({ server: "lab" }, s, null);
  }, PROFILE, clientSchema("new-items-hud.json"));
  await go(page, "/servers/lab/configs?view=locks");
  await mod(page, "new-items").getByRole("button", { name: "Show the configs of new-items" }).click(LOAD);
  const cfg = page.locator('[data-config="new-items-hud"]');
  await expect(cfg).toContainText("Defaults: no file on the server yet", LOAD);
  await cfg.getByRole("button", { name: "Use my settings" }).click();
  await expect(toastWith(page, "Copied new-items-hud to the server")).toBeVisible(LOAD);
  expect(await mock(page, (m, t) => m.configValues(t, "new-items-hud.json"), SERVER)).toEqual({ soundVolume: 0.2 });
  await expect(cfg).not.toContainText("Defaults: no file on the server yet", LOAD);
  await expect(cfg.getByRole("button", { name: "Use my settings" })).toHaveCount(0);
});

// The page as people see it (review of server-locked-settings): a server with an Auto Loot-like client config (sections,
// the author's hints) and a common config, Lock all on with one exception, a mod and its configs open. At the launcher's
// default width and at its smallest window (1024): nothing runs past the page's right edge. The pictures are attached to the
// test's results (locks-stopped-<width>.png) for a look.
test("the page at the launcher's default and smallest widths: nothing runs off the right edge", async ({ page }, testInfo) => {
  await open(page, "/servers/lab/overview");
  await mock(page, (m, s, schema) => {
    m.setServer({ running: false });
    m.addSnapshot(s, schema, { radius: 25, looting: true, looks: { colour: "gold", size: 3 } });
  }, SERVER, {
    format: 1, source: "kiln", file: "kiln-auto-loot-client.json", valueFormat: "jsonc", id: "kiln-auto-loot-client", mod: "kiln-auto-loot",
    modVersion: "0.2.35", kind: "client", written: null, kiln: null,
    sections: [{ path: "looks", comment: "How the loot rays look.", synced: false, personal: "only changes what you see" }],
    entries: [
      { path: "radius", type: "float", comment: "How far around you the mod reaches, in meters (also how far smashing reaches).", default: 15, requiresRestart: false, synced: false, min: 1, max: 50 },
      { path: "looting", type: "bool", comment: "Auto loot on or off (F9).", default: true, requiresRestart: false, synced: false },
      { path: "skipListOfItemsThatAreNeverPickedUpAutomaticallyEvenWhenTheyAreInReach", type: "string", comment: "A long key and a long comment: Items on this list stay where they are, out in the wild and in chests, and a very long sentence follows so that the comment wraps over more than one line in the narrow window.", default: "", requiresRestart: false, synced: false },
      { path: "looks.colour", type: "string", comment: null, default: "gold", requiresRestart: false, synced: false, personal: "only changes what you see" },
      { path: "looks.size", type: "int", comment: null, default: 3, requiresRestart: false, synced: false, personal: "your eyes" },
    ],
  });
  await go(page, "/servers/lab/configs?view=locks");
  await expect(lockAll(page)).toBeVisible(LOAD);
  await lockAll(page).click();
  await expect(lockAll(page)).toHaveAttribute("aria-checked", "true", LOAD);
  await mod(page, "kiln-auto-loot").getByRole("button", { name: /Show the configs of/ }).click(LOAD);
  await page.locator('[data-config="kiln-auto-loot-client"]').getByRole("button", { name: "Show the settings in kiln-auto-loot-client" }).click();
  await page.locator('[data-entry="looks.size"]').getByRole("switch").click();
  await expect(page.locator('[data-entry="looks.size"]').getByRole("switch")).toHaveAttribute("aria-checked", "false", LOAD);
  await mod(page, "big-stacks").getByRole("button", { name: /Show the configs of/ }).click();
  for (const width of [1280, 1024]) {
    await page.setViewportSize({ width, height: 900 });
    await expect(page.locator('[data-entry="radius"]')).toBeVisible();
    const over = await page.evaluate(() => [...document.querySelectorAll(".ka-locks, .ka-locks *")]
      .filter((el) => el.getBoundingClientRect().right > document.documentElement.clientWidth + 1)
      .map((el) => `${el.tagName.toLowerCase()}.${(el as HTMLElement).className}`).slice(0, 5));
    expect(over, `at ${width}px`).toEqual([]);
    await page.getByRole("radiogroup", { name: "Settings or locked for players" }).scrollIntoViewIfNeeded();
    const shot = testInfo.outputPath(`locks-stopped-${width}.png`);
    await page.screenshot({ path: shot, fullPage: true, animations: "disabled" });
    await testInfo.attach(`locks-stopped-${width}`, { path: shot, contentType: "image/png" });
  }
});

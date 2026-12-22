// Installing mod updates, as the player sees it (browser mock: src/modInstall/mock.ts, over the mock update check of
// src/api/mockUpdates.ts). The mock Library's New Items (1.1.0 on GitHub) and Weather Plus (1.1.0) have a newer
// version; Night Sky's answer is two days old. A test sets its case with `window.__kilnInstallSeed` before the page
// loads. The last tests take the screenshots of every window in both looks, in English and German (SHOTS=0 skips).
import { mkdirSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Page } from "@playwright/test";

const SHOTS = process.env.SHOTS_DIR || join(import.meta.dirname, "..", "..", ".out", "launcher", "mod-updates-shots");

type Seed = Record<string, unknown>;
interface Call { command: string; args: Record<string, unknown> }

/** Weather Plus has a newer version too (the mock's profile has 1.4.2 of it, above what its Nexus Mods page lists). */
const WEATHER = { "kiln/weather-plus": { offer: "1.5.0" } };

type Look = "new" | "classic";

async function open(page: Page, { seed, query = "", route = "/", look = "new" }: { seed?: Seed; query?: string; route?: string; look?: Look } = {}) {
  const all = { ...seed, mods: { ...WEATHER, ...(seed?.mods as object | undefined) } };
  await page.addInitScript((s) => { (window as unknown as { __kilnInstallSeed: unknown }).__kilnInstallSeed = s; }, all);
  await page.goto(`/?look=${look}${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
const install = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnInstallMock: Record<string, (...x: unknown[]) => unknown> }).__kilnInstallMock[f as string](...(a as unknown[])), [fn, args] as const);
const calls = async (page: Page, command: string) =>
  ((await install(page, "calls")) as Call[]).filter((c) => c.command === command);
const updatesMock = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnUpdatesMock: Record<string, (...x: unknown[]) => unknown> }).__kilnUpdatesMock[f as string](...(a as unknown[])), [fn, args] as const);

// the main screen's list: Classic's hero, Hearth Dusk's card
const list = (page: Page) => page.locator(".k-hero, .k-d6-load").getByRole("list", { name: "Mods" });
const row = (page: Page, name: string) => list(page).getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });
const updateButton = (page: Page, name: string) => row(page, name).getByTestId("row-update");
const toasts = (page: Page) => page.locator(".k-toast");
const toast = (page: Page, text: string | RegExp) => toasts(page).filter({ hasText: text });
const win = (page: Page) => page.getByRole("dialog");
const details = (page: Page) => page.getByTestId("details-update");

interface Prof { mods: Record<string, { id: string; version: string }[]> }
const versionOf = async (page: Page, id: string) =>
  (await api<Prof>(page, "profileGet", "ember-run")).mods.kiln.find((m) => m.id === id)?.version ?? null;

/** "What changed" sits in the list's More menu: no line of its own, so no row moves once something was updated. */
async function openWhatChanged(page: Page) {
  await page.locator(".k-hero, .k-d6-load").locator("button.k-mods-more").click();
  await page.getByRole("menuitem", { name: /What changed|Was sich geändert hat/ }).click();
}

async function openDetails(page: Page, name: string) {
  await row(page, name).getByRole("button", { name, exact: true }).click();
  await expect(details(page)).toBeVisible();
}

for (const look of ["new", "classic"] as const) test(`Update is one click when nothing needs an answer, and Undo takes it back (${look} look)`, async ({ page }) => {
  await open(page, { look });
  await expect(updateButton(page, "New Items")).toHaveText("Update 1.1.0", { timeout: 10_000 });
  await expect(row(page, "New Items").getByTestId("row-whatsnew")).toHaveText("What's new");
  await updateButton(page, "New Items").click();
  await expect(toast(page, "New Items is now 1.1.0")).toBeVisible();
  await expect(win(page)).toHaveCount(0);
  await expect(updateButton(page, "New Items")).toHaveCount(0);
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.1.0");
  await openWhatChanged(page);
  await expect(page.getByTestId("history-window").getByTestId("history-entry")).toContainText("New Items");
  await win(page).getByRole("button", { name: "Done" }).click();
  await expect(win(page)).toHaveCount(0);

  await toast(page, "New Items is now 1.1.0").getByRole("button", { name: "Undo" }).click();
  await expect(toast(page, "New Items is back on 1.0.0")).toBeVisible();
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.0.0");
  // no data changed: nothing was asked, and the version gone back from is not offered again
  expect((await calls(page, "mod_updates_undo"))[0].args.dataFromBefore).toEqual([]);
  await expect(updateButton(page, "New Items")).toHaveCount(0);
  console.log("PASS updates.one-click (launcher)");
});

test("What's new opens the window and writes nothing until its Update", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { fit: "unknown" } } } });
  await expect(updateButton(page, "New Items")).toHaveText("Update 1.1.0", { timeout: 10_000 });
  // the Update button too opens it here: Kiln can't tell whether the version fits
  for (const by of [updateButton(page, "New Items"), row(page, "New Items").getByTestId("row-whatsnew")]) {
    await by.click();
    await expect(win(page)).toContainText("Kiln can't tell whether New Items 1.1.0 fits your game.");
    await expect(win(page).getByTestId("update-group")).toContainText("1.0.0 → 1.1.0");
    await win(page).getByRole("button", { name: "Cancel" }).click();
    await expect(win(page)).toHaveCount(0);
  }
  expect(await calls(page, "mod_updates_update")).toEqual([]);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");

  await updateButton(page, "New Items").click();
  await page.getByTestId("update-go").click();
  await expect(toast(page, "New Items is now 1.1.0")).toBeVisible();
  await expect(win(page)).toHaveCount(0);
});

test("a mod the new version needs is asked about once it is known", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { brings: ["shared-lib"] }, "kiln/shared-lib": { name: "Shared Library" } } } });
  await updateButton(page, "New Items").click({ timeout: 10_000 });
  const ask = page.getByTestId("result-ask");
  await expect(ask).toContainText("New Items also needs Shared Library 1.0.0. Add it too?");
  await ask.getByRole("button", { name: "Not now" }).click();
  await expect(ask).toHaveCount(0);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");
  await win(page).getByRole("button", { name: "Done" }).click();

  await updateButton(page, "New Items").click();
  await ask.getByRole("button", { name: "Add and update" }).click();
  await expect(page.getByTestId("result-updated")).toContainText("New Items 1.1.0, Shared Library 1.0.0");
  await expect.poll(() => versionOf(page, "shared-lib")).toBe("1.0.0");
  expect(await versionOf(page, "new-items")).toBe("1.1.0");
});

test("Update all: a switch per mod, then what went in and what did not, with Try again", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/weather-plus": { offer: "1.5.0", fail: { code: "network", message: "connection reset" }, failTimes: 1 } } } });
  await expect(page.getByTestId("update-all")).toHaveText("Update all (2)", { timeout: 10_000 });
  await page.getByTestId("update-all").click();
  await expect(win(page).getByTestId("update-group")).toHaveCount(2);
  const go = page.getByTestId("update-go");
  await expect(go).toHaveText("Update 2 mods");
  const include = page.getByRole("switch", { name: "Update Weather Plus" });
  await win(page).locator(".k-toggle", { has: include }).click();
  await expect(go).toHaveText("Update 1 mod");
  await win(page).locator(".k-toggle", { has: include }).click();
  await expect(go).toHaveText("Update 2 mods");
  await go.click();

  await expect(page.getByTestId("result-updated")).toContainText("1 mod updated");
  await expect(page.getByTestId("result-updated")).toContainText("New Items 1.1.0");
  const failed = page.getByTestId("result-failed");
  await expect(failed).toContainText("1 not updated");
  await expect(failed).toContainText("Weather Plus");
  await expect(failed).toContainText("The download broke off.");
  expect(await versionOf(page, "weather-plus")).toBe("1.4.2");
  await failed.getByRole("button", { name: "Try again" }).click();
  await expect(page.getByTestId("result-updated")).toContainText("2 mods updated");
  await expect(failed).toHaveCount(0);
  await expect.poll(() => versionOf(page, "weather-plus")).toBe("1.5.0");
});

for (const look of ["new", "classic"] as const) test(`Update all takes no line of its own, at the smallest window too (${look} look)`, async ({ page }) => {
  for (const [width, height] of [[1360, 860], [1024, 640]]) {
    await page.setViewportSize({ width, height });
    await open(page, { look });
    const all = page.getByTestId("update-all");
    await expect(all).toBeVisible({ timeout: 10_000 });
    const measure = () => page.evaluate(() => {
      const row = document.querySelector<HTMLElement>(".k-d6-load-head, .k-hero .k-side-chips")!;
      return { listTop: Math.round(document.querySelector("ul.k-mods-list")!.getBoundingClientRect().top), over: row.scrollWidth - row.clientWidth };
    });
    const shown = await measure();
    expect(shown.over, `${width}: nothing sticks out of its row`).toBeLessThanOrEqual(0);
    await all.evaluate((el) => { el.style.display = "none"; });
    expect((await measure()).listTop, `${width}: the list starts where it did`).toBe(shown.listTop);
    await all.evaluate((el) => { el.style.display = ""; });
  }
});

for (const look of ["new", "classic"] as const) test(`while the game runs the update waits, with Cancel, and goes in when the game closes (${look} look)`, async ({ page }) => {
  await open(page, { seed: { running: true }, look });
  await updateButton(page, "New Items").click({ timeout: 10_000 });
  const words = "Ready. It goes in when you close the game.";
  await expect(toast(page, words)).toBeVisible();
  const waiting = row(page, "New Items").getByTestId("row-waiting");
  await expect(waiting).toContainText(words);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");
  await expect(page.getByRole("button", { name: /^Play/ }).filter({ visible: true }).first()).toBeEnabled();
  await waiting.getByRole("button", { name: "Cancel" }).click();
  await expect(toast(page, "Canceled. Nothing changes when you close the game.")).toBeVisible();
  await expect(updateButton(page, "New Items")).toHaveText("Update 1.1.0");

  await updateButton(page, "New Items").click();
  await expect(waiting).toBeVisible();
  await install(page, "running", false);
  await expect(toast(page, "Updated after you closed the game: New Items 1.1.0")).toBeVisible();
  await expect(waiting).toHaveCount(0);
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.1.0");
});

test("a check that failed or is old says Couldn't check, offers no Update and never says up to date", async ({ page }) => {
  await open(page);
  await expect(updateButton(page, "New Items")).toBeVisible({ timeout: 10_000 });
  const night = row(page, "Night Sky").getByTestId("row-blocked");
  await expect(night).toContainText("Couldn't check");
  await expect(night.getByRole("button", { name: "Check again" })).toBeVisible();
  await expect(updateButton(page, "Night Sky")).toHaveCount(0);

  await updatesMock(page, "offline", true);
  await page.getByRole("button", { name: "Check for updates" }).click();
  await expect(row(page, "New Items").getByTestId("row-blocked")).toContainText("Couldn't check");
  await expect(updateButton(page, "New Items")).toHaveCount(0);
  await expect(list(page)).not.toContainText(/up to date/i);
  expect(await calls(page, "mod_updates_update")).toEqual([]);

  // back online, Check again brings the button back
  await updatesMock(page, "offline", false);
  await row(page, "New Items").getByRole("button", { name: "Check again" }).click();
  await expect(updateButton(page, "New Items")).toHaveText("Update 1.1.0");
});

test("Undo asks about data that changed, and names the other profiles that share it", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { data: "changed", dataAlso: ["Solo", "Friends"] } } } });
  await updateButton(page, "New Items").click({ timeout: 10_000 });
  await toast(page, "New Items is now 1.1.0").getByRole("button", { name: "Undo" }).click();
  const undo = page.getByTestId("undo-window");
  await expect(undo).toContainText("New Items goes back to 1.0.0.");
  await expect(undo.getByRole("radio", { name: "Keep today's data" })).toBeChecked();
  const before = undo.getByRole("radio", { name: /Use the data from before/ });
  await expect(before).toContainText("This also changes it for Solo and Friends.");
  expect(await calls(page, "mod_updates_undo")).toEqual([]);
  await before.click();
  await expect(before).toBeChecked();
  await page.getByTestId("undo-go").click();
  await expect(toast(page, "New Items is back on 1.0.0")).toBeVisible();
  expect((await calls(page, "mod_updates_undo"))[0].args.dataFromBefore).toEqual(["kiln/new-items"]);
});

test("automatic updates are off; turned on, a mod set to Automatic goes in after the daily check and is listed", async ({ page }) => {
  await page.addInitScript(() => { (window as unknown as { __kilnDailyMs: number }).__kilnDailyMs = 1500; });
  await open(page, { route: "/settings/mods" });
  const main = page.getByRole("switch", { name: "Update mods by themselves" });
  const shared = page.getByRole("switch", { name: "Also mods that a server and its players need in the same version" });
  await expect(main).not.toBeChecked({ timeout: 10_000 });
  await expect(shared).toHaveCount(0);

  // the mod first: Automatic while the main switch is off says so, and turns it on from there
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(updateButton(page, "New Items")).toBeVisible();
  await openDetails(page, "New Items");
  const choice = details(page).getByRole("radiogroup", { name: "Updates for this mod" });
  await expect(choice.getByRole("radio", { name: "Ask me" })).toBeChecked();
  await choice.getByRole("radio", { name: "Automatic" }).click();
  await expect(details(page)).toContainText("Automatic updates are off.");
  await details(page).getByRole("button", { name: "Turn them on" }).click();

  await expect(toast(page, "New Items")).toHaveCount(0);
  await expect(page.getByTestId("update-news")).toHaveText("1 mod was updated.", { timeout: 15_000 });
  expect(await versionOf(page, "new-items")).toBe("1.1.0");
  // Weather Plus is on Ask me: it kept its version and its button
  expect(await versionOf(page, "weather-plus")).toBe("1.4.2");
  await page.getByTestId("what-changed").click();
  const entry = page.getByTestId("history-window").getByTestId("history-entry");
  await expect(entry).toContainText("New Items");
  await expect(entry).toContainText("1.0.0 → 1.1.0");
  await entry.getByRole("button", { name: "Undo" }).click();
  await expect(entry).toContainText("Undone");
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.0.0");
  await win(page).getByRole("button", { name: "Done" }).click();
  await expect(page.getByTestId("update-news")).toHaveCount(0);

  await page.evaluate(() => { location.hash = "#/settings/mods"; });
  await expect(main).toBeChecked();
  await expect(shared).not.toBeChecked();
  await page.locator(".k-toggle", { has: shared }).click();
  await expect(shared).toBeChecked();
});

test("a modpack's mod updates with the pack until the player takes it over, and Stay on keeps a version", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { pack: "Frost Pack" } } } });
  const note = row(page, "New Items").getByTestId("row-blocked");
  await expect(note).toHaveText("Updates with Frost Pack", { timeout: 10_000 });
  await expect(updateButton(page, "New Items")).toHaveCount(0);
  await expect(page.getByTestId("update-all")).toHaveText("Update all (1)");
  // the count beside the mods is what the list offers, not every newer version the check found
  await expect(page.getByTestId("play-updates-stat")).toHaveText("1 update");
  await row(page, "New Items").getByRole("button", { name: "More for New Items" }).click();
  await page.getByRole("menuitem", { name: "Manage it myself" }).click();
  await expect(updateButton(page, "New Items")).toHaveText("Update 1.1.0");

  await openDetails(page, "New Items");
  // beside the open panel the new look's row has only a mark: the button is in the panel
  const inPanel = details(page).getByTestId("row-update");
  await expect(inPanel).toHaveText("Update 1.1.0");
  await details(page).getByRole("radio", { name: "Stay on 1.0.0" }).click();
  await expect(row(page, "New Items").getByTestId("row-pin")).toContainText("Stays on 1.0.0");
  await expect(inPanel).toHaveCount(0);
  await expect(page.getByTestId("update-all")).toHaveText("Update all (1)");
  await expect(page.getByTestId("play-updates-stat")).toHaveText("1 update");
  await details(page).getByRole("radio", { name: "Ask me" }).click();
  await expect(inPanel).toBeVisible();
  await details(page).getByRole("button", { name: "Let Frost Pack manage it" }).click();
  await expect(inPanel).toHaveCount(0);
});

test("a version that needs a newer Kiln leads to the Kiln update first", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { why: "needs-newer-kiln", api: ">=0.3", kiln: "launcher" } } } });
  await row(page, "New Items").getByRole("button", { name: "Update Kiln, then the mod" }).click({ timeout: 10_000 });
  const w = page.getByTestId("kiln-window");
  await expect(w).toContainText("New Items 1.1.0 needs a newer Kiln.");
  await w.getByRole("button", { name: "Update Kiln" }).click();
  await expect(page).toHaveURL(/#\/settings#updates/);
  expect(await calls(page, "mod_updates_update")).toEqual([]);
});

test("the Nexus Mods build installs nothing: the notice and its link only", async ({ page }) => {
  await open(page, { query: "&dist=nexus" });
  await expect(row(page, "New Items").getByRole("button", { name: /Update 1\.1\.0 for New Items: open its page/ })).toBeVisible({ timeout: 10_000 });
  for (const id of ["row-update", "row-whatsnew", "row-blocked", "update-news", "update-all"]) await expect(page.getByTestId(id), id).toHaveCount(0);
  await page.locator(".k-hero, .k-d6-load").locator("button.k-mods-more").click();
  await expect(page.getByRole("menuitem").first()).toBeVisible();
  await expect(page.getByRole("menuitem", { name: "What changed" })).toHaveCount(0);
  await page.keyboard.press("Escape");
  await page.evaluate(() => { location.hash = "#/settings/mods"; });
  await expect(page.getByRole("switch", { name: "Check for mod updates once a day" })).toBeVisible();
  await expect(page.getByRole("switch", { name: "Update mods by themselves" })).toHaveCount(0);
  expect(((await install(page, "calls")) as Call[]).map((c) => c.command)).toEqual([]);
});

// ---- screenshots

/** The language, as Settings sets it (kept in the mock's settings) and at once (as tests/old-runtimes.spec.ts). */
async function language(page: Page, tag: string) {
  await page.evaluate(async (t) => {
    const api = (await import("/src/api/commands.ts")) as unknown as { appSettingsGet: () => Promise<Record<string, unknown>>; appSettingsSet: (s: unknown) => Promise<unknown> };
    await api.appSettingsSet({ ...(await api.appSettingsGet()), language: t });
    const i18n = (await import("/src/i18n/index.ts")) as unknown as { ensureLanguage: (p: string) => Promise<void>; setLanguage: (p: string) => void };
    await i18n.ensureLanguage(t);
    i18n.setLanguage(t);
    localStorage.setItem("kiln.language", t);
  }, tag);
  await expect.poll(() => page.evaluate(() => document.documentElement.lang)).toBe(tag);
}

async function shot(page: Page, name: string) {
  if (process.env.SHOTS === "0") return;
  mkdirSync(SHOTS, { recursive: true });
  await page.waitForTimeout(450); // windows scale in (k-pop)
  await page.screenshot({ path: join(SHOTS, `${name}.png`) });
}
const closeWindow = async (page: Page) => {
  await page.keyboard.press("Escape");
  await expect(win(page)).toHaveCount(0);
};
const clearToasts = (page: Page) => page.evaluate(async () => {
  const m = (await import("/src/ui/Toast.tsx")) as unknown as { useToasts: { setState: (s: unknown) => void } };
  m.useToasts.setState({ items: [] });
});

/** The rows that show every way a mod can stand: an update, one with questions, waiting for Kiln, a modpack's, old check. */
const GALLERY: Seed = {
  automatic: true,
  choices: { "kiln/big-stacks": "stay" },
  mods: {
    "kiln/new-items": { data: "changed", dataAlso: ["Solo", "Friends"] },
    "native/creative-mode": { offer: "2.4.0", sharedWithServer: true, fit: "unknown" },
    "native/hud-tweaks": { offer: "0.5.0", why: "needs-newer-kiln", api: ">=0.3", kiln: "launcher" },
    "native/fps-unlock": { offer: "2.1.0", pack: "Frost Pack" },
    "emf/beastmaster": { offer: "0.4.0", why: "no-checksum" },
  },
};

for (const look of ["classic", "new"] as const) {
  for (const lang of ["en", "de"]) {
    test(`screenshots: ${look} look, ${lang}`, async ({ page }) => {
      test.setTimeout(150_000);
      const name = (n: string) => `${look === "new" ? "dusk" : "classic"}-${lang}-${n}`;
      await open(page, { seed: GALLERY, look });
      await language(page, lang);
      const names = (n: string) => page.locator(".k-hero, .k-d6-load").getByRole("listitem").filter({ has: page.getByText(n, { exact: true }) });
      await expect(names("New Items").getByTestId("row-update")).toBeVisible({ timeout: 15_000 });
      await shot(page, name("01-list"));
      await names("New Items").scrollIntoViewIfNeeded();
      await shot(page, name("01b-list"));

      await names("New Items").getByTestId("row-whatsnew").click();
      await expect(win(page).getByTestId("update-group")).toBeVisible();
      await shot(page, name("02-whats-new"));
      await closeWindow(page);

      await page.getByTestId("update-all").click();
      await expect(win(page).getByTestId("update-group").first()).toBeVisible();
      await shot(page, name("03-update-all"));
      await closeWindow(page);

      await names("Creative Mode").getByTestId("row-whatsnew").click();
      await expect(win(page).getByTestId("update-group")).toBeVisible();
      await shot(page, name("08-questions"));
      await closeWindow(page);

      await install(page, "set", "kiln/weather-plus", { offer: "1.5.0", fail: { code: "network", message: "connection reset" } });
      await install(page, "set", "kiln/new-items", { brings: ["shared-lib"] });
      await install(page, "set", "kiln/shared-lib", { name: "Shared Library" });
      await page.getByTestId("update-all").click();
      await page.getByTestId("update-go").click();
      await expect(page.getByTestId("result-failed")).toBeVisible();
      await expect(page.getByTestId("result-ask")).toBeVisible();
      await clearToasts(page);
      await shot(page, name("04-result"));
      await closeWindow(page);

      await install(page, "set", "kiln/new-items", { brings: [] });
      await names("New Items").getByTestId("row-update").click();
      const done = toasts(page).filter({ hasText: "New Items" });
      await expect(done).toBeVisible();
      await shot(page, name("05-updated"));
      await done.locator(".k-toast-actions button").first().click();
      await expect(page.getByTestId("undo-window")).toBeVisible();
      await shot(page, name("06-undo"));
      await closeWindow(page);

      await openWhatChanged(page);
      await expect(page.getByTestId("history-entry").first()).toBeVisible();
      await shot(page, name("07-what-changed"));
      await closeWindow(page);

      await names("HUD Tweaks").getByRole("button").filter({ hasText: /Kiln/ }).click();
      await expect(page.getByTestId("kiln-window")).toBeVisible();
      await shot(page, name("09-newer-kiln"));
      await closeWindow(page);

      await install(page, "running", true);
      await clearToasts(page);
      await names("Weather Plus").getByTestId("row-whatsnew").click();
      await install(page, "set", "kiln/weather-plus", { fail: undefined });
      await page.getByTestId("update-go").click();
      await expect(names("Weather Plus").getByTestId("row-waiting")).toBeVisible();
      await shot(page, name("10-waiting"));
      await clearToasts(page);

      await names("New Items").getByRole("button", { name: "New Items", exact: true }).click();
      await expect(details(page)).toBeVisible();
      await details(page).scrollIntoViewIfNeeded();
      await shot(page, name("11-details"));

      await page.evaluate(() => { location.hash = "#/settings/mods"; });
      await expect(page.locator("#st-auto-shared")).toBeAttached();
      await page.locator("#st-auto-shared").scrollIntoViewIfNeeded();
      await shot(page, name("12-settings"));
    });
  }
}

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

  // an OK comes first, so the Undo is not taken for it
  await expect(toast(page, "New Items is now 1.1.0").locator(".k-btn")).toHaveText(["OK", "Undo"]);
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
    // (the page slides in when it opens, each part a little later than the one before: the same place twice is not yet
    // its last one)
    await page.waitForFunction(() => {
      const list = document.querySelector("ul.k-mods-list")!;
      return document.getAnimations().every((a) => a.playState === "finished" || a.effect?.getTiming().iterations === Infinity
        || !(a.effect as KeyframeEffect).target?.contains(list));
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
  const toast = (text: string) => page.locator(".k-toast").filter({ hasText: text });
  // (another mod's source did answer) what is only remembered of New Items does not count
  await expect(toast("1 mod has an update")).toBeVisible();
  await row(page, "New Items").getByRole("button", { name: "Check again" }).click();
  await expect(toast("The update check failed").filter({ hasText: "1 mod could not be checked." })).toBeVisible();
  await expect(toast("No updates found")).toHaveCount(0);
  expect(await calls(page, "mod_updates_update")).toEqual([]);

  // back online, Check again brings the button back
  await updatesMock(page, "offline", false);
  await row(page, "New Items").getByRole("button", { name: "Check again" }).click();
  await expect(updateButton(page, "New Items")).toHaveText("Update 1.1.0");
  await expect(toast("1 mod has an update").last()).toContainText("The list shows what you can update. Nothing was downloaded yet.");
  // it asks whatever is remembered (a failed check waits before the next one), and about this mod alone
  expect((await updatesMock(page, "calls") as unknown[]).at(-1)).toEqual({ refresh: true, mods: ["kiln/new-items"] });
  await expect(night).toContainText("Couldn't check");
});

/** The check found another place to update from. */
async function sourceMoved(page: Page, mod: string) {
  await updatesMock(page, "set", mod, { state: "unknown", reason: "source_conflict", candidateVersion: null });
  await page.evaluate(async () => {
    const m = (await import("/src/api/updates.ts")) as unknown as { updatesCheck: (r: unknown) => Promise<unknown> };
    await m.updatesCheck({ offline: true });
  });
}

for (const look of ["new", "classic"] as const) test(`a moved update source: Update all and the row lead to the mod's details, where it is confirmed (${look} look)`, async ({ page }) => {
  await open(page, { look });
  await expect(page.getByTestId("update-all")).toHaveAttribute("data-count", "2", { timeout: 10_000 });
  await sourceMoved(page, "new-items");
  // another check answers the same, so the row offers none
  const blocked = row(page, "New Items").getByTestId("row-blocked");
  await expect(blocked).toContainText("Couldn't check");
  await expect(blocked.getByRole("button")).toHaveText("Details");

  await page.getByTestId("update-all").click();
  const line = win(page).getByTestId("update-blocked").filter({ hasText: "The update source of New Items has moved. It has to be confirmed first." });
  await expect(line.getByRole("button")).toHaveText("Details");
  await shot(page, `source-moved-window-${look}`);
  await line.getByRole("button").click();
  await expect(win(page)).toHaveCount(0);
  await expect(details(page)).toContainText("example-org/new-items");
  await expect(details(page).getByRole("button", { name: "Check again" })).toHaveCount(0);
  await shot(page, `source-moved-details-${look}`);
  const confirms = async () => (await updatesMock(page, "calls") as { source?: unknown }[]).filter((c) => c.source);
  expect(await confirms()).toEqual([]);

  // and from the row
  await page.getByTestId("mod-details-close").click();
  await expect(details(page)).toHaveCount(0);
  await blocked.getByRole("button", { name: "Details" }).click();
  await updatesMock(page, "set", "new-items", {}); // what the check says once the yes is in
  await details(page).getByRole("button", { name: "Use the new source" }).click();
  await expect(toast(page, "The new source is accepted")).toBeVisible();
  expect(await confirms()).toEqual([{ source: { action: "confirm", kind: "kiln", id: "new-items" } }]);
  await expect(details(page).getByTestId("row-update")).toHaveText("Update 1.1.0");
  await expect(page.getByTestId("details-new-source")).toHaveCount(0);
});

test("a moved source of a mod of the Library alone can be confirmed too: a server's page leads there", async ({ page }) => {
  await open(page, { query: "&mock=ready" });
  await expect(updateButton(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await sourceMoved(page, "night-sky");
  await page.evaluate(() => { location.hash = `#/?inspect=${encodeURIComponent("kiln/night-sky")}`; });
  await expect(page.getByTestId("details-new-source")).toBeVisible();
  await expect(details(page).getByRole("radio")).toHaveCount(0);
  await updatesMock(page, "set", "night-sky", {});
  await page.getByTestId("details-new-source").click();
  await expect(toast(page, "The new source is accepted")).toBeVisible();
  await expect(details(page)).toHaveCount(0);
});

test("a download that isn't the file its page lists changes nothing, can be tried again, and links the page", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/weather-plus": { offer: "1.5.0", fail: { code: "hash_mismatch", message: "x" }, failTimes: 1 } } } });
  await updateButton(page, "Weather Plus").click({ timeout: 10_000 });
  const failed = win(page).getByTestId("result-failed");
  await expect(failed).toContainText("The download isn't the file its page lists, so nothing changed.");
  await expect(failed.getByRole("button", { name: "Open page" })).toBeVisible();
  await failed.getByRole("button", { name: "Try again" }).click();
  await expect(win(page).getByTestId("result-updated")).toContainText("Weather Plus 1.5.0");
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

test("Update all can be canceled while it works; Escape only puts its window away", async ({ page }) => {
  await open(page);
  await page.getByTestId("update-all").click({ timeout: 10_000 });
  await install(page, "slow", 1500);
  await page.getByTestId("update-go").click();
  const cancel = page.getByTestId("update-cancel");
  await expect(cancel).toBeVisible();
  // the mods say so too, and their buttons stay where they are
  await expect(updateButton(page, "New Items")).toHaveAttribute("aria-busy", "true");
  await page.keyboard.press("Escape");
  await expect(win(page)).toHaveCount(0);
  await expect(updateButton(page, "New Items")).toHaveAttribute("aria-busy", "true");
  // Update all shows the work that goes on, not a second plan
  await page.getByTestId("update-all").click();
  await expect(cancel).toBeVisible();
  await cancel.click();
  await expect(toast(page, "Canceled. Nothing was changed.")).toBeVisible();
  await expect(win(page).getByTestId("update-group")).toHaveCount(2);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");
  expect(await versionOf(page, "weather-plus")).toBe("1.4.2");
  expect(await calls(page, "mod_updates_update")).toHaveLength(1);
});

test("put away while it works, Update all still says how it ended, and two quick clicks start one update", async ({ page }) => {
  await open(page);
  await expect(updateButton(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await updateButton(page, "New Items").evaluate((b: HTMLButtonElement) => { b.click(); b.click(); });
  await expect(toast(page, "New Items is now 1.1.0")).toBeVisible();
  expect(await calls(page, "mod_updates_plan")).toHaveLength(1);
  expect(await calls(page, "mod_updates_update")).toHaveLength(1);

  await install(page, "set", "kiln/weather-plus", { fail: { code: "network", message: "connection reset" }, failTimes: 1 });
  await page.getByTestId("update-all").click();
  await install(page, "slow", 500);
  await page.getByTestId("update-go").evaluate((b: HTMLButtonElement) => { b.click(); b.click(); });
  await win(page).getByRole("button", { name: "Keep going in the background" }).click();
  await expect(win(page)).toHaveCount(0);
  await expect(page.getByTestId("result-failed")).toContainText("Weather Plus");
  expect(await calls(page, "mod_updates_update")).toHaveLength(2);
});

test("how an update ended never takes the place of a window the player has open", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/weather-plus": { offer: "1.5.0", fail: { code: "network", message: "connection reset" } } } } });
  await expect(updateButton(page, "Weather Plus")).toBeVisible({ timeout: 10_000 });
  await install(page, "slow", 700);
  await updateButton(page, "Weather Plus").click();
  await row(page, "New Items").getByTestId("row-whatsnew").click();
  await expect(win(page)).toContainText("Update New Items");
  const said = toast(page, "1 not updated");
  await expect(said).toBeVisible();
  await expect(win(page)).toContainText("Update New Items");
  await win(page).getByRole("button", { name: "Cancel" }).click();
  await said.getByRole("button", { name: "Show" }).click();
  await expect(page.getByTestId("result-failed")).toContainText("Weather Plus");
});

test("a yes is for the mod that was asked about, not for the others that update with it", async ({ page }) => {
  const asks = (candidate: string) => ({ fail: { code: "conflict", message: "other authors", detail: { reason: "authors", installed: ["ember"], candidate: [candidate] } } });
  await open(page, { seed: { mods: {
    "kiln/new-items": { together: ["kiln/weather-plus"], ...asks("mallory") }, "kiln/weather-plus": { offer: "1.5.0", together: ["kiln/new-items"], ...asks("trudy") } } } });
  await updateButton(page, "New Items").click({ timeout: 10_000 });
  await expect(win(page)).toContainText("These update together.");
  await page.getByTestId("update-go").click();
  const failed = page.getByTestId("result-failed");
  await expect(failed).toContainText("New Items now names other authors: mallory. The copy you have is by ember.");
  await failed.getByRole("button", { name: "Update anyway" }).click();
  await expect(failed).toContainText("Weather Plus now names other authors: trudy.");
  expect((await calls(page, "mod_updates_plan")).at(-1)!.args.confirmed).toEqual(["kiln/new-items"]);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");
  await failed.getByRole("button", { name: "Update anyway" }).click();
  await expect(page.getByTestId("result-updated")).toContainText("2 mods updated");
  expect((await calls(page, "mod_updates_plan")).at(-1)!.args.confirmed).toEqual(["kiln/new-items", "kiln/weather-plus"]);
});

test("Update all says how many mods Kiln can't judge, leaves them out in one click, and says there is a way back", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { fit: "unknown" }, "kiln/weather-plus": { offer: "1.5.0", fit: "unknown" }, "native/hud-tweaks": { offer: "0.5.0" } } } });
  await page.getByTestId("update-all").click({ timeout: 10_000 });
  const note = page.getByTestId("update-unknown");
  await expect(note).toContainText("Kiln can't tell whether 2 of these mods fit your game. If one doesn't work, you can go back to the version you have now.");
  await expect(page.getByTestId("update-go")).toHaveText("Update 3 mods");
  await note.getByRole("button", { name: "Leave them out" }).click();
  await expect(page.getByTestId("update-go")).toHaveText("Update 1 mod");
  await win(page).getByRole("button", { name: "Cancel" }).click();
  // one mod: the same, with the version it would go back to
  await updateButton(page, "New Items").click();
  await expect(win(page)).toContainText("If it doesn't work, you can go back to 1.0.0.");
});

test("no way back is said before the update, not after it", async ({ page }) => {
  await open(page, { seed: { keepsNone: true } });
  await updateButton(page, "New Items").click({ timeout: 10_000 });
  await expect(win(page)).toContainText("Settings keeps no earlier version, so you can't go back.");
  expect(await calls(page, "mod_updates_update")).toEqual([]);
});

test("an author's change notes are text: no markup, no link, any length and direction stays in its box", async ({ page }) => {
  const rtl = "\u202Eevil\u2066 \u05E9\u05DC\u05D5\u05DD";
  const notes = `## Fixed\n\n- **Chests** open again, see [the page](https://example.org/x)\n<img src=x onerror="window.__pwned=1"><script>window.__pwned=1</script>\n${rtl}\n${"W".repeat(5000)}\n${"line\n".repeat(3000)}`;
  await page.setViewportSize({ width: 1024, height: 640 });
  await open(page, { seed: { mods: { "kiln/new-items": { notes } } } });
  await row(page, "New Items").getByTestId("row-whatsnew").click({ timeout: 10_000 });
  const box = page.getByTestId("update-notes");
  await expect(box).toContainText("Fixed");
  await expect(box).toContainText("\u2022 Chests open again, see the page");
  await expect(box).toContainText("<img src=x onerror=");
  await expect(box.locator("*")).toHaveCount(0);
  expect(await page.evaluate(() => (window as unknown as { __pwned?: number }).__pwned)).toBeUndefined();
  const size = await box.evaluate((el) => ({ wide: el.scrollWidth - el.clientWidth, high: el.clientHeight, page: document.documentElement.scrollWidth - innerWidth }));
  expect(size.wide).toBeLessThanOrEqual(0);
  expect(size.high).toBeLessThanOrEqual(200);
  expect(size.page).toBeLessThanOrEqual(0);
  await expect(page.getByTestId("update-go")).toBeInViewport();
});

test("the keyboard keeps its place: on the button while it works, then at the mod, and back there after a window", async ({ page }) => {
  await open(page);
  await expect(updateButton(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await install(page, "slow", 400);
  await updateButton(page, "New Items").focus();
  await page.keyboard.press("Enter");
  await expect(updateButton(page, "New Items")).toHaveAttribute("aria-busy", "true");
  await expect(updateButton(page, "New Items")).toBeFocused();
  await expect(toast(page, "New Items is now 1.1.0")).toBeVisible();
  await expect(row(page, "New Items").getByRole("button", { name: "New Items", exact: true })).toBeFocused();

  // a window whose button is gone when it closes
  await install(page, "set", "kiln/weather-plus", { fit: "unknown" });
  await row(page, "Weather Plus").getByTestId("row-update").focus();
  await page.keyboard.press("Enter");
  await page.getByTestId("update-go").focus();
  await page.keyboard.press("Enter");
  await expect(toast(page, "Weather Plus is now 1.5.0")).toBeVisible();
  await expect(win(page)).toHaveCount(0);
  await expect(row(page, "Weather Plus").getByRole("button", { name: "Weather Plus", exact: true })).toBeFocused();

  // Escape in a window: back on the button that opened it
  await page.locator(".k-hero, .k-d6-load").locator("button.k-mods-more").focus();
  await openWhatChanged(page);
  await expect(page.getByTestId("history-window")).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(win(page)).toHaveCount(0);
  await expect.poll(() => page.evaluate(() => document.activeElement?.tagName)).toBe("BUTTON");
});

test("a waiting update that went in while no window was open is told when the launcher opens", async ({ page }) => {
  const mod = { kind: "kiln", id: "new-items", name: "New Items", from: { kind: "kiln", id: "new-items", version: "1.0.0", hash: "a" }, to: { kind: "kiln", id: "new-items", version: "1.1.0", hash: "b" }, switchOn: false };
  const other = { ...mod, id: "lanterns", name: "Lanterns" };
  await open(page, { seed: { notes: ["Kiln finished the update of Lanterns."], applied: [
    { state: "updated", profile: "ember-run", group: "kiln/new-items", mods: [mod], notes: [], notActivated: [], history: 7 },
    { state: "updated", profile: "ember-run", group: "kiln/lanterns", mods: [other], notes: [], notActivated: [], history: 8 },
    { state: "failed", group: "kiln/night-sky", names: ["Night Sky"], mods: ["kiln/night-sky"], error: { code: "io", message: "disk full" }, api: null }] } });
  const told = toast(page, "Updated after you closed the game: New Items 1.1.0, Lanterns 1.1.0");
  await expect(told).toBeVisible({ timeout: 10_000 });
  await expect(toast(page, "Kiln finished the update of Lanterns.")).toBeVisible();
  await expect(toast(page, "Night Sky did not update")).toBeVisible();
  // nobody clicked for it just now: it stays until it is closed, not the few seconds of an answer to a click
  await page.waitForTimeout(3500);
  await expect(told).toBeVisible();
});

test("no notice of the old kind flashes before the Update buttons", async ({ page }) => {
  await page.addInitScript(() => {
    const seen: string[] = [];
    (window as unknown as { __seen: string[] }).__seen = seen;
    new MutationObserver(() => {
      // (a mod that is only in the Library keeps the notice)
      for (const el of document.querySelectorAll('li:has(button[data-mod-key="kiln/new-items"]) .k-mod-update')) seen.push(el.outerHTML.slice(0, 200));
    }).observe(document, { childList: true, subtree: true });
    (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = { mod_updates_rows: [{ delay: 700 }], app_info: [{ delay: 300 }] };
  });
  await open(page);
  await expect(updateButton(page, "New Items")).toBeVisible({ timeout: 10_000 });
  expect(await page.evaluate(() => (window as unknown as { __seen: string[] }).__seen)).toEqual([]);
});

test("a mod that failed at the last start after its update has the way back in its row, and says who else goes back", async ({ page }) => {
  await page.addInitScript(() => { (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = {}; });
  await open(page, { seed: { mods: { "kiln/new-items": { together: ["kiln/weather-plus"] }, "kiln/weather-plus": { offer: "1.5.0", together: ["kiln/new-items"] } } } });
  await updateButton(page, "New Items").click({ timeout: 10_000 });
  await page.getByTestId("update-go").click();
  await expect(toast(page, "2 mods updated")).toBeVisible();
  const back = row(page, "New Items").getByTestId("row-goback");
  await expect(back).toHaveCount(0);
  // the game was started since, and says so in its state files
  await page.evaluate(async () => {
    const api = (await import("/src/api/commands.ts")) as unknown as { launchState: (g: string) => Promise<Record<string, unknown>>; gameList: () => Promise<{ id: string }[]> };
    const state = await api.launchState((await api.gameList())[0].id);
    const boot = state.boot as { pid: number; written: string };
    const mods = { format: 1, pid: boot.pid, written: boot.written, generation: 1, mods: [{ id: "new-items", version: "1.1.0", state: "failed", reason: "OnLoad failed" }] };
    const plans = (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans;
    plans.launch_state = Array.from({ length: 50 }, () => ({ result: { ...state, mods } }));
    (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock.emit("kiln://game", { gameId: (await api.gameList())[0].id, kind: "status" });
  });
  await expect(back).toHaveText("Go back to 1.0.0");
  await back.click();
  const undo = page.getByTestId("undo-window");
  await expect(undo).toContainText("New Items goes back to 1.0.0.");
  await expect(undo).toContainText("Weather Plus goes back to 1.4.2.");
  await page.getByTestId("undo-go").click();
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.0.0");
});

test("Automatic says at once when a mod never installs itself", async ({ page }) => {
  await open(page, { seed: { mods: { "kiln/new-items": { pack: "Frost Pack" } } } });
  await expect(row(page, "New Items").getByTestId("row-blocked")).toBeVisible({ timeout: 10_000 });
  await openDetails(page, "New Items");
  await details(page).getByRole("radio", { name: "Automatic" }).click();
  await expect(page.getByTestId("details-waits")).toHaveText("Not updated by itself: A modpack brings this mod.");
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
      await done.locator(".k-toast-undo").click();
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

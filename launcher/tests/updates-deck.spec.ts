// Mod updates on the Deck (src/modInstall/DeckUpdates.tsx and the windows in its frame, Frame.tsx), with the controller
// alone: every press is the native reader's kiln://gamepad event, as in deck.spec.ts. Browser mock:
// src/modInstall/mock.ts over src/api/mockUpdates.ts (New Items has 1.1.0 on GitHub, Weather Plus gets 1.5.0 here,
// Night Sky's answer is two days old). The last tests take pictures of every screen (SHOTS=0 skips).
import { mkdirSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Page } from "@playwright/test";

test.use({ viewport: { width: 1280, height: 800 } });

const SHOTS = process.env.SHOTS_DIR || join(import.meta.dirname, "..", "..", ".out", "launcher", "mod-updates-deck");

type Look = "new" | "classic";
type Mods = Record<string, Record<string, unknown>>;
interface Call { command: string; args: Record<string, unknown> }
interface W {
  __kilnInstallSeed: unknown;
  __kilnInstallMock: { calls: () => Call[]; running: (on: boolean) => void };
  __kilnMock: { emit: (n: string, v: unknown) => void; opened: () => string[]; calls: () => string[]; setCook: (id: string, cook: unknown) => void };
  __kilnDailyMs: number;
  __was: Element | null;
}

const WEATHER: Mods = { "kiln/weather-plus": { offer: "1.5.0" } };
const FAILS_ONCE = { fail: { code: "network", message: "connection reset" }, failTimes: 1 };

interface Open { seed?: Record<string, unknown>; mods?: Mods; look?: Look; weather?: boolean; clean?: boolean }
/** `clean`: the mock with no failed start behind it, so Home's tile tells of the updates. */
async function open(page: Page, { seed, mods, look = "new", weather = true, clean = false }: Open = {}) {
  const all = { ...seed, mods: { ...(weather ? WEATHER : {}), ...mods } };
  await page.addInitScript((s) => { (window as unknown as W).__kilnInstallSeed = s; }, all);
  await page.goto(`/?deck=steamdeck&look=${look}${clean ? "&mock=ready" : ""}#/`);
  await home(page);
}
async function home(page: Page) {
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  await expect.poll(() => focused(page)).toBe("mouth");
}

// ---------------------------------------------------------------- the controller

const emit = (page: Page, event: Record<string, unknown>) =>
  page.evaluate((e) => (window as unknown as W).__kilnMock.emit("kiln://gamepad", { ...e, device: "event9" }), event);
/** A press and release at once, as src-tauri/src/deck/gamepad.rs emits them: a press too many. */
async function tap(page: Page, button: string) {
  await emit(page, { kind: "button", button, pressed: true, repeat: false });
  await emit(page, { kind: "button", button, pressed: false, repeat: false });
  await page.waitForTimeout(60);
}
/** A press by someone who has seen what is there: right after a change these dialogs take none (src/deck/settle.ts). */
async function pad(page: Page, button: string) {
  if (["a", "x", "y"].includes(button)) await page.waitForTimeout(500);
  await tap(page, button);
}
/** A held down for `ms`. */
async function holdA(page: Page, ms: number) {
  await emit(page, { kind: "button", button: "a", pressed: true, repeat: false });
  await page.waitForTimeout(ms);
  await emit(page, { kind: "button", button: "a", pressed: false, repeat: false });
  await page.waitForTimeout(60);
}
/** The right stick held down for a moment: the reader sends its place again and again while it is held. */
async function stickDown(page: Page, ms = 500) {
  for (let held = 0; held < ms; held += 40) {
    await emit(page, { kind: "axis", axis: "ry", value: 1 });
    await page.waitForTimeout(40);
  }
  await emit(page, { kind: "axis", axis: "ry", value: 0 });
}

const focused = (page: Page) => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null);
const screen = (page: Page) => page.evaluate(() => document.querySelector("[data-deck-screen]")?.getAttribute("data-deck-screen") ?? null);
const at = (page: Page, selector: string) => page.evaluate((s) => !!document.activeElement?.matches(s), selector);
const id = (x: string) => `[data-deck-id="${x}"]`;

// (left first: a list's switches and links sit side by side, and the list can be long)
const WAYS = ["left", "down", "right", "up"] as const;
type Moves = Map<string, Map<string, string>>;
/** The first step towards a stop with a way not tried yet, over the moves seen so far. */
function towardsUntried(moves: Moves, from: string) {
  const seen = new Set([from]);
  const queue: [string, string | null][] = [[from, null]];
  for (const [stop, first] of queue) {
    for (const [way, to] of moves.get(stop) ?? []) {
      if (seen.has(to)) continue;
      seen.add(to);
      if ((moves.get(to)?.size ?? 0) < WAYS.length) return first ?? way;
      queue.push([to, first ?? way]);
    }
  }
  return null;
}
/** Until the page is done with what it was told: its next frame is drawn and nothing waits to run. */
const idle = (page: Page) => page.evaluate(() => new Promise<void>((ok) => {
  requestAnimationFrame(() => requestIdleCallback(() => ok(), { timeout: 2_000 }));
}));
/** Walks the focus to the element with the D-pad alone, trying each way from every stop it finds. Fails when none gets
 *  there: the controller cannot reach it. */
async function seek(page: Page, selector: string) {
  const here = () => page.evaluate((s) => {
    const el = document.activeElement as HTMLElement;
    el.dataset.seek ??= String(Math.random()).slice(2);
    return { stop: el.dataset.seek, found: el.matches(s) };
  }, selector);
  const moves: Moves = new Map();
  let now = await here();
  for (let step = 0; step < 250 && !now.found; step++) {
    const known = moves.get(now.stop) ?? new Map<string, string>();
    moves.set(now.stop, known);
    const way = WAYS.find((w) => !known.has(w)) ?? towardsUntried(moves, now.stop);
    if (!way) break;
    await pad(page, way);
    await idle(page);
    const next = await here();
    known.set(way, next.stop);
    now = next;
  }
  await expect.poll(() => at(page, selector), { message: `the D-pad reaches ${selector}` }).toBe(true);
}

/** RB (or LB) until that screen. Each press waits for the screen it leads to: on a busy machine that takes longer than the
 *  press, and one more press would go past it. No other screen comes: that was the last tab. */
async function tab(page: Page, name: string) {
  for (const button of ["rb", "lb"]) {
    for (let i = 0; i < 10; i++) {
      const before = await screen(page);
      if (before === name) return;
      await pad(page, button);
      const other = await page.waitForFunction((was) => {
        const now = document.querySelector("[data-deck-screen]")?.getAttribute("data-deck-screen");
        return !!now && now !== was;
      }, before, { timeout: 5_000 }).then(() => true, () => false);
      if (!other) break;
    }
  }
  await expect.poll(() => screen(page)).toBe(name);
}

// ---------------------------------------------------------------- what is on the screen

const modPage = (page: Page) => page.locator('[data-deck-dialog="mod-details"], [data-deck-dialog="home-mod-details"]');
const win = (page: Page) => page.locator('[data-deck-dialog="mod-updates"]').getByRole("dialog");
const list = (page: Page) => page.locator('[data-deck-dialog="updates"]');
const notice = (page: Page) => page.locator('[data-deck-dialog="notice"]');
const hint = (page: Page, button: string) => page.locator(`.deck-hints [data-hint="${button}"]`);
const toast = (page: Page, text: string) => page.locator(".deck-toast").filter({ hasText: text });
const modRow = (page: Page, mod: string, kind = "kiln") => page.locator(id(`mod-${kind}-${mod}`));
const onPage = (page: Page, control: string) => modPage(page).locator(id(control));

const calls = async (page: Page, command: string) =>
  (await page.evaluate(() => (window as unknown as W).__kilnInstallMock.calls())).filter((c) => c.command === command);
interface Prof { mods: Record<string, { id: string; version: string }[]> }
const versionOf = (page: Page, mod: string, kind = "kiln") => page.evaluate(async ([m, k]) => {
  const api = (await import("/src/api/commands.ts")) as unknown as { profileGet: (p: string) => Promise<unknown> };
  return ((await api.profileGet("ember-run")) as Prof).mods[k].find((x) => x.id === m)?.version ?? null;
}, [mod, kind] as const);

/** On the Mods screen, once the check has answered: the row of a mod with an update says so. */
async function modsScreen(page: Page) {
  await tab(page, "mods");
  await expect(page.locator(id("mods-update-all"))).toBeVisible({ timeout: 15_000 });
}

/** A mod's page from the Mods screen: its row, then Y. */
async function openMod(page: Page, mod: string, kind = "kiln") {
  await seek(page, id(`mod-${kind}-${mod}`));
  await pad(page, "y");
  await expect(modPage(page)).toBeVisible();
}

async function openList(page: Page) {
  await seek(page, id("home-health"));
  await pad(page, "a");
  await expect(list(page)).toBeVisible();
}

// ---------------------------------------------------------------- a mod's page

test("a mod's page: Y says what's new, A updates, Go back returns, B goes back out", async ({ page }) => {
  await open(page, { mods: { "kiln/new-items": { notes: Array.from({ length: 60 }, (_, i) => `- change ${i}`).join("\n") } } });
  await modsScreen(page);
  await expect(modRow(page, "new-items").getByTestId("deck-row-update")).toHaveText("Update 1.1.0");
  await openMod(page, "new-items");
  const update = onPage(page, "mi-update");
  await expect(update).toHaveText("Update 1.1.0");
  await expect(update).toBeFocused();
  await expect(hint(page, "a")).toContainText("Update");
  await expect(hint(page, "y")).toContainText("What's new");
  await expect(hint(page, "b")).toContainText("Close");

  await pad(page, "y");
  await expect(win(page)).toContainText("Update New Items");
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  await expect(hint(page, "b")).toContainText("Cancel");
  // long notes: the right stick scrolls them, and the focus stays on the button
  const body = win(page).locator(".deck-scroll");
  await stickDown(page);
  await expect.poll(() => body.evaluate((e) => e.scrollTop)).toBeGreaterThan(0);
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);
  await expect(update).toBeFocused();
  expect(await calls(page, "mod_updates_update")).toEqual([]);

  await pad(page, "a");
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.1.0");
  await expect(update).toHaveCount(0);
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  await expect(toast(page, "New Items is now 1.1.0")).toBeVisible();

  await expect(onPage(page, "mi-go-back")).toHaveText("Go back to 1.0.0");
  await seek(page, id("mi-go-back"));
  await pad(page, "a");
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.0.0");
  await expect(onPage(page, "mi-go-back")).toHaveCount(0);
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  // the version gone back from is not offered again
  await expect(update).toHaveCount(0);

  await pad(page, "b");
  await expect(modPage(page)).toHaveCount(0);
  await expect.poll(() => focused(page)).toBe("mod-kiln-new-items");
  await pad(page, "b");
  await home(page);
});

test("Home's mod page updates too, and B goes back to the row", async ({ page }) => {
  // (Home lists the first mods of the profile: Big Stacks is one of them)
  await open(page, { clean: true, mods: { "kiln/big-stacks": { offer: "9.0.0" } } });
  await expect(page.locator(id("home-health"))).toContainText("3 updates", { timeout: 15_000 });
  await seek(page, id("home-mod-kiln/big-stacks"));
  await pad(page, "y");
  await expect(onPage(page, "mi-update")).toBeFocused();
  await pad(page, "a");
  await expect.poll(() => versionOf(page, "big-stacks")).toBe("9.0.0");
  await expect(onPage(page, "mi-update")).toHaveCount(0);
  await expect(modPage(page).locator(":focus")).toHaveCount(1);
  await pad(page, "b");
  await expect(modPage(page)).toHaveCount(0);
  await expect.poll(() => focused(page)).toBe("home-mod-kiln/big-stacks");
  await expect(page.locator(id("home-health"))).toContainText("2 updates");
});

test("the three choices for one mod", async ({ page }) => {
  await open(page);
  await modsScreen(page);
  await openMod(page, "new-items");
  await expect(onPage(page, "mi-choice-stay")).toHaveText("Stay on 1.0.0");
  await seek(page, id("mi-choice-stay"));
  await pad(page, "a");
  await expect(onPage(page, "mi-choice-stay")).toHaveAttribute("aria-pressed", "true");
  await expect(onPage(page, "mi-update")).toHaveCount(0);
  await expect(onPage(page, "mi-choice-stay")).toBeFocused();
  await pad(page, "b");
  await expect(modRow(page, "new-items")).toContainText("Stays on 1.0.0");

  await pad(page, "y");
  await seek(page, id("mi-choice-automatic"));
  await pad(page, "a");
  await expect(modPage(page)).toContainText("Automatic updates are off.");
  await expect(onPage(page, "mi-update")).toHaveText("Update 1.1.0");
  await seek(page, id("mi-turn-on"));
  await pad(page, "a");
  await expect(onPage(page, "mi-turn-on")).toHaveCount(0);
  await expect(onPage(page, "mi-choice-automatic")).toBeFocused();
  await seek(page, id("mi-choice-ask"));
  await pad(page, "a");
  await expect(onPage(page, "mi-choice-ask")).toHaveAttribute("aria-pressed", "true");

  const mod = { what: "mod", kind: "kiln", id: "new-items" };
  expect((await calls(page, "mod_updates_set")).map((c) => c.args.change)).toEqual([
    { ...mod, choice: "stay" }, { ...mod, choice: "automatic" }, { what: "automatic", on: true }, { ...mod, choice: "ask" },
  ]);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");
});

// ---------------------------------------------------------------- the list and Update all

test("Home's count opens the list; X updates all with one switched off; B goes back step by step", async ({ page }) => {
  await open(page, { clean: true });
  const health = page.locator(id("home-health"));
  await expect(health).toContainText("2 updates", { timeout: 15_000 });
  await openList(page);
  await expect(list(page).locator(id("up-kiln/new-items"))).toContainText("1.0.0 → 1.1.0");
  await expect(list(page).locator(id("up-kiln/weather-plus"))).toContainText("1.4.2 → 1.5.0");
  await expect(list(page).locator(id("updates-all"))).toBeFocused();
  await expect(hint(page, "x")).toContainText("Update all");
  // a row says what A does, and Y what's new in it
  await seek(page, id("up-kiln/weather-plus"));
  await expect(hint(page, "a")).toContainText("Update");
  await pad(page, "y");
  await expect(win(page)).toContainText("Update Weather Plus");
  await pad(page, "b");
  await expect(list(page).locator(id("up-kiln/weather-plus"))).toBeFocused();

  await pad(page, "x");
  const go = win(page).getByTestId("update-go");
  await expect(go).toHaveText("Update 2 mods");
  await expect(go).toBeFocused();
  await seek(page, 'input[aria-label="Update Weather Plus"]');
  await expect(hint(page, "a")).toBeVisible();
  await pad(page, "a");
  await expect(win(page).getByRole("switch", { name: "Update Weather Plus" })).not.toBeChecked();
  await expect(go).toHaveText("Update 1 mod");
  await seek(page, '[data-testid="update-go"]');
  await pad(page, "a");
  await expect(win(page).getByTestId("result-updated")).toContainText("New Items 1.1.0");
  await expect(win(page).getByRole("button", { name: "Done" })).toBeFocused();
  expect(await versionOf(page, "weather-plus")).toBe("1.4.2");
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);
  await expect(list(page).locator(id("up-kiln/new-items"))).toHaveCount(0);
  await expect(list(page).locator(":focus")).toHaveCount(1);

  // the rest, from the list's own button: then there is nothing left
  await seek(page, id("updates-all"));
  await pad(page, "a");
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  await pad(page, "a");
  await expect(win(page).getByTestId("result-updated")).toContainText("Weather Plus 1.5.0");
  await pad(page, "b");
  await expect(list(page)).toContainText("There is nothing to update.");
  await expect(list(page).locator(":focus")).toHaveCount(1);
  await pad(page, "b");
  await expect(list(page)).toHaveCount(0);
  await expect(health).toContainText("0 updates");
  await expect.poll(() => focused(page)).toBe("home-health");
});

test("an update that fails says why over where it was asked for, with the focus on Try again", async ({ page }) => {
  await open(page, { clean: true, mods: { "kiln/new-items": FAILS_ONCE, "kiln/weather-plus": { offer: "1.5.0", ...FAILS_ONCE } } });
  await expect(page.locator(id("home-health"))).toContainText("2 updates", { timeout: 15_000 });
  const again = win(page).getByRole("button", { name: "Try again" });

  // from the list of updates
  await openList(page);
  await seek(page, id("up-kiln/new-items"));
  await pad(page, "a");
  await expect(win(page)).toContainText("1 not updated");
  await expect(win(page)).toContainText("The download broke off.");
  await expect(again).toBeFocused();
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);
  await expect(list(page).locator(id("up-kiln/new-items"))).toBeFocused();
  await pad(page, "b");

  // from a mod's page
  await modsScreen(page);
  await openMod(page, "weather-plus");
  await expect(onPage(page, "mi-update")).toBeFocused();
  await pad(page, "a");
  await expect(again).toBeFocused();
  await pad(page, "a");
  await expect(win(page).getByTestId("result-updated")).toContainText("Weather Plus 1.5.0");
  await expect(win(page).getByRole("button", { name: "Done" })).toBeFocused();
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);
  await expect(modPage(page).locator(":focus")).toHaveCount(1);
  expect(await versionOf(page, "weather-plus")).toBe("1.5.0");
});

test("with the game open an update waits, with Cancel on the page and in the list", async ({ page }) => {
  await open(page, { clean: true, seed: { running: true } });
  await modsScreen(page);
  await openMod(page, "new-items");
  const update = onPage(page, "mi-update");
  const waiting = modPage(page).getByTestId("deck-waiting");
  await expect(update).toBeFocused();
  await pad(page, "a");
  await expect(waiting).toContainText("Ready. It goes in when you close the game.");
  await expect(toast(page, "New Items 1.1.0 · Ready.")).toBeVisible();
  // the next press must not take back what the last one asked for, and the other way round
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  await seek(page, id("mi-cancel"));
  await pad(page, "a");
  await expect(waiting).toHaveCount(0);
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  expect(await calls(page, "mod_updates_cancel")).toHaveLength(1);
  await seek(page, id("mi-update"));
  await pad(page, "a");
  await expect(waiting).toBeVisible();
  await pad(page, "b");
  await pad(page, "b");
  await home(page);

  // the same from the list
  await openList(page);
  const row = list(page).locator(id("up-kiln/new-items"));
  await expect(row).toContainText("Ready. It goes in when you close the game.");
  await seek(page, id("up-kiln/new-items"));
  await expect(hint(page, "a")).toContainText("Cancel");
  await pad(page, "a");
  await expect(row).toContainText("1.0.0 → 1.1.0");
  await expect(row).toBeFocused();
  await pad(page, "a");
  await expect(row).toContainText("Ready.");

  // the game closes: it goes in, said once in a notice the controller closes
  await page.evaluate(() => (window as unknown as W).__kilnInstallMock.running(false));
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.1.0");
  await expect(notice(page)).toContainText("New Items 1.1.0");
  await pad(page, "b");
  await expect(notice(page)).toHaveCount(0);
  // its row is gone: the focus is on the one that took its place
  await expect(list(page).locator(id("up-kiln/weather-plus"))).toBeFocused();
});

// ---------------------------------------------------------------- what changed, Undo

test("Undo asks about changed data: keep today's, or use the data from before", async ({ page }) => {
  await open(page, { mods: { "kiln/new-items": { data: "changed" }, "kiln/weather-plus": { offer: "1.5.0", data: "changed", dataAlso: ["Solo"] } } });
  await modsScreen(page);
  await expect(page.locator(id("mods-update-all"))).toHaveText("Update all (2)");
  await seek(page, id("mods-update-all"));
  await pad(page, "a");
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  await pad(page, "a");
  await expect(win(page).getByTestId("result-updated")).toContainText("2 mods updated");
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);

  await seek(page, id("mods-what-changed"));
  await pad(page, "a");
  await expect(win(page).getByTestId("history-entry")).toHaveCount(2);
  const done = win(page).getByRole("button", { name: "Done" });
  await expect(done).toBeFocused();
  await seek(page, '[aria-label="Undo: Weather Plus"]');
  await pad(page, "a");
  const keep = win(page).getByRole("radio", { name: "Keep today's data" });
  const before = win(page).getByRole("radio", { name: /Use the data from before/ });
  await expect(keep).toBeFocused();
  await expect(win(page)).toContainText("This also changes it for Solo.");
  await seek(page, ".k-mi-pick button:nth-of-type(2)");
  await pad(page, "a");
  await expect(before).toBeChecked();
  await expect(keep).not.toBeChecked();
  await seek(page, '[data-testid="undo-go"]');
  await pad(page, "a");
  await expect.poll(() => versionOf(page, "weather-plus")).toBe("1.4.2");
  await expect(win(page)).toHaveCount(0);
  await expect.poll(() => focused(page)).toBe("mods-what-changed");

  // the other one: B leaves it, then again, keeping today's data
  await pad(page, "a");
  await expect(win(page).getByTestId("history-entry").filter({ hasText: "Weather Plus" })).toContainText("Undone");
  await expect(done).toBeFocused();
  await seek(page, '[aria-label="Undo: New Items"]');
  await pad(page, "a");
  await expect(keep).toBeFocused();
  await expect(hint(page, "b")).toContainText("Cancel");
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);
  await expect.poll(() => focused(page)).toBe("mods-what-changed");
  expect(await versionOf(page, "new-items")).toBe("1.1.0");
  await pad(page, "a");
  await seek(page, '[aria-label="Undo: New Items"]');
  await pad(page, "a");
  await expect(keep).toBeChecked();
  await seek(page, '[data-testid="undo-go"]');
  await pad(page, "a");
  await expect.poll(() => versionOf(page, "new-items")).toBe("1.0.0");
  expect((await calls(page, "mod_updates_undo")).map((c) => c.args.dataFromBefore)).toEqual([["kiln/weather-plus"], []]);
});

test("mods set to Automatic go in after the daily check, and the Mods screen says so", async ({ page }) => {
  await page.addInitScript(() => { (window as unknown as W).__kilnDailyMs = 1500; });
  await open(page, { seed: { automatic: true, choices: { "kiln/new-items": "automatic" } } });
  await expect.poll(() => versionOf(page, "new-items"), { timeout: 20_000 }).toBe("1.1.0");
  expect(await versionOf(page, "weather-plus")).toBe("1.4.2");
  await tab(page, "mods");
  await expect(page.getByTestId("update-news")).toHaveText("1 mod was updated.");
  await seek(page, id("mods-what-changed"));
  await pad(page, "a");
  await expect(win(page).getByTestId("history-entry")).toContainText("New Items");
  await pad(page, "b");
  await expect(page.getByTestId("update-news")).toHaveCount(0);
});

const NOTE = "Couldn't switch it on in the game: the disk is full.";

test("what the player has to know about an update opens with it, and stands under it in What changed", async ({ page }) => {
  await open(page, { mods: { "kiln/new-items": { note: NOTE, undoNote: "Its settings stay as they are." } } });
  await modsScreen(page);
  await openMod(page, "new-items");
  await pad(page, "a");
  await expect(win(page).getByTestId("result-updated")).toContainText(NOTE);
  await expect(win(page).getByRole("button", { name: "Done" })).toBeFocused();
  // over the page it was asked for from, and back to it
  await pad(page, "a");
  await expect(win(page)).toHaveCount(0);
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  await pad(page, "b");
  await seek(page, id("mods-what-changed"));
  await pad(page, "a");
  await expect(win(page).getByTestId("history-note")).toHaveText(NOTE);
  await seek(page, '[aria-label="Undo: New Items"]');
  await pad(page, "a");
  // a notice over the window: OK gives the focus back to it
  await expect(notice(page)).toContainText("Its settings stay as they are.");
  await expect(notice(page).getByRole("button")).toHaveCount(1);
  await pad(page, "a");
  await expect(notice(page)).toHaveCount(0);
  await expect(win(page).getByRole("button", { name: "Done" })).toBeFocused();
  await expect(win(page).getByTestId("history-note")).toHaveCount(0);
});

test("an automatic update with something to know interrupts nothing: What changed says it", async ({ page }) => {
  await page.addInitScript(() => { (window as unknown as W).__kilnDailyMs = 1500; });
  await open(page, { seed: { automatic: true, choices: { "kiln/new-items": "automatic" } }, mods: { "kiln/new-items": { note: NOTE } } });
  await expect.poll(() => versionOf(page, "new-items"), { timeout: 20_000 }).toBe("1.1.0");
  await tab(page, "mods");
  await expect(page.getByTestId("update-news")).toHaveText("1 mod was updated.");
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await seek(page, id("mods-what-changed"));
  await pad(page, "a");
  await expect(win(page).getByTestId("history-note")).toHaveText(NOTE);
});

// ---------------------------------------------------------------- a press too many

test("a press too many does nothing: a second A never updates, undoes or cancels something else", async ({ page }) => {
  await open(page, { clean: true, mods: { "kiln/big-stacks": { offer: "9.0.0" } } });
  await expect(page.locator(id("home-health"))).toContainText("3 updates", { timeout: 15_000 });
  // onto the tile, then A again and again: the list opens and nothing in it is pressed
  await seek(page, id("home-health"));
  for (let i = 0; i < 6; i++) await tap(page, "a");
  await expect(list(page)).toBeVisible();
  await expect(win(page)).toHaveCount(0);

  // X twice: Update all opens and does not start
  await pad(page, "x");
  for (let i = 0; i < 6; i++) await tap(page, "x");
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  for (let i = 0; i < 3; i++) await tap(page, "a");
  expect(await calls(page, "mod_updates_update")).toEqual([]);
  await pad(page, "b");

  // one row's update: while it works and when its row is gone, more presses update no other mod
  await seek(page, id("up-kiln/big-stacks"));
  await page.waitForTimeout(500);
  await tap(page, "a");
  await expect(hint(page, "a")).toHaveCount(0);
  for (let i = 0; i < 25 && (await list(page).locator(id("up-kiln/big-stacks")).count()); i++) await tap(page, "a");
  for (let i = 0; i < 4; i++) await tap(page, "a");
  await expect.poll(() => versionOf(page, "big-stacks")).toBe("9.0.0");
  await expect.poll(() => at(page, '[data-deck-id^="up-"]')).toBe(true);
  expect(await calls(page, "mod_updates_update")).toHaveLength(1);
  expect(await versionOf(page, "new-items")).toBe("1.0.0");
  expect(await versionOf(page, "weather-plus")).toBe("1.4.2");

  // with the game open: the row that says Cancel now is not canceled by the press after Update
  await page.evaluate(() => (window as unknown as W).__kilnInstallMock.running(true));
  await seek(page, id("up-kiln/new-items"));
  await page.waitForTimeout(500);
  await tap(page, "a");
  await expect(list(page).locator(id("up-kiln/new-items"))).toContainText("Ready.");
  for (let i = 0; i < 4; i++) await tap(page, "a");
  expect(await calls(page, "mod_updates_cancel")).toEqual([]);
});

test("Undo once: the focus goes to Done, not to the next Undo", async ({ page }) => {
  await open(page);
  await modsScreen(page);
  await seek(page, id("mods-update-all"));
  await pad(page, "a");
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  await pad(page, "a");
  await expect(win(page).getByTestId("result-updated")).toBeVisible();
  await pad(page, "b");
  // Update all is gone, and What changed stands in for it
  await expect.poll(() => focused(page)).toBe("mods-what-changed");
  await pad(page, "a");
  await seek(page, '[aria-label^="Undo: "]');
  await page.waitForTimeout(500);
  for (let i = 0; i < 6; i++) await tap(page, "a");
  await expect(win(page).getByRole("button", { name: "Done" })).toBeFocused();
  await page.waitForTimeout(500);
  expect(await calls(page, "mod_updates_undo")).toHaveLength(1);
});

test("Y and X in the list act on the row that has the focus, and on the Mods screen X is Remove only on a row", async ({ page }) => {
  await open(page, { clean: true });
  await expect(page.locator(id("home-health"))).toContainText("2 updates", { timeout: 15_000 });
  await openList(page);
  await expect(hint(page, "y")).toHaveCount(0);
  await seek(page, id("up-kiln/new-items"));
  await expect(hint(page, "y")).toContainText("What's new");
  await seek(page, id("updates-all"));
  await expect(hint(page, "y")).toHaveCount(0);
  await pad(page, "b");
  await modsScreen(page);
  await seek(page, id("mod-kiln-new-items"));
  await expect(hint(page, "x")).toContainText("Remove");
  await seek(page, id("mods-update-all"));
  await expect(hint(page, "x")).toHaveCount(0);
});

// ---------------------------------------------------------------- settings

for (const look of ["new", "classic"] as const) test(`Settings: the two switches, off at first (${look} look)`, async ({ page }) => {
  await open(page, { look });
  await tab(page, "settings");
  const main = page.locator(id("set-auto-updates"));
  const shared = page.locator(id("set-auto-shared"));
  await expect(main).toContainText("Update mods by themselves");
  await expect(main.locator(".deck-row-end")).toHaveText("Off");
  await expect(shared).toHaveCount(0);
  await seek(page, id("set-auto-updates"));
  await pad(page, "a");
  await expect(main.locator(".deck-row-end")).toHaveText("On");
  await expect(shared.locator(".deck-row-end")).toHaveText("Off");
  await seek(page, id("set-auto-shared"));
  await pad(page, "a");
  await expect(shared.locator(".deck-row-end")).toHaveText("On");
  await seek(page, id("set-auto-updates"));
  await pad(page, "a");
  await expect(shared).toHaveCount(0);
  await expect(main).toBeFocused();
  expect((await calls(page, "mod_updates_set")).map((c) => c.args.change)).toEqual([
    { what: "automatic", on: true }, { what: "sharedToo", on: true }, { what: "automatic", on: false },
  ]);
  await pad(page, "b");
  await home(page);
});

// ---------------------------------------------------------------- what cannot be updated

const BLOCKED: Mods = {
  "kiln/new-items": { why: "no-checksum", pageUrl: "https://example.org/new-items" },
  "kiln/weather-plus": { offer: "1.5.0", why: "not-premium", pageUrl: "https://example.org/weather-plus" },
  "kiln/big-stacks": { offer: "9.0.0", why: "needs-newer-kiln", kiln: "game" },
  "kiln/more-hotbars": { offer: "9.0.0", why: "needs-newer-kiln", kiln: null },
  "native/fps-unlock": { offer: "9.0.0", why: "unavailable", pageUrl: "https://example.org/fps" },
  "native/hud-tweaks": { offer: "9.0.0", why: "needs-newer-kiln", kiln: "launcher" },
  "native/creative-mode": { offer: "9.0.0", pack: "Starter Pack" },
};

test("a mod without an update says why, and its one button has the focus", async ({ page }) => {
  await open(page, { weather: false, mods: BLOCKED });
  await tab(page, "mods");
  await expect(modRow(page, "big-stacks")).toContainText("Needs a newer Kiln", { timeout: 15_000 });
  await expect(modRow(page, "night-sky")).toContainText("Couldn't check");

  const cases: { mod: string; kind?: string; says: string; also?: string; button: string | null; opens?: string }[] = [
    { mod: "new-items", says: "Kiln has no way to check the download of New Items.", button: "Open page", opens: "https://example.org/new-items" },
    { mod: "weather-plus", says: "Nexus Mods needs Premium to download Weather Plus here.", button: "Open page", opens: "https://example.org/weather-plus" },
    { mod: "fps-unlock", kind: "native", says: "can't be updated here.", button: "Open page", opens: "https://example.org/fps" },
    { mod: "more-hotbars", says: "needs a newer Kiln.", also: "No Kiln that runs it is out yet.", button: null },
    { mod: "night-sky", says: "Couldn't check Night Sky. Check again.", button: "Check again" },
  ];
  const blocked = modPage(page).getByTestId("deck-blocked");
  for (const c of cases) {
    await openMod(page, c.mod, c.kind);
    await expect(blocked).toContainText(c.says);
    if (c.also) await expect(blocked).toContainText(c.also);
    await expect(onPage(page, "mi-update")).toHaveCount(0);
    if (!c.button) await expect(blocked.getByRole("button")).toHaveCount(0);
    else {
      await expect(blocked.getByRole("button", { name: c.button })).toBeFocused();
      const before = (await page.evaluate(() => (window as unknown as W).__kilnMock.calls())).filter((x) => x === "updates_check").length;
      await pad(page, "a");
      if (c.opens) await expect.poll(() => page.evaluate(() => (window as unknown as W).__kilnMock.opened())).toContain(c.opens);
      else await expect.poll(async () => (await page.evaluate(() => (window as unknown as W).__kilnMock.calls())).filter((x) => x === "updates_check").length).toBeGreaterThan(before);
    }
    await pad(page, "b");
    await expect(modPage(page)).toHaveCount(0);
    await expect.poll(() => focused(page)).toBe(`mod-${c.kind ?? "kiln"}-${c.mod}`);
  }

  // a modpack's mod: take it over, or hand it back
  await openMod(page, "creative-mode", "native");
  await expect(modPage(page)).toContainText("Updates with Starter Pack");
  await seek(page, id("mi-manage"));
  await pad(page, "a");
  await expect(onPage(page, "mi-update")).toHaveText("Update 9.0.0");
  await expect(onPage(page, "mi-let-pack")).not.toBeFocused();
  await seek(page, id("mi-let-pack"));
  await pad(page, "a");
  await expect(onPage(page, "mi-manage")).toBeVisible();
  await expect(modPage(page).locator(":focus")).toHaveCount(1);
  await expect(onPage(page, "mi-update")).toHaveCount(0);
  expect((await calls(page, "mod_updates_manage")).map((c) => c.args.on)).toEqual([true, false]);
  await pad(page, "b");

  // Update Kiln goes where Kiln is updated
  for (const c of [{ mod: "big-stacks", kind: "kiln", to: "kiln" }, { mod: "hud-tweaks", kind: "native", to: "settings" }]) {
    await tab(page, "mods");
    await openMod(page, c.mod, c.kind);
    await expect(blocked.getByRole("button", { name: "Update Kiln" })).toBeFocused();
    await pad(page, "a");
    await expect.poll(() => screen(page)).toBe(c.to);
    await expect(modPage(page)).toHaveCount(0);
  }
});

/** The mock's check answers this about a mod from now on. */
const answers = (page: Page, mod: string, patch: Record<string, unknown>) =>
  page.evaluate(([m, p]) => (window as unknown as { __kilnUpdatesMock: { set: (id: string, patch: unknown) => void } }).__kilnUpdatesMock.set(m, p), [mod, patch] as const);
/** The check found another place to update from. */
async function sourceMoved(page: Page, mod: string) {
  await answers(page, mod, { state: "unknown", reason: "source_conflict", candidateVersion: null });
  await page.evaluate(async () => {
    const api = (await import("/src/api/updates.ts")) as unknown as { updatesCheck: (r: unknown) => Promise<unknown> };
    await api.updatesCheck({ offline: true });
  });
}

test("a mod whose update source moved: its page names the new place, and the controller says yes to it", async ({ page }) => {
  await open(page, { clean: true, weather: false });
  await sourceMoved(page, "new-items");
  await tab(page, "mods");
  await openMod(page, "new-items");
  const blocked = modPage(page).getByTestId("deck-blocked");
  await expect(blocked).toContainText("example-org/new-items");
  // a yes to a new source is not under the thumb when the page opens
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  await seek(page, id("mi-new-source"));
  await expect(hint(page, "a")).toContainText("Hold");
  // it takes a held A: a press, or two, change nothing
  await pad(page, "a");
  await tap(page, "a");
  await holdA(page, 600);
  await expect(onPage(page, "mi-new-source")).toBeVisible();
  const confirms = () => page.evaluate(() => (window as unknown as { __kilnUpdatesMock: { calls: () => { source?: unknown }[] } }).__kilnUpdatesMock.calls().filter((c) => c.source).length);
  expect(await confirms()).toBe(0);
  await answers(page, "new-items", {}); // what the check says once the yes is in
  await holdA(page, 1400);
  await expect(toast(page, "The new source is accepted")).toBeVisible();
  await expect(onPage(page, "mi-update")).toHaveText("Update 1.1.0");
  await expect(blocked).toHaveCount(0);
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  const asked = await page.evaluate(() => (window as unknown as { __kilnUpdatesMock: { calls: () => unknown[] } }).__kilnUpdatesMock.calls());
  expect(asked).toContainEqual({ source: { action: "confirm", kind: "kiln", id: "new-items" } });
});

test("a moved source in the list and in Update all: A opens the mod's page, where the button is", async ({ page }) => {
  await open(page, { clean: true });
  await expect(page.locator(id("home-health"))).toContainText("2 updates", { timeout: 15_000 });
  await sourceMoved(page, "new-items");
  await expect(page.locator(id("home-health"))).toContainText("1 update");
  await openList(page);
  const line = list(page).locator(id("up-kiln/new-items"));
  await expect(line).toContainText("The update source of New Items has moved. It has to be confirmed first.");
  await seek(page, id("up-kiln/new-items"));
  await expect(hint(page, "a")).toContainText("Details");
  await pad(page, "a");
  await expect(modPage(page)).toContainText("example-org/new-items");
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  await pad(page, "b");
  await expect(line).toBeFocused();

  await pad(page, "x");
  const blocked = win(page).getByTestId("update-blocked").filter({ hasText: "The update source of New Items has moved." });
  await expect(blocked.getByRole("button")).toHaveText("Details");
  await seek(page, '[data-testid="update-blocked"] .k-mi-actions button');
  await pad(page, "a");
  await expect(win(page)).toHaveCount(0);
  await expect(onPage(page, "mi-new-source")).toBeVisible();
  await expect(onPage(page, "mi-choice-ask")).toBeFocused();
  await pad(page, "b");
  await expect(modPage(page)).toHaveCount(0);
  await expect(list(page).locator(":focus")).toHaveCount(1);
});

test("servers that update by themselves: the notice names every one of them", async ({ page }) => {
  await page.addInitScript(() => {
    const w = window as unknown as W;
    w.__kilnInstallSeed = { servers: ["ember-isles", "hollow-lab"], choices: { "kiln/isle-guard": "automatic" } };
    w.__kilnDailyMs = 6000;
  });
  await page.goto("/?deck=steamdeck&look=new&mock=ready&servers=3#/");
  await home(page);
  // Isle Guard is on both, and 1.1.0 is out
  await page.evaluate(() => {
    const { __kilnMock: m, __kilnUpdatesMock: u } = window as unknown as {
      __kilnMock: { addLibraryMod: (kind: string, mod: unknown) => { version: string }; serverMods: { put: (rows: unknown[]) => void } };
      __kilnUpdatesMock: { source: (kind: string, id: string, repo: string, version: string) => void };
    };
    const mod = { id: "isle-guard", name: "Isle Guard", side: "server", clients: "none" };
    const source = m.addLibraryMod("kiln", { ...mod, version: "1.0.0" });
    m.addLibraryMod("kiln", { ...mod, version: "1.1.0" });
    u.source("kiln", "isle-guard", "example-org/isle-guard", "1.1.0");
    m.serverMods.put([{ id: "isle-guard", name: "Isle Guard", version: "1.0.0", folder: "isle-guard", enabled: true, source, clients: "none", state: null, kind: "kiln" }]);
  });
  const said = toast(page, "Mods updated by themselves on 2 servers.");
  await expect(said).toContainText("Ember Isles, Hollow Lab", { timeout: 30_000 });
  const box = (await said.boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(1280);
  if (process.env.SHOTS !== "0") {
    mkdirSync(SHOTS, { recursive: true });
    await page.waitForTimeout(400);
    await page.screenshot({ path: join(SHOTS, "servers-updated.png") });
  }
});

test("nothing to update: no badge, no button, and Home's count leads to Mods", async ({ page }) => {
  await open(page, { clean: true, weather: false, mods: { "kiln/new-items": { why: "not-newer" }, "kiln/big-stacks": { offer: "9.0.0", why: "needs-newer-kiln" } } });
  await tab(page, "mods");
  await expect(modRow(page, "big-stacks")).toContainText("Needs a newer Kiln", { timeout: 15_000 });
  await expect(page.locator(id("mods-update-all"))).toHaveCount(0);
  await expect(page.locator(id("mods-what-changed"))).toHaveCount(0);
  await expect(page.getByTestId("deck-row-update")).toHaveCount(0);
  await openMod(page, "new-items");
  await expect(onPage(page, "mi-choice-ask")).toBeVisible();
  await expect(onPage(page, "mi-update")).toHaveCount(0);
  await expect(modPage(page).getByTestId("deck-blocked")).toHaveCount(0);
  await expect(hint(page, "y")).toHaveCount(0);
  await pad(page, "b");
  await pad(page, "b");
  await home(page);
  await expect(page.locator(id("home-health"))).toContainText("0 updates");
  await seek(page, id("home-health"));
  await pad(page, "a");
  await expect.poll(() => screen(page)).toBe("mods");
  await expect(list(page)).toHaveCount(0);
});

test("after a failed start Home's tile tells of that, and leads to Mods as before", async ({ page }) => {
  await open(page);
  await tab(page, "mods");
  await expect(page.locator(id("mods-update-all"))).toHaveText("Update all (2)", { timeout: 15_000 });
  await tab(page, "home");
  await expect(page.locator(id("home-health"))).toContainText("1 failed");
  await seek(page, id("home-health"));
  await pad(page, "a");
  await expect.poll(() => screen(page)).toBe("mods");
  await expect(list(page)).toHaveCount(0);
});

// ---------------------------------------------------------------- many mods, the Classic look

test("300 mods: the list, Update all and the result work with the controller", async ({ page }) => {
  test.setTimeout(150_000);
  const many = Array.from({ length: 300 }, (_, i) => `big-${String(i).padStart(3, "0")}`);
  // the mock keeps its profiles and Library across a reload, so the mods can be written into them
  await page.addInitScript(() => sessionStorage.setItem("kiln.mock.persist", "1"));
  await open(page, { clean: true, mods: Object.fromEntries(many.map((m) => [`kiln/${m}`, { offer: "9.0.0", name: `Big Mod ${m.slice(4)}` }])) });
  // written before the reloaded app reads them: it saves its state after every command, over anything written sooner
  await page.addInitScript((ids) => {
    const key = Object.keys(sessionStorage).find((k) => k.startsWith("kiln.mock.state:") && !k.endsWith(":starts"))!;
    const state = JSON.parse(sessionStorage.getItem(key)!) as {
      profiles: [string, { mods: { kiln: { id: string }[] } }][]; library: { kind: string; id: string }[];
    };
    const profile = state.profiles.find(([p]) => p === "ember-run")![1];
    const entry = JSON.stringify(state.library.find((e) => e.kind === "kiln" && e.id === "weather-plus"));
    const have = profile.mods.kiln.find((m) => m.id === "weather-plus")!;
    for (const mod of ids) {
      state.library.push(JSON.parse(entry.replaceAll("weather-plus", mod).replaceAll("Weather Plus", `Big Mod ${mod.slice(4)}`)));
      profile.mods.kiln.push({ ...have, id: mod });
    }
    sessionStorage.setItem(key, JSON.stringify(state));
  }, many);
  await page.reload();
  await home(page);
  await expect(page.locator(id("home-health"))).toContainText("302 updates", { timeout: 20_000 });
  await openList(page);
  await expect(list(page).locator('[data-deck-id^="up-"]')).toHaveCount(302);
  await expect(list(page).locator(id("updates-all"))).toHaveText("Update all (302)");
  await expect(list(page).locator(id("updates-all"))).toBeFocused();
  const rows = list(page).locator(".deck-scroll");
  await pad(page, "up");
  await expect.poll(() => at(page, '[data-deck-id^="up-"]')).toBe(true);
  const from = await rows.evaluate((e) => e.scrollTop);
  for (let i = 0; i < 8; i++) await pad(page, "up");
  await expect.poll(() => rows.evaluate((e) => e.scrollTop)).toBeLessThan(from);
  await pad(page, "x");
  await expect(win(page).getByTestId("update-group")).toHaveCount(302, { timeout: 20_000 });
  await expect(win(page).getByTestId("update-go")).toHaveText("Update 302 mods");
  await expect(win(page).getByTestId("update-go")).toBeFocused();
  const body = win(page).locator(".deck-scroll");
  await stickDown(page);
  await expect.poll(() => body.evaluate((e) => e.scrollTop)).toBeGreaterThan(0);
  // switch one off: from there X updates the rest, without walking back down the list
  await seek(page, ".k-toggle input");
  await pad(page, "a");
  await expect(win(page).getByTestId("update-go")).toHaveText("Update 301 mods");
  await expect(hint(page, "x")).toContainText("Update 301 mods");
  await pad(page, "x");
  await expect(win(page).getByTestId("result-updated")).toContainText("301 mods updated", { timeout: 60_000 });
  await expect(win(page).getByRole("button", { name: "Done" })).toBeFocused();
  await pad(page, "b");
  await expect(win(page)).toHaveCount(0);
  await expect(list(page).locator('[data-deck-id^="up-"]')).toHaveCount(1);
  await pad(page, "b");
  await expect(list(page)).toHaveCount(0);
});

test("Classic look: Y keeps Cook again where it has it, and the selection menu reaches that mod's page", async ({ page }) => {
  await open(page, { look: "classic" });
  await modsScreen(page);
  await expect(modRow(page, "weather-plus").getByTestId("deck-row-update")).toHaveText("Update 1.5.0");
  await seek(page, id("mod-kiln-weather-plus"));
  await expect(hint(page, "y")).toContainText("Details");
  await pad(page, "y");
  await expect(onPage(page, "mi-update")).toBeFocused();
  await pad(page, "b");
  await expect.poll(() => focused(page)).toBe("mod-kiln-weather-plus");

  // New Items has something to cook (as cook.spec.ts sets it up): its Y is "Cook again"
  await page.evaluate(() => {
    const mock = (window as unknown as W).__kilnMock;
    mock.setCook("new-items", { reason: null });
    mock.emit("kiln://game", { gameId: "client-steam", kind: "status" });
  });
  await seek(page, id("mod-kiln-new-items"));
  await expect(hint(page, "y")).toContainText("Cook again");
  await pad(page, "lt");
  await pad(page, "rt");
  await seek(page, id("sel-details"));
  await pad(page, "a");
  await expect(onPage(page, "mi-update")).toHaveText("Update 1.1.0");
  await expect(onPage(page, "mi-update")).toBeFocused();
  await pad(page, "b");
  await expect(modPage(page)).toHaveCount(0);
  await expect.poll(() => focused(page)).toBe("mod-kiln-new-items");
});

// ---------------------------------------------------------------- pictures

/** Every way a mod can stand, so each screen has something on it. */
const GALLERY: Mods = {
  "kiln/new-items": { data: "changed", dataAlso: ["Solo"], notes: "## 1.1.0\n\n- Bronze tools craft faster.\n- New: a copper lantern.\n- Fixed the anvil's sound." },
  "kiln/weather-plus": { offer: "1.5.0", fail: { code: "network", message: "connection reset" }, failTimes: 1 },
  "kiln/big-stacks": { offer: "9.0.0", why: "needs-newer-kiln", kiln: "game" },
  "kiln/shared-lib": { name: "Shared Library" },
  "native/creative-mode": { offer: "9.0.0", pack: "Starter Pack" },
  "native/hud-tweaks": { offer: "2.0.0", brings: ["shared-lib"] },
  "native/free-cam": { offer: "2.0.0", fit: "unknown", sharedWithServer: true, dataTooBig: true },
};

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

// (the languages with the longest words at the Deck's own size)
for (const [width, height, tag] of [[1280, 800, "en"], [1280, 800, "de"], [1280, 800, "fr"], [1280, 800, "ru"], [1920, 1080, "en"], [1920, 1080, "de"]] as const) {
  test(`pictures of every screen, ${width}x${height}, ${tag}`, async ({ page }) => {
    test.skip(process.env.SHOTS === "0");
    test.setTimeout(150_000);
    await page.setViewportSize({ width, height });
    let n = 0;
    const shot = async (name: string) => {
      mkdirSync(SHOTS, { recursive: true });
      await page.waitForTimeout(450); // dialogs rise in
      await page.screenshot({ path: join(SHOTS, `${width}-${tag}-${String(++n).padStart(2, "0")}-${name}.png`) });
    };
    const closeWindow = async () => {
      await pad(page, "b");
      await expect(win(page)).toHaveCount(0);
    };
    const closePage = async () => {
      await pad(page, "b");
      await expect(modPage(page)).toHaveCount(0);
    };
    await open(page, { clean: true, weather: false, mods: GALLERY });
    await language(page, tag);

    await expect(page.locator(id("home-health"))).toContainText("4", { timeout: 15_000 });
    await shot("home");
    await modsScreen(page);
    await shot("mods");
    await openMod(page, "new-items");
    await shot("page-offer");
    await pad(page, "y");
    await expect(win(page).getByTestId("update-go")).toBeFocused();
    await shot("whats-new");
    await closeWindow();
    await closePage();
    await openMod(page, "big-stacks");
    await shot("page-needs-newer-kiln");
    await closePage();
    await openMod(page, "creative-mode", "native");
    await shot("page-modpack");
    await closePage();

    await tab(page, "home");
    await openList(page);
    await shot("list");
    await pad(page, "x");
    await expect(win(page).getByTestId("update-go")).toBeVisible();
    await shot("update-all");
    await stickDown(page, 900);
    await shot("update-all-end");
    await pad(page, "x");
    await expect(win(page).getByTestId("result-failed")).toBeVisible();
    await shot("result");
    await stickDown(page, 900);
    await shot("result-end");
    await closeWindow();
    await shot("list-after");
    await pad(page, "b");

    await modsScreen(page);
    await seek(page, id("mods-what-changed"));
    await pad(page, "a");
    await expect(win(page).getByTestId("history-entry").first()).toBeVisible();
    await shot("what-changed");
    await seek(page, '[aria-label$="New Items"]');
    await pad(page, "a");
    await expect(win(page).getByTestId("undo-window")).toBeVisible();
    await shot("undo");
    await seek(page, ".k-mi-pick button:nth-of-type(2)");
    await pad(page, "a");
    await seek(page, '[data-testid="undo-go"]');
    await shot("undo-other-data");
    await closeWindow();

    await page.evaluate(() => (window as unknown as W).__kilnInstallMock.running(true));
    await openMod(page, "weather-plus");
    await pad(page, "a");
    await expect(modPage(page).getByTestId("deck-waiting")).toBeVisible();
    await shot("page-waiting");
    await closePage();

    await tab(page, "settings");
    await seek(page, id("set-auto-updates"));
    await pad(page, "a");
    await expect(page.locator(id("set-auto-shared"))).toBeVisible();
    await shot("settings");

    await sourceMoved(page, "new-items");
    await tab(page, "mods");
    await openMod(page, "new-items");
    await shot("page-new-source");
    await closePage();
    await tab(page, "home");
    await openList(page);
    await shot("list-new-source");
  });
}

test("pictures of a mod's page, Classic look", async ({ page }) => {
  test.skip(process.env.SHOTS === "0");
  await open(page, { look: "classic", clean: true, mods: GALLERY });
  await modsScreen(page);
  mkdirSync(SHOTS, { recursive: true });
  await page.waitForTimeout(450);
  await page.screenshot({ path: join(SHOTS, "classic-1280-en-mods.png") });
  await openMod(page, "weather-plus");
  await page.waitForTimeout(450);
  await page.screenshot({ path: join(SHOTS, "classic-1280-en-page.png") });
});

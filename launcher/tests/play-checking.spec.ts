// (0.2.0-dev.33.17, HTR) The launcher's first seconds, before the game's status is read (browser mock): game_status waits
// for a gate from its first call, as a slow disk makes it wait 3-5 s. HTR's screenshot: Hearth Dusk's Play card, "Checking
// the game." over a disabled "Install Kiln" the whole time, with Kiln installed (pages/PlayPage.tsx, shell/playWord.ts).
// Every look says it is checking then, with nothing to install: Hearth Dusk (its "…" menu too), Hearth Dusk with compact
// rows, Classic Hearth (its Play door and Kiln fact) and the Deck's Home. Install Kiln shows only once the status says
// Kiln is not in the game, and a status that could not be read is not "not installed" either.
// SHOTS_DIR: where the screenshots go (SHOTS=0 skips them).
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

const SHOTS = process.env.SHOTS_DIR || join(import.meta.dirname, "..", "..", ".out", "launcher", "shots");
const G = "client-steam";
const READ_FAILED = { code: "io", message: "Could not read the game folder (test)." };

async function shot(page: Page, name: string) {
  if (process.env.SHOTS === "0") return;
  mkdirSync(SHOTS, { recursive: true });
  await page.waitForTimeout(300);
  await page.screenshot({ path: join(SHOTS, `mock-checking-${name}.png`) });
}

/** game_status waits for the "status" gate from its first call (every call until then); `answer` replaces what it then
 *  answers: another status, or an error. `launchState`: launch_state (the last boot.json, read on its own) waits too. */
async function holdStatus(page: Page, answer: { result?: unknown; error?: unknown; gate?: string | null; launchState?: boolean } = {}) {
  await page.addInitScript((a) => {
    const plan = { ...(a.gate === null ? {} : { gate: "status" }), ...(a.result ? { result: a.result } : {}), ...(a.error ? { error: a.error } : {}) };
    const plans: Record<string, unknown[]> = { game_status: Array.from({ length: 40 }, () => ({ ...plan })) };
    if (a.launchState) plans.launch_state = Array.from({ length: 40 }, () => ({ gate: "status" }));
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = plans;
  }, answer);
}
const release = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: { openGate: (g: string) => void } }).__kilnMock.openGate("status"));
const open = async (page: Page, query: string) => {
  await page.goto(`/${query}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
};
/** This game's status with Kiln not in it (read once from a first, unheld page at another address: the test's own
 *  address then loads anew, with the held status). */
async function notInstalled(page: Page) {
  await open(page, "?probe=status");
  return page.evaluate(async (g) => {
    const s = await (await import("/src/api/commands.ts")).gameStatus(g);
    return { ...s, runtime: { installed: false, receipt: null, proxy: null, modified: [], upgradeAvailable: null } };
  }, G);
}

const playBtn = (page: Page) => page.getByTestId("newlook-play-btn");
/** No button anywhere says Install while the status is not known. */
async function noInstall(page: Page) {
  await expect(page.getByRole("button", { name: /Install/ })).toHaveCount(0);
  await expect(page.getByText("Install Kiln", { exact: true })).toHaveCount(0);
}

test("Hearth Dusk: Checking…, disabled, while the game is read; nothing to install in the … menu; then Play", async ({ page }) => {
  await holdStatus(page);
  await open(page, "?lookChoice=new");
  await expect(playBtn(page)).toHaveText("Checking…");
  await expect(playBtn(page)).toBeDisabled();
  await expect(page.locator(".k-d6-setup-status")).toHaveText("Checking the game.");
  await noInstall(page);
  await shot(page, "dusk-loading");
  await page.getByRole("button", { name: "Launch options" }).click();
  const menu = page.getByRole("menu");
  await expect(menu).toBeVisible();
  await expect(menu.getByRole("menuitem", { name: /Install/ })).toHaveCount(0);
  await shot(page, "dusk-loading-menu");
  await page.keyboard.press("Escape");
  await expect(menu).toHaveCount(0);
  await release(page);
  await expect(playBtn(page)).toHaveText("Play");
  await expect(playBtn(page)).toBeEnabled();
  await expect(page.locator(".k-d6-setup-status")).toHaveCount(0);
  await expect(page.locator(".k-d6-load")).toBeVisible();
  await shot(page, "dusk-loaded");
});

test("Hearth Dusk with compact rows: the same Checking… first", async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem("kiln.modDensity", "compact"));
  await holdStatus(page);
  await open(page, "?lookChoice=new");
  await expect(playBtn(page)).toHaveText("Checking…");
  await expect(playBtn(page)).toBeDisabled();
  await noInstall(page);
  await shot(page, "compact-loading");
  await release(page);
  await expect(playBtn(page)).toHaveText("Play");
  await expect(page.locator('.k-mods[data-density="compact"]')).toBeVisible();
  await shot(page, "compact-loaded");
});

// (33.17 review) the Kiln row beside Play shows during a start too: a page loaded again while Steam starts the game (its
// web process ended; the backend keeps the start) is in that start before game_status answers. It said Not installed
// then, and a click on it opened the install.
test("Hearth Dusk, the page loaded again during a start: the Kiln row says Checking… and opens the Kiln page, never the install", async ({ page }) => {
  test.setTimeout(90_000);
  // the backend keeps its starts over the reload (kiln.mock.persist); game_status is held only on the page loaded again
  await page.addInitScript(() => {
    sessionStorage.setItem("kiln.mock.persist", "1");
    if (sessionStorage.getItem("kiln.test.holdStatus"))
      (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = { game_status: Array.from({ length: 40 }, () => ({ gate: "status" })) };
  });
  await open(page, "?lookChoice=new");
  await page.evaluate(() => (window as unknown as { __kilnMock: { scriptStart: (o: unknown) => void } }).__kilnMock.scriptStart({ scale: 0.05, noProcess: true }));
  // a Vanilla start ("…" > Vanilla): the backend follows it while it waits for Steam, and the page loaded again takes the
  // wait over (vanilla-guard.spec.ts); the mock's start with the profile goes on to its boot steps without a game
  await page.getByRole("button", { name: "Launch options" }).click();
  await page.getByRole("menuitem", { name: "Vanilla", exact: true }).click();
  await page.getByRole("dialog", { name: "Play vanilla once" }).getByRole("button", { name: "Play vanilla" }).click();
  await expect(page.getByRole("button", { name: "Stop waiting" })).toBeVisible({ timeout: 15_000 });
  await page.evaluate(() => sessionStorage.setItem("kiln.test.holdStatus", "1"));
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("button", { name: "Stop waiting" })).toBeVisible({ timeout: 10_000 });
  const kilnRow = page.locator(".k-d6-stats .k-d6-stat-btn").first();
  await expect(kilnRow.locator(".k-d6-stat-val")).toHaveText("Checking…");
  await noInstall(page);
  await expect(page.getByText("Not installed", { exact: true })).toHaveCount(0);
  await shot(page, "dusk-start-reload");
  await kilnRow.click();
  await expect(page).toHaveURL(/#\/runtime/);
  await expect(page.getByRole("dialog")).toHaveCount(0);
});

// (33.17 review) Hearth Dusk's header Play (every page but Play; it has no fire) said Install, enabled, while the status
// loaded: a click opened the install with Kiln in the game
test("Hearth Dusk's header Play on another page: Play, disabled, while the game is read; then Play", async ({ page }) => {
  await holdStatus(page);
  await page.goto("/?lookChoice=new#/saves");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const head = page.locator(".k-nl-head-play");
  await expect(head).toHaveText("Play");
  await expect(head).toBeDisabled();
  await noInstall(page);
  await shot(page, "dusk-head-loading");
  await release(page);
  await expect(head).toHaveText("Play");
  await expect(head).toBeEnabled();
});

test("Hearth Dusk's header Play, Kiln not in the game: Install once the status says so", async ({ page }) => {
  const status = await notInstalled(page);
  await holdStatus(page, { result: status });
  await page.goto("/?lookChoice=new#/saves");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const head = page.locator(".k-nl-head-play");
  await expect(head).toHaveText("Play");
  await expect(head).toBeDisabled();
  await noInstall(page);
  await release(page);
  await expect(head).toHaveText("Install");
  await expect(head).toBeEnabled();
});

test("Classic Hearth: the Play door says Checking the game and the Kiln fact Checking…, then Play and the version", async ({ page }) => {
  // the last boot's Kiln (launch_state) names a version on its own: held too, as a slow disk holds both
  await holdStatus(page, { launchState: true });
  await open(page, "");
  const door = page.locator(".k-door");
  await expect(door).toBeDisabled();
  await expect(door.locator(".k-door-word")).toHaveText("Play");
  await expect(door.locator(".k-door-sub")).toHaveText("Checking the game");
  await expect(page.locator(".k-hero-say")).toHaveText("Checking the game.");
  const kilnFact = page.locator(".k-hero-facts > div").first().locator("dd");
  await expect(kilnFact).toHaveText("Checking…");
  await noInstall(page);
  await expect(page.getByText("Not installed", { exact: true })).toHaveCount(0);
  await shot(page, "classic-loading");
  await release(page);
  await expect(door).toHaveAccessibleName("Play Ember run");
  await expect(door).toBeEnabled();
  await expect(kilnFact).not.toHaveText("Checking…");
  await expect(kilnFact).not.toHaveText("Not installed");
  await shot(page, "classic-loaded");
});

test("the Deck's Home: Play, Checking the game, while the game is read", async ({ page }) => {
  await holdStatus(page);
  await page.goto("/?deck=steamdeck#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  const mouth = page.locator(".deck-mouth");
  await expect(mouth).toHaveAccessibleName(/^Play/);
  await expect(mouth).toHaveAttribute("aria-disabled", "true");
  await expect(mouth).not.toHaveAccessibleName(/Install/);
  await shot(page, "deck-loading");
  await release(page);
  await expect(mouth).toHaveAccessibleName("Play");
  await expect(mouth).not.toHaveAttribute("aria-disabled", "true");
});

test("Hearth Dusk, Kiln not in the game: Checking… first, then Install Kiln", async ({ page }) => {
  const status = await notInstalled(page);
  await holdStatus(page, { result: status });
  await open(page, "?lookChoice=new");
  await expect(playBtn(page)).toHaveText("Checking…");
  await expect(playBtn(page)).toBeDisabled();
  await noInstall(page);
  await release(page);
  await expect(playBtn(page)).toHaveText("Install Kiln");
  await expect(playBtn(page)).toBeEnabled();
  await expect(page.locator(".k-d6-setup-status")).toHaveText("Kiln is not in this game yet.");
  await expect(page.getByRole("button", { name: "Play vanilla" })).toBeVisible();
  await shot(page, "dusk-not-installed");
});

test("Classic Hearth, Kiln not in the game: Install once the status says so", async ({ page }) => {
  const status = await notInstalled(page);
  await holdStatus(page, { result: status });
  await open(page, "");
  const door = page.locator(".k-door");
  await expect(door.locator(".k-door-sub")).toHaveText("Checking the game");
  await noInstall(page);
  await release(page);
  await expect(door.locator(".k-door-word")).toHaveText("Install");
  await expect(door).toBeEnabled();
  await expect(page.locator(".k-hero-once").getByRole("button", { name: "Install Kiln" })).toBeVisible();
  await expect(page.locator(".k-hero-say")).toHaveText("Kiln is not in this game yet.");
  await shot(page, "classic-not-installed");
});

test("a status that could not be read is not 'not installed': Play stays off and the error is said", async ({ page }) => {
  await holdStatus(page, { error: READ_FAILED, gate: null });
  await open(page, "?lookChoice=new");
  // TanStack Query tries three more times (about 7 s) before the error shows; it says Checking… meanwhile
  await expect(page.locator(".k-d6-setup-status")).toHaveText(READ_FAILED.message, { timeout: 25_000 });
  await expect(playBtn(page)).toHaveText("Play");
  await expect(playBtn(page)).toBeDisabled();
  await noInstall(page);
  await shot(page, "dusk-unread");
});

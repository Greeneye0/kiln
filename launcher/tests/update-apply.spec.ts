// The launcher update in one click (browser mock; shell/UpdateNotice.tsx, shell/updateApply.ts): Update, then the
// launcher restarts by itself after a short countdown (Later, Escape or the header word stop it), unless the game runs
// or starts or Pack Studio or an editor has unsaved work (it says why and the player restarts); after the restart the
// Kiln runtime it ships goes into the closed game by itself, once (the ordinary install, a toast); any other runtime
// stays a manual offer. And the success strip and manual details from the first status on, also
// before the game's status has loaded (a player's report on 30.3: the notice had no Update game until a poll the
// unfocused window never sent).
import { expect, test, type Page } from "@playwright/test";

const BUNDLE = "0.2.0-dev+20261104.0f1ffa6"; // a runtime bundle the mock has

async function open(page: Page, query = "", delayMs = 1500) {
  await page.addInitScript((ms) => { (window as unknown as { __kilnRestartDelayMs: number }).__kilnRestartDelayMs = ms; }, delayMs);
  await page.goto(`/${query}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

const mock = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnUpdateMock: Record<string, (...x: unknown[]) => unknown> }).__kilnUpdateMock[f as string](...(a as unknown[])), [fn, args] as const);
const game = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Record<string, (...x: unknown[]) => unknown> }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const);
const calls = (page: Page) => mock(page, "calls") as Promise<string[]>;
const restarts = async (page: Page) => (await calls(page)).filter((c) => c === "update_restart").length;
/** Marks unsaved work the way Pack Studio's drafts and the editors do (shell/unsaved.ts), or clears it. */
const unsaved = (page: Page, kind: "studio" | "editor" | null) =>
  page.evaluate(async (k) => { (await import("/src/shell/unsaved.ts")).setUnsaved("test", k); }, kind);
const toastOk = (page: Page) => page.locator(".k-toast", { hasText: `Kiln ${BUNDLE} installed` });

async function expectSuccessStrip(page: Page, version: string) {
  const strip = page.getByTestId("live-update-strip");
  await expect(strip).toContainText(`Updated to Kiln ${version}`);
  await expect(strip.getByRole("button", { name: "OK" })).toBeVisible();
  await expect(page.getByRole("dialog", { name: /^Updated to / })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Launcher update: Updated" })).toHaveAttribute("aria-expanded", "false");
}

async function updateNow(page: Page) {
  await mock(page, "offer", "0.2.0-dev.43");
  // Click the live strip's Update action rather than the transient offer popover so heavy worker load cannot lose the
  // click to the 2 s offer-absorption flight.
  await page.getByTestId("live-update-action").click();
  return expectReadyStrip(page);
}

async function expectReadyStrip(page: Page) {
  const strip = page.getByTestId("live-update-strip").filter({ has: page.getByRole("button", { name: "Update & Restart" }) });
  await expect(strip).toBeVisible({ timeout: 8000 });
  await expect(page.getByRole("dialog", { name: "Ready to restart" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Launcher update: Restart" })).toHaveAttribute("aria-expanded", "false");
  return strip;
}

async function showRestartDetails(page: Page) {
  await page.getByRole("button", { name: "Launcher update: Restart", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Ready to restart" });
  await expect(dialog).toBeVisible();
  return dialog;
}

test("one click: Update, the launcher restarts by itself, and its Kiln goes into the closed game", async ({ page }) => {
  await page.addInitScript(() => {
    (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = { runtime_install: [{ gate: "install" }] };
  });
  await open(page);
  await game(page, "setUpgradeAvailable", BUNDLE);
  const ready = await updateNow(page);
  await expect(ready.getByTestId("update-restart-in")).toHaveText(/^Restarting by itself in [12] s$/);
  await expectSuccessStrip(page, "0.2.0-dev.43");
  await expect(ready).toHaveCount(0);
  await game(page, "openGate", "install");
  await expect(toastOk(page)).toContainText("It came with the launcher update to 0.2.0-dev.43.", { timeout: 15_000 });
  await expect(page.locator(".k-upd")).toHaveCount(0);
  expect(await game(page, "installs")).toEqual([BUNDLE]);
  expect((await calls(page)).filter((c) => ["update_install", "update_restart", "update_ack"].includes(c))).toEqual(["update_install", "update_restart", "update_ack"]);
});

// Freeze time before the ready event so a slow worker can never run out the clock mid-click.
async function readyWithClock(page: Page) {
  await open(page, "", 5000);
  const start = Date.now();
  await page.clock.install({ time: new Date(start) });
  await page.clock.pauseAt(new Date(start + 60_000));
  await mock(page, "set", { phase: "ready", ready: { version: "0.2.0-dev.43", source: "frostdev.io", installed: true } });
  const strip = await expectReadyStrip(page);
  await expect(strip.getByTestId("update-restart-in")).toHaveText("Restarting by itself in 5 s");
  return strip;
}

test("a task pauses both restart controls and the bar shows a fresh countdown when it completes", async ({ page }) => {
  const ready = await readyWithClock(page);
  const action = ready.getByRole("button", { name: "Update & Restart" });
  const task = (state: "running" | "done") => page.evaluate(async (state) => {
    const { useTasks } = await import("/src/ui/TaskProgress.tsx");
    useTasks.getState().upsert({
      id: "restart-test", kind: "pack_build", title: "Save pack", state, progress: null,
      message: null, started: new Date().toISOString(), finished: state === "done" ? new Date().toISOString() : null,
    });
  }, state);
  await page.clock.fastForward(2000);
  await expect(ready.getByTestId("update-restart-in")).toHaveText("Restarting by itself in 3 s");
  await task("running");
  await expect(ready.getByTestId("update-restart-why")).toHaveText("Waiting for Save pack");
  await expect(action).toBeDisabled();
  await page.clock.runFor(7000);
  expect(await restarts(page)).toBe(0);
  await task("done");
  await expect(action).toBeEnabled();
  await expect(ready.getByTestId("update-restart-why")).toHaveCount(0);
  await expect(ready.getByTestId("update-restart-in")).toHaveText("Restarting by itself in 5 s");
  // The mock dispatches the restart through a 30 ms IPC timer after the five seconds.
  await page.clock.runFor(5100);
  await expect.poll(() => restarts(page)).toBe(1);
});

test("Later stops the restart by itself; Restart still restarts", async ({ page }) => {
  const ready = await readyWithClock(page);
  await ready.getByRole("button", { name: "Later" }).click();
  await page.clock.runFor(7000);
  expect(await restarts(page)).toBe(0);
  await expect(ready).toHaveCount(0);
  const details = await showRestartDetails(page);
  await expect(details.getByTestId("update-restart-in")).toHaveCount(0);
  await page.clock.resume();
  await details.getByRole("button", { name: "Restart", exact: true }).click();
  await expectSuccessStrip(page, "0.2.0-dev.43");
});

test("while the game runs the launcher does not restart by itself and says why", async ({ page }) => {
  await open(page);
  await page.locator(".k-door").click();
  await expect(page.locator(".k-head-state")).toHaveText(/^Running/, { timeout: 8000 });
  const ready = await updateNow(page);
  await expect(ready.getByTestId("update-restart-why")).toHaveText("The game is running, so the launcher does not restart by itself. Restart when you like: the new Kiln goes into the game once it closes.");
  await expect(ready.getByTestId("update-restart-in")).toHaveCount(0);
  // the player may still restart: a running game does not hold Restart (the next launcher's install waits for it)
  const restart = ready.getByRole("button", { name: "Update & Restart" });
  await expect(restart).toBeEnabled();
  await page.waitForTimeout(2500);
  expect(await restarts(page)).toBe(0);
  // held for good: the game closing does not start it either (today's buttons; the player restarts)
  await game(page, "stopGame");
  await expect(ready.getByTestId("update-restart-why")).toHaveCount(0, { timeout: 6000 });
  await page.waitForTimeout(2500);
  expect(await restarts(page)).toBe(0);
  await restart.click();
  await expectSuccessStrip(page, "0.2.0-dev.43");
});

test("a start of the game during the countdown holds it: Play pressed, then the game runs", async ({ page }) => {
  // launch_play waits until the test opens its gate: Play is pressed and the game not there yet
  await page.addInitScript(() => {
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = { launch_play: [{ gate: "launch" }] };
  });
  await open(page, "", 4000);
  const ready = await updateNow(page);
  await expect(ready.getByTestId("update-restart-in")).toBeVisible();
  await page.locator(".k-door").click();
  const why = ready.getByTestId("update-restart-why");
  await expect(why).toHaveText("The game is starting, so the launcher waits.");
  await expect(ready.getByTestId("update-restart-in")).toHaveCount(0);
  const restart = ready.getByRole("button", { name: "Update & Restart" });
  await expect(restart).toBeDisabled();
  await expect(restart).toHaveAttribute("title", "The game is starting, so the launcher waits.");
  // the backend refuses it too while the start has no game process yet
  const refused = await page.evaluate(async () => (await import("/src/api/commands.ts")).updateRestart().then(() => "restarted", (e: { code: string }) => e.code));
  expect(refused).toBe("busy");
  await page.waitForTimeout(5000);
  expect(await restarts(page)).toBe(1); // only the refused call above
  // the game comes: the countdown is held for good, and a manual Restart is allowed again
  await game(page, "openGate", "launch");
  await expect(why).toHaveText("The game is running, so the launcher does not restart by itself. Restart when you like: the new Kiln goes into the game once it closes.", { timeout: 8000 });
  await expect(restart).toBeEnabled();
  expect(await restarts(page)).toBe(1);
  await restart.click();
  await expectSuccessStrip(page, "0.2.0-dev.43");
});

test("Escape or the header word closes the notice and stops the restart by itself", async ({ page }) => {
  test.slow();
  await open(page, "", 4000);
  await updateNow(page);
  let ready = await showRestartDetails(page);
  await expect(ready.getByTestId("update-restart-in")).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(ready).toHaveCount(0);
  await page.waitForTimeout(5000);
  expect(await restarts(page)).toBe(0);
  const word = page.getByRole("button", { name: "Launcher update: Restart", exact: true });
  await word.click();
  await expect(ready.getByTestId("update-restart-in")).toHaveCount(0);
  await expect(ready.getByRole("button", { name: "Restart", exact: true })).toBeEnabled();

  // (0.2.0-dev.31.13) the page loaded again in the same run of the launcher (its web process ended): Later still holds
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await updateNow(page);
  ready = await showRestartDetails(page);
  await expect(ready.getByRole("button", { name: "Restart", exact: true })).toBeEnabled();
  await page.waitForTimeout(5000);
  await expect(ready.getByTestId("update-restart-in")).toHaveCount(0);
  expect(await restarts(page)).toBe(0);

  // the header word, on a fresh start of the launcher (sessionStorage is this run's: a new start has none)
  await page.evaluate(() => sessionStorage.clear());
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await updateNow(page);
  ready = await showRestartDetails(page);
  await expect(ready.getByTestId("update-restart-in")).toBeVisible();
  await page.getByRole("button", { name: "Launcher update: Restart", exact: true }).click();
  await expect(ready).toHaveCount(0);
  await page.waitForTimeout(5000);
  expect(await restarts(page)).toBe(0);
});

test("a hidden restart strip falls back to details and a visible strip takes over the same countdown", async ({ page }) => {
  await open(page, "", 12000);
  const strip = await updateNow(page);
  const details = page.getByRole("dialog", { name: "Ready to restart" });
  const hide = await page.addStyleTag({ content: ".k-notice-dock { display: none !important }" });
  await expect(details.getByTestId("update-restart-in")).toBeVisible();
  await hide.evaluate((el) => el.remove());
  await expect(strip.getByTestId("update-restart-in")).toBeVisible();
  await expect(details).toHaveCount(0);
  await showRestartDetails(page);
  await page.setViewportSize({ width: 960, height: 600 });
  await expect(details).toBeVisible();
  await details.getByRole("button", { name: "Later" }).click();
  await expect(strip.getByTestId("update-restart-in")).toHaveCount(0);
  await expect(details).toHaveCount(0);
  expect(await restarts(page)).toBe(0);
});

test("unsaved work in Pack Studio or an editor holds the restart, and the notice says whose", async ({ page }) => {
  await open(page);
  await unsaved(page, "studio");
  const ready = await updateNow(page);
  const why = ready.getByTestId("update-restart-why");
  await expect(why).toHaveText("Pack Studio has unsaved changes, so the launcher waits. Save them, then restart.");
  await unsaved(page, "editor");
  await expect(why).toHaveText("An editor has unsaved changes, so the launcher waits. Save them, then restart.");
  // the save editor's own store counts too
  await unsaved(page, null);
  await page.evaluate(async () => { (await import("/src/editor/kiln/pending.ts")).usePendingEdits.setState({ dirty: true, name: "Ember" }); });
  await expect(why).toHaveText("An editor has unsaved changes, so the launcher waits. Save them, then restart.");
  await page.waitForTimeout(2500);
  expect(await restarts(page)).toBe(0);
  await expect(ready.getByTestId("update-restart-in")).toHaveCount(0);
});

test("a Pack Studio draft is unsaved work", async ({ page }) => {
  await open(page);
  await page.evaluate(async () => {
    (await import("/src/studio/data/store.ts")).useDrafts.getState().set("pack:raw:test.json", { value: "{}", base: undefined, dirty: true });
  });
  const ready = await updateNow(page);
  await expect(ready.getByTestId("update-restart-why")).toHaveText("Pack Studio has unsaved changes, so the launcher waits. Save them, then restart.");
});

test("Updated opens details on request before the game's status has loaded, then its Kiln goes in by itself", async ({ page }) => {
  // game_status waits until the test opens its gate: the notice is there before the game's status, as after a restart
  await page.addInitScript(() => {
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = { game_status: Array.from({ length: 40 }, () => ({ gate: "status" })) };
  });
  await open(page, `?justUpdated=0.2.0-dev.41&upgrade=${encodeURIComponent(BUNDLE)}`);
  await expectSuccessStrip(page, "0.2.0-dev.42");
  await page.getByRole("button", { name: "Launcher update: Updated" }).click();
  const updated = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(updated).toBeVisible();
  await expect(updated.getByTestId("update-game-loading")).toHaveText("Looking at the game's Kiln…");
  await expect(page.getByRole("button", { name: "Launcher update: Updated", exact: true })).toBeVisible();
  expect(await game(page, "installs")).toEqual([]);
  await game(page, "openGate", "status");
  await expect(toastOk(page)).toContainText("It came with the launcher update to 0.2.0-dev.42.", { timeout: 15_000 });
  await expect(updated).toHaveCount(0);
  expect(await game(page, "installs")).toEqual([BUNDLE]);
  expect(await calls(page)).toContain("update_ack");
});

test("only the launcher's own Kiln goes in by itself, once: a newer bundle in the Library never follows", async ({ page }) => {
  // the runtime list and the game's status wait for their gates: a newer bundle (a test build's) is in the Library first
  await page.addInitScript(() => {
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = {
      runtime_list: Array.from({ length: 20 }, () => ({ gate: "bundles" })),
      game_status: Array.from({ length: 40 }, () => ({ gate: "status" })),
    };
  });
  await open(page, `?justUpdated=0.2.0-dev.41&upgrade=${encodeURIComponent(BUNDLE)}`);
  await page.evaluate(async () => { await (await import("/src/api/commands.ts")).runtimeImport("/home/player/Downloads/kiln-runtime-0.2.1-dev+20261120.beef001.zip"); });
  await game(page, "openGate", "bundles");
  await page.waitForTimeout(500);
  await game(page, "openGate", "status");
  await expect(toastOk(page)).toBeVisible({ timeout: 15_000 });
  await page.waitForTimeout(3000);
  expect(await game(page, "installs")).toEqual([BUNDLE]);
});

test("a Kiln that is not the launcher's own stays a manual offer after an update", async ({ page }) => {
  await open(page, "?justUpdated=0.2.0-dev.41");
  await game(page, "setUpgradeAvailable", "0.1.9+20261101.a41c2d0"); // a bundle the mock has, not the one it ships
  await expectSuccessStrip(page, "0.2.0-dev.42");
  await page.getByRole("button", { name: "Launcher update: Updated" }).click();
  const updated = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(updated.getByRole("button", { name: "Update game" })).toBeEnabled();
  await page.waitForTimeout(2500);
  expect(await game(page, "installs")).toEqual([]);
  await expect(updated).toBeVisible();
});

test("just updated with a newer Kiln while the game runs: the card holds Update game and says why, then installs when the game closes", async ({ page }) => {
  await page.addInitScript(() => {
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = { game_status: Array.from({ length: 40 }, () => ({ gate: "status" })) };
  });
  await open(page, `?justUpdated=0.2.0-dev.41&upgrade=${encodeURIComponent(BUNDLE)}`);
  await expectSuccessStrip(page, "0.2.0-dev.42");
  await page.getByRole("button", { name: "Launcher update: Updated" }).click();
  const updated = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(updated.getByTestId("update-game-loading")).toBeVisible();
  // the game was started from Steam before the status came: its event carries the status
  await game(page, "externalStart", "client-steam");
  const button = updated.getByRole("button", { name: "Update game" });
  await expect(button).toBeDisabled();
  await expect(button).toHaveAttribute("title", "Close the game first");
  await expect(updated.getByTestId("update-game-waiting")).toHaveText(`The game is running: Kiln ${BUNDLE} goes into the game when it closes.`);
  await game(page, "openGate", "status");
  await page.waitForTimeout(1000);
  expect(await game(page, "installs")).toEqual([]);
  // Later closes the notice; the install still follows the game's close
  await updated.getByRole("button", { name: "Later" }).click();
  await game(page, "stopGame");
  await expect(toastOk(page)).toBeVisible({ timeout: 15_000 });
  expect(await game(page, "installs")).toEqual([BUNDLE]);
  await expect(page.locator(".k-upd")).toHaveCount(0);
});

test("one launch success from first paint through repeated events and a pending install", async ({ page }) => {
  await page.addInitScript(() => {
    const w = window as unknown as { __kilnMockPlans: Record<string, unknown[]>; successCards: number };
    w.__kilnMockPlans = { runtime_install: [{ gate: "install" }] };
    w.successCards = 0;
    // Count mounts, even a card removed by a layout effect before the next assertion.
    new MutationObserver((records) => {
      for (const { addedNodes } of records) for (const node of addedNodes) {
        if (!(node instanceof Element)) continue;
        const card = '[role="dialog"][aria-label^="Updated to "]';
        if (node.matches(card) || node.querySelector(card)) w.successCards++;
      }
    }).observe(document, { childList: true, subtree: true });
  });
  await open(page, `?justUpdated=0.2.0-dev.41&upgrade=${encodeURIComponent(BUNDLE)}`);
  const strip = page.getByTestId("live-update-strip");
  const word = page.getByRole("button", { name: "Launcher update: Updated", exact: true });
  const details = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(strip).toContainText("0.2.0-dev.42");
  await expect(strip.getByRole("button", { name: "OK" })).toBeVisible();
  await mock(page, "justUpdated", "0.2.0-dev.41");
  await mock(page, "justUpdated", "0.2.0-dev.41", "Read these release notes.");
  await expect(details).toHaveCount(0);
  await expect(word).toHaveAttribute("aria-expanded", "false");
  expect(await page.evaluate(() => (window as unknown as { successCards: number }).successCards)).toBe(0);
  expect(await calls(page)).not.toContain("update_ack");
  await word.click();
  await expect(details.getByTestId("update-game-applying")).toBeVisible();
  await expect(details).toContainText("Read these release notes.");
  await expect(word).toHaveAttribute("aria-expanded", "true");
  await word.click();
  await expect(details).toHaveCount(0);
  await expect(word).toBeFocused();
  await expect(word).toHaveAttribute("aria-expanded", "false");
  expect(await calls(page)).not.toContain("update_ack");
  await game(page, "openGate", "install");
  await expect(toastOk(page)).toBeVisible({ timeout: 15_000 });
  await expect(strip).toHaveCount(0);
  expect(await game(page, "installs")).toEqual([BUNDLE]);
  expect((await calls(page)).filter((c) => c === "update_ack")).toHaveLength(1);
});

test("the strip's OK acknowledges once without opening details", async ({ page }) => {
  await open(page, "?justUpdated=0.2.0-dev.41");
  await expectSuccessStrip(page, "0.2.0-dev.42");
  await page.getByTestId("live-update-strip").getByRole("button", { name: "OK" }).click();
  await expect(page.locator(".k-upd")).toHaveCount(0);
  await expect(page.getByTestId("live-update-strip")).toHaveCount(0);
  expect((await calls(page)).filter((c) => c === "update_ack")).toHaveLength(1);
  await expect(page.getByRole("dialog", { name: /^Updated to / })).toHaveCount(0);
});

test("a missing strip gets one fallback, even through repeated status events", async ({ page }) => {
  await open(page);
  await page.evaluate(async () => {
    (await import("/src/api/statusFeed.ts")).useStatusFeedStore.getState().dismissDirectStrip("justUpdated:0.2.0-dev.42");
  });
  await mock(page, "justUpdated", "0.2.0-dev.41");
  const word = page.getByRole("button", { name: "Launcher update: Updated" });
  const details = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(details).toBeVisible();
  await expect(page.getByTestId("live-update-strip")).toHaveCount(0);
  await expect(word).toHaveAttribute("aria-expanded", "true");
  await word.click();
  await mock(page, "justUpdated", "0.2.0-dev.41");
  await expect(details).toHaveCount(0);
  await expect(word).toHaveAttribute("aria-expanded", "false");
  expect(await calls(page)).not.toContain("update_ack");
  await word.click();
  await expect(details.getByRole("button", { name: "Dismiss" })).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(word).toBeFocused();
  await expect(details).toHaveCount(0);
});

test("a hidden success strip yields to the fallback until it can be shown", async ({ page }) => {
  await open(page);
  const hide = await page.addStyleTag({ content: ".k-notice-dock { display: none !important }" });
  await mock(page, "justUpdated", "0.2.0-dev.41");
  await expect(page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" })).toBeVisible();
  await hide.evaluate((el) => el.remove());
  await expectSuccessStrip(page, "0.2.0-dev.42");
  expect(await calls(page)).not.toContain("update_ack");
});

test("manual details show the Steam wait and Later preserves the install", async ({ page }) => {
  await open(page);
  await game(page, "setSteamUpdating", true);
  await game(page, "setUpgradeAvailable", BUNDLE);
  await mock(page, "justUpdated", "0.2.0-dev.41");
  await expectSuccessStrip(page, "0.2.0-dev.42");
  const word = page.getByRole("button", { name: "Launcher update: Updated" });
  await word.click();
  const details = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(details.getByTestId("update-game-waiting")).toContainText("Steam is updating the game");
  await expect(details.getByRole("button", { name: "Update game" })).toBeDisabled();
  await mock(page, "justUpdated", "0.2.0-dev.41");
  await details.getByRole("button", { name: "Later" }).click();
  await expect(word).toBeFocused();
  expect(await calls(page)).not.toContain("update_ack");
  expect(await game(page, "installs")).toEqual([]);
  await game(page, "setSteamUpdating", false);
  await expect(toastOk(page)).toBeVisible({ timeout: 15_000 });
  expect(await game(page, "installs")).toEqual([BUNDLE]);
  await expect(word).toHaveCount(0);
});

test("reload keeps the green success strip with zero automatic dialogs", async ({ page }) => {
  await page.addInitScript(() => {
    const w = window as unknown as { successCards: number };
    w.successCards = 0;
    new MutationObserver((records) => {
      for (const { addedNodes } of records) for (const node of addedNodes) {
        if (!(node instanceof Element)) continue;
        const card = '[role="dialog"][aria-label^="Updated to "]';
        if (node.matches(card) || node.querySelector(card)) w.successCards++;
      }
    }).observe(document, { childList: true, subtree: true });
  });
  await open(page, "?justUpdated=0.2.0-dev.41");
  await expectSuccessStrip(page, "0.2.0-dev.42");
  expect(await page.evaluate(() => (window as unknown as { successCards: number }).successCards)).toBe(0);
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expectSuccessStrip(page, "0.2.0-dev.42");
  expect(await page.evaluate(() => (window as unknown as { successCards: number }).successCards)).toBe(0);
  const word = page.getByRole("button", { name: "Launcher update: Updated", exact: true });
  await word.click();
  await expect(page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" })).toBeVisible();
  await expect(word).toHaveAttribute("aria-expanded", "true");
});

test("reload after closing a fallback success dialog does not reopen it automatically", async ({ page }) => {
  await page.addInitScript(() => {
    const inject = () => {
      const style = document.createElement("style");
      style.textContent = ".k-notice-dock { display: none !important; }";
      (document.head ?? document.documentElement)?.appendChild(style);
    };
    if (document.head || document.documentElement) inject();
    else document.addEventListener("DOMContentLoaded", inject, { once: true });
  });
  await open(page, "?justUpdated=0.2.0-dev.41");
  const word = page.getByRole("button", { name: "Launcher update: Updated", exact: true });
  const details = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(details).toBeVisible();
  await expect(word).toHaveAttribute("aria-expanded", "true");
  await word.click();
  await expect(details).toHaveCount(0);
  await expect(word).toHaveAttribute("aria-expanded", "false");
  expect(await calls(page)).not.toContain("update_ack");

  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(word).toBeVisible();
  await expect(details).toHaveCount(0);
  await expect(word).toHaveAttribute("aria-expanded", "false");
  await word.click();
  await expect(details).toBeVisible();
  await expect(word).toHaveAttribute("aria-expanded", "true");
});

test("failed bundled install stays visible with retry in manual details and acknowledges on recovery", async ({ page }) => {
  await open(page);
  await page.evaluate(() => { location.hash = "#/settings/online"; });
  await expect(page.getByRole("heading", { name: "Launcher updates", exact: true })).toBeVisible();
  await game(page, "failNextInstall", "No space left on device");
  await game(page, "setUpgradeAvailable", BUNDLE);
  await mock(page, "justUpdated", "0.2.0-dev.41", "Notes https://frostdev.io/kiln/releases/0.2.0-dev.42-wrap-check");
  await expect(page.locator(".k-toast-err")).toContainText("No space left on device", { timeout: 15_000 });
  await expectSuccessStrip(page, "0.2.0-dev.42");
  expect(await calls(page)).not.toContain("update_ack");
  expect(await game(page, "installs")).toEqual([BUNDLE]);

  const word = page.getByRole("button", { name: "Launcher update: Updated", exact: true });
  await word.click();
  const details = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(details.getByTestId("update-game-failed")).toContainText("No space left on device");
  await expect(details).toContainText("0.2.0-dev.42-wrap-check");
  const retry = details.getByRole("button", { name: "Update game" });
  await expect(retry).toBeEnabled();
  await retry.click();
  await expect(toastOk(page)).toBeVisible({ timeout: 15_000 });
  await expect(details).toHaveCount(0);
  await expect(page.getByTestId("live-update-strip")).toHaveCount(0);
  await expect(word).toHaveCount(0);
  expect(await game(page, "installs")).toEqual([BUNDLE, BUNDLE]);
  expect((await calls(page)).filter((c) => c === "update_ack")).toHaveLength(1);
});

test("acknowledging the success strip reveals a queued available update without closing it", async ({ page }) => {
  await open(page, "?justUpdated=0.2.0-dev.41");
  await expectSuccessStrip(page, "0.2.0-dev.42");
  await mock(page, "set", {
    phase: "available",
    available: { version: "0.2.0-dev.43", notes: null, date: null, source: "frostdev.io", page: "https://frostdev.io/kiln", runtime: null },
  });
  await expectSuccessStrip(page, "0.2.0-dev.42");
  await page.getByTestId("live-update-strip").getByRole("button", { name: "OK" }).click();
  await expect(page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" })).toBeVisible();
  expect((await calls(page)).filter((c) => c === "update_ack")).toHaveLength(1);
});

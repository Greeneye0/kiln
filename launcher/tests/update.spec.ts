// Smoke (browser mock): the launcher update notice, one line and its buttons per state. Found → the notice opens
// under the header → Update → Updating… → Ready to restart (it restarts by itself after a countdown; Restart now) →
// Updated to … → its Kiln goes into the game by itself (the runtime). Also: Skip, a .deb install (Download), the game
// running (Update game held, Kiln goes in when it closes), a failed download (a short toast), Settings and About.
// The restart by itself, its holds and the card before the game's status are in update-apply.spec.ts.
// Screenshots go to $SHOTS_DIR, default .out/launcher/shots/ (SHOTS=0 skips).
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

const SHOTS = process.env.SHOTS_DIR || join(import.meta.dirname, "..", "..", ".out", "launcher", "shots");

async function open(page: Page, route = "/") {
  // these tests click Restart themselves: the countdown to the restart by itself is long here (update-apply.spec.ts)
  await page.addInitScript(() => { (window as unknown as { __kilnRestartDelayMs: number }).__kilnRestartDelayMs = 120_000; });
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

async function shot(page: Page, name: string) {
  if (process.env.SHOTS === "0") return;
  mkdirSync(SHOTS, { recursive: true });
  await page.waitForTimeout(400);
  await page.screenshot({ path: join(SHOTS, `mock-${name}.png`) });
}

const mock = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnUpdateMock: Record<string, (...x: unknown[]) => unknown> }).__kilnUpdateMock[f as string](...(a as unknown[])), [fn, args] as const);
const game = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Record<string, (...x: unknown[]) => unknown> }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const);
const word = (page: Page, w: string) => page.getByRole("button", { name: `Launcher update: ${w}`, exact: true });

// Hold the offer open while Playwright takes screenshots and waits for the action
// to settle. The flight tests below cover the unattended two-second timeout.
async function focusOfferAction(page: Page, name: string) {
  const button = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" }).getByRole("button", { name, exact: true });
  await button.focus();
  return button;
}

test("an update: notice, Update, Restart, then its Kiln goes into the game by itself", async ({ page }) => {
  await open(page);
  await expect(page.locator(".k-upd")).toHaveCount(0);
  await mock(page, "offer", "0.2.0-dev.43", "Notes that the notice does not show.", "0.2.0-dev+20261106.f3e65ec");
  const update = await focusOfferAction(page, "Update");
  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  await expect(offer).toBeVisible();
  await expect(offer.getByRole("button")).toHaveText(["", "Skip", "Update"]);
  await expect(offer).not.toContainText("Notes");
  await expect(word(page, "Update")).toBeVisible();
  await shot(page, "update-available");

  await update.click();
  const updating = page.getByRole("dialog", { name: "Updating…" });
  await expect(updating.getByRole("progressbar")).toBeVisible();
  await expect(word(page, "Updating")).toBeVisible();
  await shot(page, "update-downloading");
  const strip = page.getByTestId("live-update-strip");
  await expect(strip.getByTestId("update-restart-in")).toBeVisible({ timeout: 8000 });
  const ready = page.getByRole("dialog", { name: "Ready to restart" });
  await expect(ready).toHaveCount(0);
  await word(page, "Restart").click();
  await expect(ready).toBeVisible({ timeout: 8000 });
  await expect(ready.getByRole("button")).toHaveText(["", "Later", "Restart"]);
  await expect(ready.getByTestId("update-restart-in")).toHaveText(/^Restarting by itself in \d+ s$/);
  await expect(word(page, "Restart")).toBeVisible();
  await shot(page, "update-ready");

  await game(page, "setUpgradeAvailable", "0.2.0-dev+20261104.0f1ffa6"); // a bundle the mock has
  // the update writes the active profile again for the new runtime: what that kept is shown (shell/notices.ts)
  await page.evaluate(() => (window as unknown as { __kilnMock: { planActivation: (r: unknown) => void } }).__kilnMock.planActivation({
    retained: [{ path: "mods/XHL-Vein-Mining", reason: "files Kiln placed were changed. It is on in the profile; this changed copy stays as it is, and its loader may still use it.", mayRun: true }] }));
  await ready.getByRole("button", { name: "Restart", exact: true }).click();
  // after the restart the runtime it brought goes into the closed game by itself, through the ordinary install
  const toastOk = page.locator(".k-toast", { hasText: "Kiln 0.2.0-dev+20261104.0f1ffa6 installed" });
  await expect(toastOk).toBeVisible({ timeout: 15_000 });
  await expect(toastOk).toContainText("It came with the launcher update to 0.2.0-dev.43.");
  await expect(page.locator(".k-toast", { hasText: "Some mod folders were kept" })).toContainText("this changed copy stays as it is");
  await shot(page, "update-installed-runtime");
  await expect(page.locator(".k-upd")).toHaveCount(0);
  expect(await game(page, "installs")).toEqual(["0.2.0-dev+20261104.0f1ffa6"]);
  expect(await mock(page, "calls")).toContain("update_ack");
});

test("Skip hides the version until a newer one; Settings can undo", async ({ page }) => {
  await open(page);
  await mock(page, "offer", "0.2.0-dev.43");
  const skip = await focusOfferAction(page, "Skip");
  await skip.click();
  await expect(page.locator(".k-upd")).toHaveCount(0);
  await open(page, "/settings/online");
  const card = page.locator(".k-card", { has: page.getByRole("heading", { name: "Updates" }) });
  await expect(card.getByText("Skipped 0.2.0-dev.43")).toBeVisible();
  await expect(card.getByRole("switch", { name: /Check automatically/ })).toBeChecked();
  await shot(page, "update-settings");
  await card.getByRole("button", { name: "Undo" }).click();
  await expect(card.getByText("Kiln 0.2.0-dev.43 is available")).toBeVisible();
  await mock(page, "offer", "0.2.0-dev.44");
  await expect(page.getByRole("dialog", { name: "Kiln 0.2.0-dev.44" })).toBeVisible();
});

test("a .deb install offers Download; dismiss keeps the header word", async ({ page }) => {
  await open(page);
  await mock(page, "set", { install: { kind: "deb", inPlace: false, reason: "Installed from a .deb package." } });
  await mock(page, "offer", "0.2.0-dev.43");
  const dismiss = await focusOfferAction(page, "Dismiss");
  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  await expect(offer.getByRole("button")).toHaveText(["", "Skip", "Download"]);
  await shot(page, "update-deb");
  await dismiss.click();
  await expect(offer).toHaveCount(0);
  await word(page, "Update").click();
  await expect(offer).toBeVisible();
});

test("a failed download is a short toast; while the game runs Update game waits, and Kiln goes in when it closes", async ({ page }) => {
  await open(page);
  await mock(page, "failNextInstall", [
    { source: "frostdev.io", step: "signature", message: "the signature does not match the file" },
    { source: "GitHub", step: "download", message: "not reachable" },
  ]);
  await mock(page, "offer", "0.2.0-dev.43");
  const update = await focusOfferAction(page, "Update");
  await update.click();
  const toast = page.locator(".k-toast-err");
  await expect(toast).toHaveText(/Update failed/, { timeout: 8000 });
  await expect(toast).not.toContainText("signature");
  await expect(page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" }).getByRole("button", { name: "Update", exact: true })).toBeVisible();
  await shot(page, "update-failed");

  await page.locator(".k-door").click();
  await expect(page.locator(".k-head-state")).toHaveText(/^Running/, { timeout: 8000 });
  await game(page, "setUpgradeAvailable", "0.2.0-dev+20261104.0f1ffa6"); // a bundle the mock has
  await mock(page, "justUpdated", "0.2.0-dev.41");
  await expect(page.getByTestId("live-update-strip").getByRole("button", { name: "OK" })).toBeVisible();
  await expect(page.getByRole("dialog", { name: /^Updated to / })).toHaveCount(0);
  await word(page, "Updated").click();
  const updated = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  const button = updated.getByRole("button", { name: "Update game" });
  await expect(button).toBeDisabled();
  await expect(button).toHaveAttribute("title", "Close the game first");
  await expect(updated.getByTestId("update-game-waiting")).toHaveText("The game is running: Kiln 0.2.0-dev+20261104.0f1ffa6 goes into the game when it closes.");
  await shot(page, "update-game-running");
  expect(await game(page, "installs")).toEqual([]);
  await game(page, "stopGame");
  await expect(page.locator(".k-toast", { hasText: "Kiln 0.2.0-dev+20261104.0f1ffa6 installed" })).toBeVisible({ timeout: 15_000 });
  await expect(updated).toHaveCount(0);
  expect(await game(page, "installs")).toEqual(["0.2.0-dev+20261104.0f1ffa6"]);
});

// what a check found, on the line itself (a player could not tell whether Check now had checked at all: the line read
// "Up to date" before and after, and only a short toast said more)
const UP_TO_DATE = /^Kiln is up to date \(0\.2\.0-dev\.42\) · checked \d{1,2}:\d{2}/;
const FAILURES = [
  { source: "frostdev.io", step: "manifest", message: "not reachable (timed out)" },
  { source: "GitHub", step: "manifest", message: "not reachable (dns error: no such host)" },
];
const WHY = "frostdev.io: not reachable (timed out); GitHub: not reachable (dns error: no such host)";

test("About: Check now on a current launcher says Kiln is up to date, its version and the time it checked", async ({ page }) => {
  await open(page, "/about");
  const line = page.getByTestId("update-line");
  await expect(line).toHaveText(UP_TO_DATE);
  // the last check was days ago: this one's time replaces it
  await mock(page, "set", { checked: "2026-11-20T12:00:00Z" });
  await expect(line).toContainText("checked Nov 20");
  await mock(page, "checkDelay", 3000);
  await page.getByRole("button", { name: "Check now" }).click();
  await expect(line).toHaveText("Checking for updates…");
  await expect(page.getByRole("button", { name: "Check now" })).toBeDisabled();
  await expect(line).toHaveText(UP_TO_DATE, { timeout: 8000 });
  await expect(line).not.toContainText("Nov 20");
  await expect(page.locator(".k-toast", { hasText: "Kiln is up to date (0.2.0-dev.42)" })).toBeVisible();
  await shot(page, "update-about-checked");
});

test("About: a failed check says why on the line, and in a toast", async ({ page }) => {
  await open(page, "/about");
  await mock(page, "failNextCheck", FAILURES);
  await page.getByRole("button", { name: "Check now" }).click();
  const line = page.getByTestId("update-line");
  await expect(line.locator(".k-error-text")).toHaveText(new RegExp(`^Check failed: ${WHY.replace(/[().]/g, "\\$&")} · checked \\d{1,2}:\\d{2}`));
  const toast = page.locator(".k-toast-err");
  await expect(toast).toContainText("Check failed");
  await expect(toast).toContainText(WHY);
  await shot(page, "update-about-failed");
  // the next check works again: the line says so
  await page.getByRole("button", { name: "Check now" }).click();
  await expect(line).toHaveText(UP_TO_DATE);
  await expect(line.locator(".k-error-text")).toHaveCount(0);
});

test("Settings: Check now says the same on its row", async ({ page }) => {
  await open(page, "/settings/online");
  const card = page.locator(".k-card", { has: page.getByRole("heading", { name: "Updates" }) });
  const line = card.getByTestId("update-line");
  await expect(line).toHaveText(UP_TO_DATE);
  await mock(page, "failNextCheck", FAILURES);
  await card.getByRole("button", { name: "Check now" }).click();
  await expect(line.locator(".k-error-text")).toContainText(`Check failed: ${WHY}`);
  await expect(page.locator(".k-toast-err")).toContainText(WHY);
  await card.getByRole("button", { name: "Check now" }).click();
  await expect(line).toHaveText(UP_TO_DATE);
  await expect(page.locator(".k-toast", { hasText: "Kiln is up to date (0.2.0-dev.42)" })).toBeVisible();
});

test("Deck: Check says when it checked, why a check failed, and toasts the answer", async ({ page }) => {
  await page.goto("/?deck=steamdeck#/deck/settings");
  const row = page.locator('[data-deck-id="set-update"]');
  await expect(row).toContainText("Up to date");
  await expect(row.locator(".deck-row-sub")).toHaveText(/^Kiln Launcher 0\.2\.0-dev\.42 · checked \d{1,2}:\d{2}/);
  await mock(page, "failNextCheck", FAILURES);
  await row.click();
  await expect(row).toContainText("Check failed");
  await expect(row.locator(".deck-row-sub")).toContainText(`Check failed: ${WHY}`);
  await shot(page, "update-deck-failed");
  await expect(page.locator(".deck-toasts, .deck-dialog, [role=dialog]").filter({ hasText: WHY }).first()).toBeVisible();
  await row.click();
  await expect(row.locator(".deck-row-sub")).toHaveText(/^Kiln Launcher 0\.2\.0-dev\.42 · checked \d{1,2}:\d{2}/);
  await expect(page.locator(".deck-toasts", { hasText: "Kiln is up to date (0.2.0-dev.42)" })).toBeVisible();
});

// A normal locator retry can jump over the entire 260 ms fade. Step through the hold
// with the page clock paused so we can inspect the departing card before it unmounts.
async function pauseOfferClock(page: Page) {
  const start = Date.now();
  await page.clock.install({ time: new Date(start) });
  await page.clock.pauseAt(new Date(start + 60_000));
}

test("offer with strip visible flies into the strip Update button, marks it, and never stays beside the strip", async ({ page }) => {
  await open(page);
  await pauseOfferClock(page);
  await mock(page, "set", { phase: "available", available: { version: "0.2.0-dev.43", notes: "Release notes for 0.2.0-dev.43." } });

  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  const strip = page.getByTestId("live-update-strip");
  const stripBtn = page.getByTestId("live-update-action");
  await expect(offer).toBeVisible();
  await expect(strip).toBeVisible();
  await expect(stripBtn).toBeVisible();
  await expect(stripBtn).not.toHaveAttribute("data-update-absorbed", "true");

  // Wait for the black-hole flight to begin after the brief hold.
  await page.clock.fastForward(2000);
  const flying = page.locator('.k-upd-pop[data-update-flight="flying"]');
  await expect(flying).toBeVisible({ timeout: 4000 });
  const vars = await flying.evaluate((el) => {
    const st = (el as HTMLElement).style;
    // Keyboard focus must not land on a hidden action while the card is leaving.
    const action = el.querySelector("button")!;
    action.focus();
    return {
      dx: st.getPropertyValue("--bh-dx"),
      dy: st.getPropertyValue("--bh-dy"),
      spin: st.getPropertyValue("--bh-spin"),
      focused: document.activeElement === action,
    };
  });
  expect(vars.focused).toBe(false);
  expect(vars.dx).toMatch(/^-?\d+(\.\d+)?px$/);
  expect(vars.dy).toMatch(/^-?\d+(\.\d+)?px$/);
  expect(vars.spin).toMatch(/^-?\d+deg$/);

  // Flight lands: the toast is gone and the strip button is marked.
  await page.clock.resume();
  await expect(page.locator(".k-upd-pop")).toHaveCount(0, { timeout: 3000 });
  await expect(stripBtn).toHaveAttribute("data-update-absorbed", "true");
  await expect(stripBtn).toHaveClass(/is-absorbed/);

  // Re-opening from the tray for the same offer must not leave the toast up beside the strip; it pulses the strip button.
  await expect(stripBtn).not.toHaveAttribute("data-absorb-pulse", "true");
  await page.evaluate(() => (window as unknown as { __kilnMock: { tray: { click: (k: string, t?: string) => void } } }).__kilnMock.tray.click("open", "update"));
  await expect(stripBtn).toHaveAttribute("data-absorb-pulse", "true");
  await expect(page.locator(".k-upd-pop")).toHaveCount(0);
});

test("the collapsed header button reopens a departing offer on the first activation", async ({ page }) => {
  await open(page);
  await pauseOfferClock(page);
  await mock(page, "set", { phase: "available", available: { version: "0.2.0-dev.43" } });
  const header = word(page, "Update");
  await expect(header).toHaveAttribute("aria-expanded", "true");
  await page.clock.fastForward(2000);
  await expect(header).toHaveAttribute("aria-expanded", "false");
  await header.press("Enter");
  await expect(header).toHaveAttribute("aria-expanded", "true");
  await page.clock.fastForward(4000);
  await expect(page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" })).toBeVisible();
  await header.press("Enter");
  await expect(page.locator(".k-upd-pop")).toHaveCount(0);
});

test("hovering or focusing the offer toast holds it until interaction leaves, then it flies into the strip button", async ({ page }) => {
  await open(page);
  await mock(page, "offer", "0.2.0-dev.43");

  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  const stripBtn = page.getByTestId("live-update-action");
  await expect(offer).toBeVisible();
  await expect(stripBtn).toBeVisible();

  // Hovering holds the toast past the 2 s hold duration so the user can still read or click it.
  await offer.hover();
  await page.waitForTimeout(2300);
  await expect(offer).toBeVisible();
  await expect(page.locator(".k-upd-pop[data-update-flight]")).toHaveCount(0);

  // Focusing a button inside the toast also keeps it held after the pointer moves away.
  await offer.getByRole("button", { name: "Update", exact: true }).focus();
  await page.mouse.move(10, 10);
  await page.waitForTimeout(1200);
  await expect(offer).toBeVisible();
  await expect(page.locator(".k-upd-pop[data-update-flight]")).toHaveCount(0);

  // Blurring focus resumes and completes the flight into the strip button.
  await offer.getByRole("button", { name: "Update", exact: true }).evaluate((el) => (el as HTMLElement).blur());
  await expect(page.locator(".k-upd-pop")).toHaveCount(0, { timeout: 3000 });
  await expect(stripBtn).toHaveAttribute("data-update-absorbed", "true");
});

test("a fresh check clears hover and focus from the previous offer card", async ({ page }) => {
  await open(page);
  await mock(page, "set", { phase: "available", available: { version: "0.2.0-dev.43" } });
  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  await offer.hover();
  await offer.getByRole("button", { name: "Update", exact: true }).focus();

  // Checking temporarily removes the card without closing the notice in the store.
  await mock(page, "set", { phase: "checking" });
  await expect(offer).toHaveCount(0);
  await page.mouse.move(10, 10);
  await mock(page, "set", { phase: "available" });
  await expect(offer).toBeVisible();
  await expect(page.getByTestId("live-update-action")).toHaveAttribute("data-update-absorbed", "true", { timeout: 5000 });
  await expect(offer).toHaveCount(0);
});

test("reduced motion shows no flight and statically highlights the strip Update button", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await open(page);

  await page.evaluate(() => {
    const seen = { flight: false, pulse: false };
    (window as unknown as { __bhSeen?: typeof seen }).__bhSeen = seen;
    const obs = new MutationObserver(() => {
      if (document.querySelector('[data-update-flight], .k-upd-flying, .k-upd-fading')) seen.flight = true;
      if (document.querySelector('[data-absorb-pulse="true"], .is-absorb-pulse')) seen.pulse = true;
    });
    obs.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ["class", "data-update-flight", "data-absorb-pulse"] });
  });

  await mock(page, "offer", "0.2.0-dev.43");

  const stripBtn = page.getByTestId("live-update-action");
  await expect(stripBtn).toBeVisible();
  await expect(stripBtn).toHaveAttribute("data-update-absorbed", "true");
  await expect(stripBtn).toHaveClass(/is-absorbed/);
  await expect(page.locator(".k-upd-pop")).toHaveCount(0);

  await page.waitForTimeout(500);
  const seen = await page.evaluate(() => (window as unknown as { __bhSeen: { flight: boolean; pulse: boolean } }).__bhSeen);
  expect(seen.flight).toBe(false);
  expect(seen.pulse).toBe(false);
});

test("with no strip visible (auto-check off or strip hidden), the offer toast stays open as before", async ({ page }) => {
  await open(page, "/settings/online");
  // Turning off automatic checks hides the live update strip unless a manual check is triggered.
  const card = page.locator(".k-card", { has: page.getByRole("heading", { name: "Updates" }) });
  const toggle = card.getByRole("switch", { name: /Check automatically/ });
  await expect(toggle).toBeChecked();
  await card.locator("label.k-toggle", { has: page.locator("#st-upd-auto") }).click();
  await expect(toggle).not.toBeChecked();

  await mock(page, "offer", "0.2.0-dev.43");
  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  await expect(offer).toBeVisible();
  await expect(page.getByTestId("live-update-strip")).toHaveCount(0);

  // Stays open well past the hold + flight window.
  await page.waitForTimeout(3000);
  await expect(offer).toBeVisible();
  await expect(offer.getByRole("button", { name: "Update", exact: true })).toBeVisible();

  // A CSS-hidden strip also keeps the offer toast open rather than flying into an invisible button.
  await page.addStyleTag({ content: ".k-notice-dock { display: none !important; }" });
  await card.locator("label.k-toggle", { has: page.locator("#st-upd-auto") }).click();
  await mock(page, "offer", "0.2.0-dev.44");
  const offer2 = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.44" });
  await expect(offer2).toBeVisible();
  await page.waitForTimeout(3000);
  await expect(offer2).toBeVisible();
});

test("unmeasurable strip button rect falls back to plain fade, and resize mid-flight still lands cleanly", async ({ page }) => {
  // Part 1: unmeasurable target rect -> plain fade fallback.
  await open(page);
  await pauseOfferClock(page);
  await mock(page, "set", { phase: "available", available: { version: "0.2.0-dev.43" } });
  const stripBtn = page.getByTestId("live-update-action");
  await expect(stripBtn).toBeVisible();
  await stripBtn.evaluate((el) => {
    el.getBoundingClientRect = () => new DOMRect(0, 0, 0, 0);
  });

  await page.clock.fastForward(2000);
  await expect(page.locator('.k-upd-pop[data-update-flight="fading"]')).toBeVisible({ timeout: 4000 });
  await page.clock.fastForward(260);
  await expect(page.locator(".k-upd-pop")).toHaveCount(0, { timeout: 2000 });
  await expect(stripBtn).toHaveAttribute("data-update-absorbed", "true");

  // Restore getBoundingClientRect before testing live resize mid-flight on a fresh offer.
  await stripBtn.evaluate((el) => {
    delete (el as { getBoundingClientRect?: unknown }).getBoundingClientRect;
  });

  // Part 2: resize mid-flight on a fresh offer -> lands cleanly with no error.
  await mock(page, "set", { phase: "available", available: { version: "0.2.0-dev.44" } });
  await expect(page.getByRole("dialog", { name: "Kiln 0.2.0-dev.44" })).toBeVisible();
  await page.clock.fastForward(2000);
  const flying = page.locator('.k-upd-pop[data-update-flight="flying"]');
  await expect(flying).toBeVisible({ timeout: 4000 });
  await page.setViewportSize({ width: 1060, height: 760 });
  await page.clock.resume();
  await expect(page.locator(".k-upd-pop")).toHaveCount(0, { timeout: 3000 });
  await expect(page.getByTestId("live-update-action")).toHaveAttribute("data-update-absorbed", "true");
});

// (33.12 owner review) Hearth Dusk: the header's UPDATE word and its card never stand beside the full-width UPDATE
// AVAILABLE strip; the strip is the one place to act on the offer. Dismissed, the word is back and opens the offer.
test("Hearth Dusk: with the update strip up there is no header word or card; dismissed, the word is back", async ({ page }) => {
  await page.addInitScript(() => { (window as unknown as { __kilnRestartDelayMs: number }).__kilnRestartDelayMs = 120_000; });
  await page.goto("/?look=new#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect.poll(() => page.evaluate(() => document.documentElement.dataset.look ?? "classic")).toBe("new");
  await mock(page, "offer", "0.2.0-dev.43");
  const strip = page.getByTestId("live-update-strip");
  const stripBtn = page.getByTestId("live-update-action");
  const offer = page.getByRole("dialog", { name: "Kiln 0.2.0-dev.43" });
  await expect(strip).toBeVisible();
  await expect(stripBtn).toBeVisible();
  await expect(page.locator(".k-upd")).toHaveCount(0);
  await expect(offer).toHaveCount(0);
  // past the old card's two-second hold: still nothing beside the strip
  await page.waitForTimeout(2600);
  await expect(page.locator(".k-upd")).toHaveCount(0);
  await expect(page.locator(".k-upd-pop")).toHaveCount(0);
  // the tray asking to see the update pulses the strip's Download instead of opening a card
  await page.evaluate(() => (window as unknown as { __kilnMock: { tray: { click: (k: string, t?: string) => void } } }).__kilnMock.tray.click("open", "update"));
  await expect(stripBtn).toHaveAttribute("data-absorb-pulse", "true");
  await expect(page.locator(".k-upd-pop")).toHaveCount(0);
  // the Download is forged copper with ivory words, not a flat orange plate with dark ones
  const ink = await stripBtn.evaluate((e) => getComputedStyle(e).color);
  expect(ink).toBe("rgb(255, 247, 235)");
  // dismissed: the header word is back and opens the offer
  await strip.getByRole("button", { name: "Dismiss", exact: true }).click();
  await expect(strip).toHaveCount(0);
  await word(page, "Update").click();
  await expect(offer).toBeVisible();
});

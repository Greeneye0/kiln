// Smoke (browser mock): "Kiln Launcher is already running" (0.2.0-dev.32.7, src/shell/AlreadyRunning.tsx). The mock starts
// with another launcher holding the data folder from `?peer=` (src/api/mock.ts): `new` answers Show it and Close it, `old`
// does not (ended only after its own confirmation), `windows` cannot be ended from here (Close it yourself, Try again).
import { expect, test, type Page } from "@playwright/test";

const TITLE = /Kiln Launcher( 0\.2\.0-dev\.32\.7)? is already running/;
const calls = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: { calls: () => string[] } }).__kilnMock.calls());
const dialog = (page: Page) => page.getByRole("dialog", { name: TITLE });
type Mock = { planCommand: (cmd: string, plan: unknown) => void; openGate: (name: string) => void };
/** A press of the controller as the native reader sends it (src/deck/input.ts). */
async function pad(page: Page, button: string) {
  for (const pressed of [true, false]) await page.evaluate(([b, p]) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
}

test("a launcher that answers: Close it and continue opens this one; never the beta copy's dialog", async ({ page }) => {
  await page.goto("/?peer=new#/settings/mods");
  await expect(dialog(page)).toBeVisible();
  await expect(page.getByRole("heading", { name: "Kiln Launcher 0.2.0-dev.32.7 is already running" })).toBeVisible();
  await expect(page.getByText("before the beta")).toHaveCount(0);
  await expect(dialog(page).getByRole("button")).toHaveText(["Quit", "Show it", "Close it and continue"]);
  await page.keyboard.press("Escape");
  await expect(dialog(page)).toBeVisible();
  await dialog(page).getByRole("button", { name: "Close it and continue" }).click();
  await expect(dialog(page)).toHaveCount(0);
  const c = await calls(page);
  expect(c).toContain("launcher_peer_close");
  expect(c).toContain("launcher_peer_retry");
  expect(c).not.toContain("snapshot_continue");
});

test("Show it brings the other window forward and this launcher quits", async ({ page }) => {
  await page.goto("/?peer=new#/settings/mods");
  await dialog(page).getByRole("button", { name: "Show it" }).click();
  await expect.poll(() => calls(page)).toContain("deck_quit");
  expect(await calls(page)).toContain("launcher_peer_show");
});

test("an older launcher that does not answer is ended only after a confirmation", async ({ page }) => {
  await page.goto("/?peer=old#/settings/mods");
  await expect(page.getByRole("heading", { name: "Kiln Launcher is already running" })).toBeVisible();
  await expect(dialog(page)).toContainText("It is an older launcher");
  await expect(dialog(page).getByRole("button")).toHaveText(["Quit", "Close it and continue"]);
  await dialog(page).getByRole("button", { name: "Close it and continue" }).click();
  await expect(dialog(page)).toContainText("The other launcher does not answer.");
  await expect(dialog(page).getByRole("button")).toHaveText(["Back", "End it and continue"]);
  await dialog(page).getByRole("button", { name: "Back" }).click();
  await expect(dialog(page).getByRole("button")).toHaveText(["Quit", "Close it and continue"]);
  await dialog(page).getByRole("button", { name: "Close it and continue" }).click();
  await dialog(page).getByRole("button", { name: "End it and continue" }).click();
  await expect(dialog(page)).toHaveCount(0);
});

test("a launcher that did not come forward when this start asked it: said at once, with the way on", async ({ page }) => {
  await page.goto("/?peer=stuck#/settings/mods");
  await expect(dialog(page)).toContainText("The other launcher did not come forward.");
  await expect(dialog(page).getByRole("button")).toHaveText(["Quit", "Close it and continue"]);
  await expect(dialog(page).getByRole("button", { name: "Quit" })).toBeFocused();
  await dialog(page).getByRole("button", { name: "Close it and continue" }).click();
  await expect(dialog(page)).toContainText("The other launcher does not answer.");
  await dialog(page).getByRole("button", { name: "End it and continue" }).click();
  await expect(dialog(page)).toHaveCount(0);
  expect(await calls(page)).not.toContain("launcher_peer_show");
});

test("where it cannot be ended from here: close it yourself, then Try again", async ({ page }) => {
  await page.goto("/?peer=windows#/settings/mods");
  await dialog(page).getByRole("button", { name: "Close it and continue" }).click();
  await expect(dialog(page)).toContainText("Close it yourself");
  await expect(dialog(page).getByRole("button")).toHaveText(["Quit", "Try again"]);
  await dialog(page).getByRole("button", { name: "Try again" }).click();
  // the screen's own words, not the backend's message
  await expect(dialog(page)).toContainText("The other launcher still uses your settings, profiles and mods.");
  await expect(dialog(page)).not.toContainText("Another Kiln Launcher uses the data folder");
  await dialog(page).getByRole("button", { name: "Quit" }).click();
  await expect.poll(() => calls(page)).toContain("deck_quit");
});

test("when the other launcher closes by itself, this one goes on without a click", async ({ page }) => {
  await page.goto("/?peer=old#/settings/mods");
  await expect(dialog(page)).toBeVisible();
  await page.evaluate(() => (window as unknown as { __kilnMock: { peerLeaves: () => void } }).__kilnMock.peerLeaves());
  await expect(dialog(page)).toHaveCount(0, { timeout: 10_000 });
  expect(await calls(page)).not.toContain("launcher_peer_close");
});

test("a launcher that said it closed and still holds the folder for a moment: no error, the start goes on by itself", async ({ page }) => {
  await page.goto("/?peer=new#/settings/mods");
  // Windows and macOS: its presence goes at its exit, a moment before its lock; the first retry still finds it held
  await page.evaluate(() => (window as unknown as { __kilnMock: Mock }).__kilnMock.planCommand("launcher_peer_close", { gate: "closed" }));
  await dialog(page).getByRole("button", { name: "Close it and continue" }).click();
  await expect(dialog(page)).toContainText("Asking the other launcher to close");
  await page.evaluate(() => {
    const m = (window as unknown as { __kilnMock: Mock }).__kilnMock;
    m.planCommand("launcher_peer_retry", { error: { code: "busy", message: "Another Kiln Launcher uses the data folder. Close it to go on." } });
    m.openGate("closed");
  });
  await expect.poll(async () => (await calls(page)).filter((c) => c === "launcher_peer_retry").length).toBeGreaterThan(0);
  // not left on "closing" (only Quit, no quiet retries): the next quiet retry goes on, without a click
  await expect(dialog(page)).not.toContainText("Asking the other launcher to close");
  await expect(dialog(page).getByRole("alert")).toHaveCount(0);
  await expect(dialog(page)).toHaveCount(0, { timeout: 10_000 });
});

test("a request that fails: the screen's own line, and the Try again it asks for", async ({ page }) => {
  await page.goto("/?peer=new#/settings/mods");
  await expect(dialog(page)).toBeVisible();
  await page.evaluate(() => (window as unknown as { __kilnMock: Mock }).__kilnMock.planCommand("launcher_peer_show",
    { error: { code: "io", message: "/run/user/1000/kiln-launcher/0123/4242.req: permission denied" } }));
  await dialog(page).getByRole("button", { name: "Show it" }).click();
  await expect(dialog(page).getByRole("alert")).toHaveText("Kiln could not reach the other launcher. Close it yourself, then choose Try again.");
  await expect(dialog(page)).not.toContainText("/run/");
  await expect(dialog(page).getByRole("button", { name: "Try again" })).toBeFocused();
});

test("focus follows the step, on a choice that changes nothing for the other launcher, from the keyboard alone", async ({ page }) => {
  await page.goto("/?peer=old#/settings/mods");
  const quit = dialog(page).getByRole("button", { name: "Quit" });
  const close = dialog(page).getByRole("button", { name: "Close it and continue" });
  const back = dialog(page).getByRole("button", { name: "Back" });
  await expect(quit).toBeFocused();
  await page.keyboard.press("ArrowRight");
  await expect(close).toBeFocused();
  await page.keyboard.press("Enter");
  // the confirmation to end it focuses Back: a second Enter does not end it
  await expect(back).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(quit).toBeFocused();
  await page.keyboard.press("ArrowRight");
  await page.keyboard.press("Enter");
  await expect(back).toBeFocused();
  // Escape is Back on the confirmation (as B), and nothing else on this screen
  await page.keyboard.press("Escape");
  await expect(quit).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(dialog(page)).toBeVisible();
  expect(await calls(page)).not.toContain("deck_quit");
});

test("a stray Enter on a launcher that answers shows it, never asks it to close", async ({ page }) => {
  await page.goto("/?peer=new#/settings/mods");
  await expect(dialog(page).getByRole("button", { name: "Show it" })).toBeFocused();
  await page.keyboard.press("Enter");
  await expect.poll(() => calls(page)).toContain("launcher_peer_show");
  expect(await calls(page)).not.toContain("launcher_peer_close");
});

test("the Steam Deck controller: the D-pad moves between the buttons, A presses, B is Back", async ({ page }) => {
  await page.goto("/?peer=old&deck=steamdeck");
  await expect(dialog(page)).toBeVisible();
  const quit = dialog(page).getByRole("button", { name: "Quit" });
  const close = dialog(page).getByRole("button", { name: "Close it and continue" });
  const back = dialog(page).getByRole("button", { name: "Back" });
  const end = dialog(page).getByRole("button", { name: "End it and continue" });
  await expect(quit).toBeFocused();
  await pad(page, "right");
  await expect(close).toBeFocused();
  await pad(page, "left");
  await expect(quit).toBeFocused();
  await pad(page, "right");
  await pad(page, "a");
  await expect(back).toBeFocused();
  await pad(page, "b");
  await expect(quit).toBeFocused();
  await pad(page, "right");
  await pad(page, "a");
  await expect(back).toBeFocused();
  await pad(page, "right");
  await expect(end).toBeFocused();
  await pad(page, "a");
  await expect(dialog(page)).toHaveCount(0);
  const c = await calls(page);
  expect(c).toContain("launcher_peer_close");
  expect(c).not.toContain("deck_quit");
});

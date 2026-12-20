// A launcher without a Kiln runtime in it (src-tauri/src/pair.rs; `?runtime=download`): it downloads the one it belongs to
// when the player first installs, and by itself after a launcher update. The install says how much it downloads, can be
// canceled meanwhile, and goes on once it is there; Runtime names the file for a PC without internet.
import { expect, test, type Page } from "@playwright/test";

const BUNDLE = "0.2.0-dev+20261104.0f1ffa6"; // the mock launcher's own runtime
const ZIP = "kiln-runtime-0.2.0-dev.zip";
const DOWNLOAD = { gate: "download", stage: "runtime_download" };

const call = (page: Page, on: string, fn: string, ...args: unknown[]) =>
  page.evaluate(([o, f, a]) => (window as unknown as Record<string, Record<string, (...x: unknown[]) => unknown>>)[o as string][f as string](...(a as unknown[])), [on, fn, args] as const);
const mock = (page: Page, fn: string, ...args: unknown[]) => call(page, "__kilnMock", fn, ...args);
/** Whether the game has Kiln (the mock's `installs` counts an install from its start, also one that is canceled). */
const hasKiln = (page: Page) => page.evaluate(async () => {
  const api = await import("/src/api/commands.ts");
  const g = (await api.gameList()).find((x) => x.kind === "client")!;
  return (await api.runtimeStatus(g.id)).installed;
});
const errors = (page: Page) => page.locator('.k-toast[data-kind="error"]');

async function open(page: Page, query: string, route = "/") {
  await page.goto(`/?${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("first install: the size before it, its progress, Cancel leaves the game as it was, and the next try installs", async ({ page }) => {
  await open(page, "mock=fresh&runtime=download");
  await mock(page, "holdTasks", "runtime_install", DOWNLOAD);
  const door = page.locator(".k-door");
  await expect(door).toHaveAccessibleName("Install Kiln");
  const install = async () => {
    await door.click();
    const dialog = page.getByRole("dialog", { name: "Install Kiln" });
    await expect(dialog.getByTestId("runtime-download-size")).toHaveText("78 MB to download");
    await dialog.getByRole("button", { name: "Install" }).click();
    await expect(page.locator(".k-hero")).toContainText("78 MB of 78 MB"); // held at the end of the download
  };
  await install();
  await page.locator(".k-hero").getByRole("button", { name: "Cancel Install Kiln 0.2.0-dev" }).click();
  await expect(door).toHaveAccessibleName("Install Kiln");
  await expect(errors(page)).toHaveCount(0);
  expect(await hasKiln(page)).toBe(false);

  await install();
  await mock(page, "openGate", "download");
  await expect(page.locator(".k-hero .k-hero-say")).toHaveText("No mods yet.");
  expect(await hasKiln(page)).toBe(true);
});

test("Runtime: not downloaded, the file for a PC without internet, and both gone once it is there", async ({ page }) => {
  await open(page, "runtime=download", "/runtime");
  await expect(page.getByTestId("runtime-pending")).toHaveText("Not downloaded (78 MB)");
  const byHand = page.getByTestId("runtime-by-hand");
  await expect(byHand).toHaveText(`No internet on this PC? Get ${ZIP} (136 MB) on another one and add it here.`);
  await byHand.getByRole("button", { name: ZIP }).click();
  await expect.poll(() => mock(page, "opened")).toContain(`https://example.org/0.2.0-dev/${ZIP}`);

  await mock(page, "downloadRuntime", BUNDLE);
  await expect(page.getByTestId("runtime-pending")).toHaveCount(0);
  await expect(byHand).toHaveCount(0);
});

/** The launcher was updated and started again; its Kiln is newer than the closed game's and is not downloaded. Returns the
 *  update's card. */
async function updated(page: Page) {
  await open(page, "justUpdated=0.2.0-dev.41&runtime=download");
  await mock(page, "setUpgradeAvailable", BUNDLE);
  await page.getByRole("button", { name: "Launcher update: Updated" }).click();
  const card = page.getByRole("dialog", { name: "Updated to 0.2.0-dev.42" });
  await expect(card.getByRole("button", { name: "Update game" })).toBeEnabled();
  expect(await mock(page, "installs")).toEqual([]);
  return card;
}

test("after a launcher update: the new Kiln goes into the closed game once its download is there, and only then", async ({ page }) => {
  const card = await updated(page);
  await mock(page, "holdTasks", "runtime_download", DOWNLOAD);
  await mock(page, "downloadRuntime", BUNDLE);
  await expect(card.getByTestId("update-game-waiting")).toHaveText(`Kiln ${BUNDLE} is downloading. It goes into the game when it is here.`);
  expect(await mock(page, "installs")).toEqual([]);
  await mock(page, "openGate", "download");
  await expect(page.locator(".k-toast", { hasText: `Kiln ${BUNDLE} installed` })).toBeVisible();
  expect(await mock(page, "installs")).toEqual([BUNDLE]);
});

test("after a launcher update whose download failed: nothing goes in by itself, Update game downloads and installs", async ({ page }) => {
  const card = await updated(page);
  await mock(page, "holdTasks", "runtime_download", { ...DOWNLOAD, fail: "No connection to frostdev.io or GitHub." });
  await mock(page, "downloadRuntime", BUNDLE);
  await expect(card.getByTestId("update-game-waiting")).toBeVisible();
  await mock(page, "openGate", "download");
  await expect(card.getByTestId("update-game-waiting")).toHaveCount(0);
  expect(await mock(page, "installs")).toEqual([]);
  await card.getByRole("button", { name: "Update game" }).click();
  await expect(page.locator(".k-toast", { hasText: `Kiln ${BUNDLE} installed` })).toBeVisible();
  expect(await mock(page, "installs")).toEqual([BUNDLE]);
});

test.describe("Deck", () => {
  test.use({ viewport: { width: 1280, height: 800 } });
  test("the install says its size and progress, and the Kiln screen cancels the download", async ({ page }) => {
    await page.goto("/?mock=fresh&runtime=download&deck=steamdeck#/");
    await mock(page, "holdTasks", "runtime_install", DOWNLOAD);
    const mouth = page.locator('[data-deck-id="mouth"]');
    await expect(mouth).toContainText("Install");
    await mouth.click();
    const dialog = page.locator('[data-deck-dialog="install"]');
    await expect(dialog.getByTestId("runtime-download-size")).toHaveText("78 MB to download");
    await dialog.getByRole("button", { name: "Install" }).click();
    await expect(page.getByTestId("deck-kiln-state")).toContainText("Downloading Kiln 0.2.0-dev: 78 MB of 78 MB");
    await page.evaluate(() => { location.hash = "#/deck/kiln"; });
    await page.locator('[data-deck-id="cancel-download"]').click();
    await expect(page.locator('[data-deck-id="install"]')).toBeEnabled();
    expect(await hasKiln(page)).toBe(false);
  });
});

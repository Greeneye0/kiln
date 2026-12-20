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
const errors = (page: Page) => page.locator('.k-toast[data-kind="err"]');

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

const BETA = "0.2.1-dev+20261115.b3e7a11";
const launches = (page: Page) => mock(page, "calls").then((c) => (c as string[]).filter((x) => x === "launch_play").length);
/** Back from a test build: the game has the beta's Kiln, and the release's is not downloaded. Play puts it in first. */
async function switchedBack(page: Page, hold: object = DOWNLOAD) {
  await mock(page, "setSwitchBack", BETA, BUNDLE);
  await mock(page, "holdTasks", "runtime_install", hold);
}
const STARTS_WITH_BETA = `Kiln ${BUNDLE} could not be installed: the game starts with Kiln ${BETA} from the beta`;

test("Play after a switch back: the download shows, and Cancel starts the game with the Kiln it has", async ({ page }) => {
  await open(page, "runtime=download");
  await switchedBack(page);
  await page.getByRole("button", { name: /^Play / }).first().click();
  const tray = page.getByRole("button", { name: /^Tasks: Install Kiln 0\.2\.0-dev/ });
  await tray.click();
  expect(await launches(page)).toBe(0);
  await page.getByRole("button", { name: "Cancel Install Kiln 0.2.0-dev" }).click();
  await expect.poll(() => launches(page)).toBe(1);
  await expect(page.locator(".k-toast", { hasText: STARTS_WITH_BETA })).toBeVisible();
  await expect(errors(page)).toHaveCount(0); // the player's own Cancel
  // nothing of it stays as a failure, or holds the next change
  expect(await mock(page, "installs")).toEqual([BUNDLE]);
  await expect(page.getByText("Update to " + BUNDLE + " failed")).toHaveCount(0);
});

test("Play after a switch back whose download fails: the game starts with the Kiln it has, and says so", async ({ page }) => {
  await open(page, "runtime=download");
  await switchedBack(page, { ...DOWNLOAD, fail: "No connection to frostdev.io or GitHub." });
  await page.getByRole("button", { name: /^Play / }).first().click();
  await mock(page, "openGate", "download");
  await expect.poll(() => launches(page)).toBe(1);
  await expect(errors(page).filter({ hasText: STARTS_WITH_BETA })).toContainText("No connection to frostdev.io or GitHub.");
});

/** An install that was canceled (or failed) and could not put every file back: what the backend says then. */
const HALF = {
  code: "io", message: "Put kiln/kiln-core.dll back by hand from /home/player/.local/share/kiln/backups/install/x.",
  detail: { halfInstalled: true },
};

test("Play after a switch back that stopped halfway: the game does not start with half a Kiln, and Runtime keeps saying so", async ({ page }) => {
  await open(page, "runtime=download");
  await switchedBack(page, { ...DOWNLOAD, fail: HALF });
  await page.getByRole("button", { name: /^Play / }).first().click();
  await mock(page, "openGate", "download");
  const said = errors(page).filter({ hasText: "The game did not start: Kiln is only partly installed. Repair Kiln, then press Play again" });
  await expect(said).toContainText(HALF.message);
  await expect(page.locator(".k-toast", { hasText: STARTS_WITH_BETA })).toHaveCount(0);
  await page.evaluate(() => { location.hash = "#/runtime"; });
  await expect(page.getByTestId("runtime-half").first()).toHaveText("Kiln is only partly installed in this game. Install or repair it again before you play.");
  expect(await launches(page)).toBe(0);

  // the next try, canceled: the game still has what the first one left
  await page.evaluate(() => { location.hash = "#/"; });
  await mock(page, "setRuntimePending", BUNDLE);
  await mock(page, "holdTasks", "runtime_install", { ...DOWNLOAD, gate: "again" });
  await page.getByRole("button", { name: /^Play / }).first().click();
  await page.getByRole("button", { name: /^Tasks: Install Kiln 0\.2\.0-dev/ }).click();
  await page.getByRole("button", { name: "Cancel Install Kiln 0.2.0-dev" }).click();
  await expect(page.getByRole("button", { name: /^Cancel Install Kiln/ })).toHaveCount(0);
  await expect(page.getByRole("button", { name: /^Play / }).first()).toBeEnabled();
  expect(await launches(page)).toBe(0);
  // and one that goes through starts it
  await mock(page, "holdTasks", "runtime_install", null);
  await page.getByRole("button", { name: /^Play / }).first().click();
  await expect.poll(() => launches(page)).toBe(1);
});

/** The client game's id. */
const clientId = (page: Page) => page.evaluate(async () => {
  const api = await import("/src/api/commands.ts");
  return (await api.gameList()).find((x) => x.kind === "client")!.id;
});
/** Whether the client game runs (launches counts every launch_play, also one that is refused). */
const started = (page: Page) => page.evaluate(async () => {
  const api = await import("/src/api/commands.ts");
  const g = (await api.gameList()).find((x) => x.kind === "client")!;
  return !!(await api.gameStatus(g.id)).running;
});
const REFUSED = "The game did not start: Kiln is only partly installed. Repair Kiln, then press Play again";
const HALF_TEXT = "Kiln is only partly installed in this game. Install or repair it again before you play.";

test("a Kiln an install left half installed before a restart: Play refuses with Repair, Runtime offers it, and Repair puts it right", async ({ page }) => {
  await open(page, "");
  await mock(page, "markHalfInstalled", await clientId(page));
  await expect(page.getByTestId("play-half-status")).toHaveText(HALF_TEXT);
  await page.getByRole("button", { name: /^Play / }).first().click();
  const said = errors(page).filter({ hasText: REFUSED });
  await expect(said).toBeVisible();
  expect(await started(page)).toBe(false);
  // every file the receipt lists is as it says: only the half install itself tells Runtime to offer Repair
  await said.getByRole("button", { name: "Repair" }).click();
  await expect(page.getByTestId("runtime-half-status")).toHaveText(HALF_TEXT);
  const row = page.getByRole("row").filter({ hasText: BUNDLE });
  await expect(row.getByRole("button", { name: "Repair" })).toBeEnabled();
  await page.locator(".k-banner").filter({ has: page.getByTestId("runtime-half-status") }).getByRole("button", { name: "Repair" }).click();
  await page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" }).getByRole("button", { name: "Install" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: `Kiln ${BUNDLE} installed` })).toBeVisible({ timeout: 8000 });
  await expect(page.getByTestId("runtime-half-status")).toHaveCount(0);
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(page.getByTestId("play-half-status")).toHaveCount(0);
  await page.getByRole("button", { name: /^Play / }).first().click();
  await expect.poll(() => started(page)).toBe(true);
});

test("a half-installed Kiln whose undo put ShroudForge's loader back: Runtime's Repair asks to switch from ShroudForge, as its other Repairs do", async ({ page }) => {
  await open(page, "");
  const id = await clientId(page);
  await mock(page, "markHalfInstalled", id, "shroudforge");
  await page.evaluate((game) => { location.hash = `#/runtime?game=${game}`; }, id);
  await page.locator(".k-banner").filter({ has: page.getByTestId("runtime-half-status") }).getByRole("button", { name: "Repair" }).click();
  await expect(page.getByRole("dialog", { name: "Switch from ShroudForge?" })).toBeVisible();
  // a plain install would only be refused: ShroudForge's loader is in Kiln's place
  await expect(page.getByRole("dialog", { name: /^Install Kiln/ })).toHaveCount(0);
});

test("Runtime's Repair that stops halfway, then a canceled retry: Runtime keeps saying so and Play still refuses", async ({ page }) => {
  await open(page, "", "/runtime");
  await mock(page, "setModified", ["kiln/kiln-core.dll"]);
  await mock(page, "failNextInstall", HALF);
  const row = page.getByRole("row").filter({ hasText: BUNDLE });
  const repair = async () => {
    await row.getByRole("button", { name: "Repair" }).click();
    await page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" }).getByRole("button", { name: "Install" }).click();
  };
  await repair();
  await expect(page.getByTestId("runtime-half").first()).toHaveText(HALF_TEXT);
  // the next try, canceled: undone, the game is as the first one left it
  await mock(page, "holdTasks", "runtime_install", { gate: "again" });
  await repair();
  await page.getByRole("button", { name: "Cancel Install Kiln 0.2.0-dev" }).first().click();
  await expect(page.getByRole("button", { name: /^Cancel Install Kiln/ })).toHaveCount(0);
  await expect(page.getByTestId("runtime-half").first()).toHaveText(HALF_TEXT);
  await page.evaluate(() => { location.hash = "#/"; });
  await page.getByRole("button", { name: /^Play / }).first().click();
  await expect(errors(page).filter({ hasText: REFUSED })).toBeVisible();
  expect(await started(page)).toBe(false);
});

test("the download's errors are in the player's language", async ({ page }) => {
  await page.addInitScript(() => Object.defineProperty(navigator, "languages", { get: () => ["de-DE"] }));
  await open(page, "runtime=download");
  await switchedBack(page, { ...DOWNLOAD, fail: {
    code: "network", message: "Kiln 0.2.0-dev could not be downloaded: the download servers can't be reached.",
    detail: { runtimeFile: { why: "full", kiln: "0.2.0-dev", free: 52_428_800, need: 209_715_200 } },
  } });
  const door = page.locator(".k-door");
  await expect(door).toHaveAccessibleName(/ spielen$/);
  await door.click();
  await mock(page, "openGate", "download");
  const said = errors(page).filter({ hasText: "Für den Download von Kiln 0.2.0-dev ist nicht genug Platz" });
  await expect(said).toContainText("50 MB frei");
  await expect(said).toContainText("gebraucht werden 200 MB");
  await expect(said).not.toContainText("can't be reached");
  await expect.poll(() => launches(page)).toBe(1); // with the Kiln the game has
});

test.describe("Deck", () => {
  test.use({ viewport: { width: 1280, height: 800 } });
  test("Play after a switch back shows the download, and the Kiln screen's Cancel starts the game with the Kiln it has", async ({ page }) => {
    await page.goto("/?runtime=download&deck=steamdeck#/deck");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await switchedBack(page);
    await page.locator('[data-deck-id="mouth"]').click();
    await expect(page.getByTestId("deck-kiln-state")).toContainText("Downloading Kiln 0.2.0-dev: 78 MB of 78 MB");
    expect(await launches(page)).toBe(0);
    await page.evaluate(() => { location.hash = "#/deck/kiln"; });
    await page.locator('[data-deck-id="cancel-download"]').click();
    await expect.poll(() => launches(page)).toBe(1);
  });

  test("Play that first adds a part of Kiln a mod needs shows its download, and the Kiln screen's Cancel ends the start without an error", async ({ page }) => {
    await page.goto("/?runtime=download&deck=steamdeck#/deck");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await mock(page, "setNeededParts", ["admin"]);
    const installed = await page.evaluate(async () => {
      const api = await import("/src/api/commands.ts");
      return (await api.runtimeStatus("client-steam")).receipt!.runtime.version;
    });
    await mock(page, "setRuntimePending", installed);
    await mock(page, "holdTasks", "runtime_install", DOWNLOAD);
    await page.locator('[data-deck-id="mouth"]').click();
    await expect(page.getByTestId("deck-kiln-state")).toContainText("78 MB of 78 MB");
    await page.evaluate(() => { location.hash = "#/deck/kiln"; });
    await page.locator('[data-deck-id="cancel-download"]').click();
    await expect(page.locator('[data-deck-id="cancel-download"]')).toHaveCount(0);
    await expect(errors(page)).toHaveCount(0);
    expect(await launches(page)).toBe(0);
  });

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

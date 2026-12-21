// Deck mode (src/deck/, docs/kiln/launcher/deck.md) at the Steam Deck's 1280×800, in mock mode: how it is chosen,
// spatial focus, every screen reachable and left with B, Play, adding a mod from Downloads, the hold to uninstall,
// dialogs, touch, and every input source (keyboard, the native reader's kiln://gamepad events, the browser Gamepad
// API). `KILN_DECK_SHOTS=<dir>` also saves a screenshot of every screen there.
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

test.use({ viewport: { width: 1280, height: 800 } });

const DECK = "/?deck=steamdeck#/";

/** A press and release on the native reader's event (what src-tauri/src/deck/gamepad.rs emits). */
async function pad(page: Page, button: string, holdMs = 0) {
  const send = (pressed: boolean) => page.evaluate(([b, p]) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
  await send(true);
  if (holdMs) await page.waitForTimeout(holdMs);
  await send(false);
  await page.waitForTimeout(60);
}

const focused = (page: Page) => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null);
const screen = (page: Page) => page.evaluate(() => document.querySelector("[data-deck-screen]")?.getAttribute("data-deck-screen") ?? null);

async function openDeck(page: Page, url = DECK) {
  await page.goto(url);
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  await expect.poll(() => focused(page)).toBe("mouth");
}

test.describe("choosing the UI", () => {
  test("a Steam Deck start (Game Mode env) lands in Deck mode, never mounting the desktop shell", async ({ page }) => {
    await page.addInitScript(() => {
      const get = HTMLCanvasElement.prototype.getContext;
      (window as unknown as { __gl: string[] }).__gl = [];
      HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, ...a: Parameters<typeof get>) {
        if (String(a[0]).startsWith("webgl")) (window as unknown as { __gl: string[] }).__gl.push(this.className);
        return get.apply(this, a);
      } as typeof get;
    });
    await openDeck(page);
    expect(page.url()).toContain("#/deck");
    await expect(page.locator(".k-app")).toHaveCount(0);
    // one WebGL context: the Deck's fire, never the desktop stage's
    await expect(page.locator(".k-stage-gl")).toHaveCount(0);
    const canvases = await page.evaluate(() => (window as unknown as { __gl: string[] }).__gl);
    expect(canvases.filter((c) => c !== "deck-fire-gl")).toEqual([]);
    // the detection is shown for testers
    await page.goto("/?deck=steamdeck#/deck/settings");
    await expect(page.getByTestId("deck-detection")).toContainText("SteamDeck=1");
  });

  test("--deck forces it; --desktop and a plain desktop do not", async ({ page }) => {
    await page.goto("/?deck=forced#/");
    await expect(page.locator(".deck")).toBeVisible();
    await page.goto("/?deck=desktop#/");
    await expect(page.locator(".k-app")).toBeVisible();
    await expect(page.locator(".deck")).toHaveCount(0);
    await page.goto("/#/");
    await expect(page.locator(".k-app")).toBeVisible();
  });

  test("the setting wins over detection, and both UIs switch to each other", async ({ page }) => {
    await openDeck(page);
    // Deck Settings: Start in Auto -> Deck mode -> Desktop
    for (let i = 0; i < 8; i++) await pad(page, "rb");
    await expect.poll(() => screen(page)).toBe("settings");
    await expect.poll(() => focused(page)).toBe("set-desktop");
    await page.keyboard.press("ArrowDown");
    await expect.poll(() => focused(page)).toBe("set-start");
    await pad(page, "a");
    await pad(page, "a");
    await expect(page.locator('[data-deck-id="set-start"]')).toContainText("Desktop");
    // the order (the mock forgets settings on reload, so the rule itself is checked here): flag, setting, detection
    const picks = await page.evaluate(async () => {
      const { chooseUi } = await import("/src/deck/mode.tsx");
      const deck = { detected: true, signals: ["SteamDeck=1"], gamescope: true, device: "jupiter", forced: null };
      const plain = { ...deck, detected: false, signals: [], gamescope: false, device: null };
      const info = (d: unknown) => ({ version: "", kiln: "", platform: "linux", arch: "", dataDir: "", commit: null, mock: true, deck: d });
      const st = (uiMode: string | null) => ({ steamRoots: [], defaultGameId: null, allowHttpModpacks: false, savesKeep: 10, updateCheck: true, uiMode });
      return [
        chooseUi(info(deck) as never, st(null) as never), chooseUi(info(deck) as never, st("desktop") as never), chooseUi(info(plain) as never, st("deck") as never),
        chooseUi(info({ ...deck, forced: "desktop" }) as never, st("deck") as never), chooseUi(info(plain) as never, st("auto") as never), chooseUi(null, null),
      ].map((c) => `${c.ui}:${c.why}`);
    });
    expect(picks).toEqual(["deck:detected", "desktop:setting", "deck:setting", "desktop:flag", "desktop:default", "desktop:default"]);
    // the desktop Settings has the card to go back
    await page.goto("/?deck=steamdeck#/settings");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const card = page.locator(".k-card", { hasText: "Steam Deck" });
    await card.getByRole("radio", { name: "Deck mode" }).click();
    await expect(card.getByRole("radio", { name: "Deck mode" })).toHaveAttribute("aria-checked", "true");
    await card.getByRole("radio", { name: "Auto" }).click();
    await page.getByRole("button", { name: "Open Deck mode" }).click();
    await expect(page.locator(".deck")).toBeVisible();
    // and Deck Settings' first row goes to the desktop UI now (the screen remembers its last focus: "Start in")
    // one tab at a time: the Editor tab draws a whole inventory on the way (the session from the first visit)
    for (const n of ["mods", "add", "catalog", "kiln", "editor", "community", "help", "settings"]) { await pad(page, "rb"); await expect.poll(() => screen(page)).toBe(n); }
    await expect.poll(() => focused(page)).toBe("set-start");
    await pad(page, "up");
    expect(await focused(page)).toBe("set-desktop");
    await pad(page, "a");
    await expect(page.locator(".k-app")).toBeVisible();
  });
});

test.describe("controls", () => {
  test("focus moves predictably with the D-pad and stops at the edges", async ({ page }) => {
    await openDeck(page);
    // (dev.30) left of the mouth: Crucible's Share and Enter a code (Home's text column); right goes back to the mouth
    await page.keyboard.press("ArrowLeft");
    expect(["crucible-share", "crucible-code"]).toContain(await focused(page));
    await page.keyboard.press("ArrowRight");
    expect(await focused(page)).toBe("mouth");
    await page.keyboard.press("ArrowUp");
    expect(await focused(page)).toBe("mouth");
    await page.keyboard.press("ArrowRight");
    expect(await focused(page)).toBe("mouth");
    // a list moves row by row, both ways, with the pad's D-pad too (every kind, by name)
    await pad(page, "rb");
    await expect.poll(() => focused(page)).toBe("mod-emf-beastmaster");
    const order: (string | null)[] = [];
    for (let i = 0; i < 4; i++) { await pad(page, "down"); order.push(await focused(page)); }
    expect(order).toEqual(["mod-shroudforge-better-chests", "mod-kiln-big-stacks", "mod-shroudlink-chestsort", "mod-flame-creative-build"]);
    await pad(page, "up");
    expect(await focused(page)).toBe("mod-shroudlink-chestsort");
    // the focused row is scrolled into view at the bottom of a long list
    for (let i = 0; i < 12; i++) await pad(page, "down");
    const last = await focused(page);
    const box = await page.locator(`[data-deck-id="${last}"]`).boundingBox();
    expect(box!.y + box!.height).toBeLessThanOrEqual(736.5); // sub-pixel: the list scrolled to its end
  });

  test("every screen is reachable with L1/R1 and the menu, and B goes back to Home", async ({ page }) => {
    await openDeck(page);
    const names = ["home", "mods", "add", "catalog", "kiln", "editor", "community", "help", "settings"];
    for (const n of names.slice(1)) {
      await pad(page, "rb");
      await expect.poll(() => screen(page)).toBe(n);
      // every screen gives something focus
      await expect.poll(() => focused(page)).not.toBeNull();
    }
    // no wrap past the last tab
    await pad(page, "rb");
    expect(await screen(page)).toBe("settings");
    // presses that come faster than a tab is drawn all count (the Editor tab draws a whole inventory on the way)
    const burst = (button: string, times: number) => page.evaluate(([b, n]) => {
      const emit = (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock.emit;
      for (let i = 0; i < n; i++) for (const pressed of [true, false]) emit("kiln://gamepad", { kind: "button", button: b, pressed, repeat: false, device: "event9" });
    }, [button, times] as const);
    await burst("lb", 8);
    await expect.poll(() => screen(page)).toBe("home");
    await burst("rb", 5);
    await expect.poll(() => screen(page)).toBe("editor");
    await burst("lb", 2);
    await expect.poll(() => screen(page)).toBe("catalog");
    await burst("rb", 5);
    await expect.poll(() => screen(page)).toBe("settings");
    for (const n of names.slice(1)) {
      await page.goto(`/?deck=steamdeck#/deck/${n === "add" ? "add" : n}`);
      await expect.poll(() => screen(page)).toBe(n);
      await pad(page, "b");
      await expect.poll(() => screen(page)).toBe("home");
      await expect.poll(() => focused(page)).toBe("mouth");
    }
    // Start: the menu lists every screen; B closes it; picking one opens it
    await pad(page, "start");
    await expect(page.locator('[data-deck-dialog="menu"]')).toBeVisible();
    await pad(page, "b");
    await expect(page.locator('[data-deck-dialog="menu"]')).toHaveCount(0);
    await pad(page, "start");
    for (let i = 0; i < 7; i++) await pad(page, "down");
    await pad(page, "a");
    await expect.poll(() => screen(page)).toBe("help");
    // View opens Help from anywhere
    await pad(page, "b");
    await pad(page, "select");
    await expect.poll(() => screen(page)).toBe("help");
  });

  test("keyboard (Steam Input templates): Q/E switch tabs, Escape is B, Enter is A", async ({ page }) => {
    await openDeck(page);
    await page.keyboard.press("e");
    await expect.poll(() => screen(page)).toBe("mods");
    await page.keyboard.press("PageDown");
    await expect.poll(() => screen(page)).toBe("add");
    await page.keyboard.press("q");
    await expect.poll(() => screen(page)).toBe("mods");
    await page.keyboard.press("Escape");
    await expect.poll(() => screen(page)).toBe("home");
  });

  test("the browser Gamepad API drives it when there is no native reader", async ({ page }) => {
    await page.addInitScript(() => {
      const btn = () => ({ pressed: false, touched: false, value: 0 });
      const p = { id: "Xbox 360 Controller (STANDARD GAMEPAD)", index: 0, connected: true, mapping: "standard", timestamp: 0, axes: [0, 0, 0, 0], buttons: Array.from({ length: 17 }, btn) };
      (window as unknown as { __pad: typeof p }).__pad = p;
      Object.defineProperty(navigator, "getGamepads", { value: () => [p] });
    });
    await openDeck(page);
    const hold = async (i: number, ms = 120) => {
      await page.evaluate((k) => { (window as unknown as { __pad: { buttons: { pressed: boolean; value: number }[] } }).__pad.buttons[k] = { pressed: true, value: 1 }; }, i);
      await page.waitForTimeout(ms);
      await page.evaluate((k) => { (window as unknown as { __pad: { buttons: { pressed: boolean; value: number }[] } }).__pad.buttons[k] = { pressed: false, value: 0 }; }, i);
      await page.waitForTimeout(80);
    };
    await page.evaluate(() => window.dispatchEvent(new Event("gamepadconnected")));
    await hold(5); // RB
    await expect.poll(() => screen(page)).toBe("mods");
    // the stick held down repeats: several rows
    await page.evaluate(() => { (window as unknown as { __pad: { axes: number[] } }).__pad.axes[1] = 0.95; });
    await page.waitForTimeout(700);
    await page.evaluate(() => { (window as unknown as { __pad: { axes: number[] } }).__pad.axes[1] = 0; });
    const at = await focused(page);
    expect(["mod-kiln-big-stacks", "mod-shroudlink-chestsort", "mod-flame-creative-build"]).toContain(at);
    await hold(1); // B
    await expect.poll(() => screen(page)).toBe("home");
  });

  test("touch works without the controller", async ({ browser }) => {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 }, hasTouch: true });
    const page = await ctx.newPage();
    await openDeck(page);
    await page.getByRole("button", { name: "Mods", exact: true }).tap();
    await expect.poll(() => screen(page)).toBe("mods");
    const row = page.locator('[data-deck-id="mod-kiln-big-stacks"]');
    await expect(row).toContainText("Off");
    await row.tap();
    await expect(row).toContainText("On");
    // the hint bar's buttons are tappable too: B
    await page.locator('.deck-hint[data-hint="b"]').tap();
    await expect.poll(() => screen(page)).toBe("home");
    await ctx.close();
  });
});

test.describe("what a player does", () => {
  test("Play starts the game", async ({ page }) => {
    await openDeck(page);
    await expect(page.getByTestId("deck-last-boot")).toContainText("Booted");
    // the count covers every kind
    await expect(page.getByTestId("deck-mods")).toContainText("12 mods on, 15 off");
    await pad(page, "a");
    await expect(page.getByTestId("deck-state")).toHaveText(/Starting|Running/);
    await expect(page.locator(".deck-toast")).toContainText("Starting");
    await expect(page.getByTestId("deck-state")).toHaveText(/Running/, { timeout: 8000 });
    await page.evaluate(() => (window as unknown as { __kilnMock: { stopGame: () => void } }).__kilnMock.stopGame());
  });

  test("add a mod from Downloads with A; it is on in the Mods list", async ({ page }) => {
    await openDeck(page);
    await pad(page, "rb");
    await pad(page, "rb");
    await expect.poll(() => screen(page)).toBe("add");
    await expect(page.locator(".deck-title")).toHaveText("Downloads");
    await expect.poll(() => focused(page)).toBe("file-lantern-glow-1.2.0.zip");
    // junk (photos, a png) is not listed
    await expect(page.locator('[data-deck-id="file-holiday-photos.zip"]')).toHaveCount(0);
    await pad(page, "a");
    await expect(page.locator(".deck-toast")).toContainText("Added Lantern Glow");
    await expect(page.locator('[data-deck-id="file-lantern-glow-1.2.0.zip"]')).toContainText("On");
    await pad(page, "lb");
    await expect.poll(() => screen(page)).toBe("mods");
    await expect(page.locator('[data-deck-id="mod-kiln-lantern-glow"]')).toContainText("On");
  });

  test("browse other folders: Places, a folder, B goes back up", async ({ page }) => {
    await openDeck(page);
    await page.goto("/?deck=steamdeck#/deck/add");
    await expect(page.locator(".deck-title")).toHaveText("Downloads");
    await pad(page, "y");
    await expect(page.locator(".deck-places")).toBeVisible();
    await page.locator('[data-deck-id="place-card-SD card"]').focus();
    await pad(page, "a");
    await expect(page.locator(".deck-title")).toHaveText("mmcblk0p1");
    // a folder: A opens it, B comes back
    await expect.poll(() => focused(page)).not.toBeNull();
    await page.locator('[data-deck-id="dir-mods"]').focus();
    await pad(page, "a");
    await expect(page.locator(".deck-title")).toHaveText("mods");
    await expect(page.locator('[data-deck-id="file-big-loot-1.0.0.zip"]')).toBeVisible();
    await pad(page, "b");
    await expect(page.locator(".deck-title")).toHaveText("mmcblk0p1");
    await pad(page, "b");
    await expect(page.locator(".deck-title")).toHaveText("Downloads");
    await pad(page, "b");
    await expect.poll(() => screen(page)).toBe("home");
  });

  test("a modpack zip asks for consent before anything installs", async ({ page }) => {
    await openDeck(page);
    await page.goto("/?deck=steamdeck#/deck/add");
    await page.locator('[data-deck-id="file-server-ember-isles-modpack.zip"]').focus();
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="modpack"]')).toContainText("runs code on your PC");
    await pad(page, "b");
    await expect(page.locator('[data-deck-dialog="modpack"]')).toHaveCount(0);
    expect(await focused(page)).toBe("file-server-ember-isles-modpack.zip");
  });

  test("Mods: A turns a mod off, X removes it after a confirm; the profile is switched in Settings", async ({ page }) => {
    await openDeck(page);
    await pad(page, "rb");
    await expect.poll(() => focused(page)).toBe("mod-emf-beastmaster");
    // no profile switch on the Mods screen
    await expect(page.locator('.deck-hint[data-hint="y"]')).toHaveCount(0);
    await page.locator('[data-deck-id="mod-kiln-new-items"]').focus();
    const row = page.locator('[data-deck-id="mod-kiln-new-items"]');
    await expect(row).toContainText("On");
    await pad(page, "a");
    await expect(row).toContainText("Off");
    await expect(page.locator('.deck-hint[data-hint="a"]')).toContainText("Turn on");
    await pad(page, "x");
    await expect(page.locator('[data-deck-dialog="remove"]')).toBeVisible();
    // under a dialog L1/R1 do nothing
    await pad(page, "rb");
    expect(await screen(page)).toBe("mods");
    // once the check of what else uses it is done, focus is on its primary button (Remove), so A removes
    const remove = page.locator('[data-deck-dialog="remove"]').getByRole("button", { name: "Remove", exact: true });
    await expect(remove).toBeEnabled();
    await expect(remove).toBeFocused();
    await pad(page, "a");
    await expect(row).toHaveCount(0);
    // removed: out of the profile and out of the library
    await expect.poll(() => page.evaluate(async () => (await (await import("/src/api/commands.ts")).libraryList()).some((e) => e.id === "new-items"))).toBe(false);
    // Settings has the profiles: A opens them, B closes
    await page.goto("/?deck=steamdeck#/deck/settings");
    await page.locator('[data-deck-id="set-profile"]').focus();
    await expect(page.locator('[data-deck-id="set-profile"]')).toContainText("Ember run");
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="profiles"]')).toBeVisible();
    await pad(page, "b");
    await expect(page.locator('[data-deck-dialog="profiles"]')).toHaveCount(0);
  });

  test("Kiln: a short press does nothing, holding A uninstalls, then Install puts it back", async ({ page }) => {
    await openDeck(page);
    await page.goto("/?deck=steamdeck#/deck/kiln");
    await expect.poll(() => focused(page)).toBe("facts");
    await pad(page, "down");
    expect(await focused(page)).toBe("uninstall");
    await pad(page, "a", 300);
    await page.waitForTimeout(1200);
    await expect(page.locator('[data-deck-id="uninstall"]')).toBeVisible();
    await page.keyboard.down("Enter");
    await page.waitForTimeout(1400);
    await page.keyboard.up("Enter");
    await expect(page.locator('[data-deck-id="install"]')).toBeVisible({ timeout: 8000 });
    await page.locator('[data-deck-id="install"]').focus();
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="install"]')).toBeVisible();
    await pad(page, "a");
    await expect(page.locator('[data-deck-id="uninstall"]')).toBeVisible({ timeout: 10000 });
  });

  test("first start without a game: Find game, then pick the folder by hand", async ({ page }) => {
    await page.goto("/?mock=empty&deck=steamdeck#/");
    await expect(page.locator(".deck-mouth")).toHaveAttribute("aria-label", /Find game/, { timeout: 8000 });
    await expect(page.getByTestId("deck-kiln-state")).toContainText("Game not found");
    await page.locator(".deck-mouth").focus();
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="find-game"]')).toBeVisible({ timeout: 8000 });
    await page.locator('[data-deck-id="place-games-Steam games"]').focus();
    await pad(page, "a");
    await page.locator('[data-deck-id="dir-Enshrouded"]').waitFor();
    await page.locator('[data-deck-id="dir-Enshrouded"]').focus();
    await pad(page, "a");
    await expect.poll(() => focused(page)).toBe("use-folder");
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="find-game"]')).toHaveCount(0);
    await expect(page.locator(".deck-mouth")).toHaveAttribute("aria-label", /Install/);
    // what opened the dialog (Pick folder) is gone: focus lands on the screen's first stop, the arch
    await expect.poll(() => focused(page)).toBe("mouth");
  });

  test("the Hearth fire runs in Deck mode: the mouth on Home, the pilot light elsewhere; Settings turns it off", async ({ page }) => {
    await openDeck(page);
    const gl = await page.evaluate(() => !!document.createElement("canvas").getContext("webgl"));
    test.skip(!gl, "no WebGL in this browser");
    await expect(page.locator(".deck")).toHaveAttribute("data-gl", "1");
    await expect(page.locator(".deck-fire-gl")).toBeVisible();
    // the focused Play arch shows the gold ring over the shader's mouth
    await expect(page.locator(".deck-mouth-ring")).toHaveCSS("opacity", "1");
    await page.goto("/?deck=steamdeck#/deck/settings");
    await page.locator('[data-deck-id="set-fire"]').focus();
    await expect(page.locator('[data-deck-id="set-fire"]')).toContainText("On");
    await pad(page, "a");
    await expect(page.locator('[data-deck-id="set-fire"]')).toContainText("Off");
    await expect(page.locator(".deck")).not.toHaveAttribute("data-gl", "1");
    await expect(page.locator(".deck-fire-gl")).toBeHidden();
    // the CSS fire still burns in the arch
    await pad(page, "b");
    await expect(page.locator(".deck-mouth-fire")).toBeVisible();
  });

  // 0.2.0-dev.33.4: the fire that flickered on the way back to Home (Deck checklist item 7; seen once, not reproduced). What
  // the fire's code gets wrong is checked here: its heat had two writers, a lost WebGL context was never rebuilt, and a
  // focus event the page missed left the fire a still frame. Frames are counted at the WebGL call.
  /** Counts the fire's frames (window.__draws) from before the page starts. */
  async function countDraws(page: Page) {
    await page.addInitScript(() => {
      const w = window as unknown as { __draws: number };
      w.__draws = 0;
      const draw = WebGLRenderingContext.prototype.drawArrays;
      WebGLRenderingContext.prototype.drawArrays = function (this: WebGLRenderingContext, ...a: Parameters<typeof draw>) { w.__draws++; return draw.apply(this, a); };
    });
  }
  const draws = (page: Page) => page.evaluate(() => (window as unknown as { __draws: number }).__draws);
  const hasWebgl = (page: Page) => page.evaluate(() => !!document.createElement("canvas").getContext("webgl"));

  test("the fire's heat has one owner: Home's own while Home is up, the top bar's on every other tab", async ({ page }) => {
    await openDeck(page);
    const fire = () => page.evaluate(async () => {
      const url = "/src/deck/Fire.tsx";
      const f = await import(/* @vite-ignore */ url);
      return { play: f.deckFire.play as boolean, home: (f.deckFire.home ?? null) as string | null, bar: f.deckFire.heat as string, now: f.fireHeat(f.deckFire) as string };
    });
    const home = await fire();
    expect(home.play).toBe(true);
    expect(home.home).not.toBeNull();
    expect(home.now).toBe(home.home);
    // another tab: Home and its heat are gone; the bar's is the fire's
    await pad(page, "rb");
    await expect.poll(() => screen(page)).not.toBe("home");
    const other = await fire();
    expect(other.play).toBe(false);
    expect(other.home).toBeNull();
    expect(other.now).toBe(other.bar);
    // back to Home (B): Home's own heat again
    await pad(page, "b");
    await expect.poll(() => screen(page)).toBe("home");
    const back = await fire();
    expect(back.play).toBe(true);
    expect(back.home).not.toBeNull();
    expect(back.now).toBe(back.home);
  });

  test("a lost WebGL context is built again when the driver gives it back; the CSS arch stands in meanwhile", async ({ page }) => {
    await countDraws(page);
    await openDeck(page);
    test.skip(!(await hasWebgl(page)), "no WebGL in this browser");
    await expect(page.locator(".deck")).toHaveAttribute("data-gl", "1");
    const lose = await page.evaluate(() => {
      const canvas = document.querySelector<HTMLCanvasElement>(".deck-fire-gl")!;
      const ext = canvas.getContext("webgl")?.getExtension("WEBGL_lose_context") ?? null;
      (window as unknown as { __lose: unknown }).__lose = ext;
      return !!ext;
    });
    test.skip(!lose, "no WEBGL_lose_context in this browser");
    type Lose = { loseContext(): void; restoreContext(): void };
    await page.evaluate(() => (window as unknown as { __lose: Lose }).__lose.loseContext());
    await expect(page.locator(".deck")).not.toHaveAttribute("data-gl", "1");
    await expect(page.locator(".deck-mouth-fire")).toBeVisible();
    await page.evaluate(() => (window as unknown as { __lose: Lose }).__lose.restoreContext());
    await expect(page.locator(".deck")).toHaveAttribute("data-gl", "1");
    await expect(page.locator(".deck-fire-gl")).toBeVisible();
    await expect(page.locator(".deck-mouth-fire")).toBeHidden();
    // and it draws again
    const n = await draws(page);
    await expect.poll(() => draws(page)).toBeGreaterThan(n + 3);
  });

  test("a focus event the page missed does not leave the fire a still frame while the document has focus", async ({ page }) => {
    await countDraws(page);
    await openDeck(page);
    test.skip(!(await hasWebgl(page)), "no WebGL in this browser");
    test.skip(!(await page.evaluate(() => document.hasFocus())), "the page has no focus in this browser");
    await expect(page.locator(".deck")).toHaveAttribute("data-gl", "1");
    // the page was told the window lost focus, and was never told it got it back (the document has it)
    await page.evaluate(() => window.dispatchEvent(new Event("blur")));
    // the mouth's spring and the heat settle in about three seconds; after that a fire that thinks it is away draws nothing
    await page.waitForTimeout(4000);
    const n = await draws(page);
    await page.waitForTimeout(700);
    expect((await draws(page)) - n).toBeGreaterThan(8);
  });

  test("Help shows the exact launch option and the steps", async ({ page }) => {
    await openDeck(page);
    await page.goto("/?deck=steamdeck#/deck/help");
    await expect(page.getByTestId("deck-launch-option")).toHaveText('WINEDLLOVERRIDES="dinput8=n,b" %command%');
    await expect(page.locator(".deck-help")).toContainText("Launch Options");
    await expect(page.locator(".deck-help")).toContainText("Add a Non-Steam Game");
    // 0.2.0-dev.33.1: Steam has no Games menu now: Library, Add a game (bottom left), Add a Non-Steam Game; the ☰ glyph is named
    await expect(page.locator(".deck-help")).toContainText("In Library, choose Add a game (bottom left), then Add a Non-Steam Game.");
    await expect(page.locator(".deck-help")).toContainText("or the Menu button");
    await expect.poll(() => focused(page)).toBe("help-steam");
    await pad(page, "down");
    expect(await focused(page)).toBe("help-noload");
    await expect(page.locator(".deck-help")).toContainText("kiln/logs/proxy.log");
    await pad(page, "down");
    expect(await focused(page)).toBe("help-add");
  });
});

test("screenshots of every Deck screen (KILN_DECK_SHOTS)", async ({ page }) => {
  const dir = process.env.KILN_DECK_SHOTS;
  test.skip(!dir, "set KILN_DECK_SHOTS=<dir>");
  mkdirSync(dir!, { recursive: true });
  const shot = async (name: string) => { await page.waitForTimeout(450); await page.screenshot({ path: `${dir}/${name}.png` }); };
  await openDeck(page);
  await shot("01-home");
  await page.goto("/?deck=steamdeck#/deck/settings");
  await page.locator('[data-deck-id="set-profile"]').focus();
  await pad(page, "a");
  await shot("02-settings-profile");
  await pad(page, "b");
  for (const [n, file] of [["mods", "03-mods"], ["add", "04-add-mods"], ["kiln", "06-kiln"], ["help", "07-help"], ["settings", "08-settings"]] as const) {
    await page.goto(`/?deck=steamdeck#/deck/${n}`);
    await expect.poll(() => screen(page)).toBe(n);
    await shot(file);
    if (n === "add") {
      await pad(page, "y");
      await shot("05-add-mods-places");
    }
  }
  await pad(page, "start");
  await shot("09-menu");
  await page.goto("/?mock=empty&deck=steamdeck#/");
  await expect(page.locator(".deck-mouth")).toHaveAttribute("aria-label", /Find game/, { timeout: 8000 });
  await shot("10-home-no-game");
  await page.goto("/?mock=fresh&deck=steamdeck#/");
  await expect(page.locator(".deck-mouth")).toHaveAttribute("aria-label", /Install/, { timeout: 8000 });
  await shot("11-home-install-kiln");
  await page.goto("/?deck=steamdeck#/deck/kiln");
  await page.locator('[data-deck-id="uninstall"]').focus();
  await page.keyboard.down("Enter");
  await page.waitForTimeout(700);
  await page.screenshot({ path: `${dir}/12-kiln-holding.png` });
  await page.keyboard.up("Enter");
});

test.describe("notices", () => {
  const KEPT = { retained: [{ path: "mods/XHL-Vein-Mining", reason: "files Kiln placed were changed or removed, or code was added (native-plugin.ini). It is off in the profile, but its own loader may still load it from there.", mayRun: true }] };
  const plan = (page: Page, r: unknown = KEPT) => page.evaluate((r) => (window as unknown as { __kilnMock: { planActivation: (r: unknown) => void } }).__kilnMock.planActivation(r), r);

  test("adding a mod or a modpack from Downloads says what writing the profile kept", async ({ page }) => {
    await openDeck(page);
    await page.goto("/?deck=steamdeck#/deck/add");
    await expect.poll(() => focused(page)).toBe("file-lantern-glow-1.2.0.zip");
    await plan(page);
    await pad(page, "a");
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("mods/XHL-Vein-Mining");
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
    await page.locator('[data-deck-id="file-server-ember-isles-modpack.zip"]').focus();
    await pad(page, "a");
    const install = page.locator('[data-deck-dialog="modpack"]').getByRole("button", { name: "Install", exact: true });
    await expect(install).toBeEnabled();
    // the same folder again is not raised again (each sentence once per game: shell/notices.ts); another one is
    await plan(page, { retained: [{ ...KEPT.retained[0], path: "mods/XHL-Auto-Loot" }, ...KEPT.retained] });
    await install.click();
    await expect(notice).toContainText("mods/XHL-Auto-Loot", { timeout: 8000 });
    await expect(notice).not.toContainText("mods/XHL-Vein-Mining");
  });

  test("adding a mod from Downloads says what else it changed in the profile", async ({ page }) => {
    await openDeck(page);
    await page.goto("/?deck=steamdeck#/deck/add");
    await expect.poll(() => focused(page)).toBe("file-lantern-glow-1.2.0.zip");
    const line = "XHL-Core 1.4.0 stays in the profile: the XHL-Core that came with XHL-Auto-Loot is older.";
    await page.evaluate((n) => (window as unknown as { __kilnMock: { planAddNotices: (l: string[]) => void } }).__kilnMock.planAddNotices([n]), line);
    await pad(page, "a");
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Changes in your mod list");
    await expect(notice).toContainText(line);
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
  });

  test("a long notice scrolls with the right stick, comes once, and focus goes back after several", async ({ page }) => {
    await openDeck(page);
    const many = Array.from({ length: 12 }, (_, i) => ({ path: `/home/player/.local/share/Steam/steamapps/common/Enshrouded/mods/Mod-${i}`, reason: "files Kiln placed were changed or removed, or code was added (native-plugin.ini). It is off in the profile, but its own loader may still load it from there.", mayRun: true }));
    expect(await focused(page)).toBe("mouth");
    await page.evaluate(async (retained) => {
      const { notifyActivation } = await import("/src/shell/notices.ts");
      const a = { gameId: "client-steam", profileId: "ember-run", generation: 9, pathMode: "z", profileJson: "/x", copied: 0, fingerprint: "kms1:00", activated: "2026-11-11T10:00:00Z", retained };
      await notifyActivation(a as never);
      // the next activation says the same while that notice is open: no second copy
      await notifyActivation(a as never);
      await notifyActivation({ ...a, retained: [], warnings: ["a second notice"] } as never);
    }, many);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Some mod folders were kept");
    await expect(notice).not.toContainText("(2 times)");
    const body = notice.locator("[data-deck-notice]");
    const fits = await body.evaluate((el) => el.scrollHeight <= el.clientHeight);
    expect(fits, "a dozen folders do not fit at 1280x800").toBe(false);
    const send = (value: number) => page.evaluate((v) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
      .emit("kiln://gamepad", { kind: "axis", axis: "ry", value: v, device: "event9" }), value);
    for (let i = 0; i < 20; i++) await send(1);
    await send(0);
    await expect.poll(() => body.evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
    await pad(page, "a");
    await expect(notice).toContainText("Notes on your mods");
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
    await expect.poll(() => focused(page)).toBe("mouth");
  });

  test("an error folded into the earlier notices stays with them until the player closes them", async ({ page }) => {
    // the error and nine notices come in one go: the error is folded before the bar ever drew it. Nothing is known of
    // it then (not that it was seen, not that it fits), so it does not go by itself: short or long
    await openDeck(page);
    await page.clock.install();
    const long = Array.from({ length: 12 }, (_, i) => `piece ${i} of an error nobody has seen yet, with /a/long/path/${i}.`).join(" ");
    await page.evaluate(async (m) => {
      const { toast } = await import("/src/ui/Toast.tsx");
      toast.error({ code: "io", message: "an old error" });
      toast.error({ code: "io", message: m }, "Could not read the library");
      for (let i = 0; i < 9; i++) toast.info(`Kept folder ${i}`, `mods/Mod-${i}: may still run`, { ms: 0 });
    }, long);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("earlier notices");
    await page.clock.fastForward(7000);
    await expect(notice).toContainText("Kept folder 0");
    await expect(notice).toContainText("an old error");
    await expect(notice).toContainText("piece 11");
    // closing the earlier notices closes what is in them
    await pad(page, "a");
    await expect(notice).not.toContainText("an old error");
  });

  // (0.2.0-dev.33.12, HTR O1) the Deck's Close all: from three lasting notices on (the one on screen too), Y closes
  // every one of them as OK would (each counts as seen), never their buttons; the bar's short toasts are not among them
  test("three lasting notices: Y closes all of them; two have no Close all", async ({ page }) => {
    await openDeck(page);
    const push = (from: number, n: number) => page.evaluate(async ([from, n]) => {
      const { toast } = await import("/src/ui/Toast.tsx");
      const w = window as unknown as { __closed?: number[]; __undo?: number };
      w.__closed ??= [];
      w.__undo ??= 0;
      for (let i = from; i < from + n; i++)
        toast.info(`Kept folder ${i}`, `mods/Mod-${i}: may still run`, { ms: 0, onClosed: () => w.__closed!.push(i), actions: [{ label: "Undo", onClick: () => { w.__undo!++; } }] });
    }, [from, n] as const);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await push(0, 2);
    await expect(notice).toContainText("Kept folder 0");
    await expect(notice.getByRole("button", { name: /Close all/ })).toHaveCount(0);
    await push(2, 1);
    await expect(notice.getByRole("button", { name: "Close all (3)" })).toBeVisible();
    await page.evaluate(async () => { (await import("/src/ui/Toast.tsx")).toast.ok("Saved a thing"); });
    await pad(page, "y");
    await expect(notice).toHaveCount(0);
    expect(await page.evaluate(() => (window as unknown as { __closed: number[] }).__closed)).toEqual([0, 1, 2]);
    expect(await page.evaluate(() => (window as unknown as { __undo: number }).__undo)).toBe(0);
    expect(await page.evaluate(async () => (await import("/src/ui/Toast.tsx")).useToasts.getState().items.map((i) => i.title))).toEqual(["Saved a thing"]);
  });

  test("(33.25, HTR) a notice with Undo: a primary OK first, with focus; A on it closes without Undo", async ({ page }) => {
    await openDeck(page);
    // deck/screens/Mods.tsx: switching mods off that leaves companions on is such a notice (ms 0, Undo)
    await page.evaluate(async () => {
      const { toast, undoAction } = await import("/src/ui/Toast.tsx");
      const w = window as unknown as { __closed: number; __undo: number };
      w.__closed = 0;
      w.__undo = 0;
      toast.info("Switched off 2 mods", "Ember Core stays on: Lantern Glow needs it.", { ms: 0, onClosed: () => { w.__closed++; }, actions: [undoAction(() => { w.__undo++; })] });
    });
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Switched off 2 mods");
    const buttons = await notice.locator(".deck-btn").evaluateAll((els) => els.map((e) => `${e.textContent}${e.classList.contains("primary") ? ":primary" : ""}`));
    expect(buttons).toEqual(["OK:primary", "Undo"]);
    await expect.poll(() => page.evaluate(() => document.activeElement?.textContent ?? null)).toBe("OK");
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
    expect(await page.evaluate(() => (window as unknown as { __closed: number; __undo: number }).__closed)).toBe(1);
    expect(await page.evaluate(() => (window as unknown as { __closed: number; __undo: number }).__undo)).toBe(0);
  });

  test("an error that waits behind the two the bar shows gets its six seconds when it is drawn", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    await page.evaluate(async () => {
      const { toast } = await import("/src/ui/Toast.tsx");
      for (const n of ["first", "second", "third"]) toast.error({ code: "io", message: `${n} error` });
    });
    const bar = page.locator(".deck-toasts");
    await expect(bar).toContainText("second error");
    await expect(bar).toContainText("third error");
    await expect(bar).not.toContainText("first error");   // behind the two that are shown
    await page.clock.fastForward(6500);
    await expect(bar).toContainText("first error");        // not gone unseen: it is drawn now
    await expect(bar).not.toContainText("third error");
    await page.clock.fastForward(6500);
    await expect(bar).toHaveCount(0);
  });

  test("a notice counts as seen when the player closes its dialog, not when it is displayed", async ({ page }) => {
    // two notices; the Deck shows one dialog at a time; the player closes the first, the second is displayed, the
    // launcher closes: the second comes again, the first does not
    await openDeck(page);
    const act = { gameId: "client-steam", profileId: "ember-run", generation: 9, pathMode: "z", profileJson: "/x", copied: 0, fingerprint: "kms1:00",
      activated: "2026-11-11T10:00:00Z", ...KEPT, warnings: ["shroudforge:a: the second notice"] };
    const notify = () => page.evaluate(async (a) => { await (await import("/src/shell/notices.ts")).notifyActivation(a as never); }, act);
    await notify();
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Some mod folders were kept");
    await expect(notice).not.toContainText("the second notice");
    await pad(page, "a");
    await expect(notice).toContainText("the second notice");
    // the launcher closes with the second one displayed, not closed
    await page.evaluate(async () => { (await import("/src/ui/Toast.tsx")).useToasts.setState({ items: [] }); });
    await expect(notice).toHaveCount(0);
    // the next activation says both again: the closed folder notice does not come, the displayed one does
    await notify();
    await expect(notice).toContainText("Notes on your mods");
    await expect(notice).toContainText("the second notice");
    await expect(notice).not.toContainText("mods/XHL-Vein-Mining");
    // closed with B now: not again
    await pad(page, "b");
    await expect(notice).toHaveCount(0);
    await notify();
    await page.waitForTimeout(300);
    await expect(notice).toHaveCount(0);
  });

  test("a long error opens as a notice: all its text, on the screen, scrolled and closed with the pad", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    const long = Array.from({ length: 12 }, (_, i) => `part ${i} of a long error from the backend that names /home/player/.local/share/kiln/library/x/${i}.`).join(" ");
    await page.evaluate(async (m) => { (await import("/src/ui/Toast.tsx")).toast.error({ code: "io", message: m }, "Could not add the mod"); }, long);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Could not add the mod");
    const body = notice.locator("[data-deck-notice]");
    await expect(body).toContainText("part 0 of a long error");
    await expect(body).toContainText("part 11");
    // not in the bar any more, and nothing of the dialog is outside the 1280x800 screen
    await expect(page.locator(".deck-toast.err")).toHaveCount(0);
    const box = (await notice.locator(".deck-dialog").boundingBox())!;
    expect(box.y, "the dialog's top is on the screen").toBeGreaterThanOrEqual(0);
    expect(box.y + box.height, "the dialog's bottom is on the screen").toBeLessThanOrEqual(800);
    expect(box.x >= 0 && box.x + box.width <= 1280, "the dialog's sides are on the screen").toBe(true);
    // it does not go after six seconds: the player closes it
    await page.clock.fastForward(7000);
    await expect(notice).toContainText("part 11");
    // what does not fit scrolls with the right stick
    const fits = await body.evaluate((el) => el.scrollHeight <= el.clientHeight);
    if (!fits) {
      const send = (value: number) => page.evaluate((v) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
        .emit("kiln://gamepad", { kind: "axis", axis: "ry", value: v, device: "event9" }), value);
      for (let i = 0; i < 20; i++) await send(1);
      await send(0);
      await expect.poll(() => body.evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
    }
    await pad(page, "b");
    await expect(notice).toHaveCount(0);
    await expect.poll(() => focused(page)).toBe("mouth");
  });

  test("an error whose long text is its title opens as a notice too, with the text in the body", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    const long = Array.from({ length: 12 }, (_, i) => `part ${i} of a failure to start the game that names /home/player/.local/share/Steam/steamapps/common/Enshrouded/x/${i}.`).join(" ");
    // no title given: toast.error puts the message into the title, and only the code into the detail
    await page.evaluate(async (m) => { (await import("/src/ui/Toast.tsx")).toast.error({ code: "io", message: m }); }, long);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice.locator(".deck-dialog-title")).toHaveText("Something went wrong");
    const body = notice.locator("[data-deck-notice]");
    await expect(body).toContainText("part 0 of a failure");
    await expect(body).toContainText("part 11");
    await expect(page.locator(".deck-toast.err")).toHaveCount(0);
    const box = (await notice.locator(".deck-dialog").boundingBox())!;
    expect(box.y >= 0 && box.y + box.height <= 800, "the dialog is on the screen").toBe(true);
    await page.clock.fastForward(7000);
    await expect(body).toContainText("part 11");
    await pad(page, "b");
    await expect(notice).toHaveCount(0);
  });

  test("a long error folded into the earlier notices stays until the player has closed them", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    const long = Array.from({ length: 12 }, (_, i) => `part ${i} of a long error that names /home/player/.local/share/kiln/library/x/${i}.`).join(" ");
    await page.evaluate(async (m) => {
      const { toast } = await import("/src/ui/Toast.tsx");
      toast.info("Kept folder first", "mods/First: may still run", { ms: 0 });   // a notice is open
      toast.error({ code: "io", message: m }, "Could not add the mod");           // the long error waits behind it
    }, long);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Kept folder first");
    await page.waitForTimeout(100);
    // more notices than stay loose: the oldest, the long error among them, fold into "earlier notices"
    await page.evaluate(async () => {
      const { toast } = await import("/src/ui/Toast.tsx");
      for (let i = 0; i < 9; i++) toast.info(`Kept folder ${i}`, `mods/Mod-${i}: may still run`, { ms: 0 });
    });
    await expect(notice).toContainText("earlier notices");
    await expect(notice).toContainText("part 11");
    await page.clock.fastForward(7000);
    await expect(notice).toContainText("part 11");   // a short folded error would be gone by now; this one is not
    await expect(notice).toContainText("Could not add the mod");
  });

  test("an error whose text grows after it was shown is measured again", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    await page.evaluate(async () => { (await import("/src/ui/Toast.tsx")).toast.error({ code: "io", message: "A short reason." }, "Could not add the mod"); });
    const toast = page.locator(".deck-toast.err");
    await expect(toast).toContainText("A short reason.");
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toHaveCount(0);
    // the text inside grows without the toast rendering again (what a detail that is a component of its own does)
    await page.evaluate(() => {
      const inner = document.querySelector(".deck-toast.err .deck-toast-detail > span")!;
      inner.textContent = Array.from({ length: 40 }, (_, i) => `line ${i} of the reasons, each one long enough to wrap in the bar.`).join(" ");
    });
    await expect(notice).toHaveCount(1);
    await expect(notice).toContainText("Could not add the mod");
    await expect(toast).toHaveCount(0);
    await page.clock.fastForward(7000);
    await expect(notice).toHaveCount(1);   // it is a notice now: it stays until closed
    await pad(page, "b");
    await expect(notice).toHaveCount(0);
  });

  test("a short error stays in the bar with all its text and goes after six seconds", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    await page.evaluate(async () => { (await import("/src/ui/Toast.tsx")).toast.error({ code: "io", message: "The archive is not a mod Kiln knows." }, "Could not add the mod"); });
    const toast = page.locator(".deck-toast.err");
    const detail = toast.locator(".deck-toast-detail");
    await expect(detail).toContainText("The archive is not a mod Kiln knows.");
    expect(await detail.evaluate((el) => el.scrollHeight <= el.clientHeight + 1), "a short error's detail is cut").toBe(true);
    await expect(page.locator('[data-deck-dialog="notice"]')).toHaveCount(0);
    const box = (await toast.boundingBox())!;
    expect(box.y + box.height).toBeLessThanOrEqual(800);
    await page.clock.fastForward(7000);
    await expect(toast).toHaveCount(0);
  });

  test("an error of four lines still fits the bar; one line more makes it a notice", async ({ page }) => {
    await openDeck(page);
    await page.clock.install();
    const push = (m: string) => page.evaluate(async (text) => { (await import("/src/ui/Toast.tsx")).toast.error({ code: "io", message: text }, "Could not add the mod"); }, m);
    // grow the text until the bar no longer holds it: the last text that fit was never cut, the first that did not is a dialog
    let text = "word";
    let fitted = 0;
    for (let i = 0; i < 400; i++) {
      await push(text);
      await page.waitForTimeout(30);
      if (await page.locator('[data-deck-dialog="notice"]').count()) break;
      const detail = page.locator(".deck-toast.err .deck-toast-detail").last();
      expect(await detail.evaluate((el) => el.scrollHeight <= el.clientHeight + 1), `cut in the bar at ${text.length} characters`).toBe(true);
      fitted = text.length;
      await page.clock.fastForward(7000);
      text += " another word of the error";
    }
    expect(fitted, "some error fits the bar").toBeGreaterThan(100);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toHaveCount(1);
    await expect(notice.locator("[data-deck-notice]")).toContainText(text);
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
  });

  test("Settings reads the notes about mod folders again and turns them off", async ({ page }) => {
    await openDeck(page);
    const OWN = "shroudforge:better-chests: the game uses your own folder /games/Enshrouded/mods/BetterChests for this mod; Kiln leaves it as it is and places no copy of its own.";
    await page.evaluate(async (own) => {
      const { notifyActivation } = await import("/src/shell/notices.ts");
      await notifyActivation({ gameId: "client-steam", profileId: "ember-run", generation: 9, pathMode: "z", profileJson: "/x", copied: 0, fingerprint: "kms1:00",
        activated: "2099-01-01T00:00:00Z", warnings: [own] } as never);
    }, OWN);
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText(OWN);
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
    await page.evaluate(() => { location.hash = "#/deck/settings"; });
    const read = page.locator('[data-deck-id="set-notes"]');
    await expect(read).toContainText("1");
    const sw = page.locator('[data-deck-id="set-notes-switch"]');
    await expect(sw).toContainText("On");
    await sw.focus();
    await pad(page, "a");
    await expect(sw).toContainText("Off");
    await expect.poll(() => page.evaluate(async () => (await (await import("/src/api/commands.ts")).appSettingsGet()).modFolderNotes)).toBe(false);
    await page.evaluate(async (own) => {
      const { notifyActivation } = await import("/src/shell/notices.ts");
      await notifyActivation({ gameId: "client-steam", profileId: "ember-run", generation: 10, pathMode: "z", profileJson: "/x", copied: 0, fingerprint: "kms1:00",
        activated: "2099-01-01T00:00:01Z", warnings: [own, "shroudforge:x: another note"] } as never);
    }, OWN);
    await expect(read).toContainText("2");
    await expect(notice).toHaveCount(0);
    await read.focus();
    await pad(page, "a");
    const dialog = page.locator('[data-deck-dialog="folder-notes"]');
    await expect(dialog).toContainText(OWN);
    await expect(dialog).toContainText("another note");
    await pad(page, "b");
    await expect(dialog).toHaveCount(0);
  });

  test("the retained-folder warning shows its paths and reasons and a pad closes it", async ({ page }) => {
    await openDeck(page);
    await page.evaluate(() => (window as unknown as { __kilnMock: { planActivation: (r: unknown) => void } }).__kilnMock.planActivation({
      retained: [{ path: "mods/XHL-Vein-Mining", reason: "files Kiln placed were changed or removed, or code was added (native-plugin.ini). It is off in the profile, but its own loader may still load it from there.", mayRun: true }],
      keptFiles: ["xhl:xhl-vein-mining: kept runtime settings (config.txt) in kiln/state/placed-settings/xhl/xhl-vein-mining"],
    }));
    // profiles are in Settings
    await page.goto("/?deck=steamdeck#/deck/settings");
    await page.locator('[data-deck-id="set-profile"]').focus();
    expect(await focused(page)).toBe("set-profile");
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="profiles"]')).toBeVisible();
    await page.locator('[data-deck-id="profile-vanilla-plus"]').click();
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toContainText("Some mod folders were kept");
    await expect(notice).toContainText("mods/XHL-Vein-Mining");
    await expect(notice).toContainText("native-plugin.ini");
    await expect(notice).toContainText("may still load it");
    // A on its OK closes it; the next notice follows, B closes that one
    await pad(page, "a");
    await expect(notice).toContainText("Mod settings kept");
    await expect(notice).toContainText("placed-settings");
    await pad(page, "b");
    await expect(notice).toHaveCount(0);
  });
});

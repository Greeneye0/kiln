// The look editors' 3D character in the launcher (dev33 char3d lane 5: components/CharacterPreview.tsx registers
// src/editor/kiln/char3d as LookViewport.jsx's renderer), in Chromium's WebGL2 (SwiftShader), over a SYNTHETIC character
// art (tests/char3d/drawable.ts: lane 3's synthetic index drawn by lane 2's cube-man) served at the mock's
// `/assets-local/character/`. The art's status comes from the browser mock (`?charArt=`, api/mock.ts). No game data;
// the real art's shots run on the PC only (tests/char3d-editor-real.spec.ts).
// Checks: the save editor's Appearance (both launcher looks), the Deck's and a server profile's look draw the character;
// every pick reaches the view; the camera follows the tab; drag turns; every no-art state keeps the stand-in and says
// one sentence with its button; the game running drops the WebGL context; a lost context; a mod look drawn as the
// game's; three.js and the art load only on the first mount; repeated mounts leave nothing on the GPU.
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import config from "../playwright.config";
import { pickerModLooks, syntheticModLooks } from "../unit/char-index-fixture";
import { artFile, drawableArt, type DrawableArt } from "./char3d/drawable";

test.use({ launchOptions: { executablePath: config.use?.launchOptions?.executablePath, args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist", "--js-flags=--expose-gc"] } });

const SHOTS = "test-results/char3d-editor-shots";
type Host = HTMLElement & { __char3d?: { debug: any } };
type Mock = { externalStart: (id: string) => void; stopGame: (id?: string) => void; holdTasks: (kind: string, hold: { gate: string; fail?: string } | null) => void; openGate: (name: string) => void; assetsReadable: () => void };

/** Serves the synthetic art at the mock's character art address; returns the paths asked for (`asked`: with their query). */
async function serveArt(page: Page, art: DrawableArt = drawableArt(), mods: unknown = null, asked: string[] = []) {
  const seen: string[] = [];
  await page.route("**/assets-local/character/**", (route) => {
    const url = new URL(route.request().url());
    const path = decodeURIComponent(url.pathname).replace(/^.*\/assets-local\/character\//, "");
    seen.push(path);
    asked.push(path + url.search);
    const f = artFile(art, path);
    return f ? route.fulfill({ status: 200, body: f.body, contentType: f.type }) : route.fulfill({ status: 404, body: "" });
  });
  if (mods) await page.route(/\/assets-local\/editor\/modded\/looks\.json(\?.*)?$/, (route) => route.fulfill({ status: 200, json: mods }));
  return seen;
}

const view = (page: Page) => page.getByTestId("look-viewport").first();
const note = (page: Page) => page.getByTestId("look-viewport-note").first();
const lookTab = (page: Page, id: string) => page.locator(`[data-look-tab="${id}"]`).first();
const appearance = (page: Page) => page.getByRole("tab", { name: "Appearance", exact: true });
const mock = (page: Page, f: (m: Mock) => void) => page.evaluate(`(${f.toString()})(window.__kilnMock)`);
/** The character art's status as the backend (the mock) gives it now. */
const character = (page: Page) => page.evaluate(async () => {
  const api = await import(/* @vite-ignore */ "/src/api/commands.ts");
  const c = (await api.appAssetsStatus()).character;
  return { present: c?.present, task: c?.task ?? null };
});

async function openEditor(page: Page, query = "charArt=ready", deck = false) {
  await page.goto(deck ? `/?ui=deck&${query}#/deck/editor` : `/?${query}#/editor`);
  await expect(page.locator(deck ? ".dke-name" : ".k-page-title")).toContainText("Aldric", { timeout: 20000 });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
}
/** The view's debug hooks (dev builds: char3d/index.js puts its handle on the host) once three.js is in. */
async function debugReady(page: Page) {
  await expect.poll(() => page.evaluate(() => !!(document.querySelector(".ke-lv-host") as Host | null)?.__char3d?.debug), { timeout: 30000 }).toBe(true);
}
/** Waits until the view has the look it was last given on its stage (CharacterView debug.drawn), then two frames. */
const drawn = (page: Page) => page.evaluate(async () => {
  await (document.querySelector(".ke-lv-host") as Host).__char3d!.debug.drawn();
  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
});
const stats = (page: Page) => page.evaluate(() => (document.querySelector(".ke-lv-host") as Host).__char3d!.debug.stats());
const hairModel = async (page: Page) => (await stats(page)).parts.find((p: { slot: string }) => p.slot === "hair")?.model as string | undefined;
const pick = (page: Page, field: string, id: number) =>
  page.locator(`.ke-lg[data-look-field="${field}"] [data-deck-id="look-${field}-${(id >>> 0).toString(16).padStart(8, "0")}"]`).first().click();

/** The canvas's drawing buffer has its element's shape (the view resized it to its stage). */
const canvasFits = (page: Page) => page.evaluate(() => {
  const c = document.querySelector("canvas.ke-c3d") as HTMLCanvasElement | null;
  return !!c && c.clientHeight > 0 && Math.abs(c.height / c.width - c.clientHeight / c.clientWidth) < 0.02;
});
/** The 3D view is up: its canvas, no stand-in, no sentence. */
async function drawing(page: Page) {
  await expect(view(page)).toHaveAttribute("data-renderer", "character-3d", { timeout: 20000 });
  await expect(view(page).locator("canvas.ke-c3d")).toHaveCount(1, { timeout: 30000 });
  await debugReady(page);
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(0, { timeout: 30000 });
  await drawn(page);
}
/** The stand-in and its one sentence (and button, when there is one). */
async function standIn(page: Page, state: string, line: string | RegExp, button: string | null) {
  await expect(view(page)).toHaveAttribute("data-preview", state, { timeout: 15000 });
  await expect(view(page)).toHaveAttribute("data-renderer", "placeholder");
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(1);
  await expect(view(page).locator("canvas")).toHaveCount(0);
  await expect(note(page)).toContainText(line);
  if (button) await expect(note(page).getByRole("button")).toHaveText(button);
  else await expect(note(page).getByRole("button")).toHaveCount(0);
}

for (const [look, query] of [["Classic", "charArt=ready"], ["HD", "charArt=ready&lookChoice=new"]] as const) {
  test(`save editor (${look}): the character drawn from the character art; picks, the camera per tab, turning; idle draws nothing`, async ({ page }) => {
    await serveArt(page);
    await openEditor(page, query);
    await appearance(page).click();
    await drawing(page);
    await expect(view(page)).toHaveAttribute("data-preview", "ready");
    await expect(note(page)).toHaveCount(0);
    // Aldric: Preset 01, its hairstyle (the creator's first: odd, the cube-man's hair)
    const first = await hairModel(page);
    expect(first).toMatch(/^m:hair:\d+$/);
    // nothing renders while idle
    const f0 = (await stats(page)).frames;
    await page.waitForTimeout(1200);
    expect((await stats(page)).frames).toBe(f0);
    mkdirSync(SHOTS, { recursive: true });
    await view(page).screenshot({ path: `${SHOTS}/${look.toLowerCase()}-body.png` });
    // the hair tab: the head's camera, and a hairstyle pick changes the drawn hair
    await lookTab(page, "hair").click();
    await expect(view(page)).toHaveAttribute("data-view", "head");
    await pick(page, "hair", 0x01d5f450);
    await drawn(page);
    await expect.poll(() => hairModel(page)).toBe("m:hair:2");
    await expect.poll(async () => (await stats(page)).view, { timeout: 5000 }).toBe("head");
    await view(page).screenshot({ path: `${SHOTS}/${look.toLowerCase()}-head.png` });
    // eyes: the eye camera; skin: the body's, and the skin colour reaches the shader
    await lookTab(page, "eyes").click();
    await expect.poll(async () => (await stats(page)).view, { timeout: 5000 }).toBe("eyes");
    await lookTab(page, "skin").click();
    await expect.poll(async () => (await stats(page)).view, { timeout: 5000 }).toBe("body");
    const skin0 = (await stats(page)).uniforms.skin;
    await pick(page, "skin", 0x1e70734c);
    await drawn(page);
    await expect.poll(async () => (await stats(page)).uniforms.skin).not.toEqual(skin0);
    // drag turns the character (90 px a radian), in small steps
    const box = (await view(page).locator(".ke-lv-stage").boundingBox())!;
    const yaw0 = (await stats(page)).yaw;
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width / 2 + 90, box.y + box.height / 2, { steps: 6 });
    await page.mouse.up();
    await expect.poll(async () => (await stats(page)).yaw - yaw0, { timeout: 5000 }).toBeCloseTo(1, 1);
    // still one canvas, nothing said
    await expect(view(page).locator("canvas.ke-c3d")).toHaveCount(1);
    await expect(note(page)).toHaveCount(0);
  });
}

test("worn clothes keep their own colours: the art's items[].tints reach the drawn part; body parts and skin picks never take them", async ({ page }) => {
  // the synthetic art's starter trousers (Aldric's preset wears them) with colours of their own
  const own = [[60, 90, 200], [255, 255, 255], [10, 20, 30]];
  await serveArt(page, drawableArt({ legTints: own }));
  await openEditor(page);
  await appearance(page).click();
  await drawing(page);
  type Part = { slot: string; tint: string; tints: number[][] | null };
  const parts = async () => (await stats(page)).parts as Part[];
  const legs = (await parts()).find((p) => p.slot === "armourLowerBody");
  expect(legs).toMatchObject({ tint: "item", tints: own });
  for (const p of await parts()) {
    if (p.slot === "armourLowerBody") continue;
    expect([p.slot, p.tints]).toEqual([p.slot, null]);
  }
  expect((await parts()).filter((p) => p.tint === "body").length).toBeGreaterThan(3);
  // a skin pick changes the character's colour, never the trousers'
  const skin0 = (await stats(page)).uniforms.skin;
  await lookTab(page, "skin").click();
  await pick(page, "skin", 0x1e70734c);
  await drawn(page);
  await expect.poll(async () => (await stats(page)).uniforms.skin).not.toEqual(skin0);
  expect((await parts()).find((p) => p.slot === "armourLowerBody")).toMatchObject({ tint: "item", tints: own });
});

test("Deck: the Deck's save editor draws the character; a drag turns it without a jump", async ({ page }) => {
  await serveArt(page);
  await openEditor(page, "charArt=ready", true);
  await page.locator('[data-deck-id="ed-tab-look"]').click();
  await drawing(page);
  mkdirSync(SHOTS, { recursive: true });
  await view(page).screenshot({ path: `${SHOTS}/deck-body.png` });
  const box = (await view(page).locator(".ke-lv-stage").boundingBox())!;
  const yaws: number[] = [(await stats(page)).yaw];
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  for (let i = 1; i <= 6; i++) {
    await page.mouse.move(box.x + box.width / 2 + i * 15, box.y + box.height / 2);
    yaws.push((await stats(page)).yaw);
  }
  await page.mouse.up();
  // each 15 px step turns about 1/6 radian: no step jumps
  const steps = yaws.slice(1).map((y, i) => y - yaws[i]);
  for (const s of steps) expect(Math.abs(s)).toBeLessThan(0.4);
  expect(yaws.at(-1)! - yaws[0]).toBeCloseTo(1, 1);
  // the hair tab: the head's camera on the Deck too
  await lookTab(page, "hair").click();
  await expect.poll(async () => (await stats(page)).view, { timeout: 5000 }).toBe("head");
  await view(page).screenshot({ path: `${SHOTS}/deck-head.png` });
});

test("a server profile's look: the summary's small view and the whole editor draw the character", async ({ page }) => {
  await serveArt(page);
  await page.goto("/?charArt=ready#/servers/lab/overview");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await page.evaluate(() => {
    (window as unknown as { __kilnMock: { setServer: (o: { running: boolean }) => void } }).__kilnMock.setServer({ running: false });
    location.hash = "/servers/lab/characters";
  });
  const dialog = page.getByRole("dialog");
  await page.getByRole("button", { name: "Customize fresh", exact: true }).click({ timeout: 30000 });
  await dialog.getByRole("radiogroup", { name: "Appearance", exact: true }).getByRole("radio", { name: "Set", exact: true }).click();
  const summary = dialog.getByTestId("profile-look-summary");
  await expect(summary).toBeVisible();
  await expect(summary.getByTestId("look-viewport")).toHaveAttribute("data-renderer", "character-3d", { timeout: 20000 });
  await expect(summary.locator("canvas.ke-c3d")).toHaveCount(1);
  await expect(summary.locator(".ke-lv-svg")).toHaveCount(0, { timeout: 30000 });
  await dialog.getByRole("button", { name: "Edit look", exact: true }).click();
  const full = dialog.getByTestId("look-viewport");
  await expect(full).toHaveAttribute("data-renderer", "character-3d", { timeout: 20000 });
  await expect(full.locator(".ke-lv-svg")).toHaveCount(0, { timeout: 30000 });
  await dialog.locator('[data-look-tab="body"]').click();
  await dialog.locator('.ke-lg[data-look-field="preset"]').getByRole("button", { name: "Preset 07", exact: true }).click();
  await debugReady(page);
  await drawn(page);
  expect((await stats(page)).parts.length).toBeGreaterThan(3);
  // one canvas on the page: the summary's view went when the whole editor came
  await expect(page.locator("canvas.ke-c3d")).toHaveCount(1);
});

test("no art yet: the stand-in says so with Make it now; making it shows progress and Cancel, then the character", async ({ page }) => {
  const seen = await serveArt(page);
  await openEditor(page, "charArt=missing");
  await appearance(page).click();
  await standIn(page, "missing", "The 3D character is not made from your game yet.", "Make it now");
  // nothing of the art (nor three.js) is read while the stand-in draws
  expect(seen).toEqual([]);
  await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "make" }));
  await note(page).getByRole("button", { name: "Make it now" }).click();
  await expect(view(page)).toHaveAttribute("data-preview", "extracting");
  await expect(note(page)).toContainText("Making the 3D character from your game");
  await expect(note(page).getByRole("progressbar")).toBeVisible();
  await expect(note(page).getByRole("button")).toHaveText("Cancel");
  await mock(page, (m) => { m.holdTasks("app_assets_import", null); m.openGate("make"); });
  // done: the character draws
  await drawing(page);
  await expect(note(page)).toHaveCount(0);
  expect(seen).toContain("index.json");
});

test("making the art: Cancel stops it and the stand-in offers it again; a failure says so and offers Try again, with no toast", async ({ page }) => {
  await serveArt(page);
  await openEditor(page, "charArt=missing");
  await appearance(page).click();
  await standIn(page, "missing", "not made from your game yet", "Make it now");
  // held before its end (the mock's gate), so Cancel is there however slow the runner is
  await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "cancel" }));
  await note(page).getByRole("button", { name: "Make it now" }).click();
  await expect(view(page)).toHaveAttribute("data-preview", "extracting");
  await note(page).getByRole("button", { name: "Cancel" }).click();
  await standIn(page, "missing", "not made from your game yet", "Make it now");
  // canceled for real: no art, nothing running (then the gate goes: nothing waits at it)
  await expect.poll(() => character(page)).toEqual({ present: false, task: null });
  await mock(page, (m) => { m.holdTasks("app_assets_import", null); m.openGate("cancel"); });
  // a failure
  await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "char", fail: "The game's archive could not be read." }));
  await note(page).getByRole("button", { name: "Make it now" }).click();
  await expect(view(page)).toHaveAttribute("data-preview", "extracting");
  await mock(page, (m) => m.openGate("char"));
  await standIn(page, "failed", "The 3D character could not be made from your game.", "Try again");
  // the view's sentence says it, no toast repeats it over the view's buttons; the failure stays for tests and support
  await page.waitForTimeout(500);
  await expect(page.locator(".k-toast")).toHaveCount(0);
  expect(await page.evaluate(async () => (await import(/* @vite-ignore */ "/src/components/CharacterPreview.tsx")).characterArtFailureNow()))
    .toMatchObject({ message: "The game's archive could not be read." });
  await mock(page, (m) => m.holdTasks("app_assets_import", null));
  await note(page).getByRole("button", { name: "Try again" }).click();
  await drawing(page);
});

test("art the launcher has but can't read (its index gone): the stand-in offers to make it again, and then it draws", async ({ page }) => {
  const art = drawableArt();
  const index = art.files.get("index.json")!;
  art.files.delete("index.json");
  await serveArt(page, art);
  await openEditor(page, "charArt=ready");
  await appearance(page).click();
  await expect(view(page)).toHaveAttribute("data-renderer", "placeholder", { timeout: 30000 });
  await expect(note(page)).toContainText("The 3D character is not made from your game yet.", { timeout: 30000 });
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(1);
  // made again (the mock's extraction); this time its index is there
  art.files.set("index.json", index);
  await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "remake" }));
  await note(page).getByRole("button", { name: "Make it now" }).click();
  await expect(view(page)).toHaveAttribute("data-preview", "remaking");
  await expect(note(page)).toContainText("Making the 3D character again from your game");
  await mock(page, (m) => { m.holdTasks("app_assets_import", null); m.openGate("remake"); });
  await expect(view(page)).toHaveAttribute("data-preview", "ready", { timeout: 15000 });
  await drawing(page);
  await expect(note(page)).toHaveCount(0);
});

test("the automatic Game art makes the character art on its own (the desktop app's GameArtAuto), never while the game runs", async ({ page }) => {
  await serveArt(page);
  await page.addInitScript(() => localStorage.setItem("kiln.mock.gameArtAuto", "1"));
  // the game runs: nothing starts (one that started first is canceled), the view says why
  await page.goto("/?charArt=missing#/editor");
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await mock(page, (m) => m.externalStart("client-steam"));
  await expect(page.locator(".k-page-title")).toContainText("Aldric", { timeout: 20000 });
  await appearance(page).click();
  await standIn(page, "game", "The 3D view is off while the game runs", null);
  await page.waitForTimeout(2500);
  expect(await character(page)).toEqual({ present: false, task: null });
  // the game closes: it starts without a click, and the character draws when it is done
  await mock(page, (m) => m.stopGame("client-steam"));
  await expect(view(page)).toHaveAttribute("data-preview", /extracting|ready/, { timeout: 30000 });
  await drawing(page);
  expect((await character(page)).present).toBe(true);
});

test("no client, the Mac, outdated art, no WebGL, the launcher drawing without the GPU: each says one sentence", async ({ page }) => {
  const asked: string[] = [];
  const seen = await serveArt(page, drawableArt(), null, asked);
  await openEditor(page, "charArt=none");
  await appearance(page).click();
  await standIn(page, "no-client", "The 3D view needs the game on this computer. Add it in Settings.", "Open Settings");
  await note(page).getByRole("button", { name: "Open Settings" }).click();
  await expect(page).toHaveURL(/#\/settings#games$/);

  await openEditor(page, "charArt=none&platform=macos");
  await appearance(page).click();
  await standIn(page, "mac", "Enshrouded has no Mac version", null);

  await openEditor(page, "charArt=ready&webgl=0");
  await appearance(page).click();
  await standIn(page, "no-webgl", "This window can't draw in 3D, so a drawn figure stands in.", null);

  await openEditor(page, "charArt=ready&render=software");
  await appearance(page).click();
  await standIn(page, "software", "drawing without your graphics card", "Open Settings");
  await note(page).getByRole("button", { name: "Open Settings" }).click();
  await expect(page).toHaveURL(/#\/settings#drawing$/);
  expect(seen).toEqual([]);

  // outdated art still draws, and offers to make it again
  await openEditor(page, "charArt=outdated");
  await appearance(page).click();
  await expect(view(page)).toHaveAttribute("data-preview", "outdated");
  await drawing(page);
  await expect(note(page)).toContainText("The 3D character is from an older version of the game.");
  await expect(note(page).getByRole("button")).toHaveText("Update it");
  // the sentence stands above the 3D view, never over it (over the stage it covered the top of the character's head)
  const line = (await note(page).boundingBox())!;
  const host = (await view(page).locator(".ke-lv-host").boundingBox())!;
  expect(line.y + line.height).toBeLessThanOrEqual(host.y + 0.5);
  // the shorter stage: the canvas drawn at its size, and still nothing drawn while idle (a resize is one frame, no loop)
  await expect.poll(() => canvasFits(page)).toBe(true);
  const idle = (await stats(page)).frames;
  await page.waitForTimeout(1200);
  expect((await stats(page)).frames).toBe(idle);
  await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "update" }));
  await note(page).getByRole("button", { name: "Update it" }).click();
  await expect(view(page)).toHaveAttribute("data-preview", "updating");
  // the old art keeps drawing while the new is made
  await expect(view(page).locator("canvas.ke-c3d")).toHaveCount(1);
  const before = asked.length;
  expect(asked.filter((a) => /^geo\//.test(a)).every((a) => !a.includes("?"))).toBe(true);
  await mock(page, (m) => { m.holdTasks("app_assets_import", null); m.openGate("update"); });
  await expect(view(page)).toHaveAttribute("data-preview", "ready", { timeout: 15000 });
  await expect(note(page)).toHaveCount(0);
  // the new art (same file names) is read past the webview's cache: the index and every model file the view reads again
  await expect.poll(() => asked.slice(before).filter((a) => /^index\.json\?v=\d+$/.test(a)).length, { timeout: 15000 }).toBe(1);
  await expect.poll(() => asked.slice(before).filter((a) => /^geo\/[^?]+\?v=\d+$/.test(a)).length, { timeout: 15000 }).toBeGreaterThan(0);
  expect(asked.slice(before).filter((a) => /^geo\//.test(a) && !a.includes("?v="))).toEqual([]);
  await drawing(page);
  // the sentence gone: the stage is the whole view again (the framing as without one), the canvas at that size, idle
  const whole = (await view(page).boundingBox())!;
  const back = (await view(page).locator(".ke-lv-host").boundingBox())!;
  expect(Math.abs(back.y - whole.y)).toBeLessThanOrEqual(0.5);
  expect(Math.abs(back.height - whole.height)).toBeLessThanOrEqual(0.5);
  await expect.poll(() => canvasFits(page)).toBe(true);
  const rest = (await stats(page)).frames;
  await page.waitForTimeout(1200);
  expect((await stats(page)).frames).toBe(rest);
});

test("the art's status can't be read: the stand-in says so, and Try again reads it again", async ({ page }) => {
  const seen = await serveArt(page);
  await openEditor(page, "charArt=error");
  await appearance(page).click();
  // (react-query's own retries first, then the sentence)
  await standIn(page, "no-status", "The launcher could not check the 3D character's files.", "Try again");
  await mock(page, (m) => m.assetsReadable());
  await note(page).getByRole("button", { name: "Try again" }).click();
  await standIn(page, "missing", "The 3D character is not made from your game yet.", "Make it now");
  expect(seen).toEqual([]);
});

test("the game running: the view drops its WebGL context and says why; it comes back after the game", async ({ page }) => {
  await serveArt(page);
  await openEditor(page, "charArt=ready");
  await appearance(page).click();
  await drawing(page);
  const d = await page.evaluateHandle(() => (document.querySelector(".ke-lv-host") as Host).__char3d!.debug);
  await mock(page, (m) => m.externalStart("client-steam"));
  await standIn(page, "game", "The 3D view is off while the game runs", null);
  // freed: no GL object left (three's live counts at dispose), the context lost
  expect(await d.evaluate((x) => x.leftover)).toEqual({ geometries: 0, textures: 0 });
  expect(await d.evaluate((x) => x.renderer.getContext().isContextLost())).toBe(true);
  await mock(page, (m) => m.stopGame("client-steam"));
  await drawing(page);
});

test("a lost WebGL context: the stand-in while it may come back, the character again when it does; lost for good: Try again", async ({ page }) => {
  await serveArt(page);
  await openEditor(page, "charArt=ready");
  await appearance(page).click();
  await drawing(page);
  // lost and restored within the view's wait
  await page.evaluate(() => {
    const c = document.querySelector("canvas.ke-c3d") as HTMLCanvasElement & { __lose?: WEBGL_lose_context };
    c.__lose = c.getContext("webgl2")!.getExtension("WEBGL_lose_context")!;
    c.__lose.loseContext();
  });
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(1);
  await expect(note(page)).toContainText("Getting the 3D view back");
  await page.evaluate(() => (document.querySelector("canvas.ke-c3d") as HTMLCanvasElement & { __lose: WEBGL_lose_context }).__lose.restoreContext());
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(0, { timeout: 20000 });
  await expect(note(page)).toHaveCount(0);
  await expect(view(page)).toHaveAttribute("data-renderer", "character-3d");
  // lost for good: after the wait, the stand-in says what happened and offers to try again
  await page.evaluate(() => (document.querySelector("canvas.ke-c3d") as HTMLCanvasElement).getContext("webgl2")!.getExtension("WEBGL_lose_context")!.loseContext());
  await expect(view(page)).toHaveAttribute("data-renderer", "placeholder", { timeout: 15000 });
  await expect(note(page)).toContainText("The 3D view stopped because the graphics driver reset it.");
  await note(page).getByRole("button", { name: "Try again" }).click();
  await drawing(page);
});

test("a mod look the view can't draw: the game's look stands in, and the view says so", async ({ page }) => {
  await serveArt(page, drawableArt(), syntheticModLooks());
  await openEditor(page, "charArt=ready");
  // Brienne wears a mod's hairstyle (the mock's 0x7f00beef: a glTF this art does not have)
  await page.locator(".ke-who-btn").click();
  await page.locator('[role="option"]').filter({ hasText: "Brienne" }).click();
  await expect(page.locator(".k-page-title")).toContainText("Brienne");
  await appearance(page).click();
  await drawing(page);
  await expect(note(page)).toContainText("Some mod looks can't be shown in 3D yet; the game's look stands in.", { timeout: 15000 });
  await expect(view(page).locator("canvas.ke-c3d")).toHaveCount(1);
});

test("putting mod looks on: a race and a body size reach the 3D view at once", async ({ page }) => {
  await serveArt(page, drawableArt(), pickerModLooks());
  await openEditor(page, "charArt=ready&kilnRuntime=0.2.0-dev.33.17.1");
  await appearance(page).click();
  await drawing(page);
  const skin0 = (await stats(page)).uniforms.skin;
  // the race (its mod skin over Preset 07's look) from the Mod looks tab
  await lookTab(page, "mods").click();
  await page.locator('[data-look-add="character-looks:tiefling"]').click();
  await drawn(page);
  await expect.poll(async () => (await stats(page)).uniforms.skin).not.toEqual(skin0);
  // a size from the Body size tab: the body scales, the camera steps back
  await lookTab(page, "shape").click();
  await page.locator('[data-deck-id="look-size-height-125"]').click();
  await drawn(page);
  await expect.poll(async () => (await stats(page)).shape).toMatchObject({ height: 1.25 });
  await expect(view(page).locator("canvas.ke-c3d")).toHaveCount(1);
  await expect(view(page).locator(".ke-lv-svg")).toHaveCount(0);
});

test("cost: three.js and the art load on the first mount only; leaving the tab frees the view; repeated mounts leak nothing", async ({ page }) => {
  // seven mounts and draws in SwiftShader: 52-58 s on mac1 under a full worker set, so the default 60 s failed it twice
  // there by a few seconds (alone it takes ~14 s)
  test.setTimeout(180_000);
  const seen = await serveArt(page);
  const chunks: string[] = [];
  page.on("request", (r) => { if (/CharacterView|\/three(\.module)?|node_modules\/\.vite\/deps\/three/.test(r.url())) chunks.push(r.url()); });
  await page.addInitScript(() => {
    // live WebGL contexts: made minus lost
    const w = window as unknown as { __gl: { made: number; lost: number } };
    w.__gl = { made: 0, lost: 0 };
    const get = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, kind: string, ...a: unknown[]) {
      const had = (this as unknown as { __counted?: boolean }).__counted;
      const c = (get as (...x: unknown[]) => unknown).call(this, kind, ...a);
      if (c && kind === "webgl2" && !had && this.classList.contains("ke-c3d")) {
        (this as unknown as { __counted: boolean }).__counted = true;
        w.__gl.made++;
        this.addEventListener("webglcontextlost", () => { w.__gl.lost++; });
      }
      return c;
    } as typeof get;
  });
  await openEditor(page, "charArt=ready");
  // the editor's other tabs: nothing of the 3D view
  await page.waitForTimeout(800);
  expect(chunks).toEqual([]);
  expect(seen).toEqual([]);
  await appearance(page).click();
  await drawing(page);
  expect(chunks.length).toBeGreaterThan(0);
  const firstChunks = chunks.length;
  const reads = seen.length;
  const heap = () => page.evaluate(() => { (window as unknown as { gc?: () => void }).gc?.(); return (performance as unknown as { memory?: { usedJSHeapSize: number } }).memory?.usedJSHeapSize ?? 0; });
  const heap0 = await heap();
  const inventory = page.getByRole("tab", { name: "Backpack", exact: true });
  for (let i = 0; i < 6; i++) {
    const d = await page.evaluateHandle(() => (document.querySelector(".ke-lv-host") as Host).__char3d!.debug);
    await inventory.click();
    await expect(page.locator("canvas.ke-c3d")).toHaveCount(0);
    // the view freed every GL object and its context
    expect(await d.evaluate((x) => x.leftover)).toEqual({ geometries: 0, textures: 0 });
    await d.dispose();
    await appearance(page).click();
    await drawing(page);
    // a pick each round, so the pools see new looks
    await lookTab(page, "hair").click();
    await pick(page, "hair", i % 2 ? 0x01d5f450 : 0xf3c51cf2);
    await drawn(page);
  }
  // live contexts: only this view's
  expect(await page.evaluate(() => { const g = (window as unknown as { __gl: { made: number; lost: number } }).__gl; return g.made - g.lost; })).toBe(1);
  // three.js came once (the module stays loaded), the index once (look-parts.js keeps it)
  expect(chunks.length).toBe(firstChunks);
  expect(seen.filter((p) => p === "index.json").length).toBe(1);
  expect(seen.length).toBeGreaterThanOrEqual(reads);
  const grown = (await heap()) - heap0;
  if (heap0) expect(grown).toBeLessThan(40 * 1024 * 1024);
});

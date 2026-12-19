// The character look editor (editor/kiln/Appearance.jsx) as screenshots for a reviewer who reads every picture: the save
// editor's Appearance tab, every creator and Kiln tab, in both looks (hd: Hearth Dusk, classic) at 1280x720, one
// 2560x1369 shot per look, the Steam Deck at 1280x800, and a server character profile's look editor. A capture run only:
// it asserts only what it needs to reach each state, and it is skipped (no browser, no page) unless KILN_LOOK_SHOTS names
// the folder to write to.
//   KILN_LOOK_SHOTS=$PWD/shots [KILN_LOOK_ART=<editor art folder>] bun x playwright test tests/char-editor-shots.spec.ts
// KILN_LOOK_ART: an editor art folder made by the launcher from a game (kiln_manage::gameart, with looks/): the page's
// /assets-local/editor/ requests are answered from it, so the shots show the creator's own pictures as a player with
// Game art sees them (the art is the game's: never committed). Without it the pickers show their drawn stand-ins, and
// the page is told the editor's art is there (one tiny stand-in image), so the dev server's "run the fetch script" line,
// which no built launcher shows, stays out of the pictures.
// Names: <screen>-<look>-<state>[-hero].png; zoom-<look>-*.png at 200% (the launcher's smallest layout, 1024x640 CSS px).
// The 3D character (dev33 char3d): without KILN_LOOK_CHAR_ART the views keep their stand-in (no character art yet,
// "Make it now"), and `states-*` shoot every other state of the view over the synthetic cube-man art
// (tests/char3d/drawable.ts), `lang-<tag>-*` a few of them in German and Japanese. KILN_LOOK_CHAR_ART: a character art
// folder made by the launcher from a game (kiln_manage::gameart character, `character-assets/`, PC only, never
// committed): every screen draws the 3D character from it, and `real-<look>-p<NN>` pick a few creator presets.
import { expect, test, type Browser, type Page } from "@playwright/test";
import { existsSync, mkdirSync, statSync } from "node:fs";
import { join, normalize } from "node:path";
import config from "../playwright.config";
import { artFile, drawableArt } from "./char3d/drawable";
import { pickerModLooks } from "../unit/char-index-fixture";

const DIR = process.env.KILN_LOOK_SHOTS;
const ART = process.env.KILN_LOOK_ART;
// read only where it is (the PC): a folder that isn't on this runner skips the real-art tests instead of 404ing every read
const CHAR_ENV = process.env.KILN_LOOK_CHAR_ART;
const CHAR = CHAR_ENV && existsSync(CHAR_ENV) ? CHAR_ENV : undefined;
const NO_CHAR = CHAR_ENV ? `KILN_LOOK_CHAR_ART is not on this runner (${CHAR_ENV}): real character art is PC only` : "real character art only (KILN_LOOK_CHAR_ART)";
test.skip(!DIR, "a capture run only: set KILN_LOOK_SHOTS to a folder");
test.describe.configure({ mode: "parallel", retries: 1, timeout: CHAR ? 600_000 : 180_000 });
// WebGL in headless Chromium (SwiftShader), as the char3d specs draw
test.use({ launchOptions: { executablePath: config.use?.launchOptions?.executablePath, args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"] } });

type Look = "hd" | "classic";
const LOOKS: Look[] = ["hd", "classic"];
const SIZE = { width: 1280, height: 720 };
const HERO = { width: 2560, height: 1369 };
const DECK = { width: 1280, height: 800 };
test.use({ viewport: SIZE });

type W = Window & {
  editorSession: any;
  __kilnMockEditor: { setSidecar: (f: string, text: string) => Promise<void> };
  __kilnMock: { setServer: (o: { running: boolean }) => void; addSnapshot: (t: { server: string }, s: { file: string; entries: [] }, v: unknown) => void;
    externalStart: (gameId: string) => void; stopGame: () => void };
};

const TABS = ["body", "skin", "hair", "hairColor", "beard", "beardColor", "eyes", "eyeBrows", "voice", "shape", "parts", "mods"];

// a 1x1 PNG: the editor's "is there Game art" probe (platform.js assetsPresent) answers yes
const PIXEL = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=", "base64");
/** Answers /assets-local/<prefix>/ from a folder (never outside it). */
async function serveFolder(page: Page, prefix: string, root: string) {
  await page.route(`**/assets-local/${prefix}/**`, (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname.replace(new RegExp(`^/assets-local/${prefix}/`), ""));
    const path = normalize(join(root, rel));
    if (!path.startsWith(normalize(root)) || !existsSync(path) || !statSync(path).isFile()) return route.fulfill({ status: 404, body: "" });
    return route.fulfill({ path });
  });
}
async function art(page: Page) {
  if (CHAR) await serveFolder(page, "character", CHAR);
  if (!ART) {
    await page.route("**/assets-local/editor/ui/tinted/tab_mark.webp", (route) => route.fulfill({ status: 200, contentType: "image/png", body: PIXEL }));
    return;
  }
  await serveFolder(page, "editor", ART);
}
/** The synthetic character art (the cube-man) at the mock's character art address: the states that draw. */
async function synthetic(page: Page) {
  const a = drawableArt();
  await page.route("**/assets-local/character/**", (route) => {
    const path = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^.*\/assets-local\/character\//, "");
    const f = artFile(a, path);
    return f ? route.fulfill({ status: 200, body: f.body, contentType: f.type }) : route.fulfill({ status: 404, body: "" });
  });
}
type Host = HTMLElement & { __char3d?: { debug: { drawn: () => Promise<void>; stats: () => { glide: unknown } } } };
/** Every 3D view on the page that should draw has drawn its last look and ended its camera glide. */
async function views3d(page: Page) {
  const ready = () => page.evaluate(() => [...document.querySelectorAll('[data-testid="look-viewport"]')].every((v) => {
    const el = v as HTMLElement;
    const state = el.dataset.preview ?? "";
    if (!["ready", "outdated", "updating", "remaking"].includes(state)) return true;
    const host = el.querySelector(".ke-lv-host") as Host | null;
    return el.dataset.renderer === "character-3d" && !!host?.__char3d?.debug && !el.querySelector(".ke-lv-svg");
  }));
  await expect.poll(ready, { timeout: CHAR ? 120_000 : 30_000 }).toBe(true).catch(() => {});
  await page.evaluate(async () => {
    for (const h of [...document.querySelectorAll(".ke-lv-host")] as Host[]) {
      const d = h.__char3d?.debug;
      if (!d) continue;
      await Promise.race([d.drawn(), new Promise((r) => setTimeout(r, 60_000))]);
      for (let i = 0; i < 200 && d.stats().glide; i++) await new Promise((r) => setTimeout(r, 50));
    }
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
  }).catch(() => {});
}
async function settle(page: Page) {
  await page.evaluate(() => document.fonts.ready);
  // the pictures of the open tab loaded (or fallen back to their stand-ins)
  await page.waitForFunction(() => [...document.querySelectorAll("img")].every((i) => i.complete), null, { timeout: 10_000 }).catch(() => {});
  await views3d(page);
  await page.waitForTimeout(600);
}
async function shot(page: Page, name: string) {
  mkdirSync(DIR!, { recursive: true });
  await settle(page);
  await page.screenshot({ path: join(DIR!, `${name}.png`), animations: "disabled", caret: "hide" });
}
async function hero(page: Page, name: string) {
  await page.setViewportSize(HERO);
  await settle(page);
  await page.screenshot({ path: join(DIR!, `${name}-hero.png`), animations: "disabled", caret: "hide" });
  await page.setViewportSize(SIZE);
  await settle(page);
}
// the mods' looks the save editor's Mod looks, Body parts and Body size tabs offer (SYNTHETIC: unit/char-index-fixture.ts
// pickerModLooks), and a game Kiln new enough for every pick (the mock's own is older: the one-sentence state)
const NEW_KILN = "kilnRuntime=0.2.0-dev.33.17.1";
async function modLooks(page: Page, looks: unknown) {
  // any query: new Game art asks past the cache (look-parts.js lookDataUrl `?v=`)
  await page.route(/\/assets-local\/editor\/modded\/looks\.json(\?.*)?$/, (route) => route.fulfill({ status: 200, json: looks }));
}
/** The real art's runs say the art is ready, unless the query sets the art's state itself (the mock reads the first `charArt`). */
const charParam = (query = "") => (CHAR && !/(^|&)charArt=/.test(query) ? "&charArt=ready" : "");
const lookParam = (look: Look, query = "") => `look=${look === "hd" ? "new" : "classic"}${charParam(query)}`;
/** A page's first load: a fresh dev server's first transforms on a busy runner can take a while (four workers at once). */
const FIRST_LOAD = 45_000;
const lookTab = (page: Page, id: string) => page.locator(`[data-look-tab="${id}"]`).first();

// ---------------------------------------------------------------- the save editor

const tab = (page: Page) => page.getByRole("tab", { name: "Appearance", exact: true });
/** The save editor; `query` more of the mock's switches, `mods` a modded/looks.json for the mod look pickers. */
async function openEditor(page: Page, look: Look, query = "", mods: unknown = null) {
  await art(page);
  if (mods) await modLooks(page, mods);
  await page.goto(`/?${lookParam(look, query)}${query ? `&${query}` : ""}#/editor`);
  await expect(page.locator(".k-page-title")).toContainText("Aldric", { timeout: FIRST_LOAD });
  await page.evaluate(async () => {
    Object.assign(window, { editorSession: await import(/* @vite-ignore */ "/src/editor/kiln/session.js") });
  });
}
async function switchTo(page: Page, name: string) {
  await page.locator(".ke-who-btn").click();
  await page.locator('[role="option"]').filter({ hasText: name }).click();
  await expect(page.locator(".k-page-title")).toContainText(name);
}
/** A mod race in Kiln's look layer, as Kiln.Saves writes it: a skin and eye colour, hair colour, body parts and a size
 *  (mock ids: a launcher can't know a mod's real ids), with the mod hairstyle the mock gives Brienne. */
const RACE_LAYER = {
  Body: null, Voice: 0, Preset: 0, Hair: 0x7f00beef, Beard: 0, HairColor: 0x7f00a005, BeardColor: 0, Skin: 0x7f00a002, EyeBrows: 0,
  Eyes: 0x7f00a003, Parts: { Chest: 0x7f00a010, Hands: 0 }, Shape: { Height: 1.08, Width: null },
};

for (const look of LOOKS) {
  test(`save editor ${look}: every tab of a game look, and the hero`, async ({ page }) => {
    await openEditor(page, look);
    await tab(page).click();
    await expect(page.locator('.ke-lg[data-look-field="preset"]').getByRole("button")).toHaveCount(25);
    for (const id of TABS) {
      await lookTab(page, id).click();
      await shot(page, `editor-${look}-${id}`);
    }
    await lookTab(page, "body").click();
    await hero(page, `editor-${look}-body`);
    await lookTab(page, "hair").click();
    await hero(page, `editor-${look}-hair`);
    // turned by a drag
    await lookTab(page, "body").click();
    const stage = page.locator(".ke-lv-stage");
    const box = (await stage.boundingBox())!;
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width / 2 + 70, box.y + box.height / 2, { steps: 4 });
    await page.mouse.up();
    await shot(page, `editor-${look}-turned`);
  });

  test(`save editor ${look}: a mod race, read-only and the game running`, async ({ page }) => {
    await openEditor(page, look);
    await page.evaluate((layer) => (window as unknown as W).__kilnMockEditor.setSidecar("character1.ksd", JSON.stringify({ format: 1,
      character: "01010101-0101-0101-0101-010101010101", revision: 6, mods: { "kiln-looks": { look: layer } } })), RACE_LAYER);
    // the character picker open over the Appearance tab, then Brienne from it
    await tab(page).click();
    await page.locator(".ke-who-btn").click();
    await expect(page.locator('[role="option"]').filter({ hasText: "Brienne" })).toBeVisible();
    await shot(page, `editor-${look}-picker`);
    await page.locator('[role="option"]').filter({ hasText: "Brienne" }).click();
    await expect(page.locator(".k-page-title")).toContainText("Brienne");
    await tab(page).click();
    for (const id of ["body", "skin", "hair", "shape", "parts", "mods"]) {
      await lookTab(page, id).click();
      await shot(page, `editor-${look}-race-${id}`);
    }
    // the game running as the mock reports it (the session polls it every 3 s)
    await page.evaluate(() => {
      (window as unknown as W).__kilnMock.externalStart("client-steam");
      (window as unknown as W).editorSession.useSession.setState({ running: true });
    });
    await lookTab(page, "skin").click();
    await expect(page.locator(".ke-le-side")).toContainText("Close Enshrouded to save");
    await shot(page, `editor-${look}-running`);
    await expect(page.locator(".ke-le-side")).toContainText("Close Enshrouded to save");
    await page.evaluate(() => {
      (window as unknown as W).__kilnMock.stopGame();
      (window as unknown as W).editorSession.useSession.setState({ running: false });
    });
    await page.evaluate(() => (window as unknown as W).editorSession.discard?.());
    await switchTo(page, "Mordred");
    await tab(page).click();
    // the view stays off for the 3 s exit grace after the game stops (shell/gameActive.ts GAME_EXIT_GRACE_MS)
    await expect(viewport(page)).not.toHaveAttribute("data-preview", "game", { timeout: 15_000 });
    await shot(page, `editor-${look}-readonly`);
  });

  test(`save editor deck ${look}: the Appearance tab`, async ({ page }) => {
    await page.setViewportSize(DECK);
    await art(page);
    await page.goto(`/?ui=deck&${lookParam(look)}#/deck/editor`);
    await expect(page.locator(".dke-name")).toContainText("Aldric", { timeout: FIRST_LOAD });
    await page.locator('[data-deck-id="ed-tab-look"]').click();
    await expect(page.locator('.deck-editor [data-deck-id^="look-preset-"]')).toHaveCount(25);
    await shot(page, `deck-${look}-body`);
    for (const id of ["hair", "skin", "voice"]) {
      await page.locator(`.deck-editor [data-deck-id="look-tab-${id}"]`).click();
      await shot(page, `deck-${look}-${id}`);
    }
    await page.locator('.deck-editor [data-deck-id^="look-voice-"]').nth(2).focus();
    await shot(page, `deck-${look}-focus`);
    // an icon tab with pad focus shows its name; the chosen one keeps its ember edge under the ring
    await page.locator('.deck-editor [data-deck-id="look-tab-hairColor"]').focus();
    await shot(page, `deck-${look}-tabfocus`);
    await page.locator('.deck-editor [data-deck-id="look-tab-voice"]').focus();
    await shot(page, `deck-${look}-tabfocus-on`);
    await page.locator('.deck-editor [data-deck-id="look-view"]').focus();
    await shot(page, `deck-${look}-stagefocus`);
  });
}

// ---------------------------------------------------------------- putting mod looks on (the save editor)

for (const look of LOOKS) {
  test(`save editor ${look}: putting mod looks on (a race, a colour, a hairstyle, body parts, a size)`, async ({ page }) => {
    await openEditor(page, look, NEW_KILN, pickerModLooks());
    await tab(page).click();
    await lookTab(page, "mods").click();
    await expect(page.locator("[data-look-mod-group]")).toHaveCount(1);
    await shot(page, `editor-${look}-add-mods`);
    await page.locator('[data-look-add="character-looks:tiefling"]').click();
    await shot(page, `editor-${look}-add-race`);
    await page.locator('[data-look-add="hairColor:character-looks:frost"]').click();
    await page.locator('[data-look-add="character-looks:braids"]').click();
    await shot(page, `editor-${look}-add-mods-on`);
    await hero(page, `editor-${look}-add-mods-on`);
    await lookTab(page, "skin").click();
    await shot(page, `editor-${look}-add-skin-card`);
    await lookTab(page, "parts").click();
    await shot(page, `editor-${look}-add-parts`);
    await page.locator('[data-look-slot="Head"]').click();
    await page.locator('.ke-lg[data-look-field="part-Head"] [data-look-add^="game:"]').nth(1).click();
    await shot(page, `editor-${look}-add-part-head`);
    await page.locator('[data-look-slot="Hands"]').click();
    await page.locator('[data-look-add="character-looks:claws"]').click();
    await shot(page, `editor-${look}-add-part-hands`);
    await lookTab(page, "shape").click();
    await page.locator('[data-deck-id="look-size-height-125"]').click();
    await page.locator('[data-deck-id="look-size-width-115"]').click();
    await shot(page, `editor-${look}-add-size`);
    await hero(page, `editor-${look}-add-size`);
  });

  test(`save editor ${look}: putting mod looks on with an older Kiln, and a mod Kiln has not read yet`, async ({ page }) => {
    await openEditor(page, look, "", pickerModLooks());
    await tab(page).click();
    await lookTab(page, "mods").click();
    await expect(page.getByTestId("look-runtime-old")).toBeVisible();
    await shot(page, `editor-${look}-add-old-mods`);
    await lookTab(page, "parts").click();
    await shot(page, `editor-${look}-add-old-parts`);
    await lookTab(page, "shape").click();
    await shot(page, `editor-${look}-add-old-size`);
  });

  test(`save editor deck ${look}: putting mod looks on`, async ({ page }) => {
    await page.setViewportSize(DECK);
    await art(page);
    await modLooks(page, pickerModLooks());
    await page.goto(`/?ui=deck&${lookParam(look)}&${NEW_KILN}#/deck/editor`);
    await expect(page.locator(".dke-name")).toContainText("Aldric", { timeout: FIRST_LOAD });
    await page.locator('[data-deck-id="ed-tab-look"]').click();
    await page.locator('.deck-editor [data-deck-id="look-tab-mods"]').click();
    await page.locator('.deck-editor [data-deck-id="look-add-preset-7f00d001"]').focus();
    await shot(page, `deck-${look}-add-mods`);
    await page.keyboard.press("Enter");
    await page.locator('.deck-editor [data-deck-id="look-add-hairColor-7f00c002"]').focus();
    await shot(page, `deck-${look}-add-mods-focus`);
    await page.locator('.deck-editor [data-deck-id="look-tab-parts"]').click();
    await page.locator('.deck-editor [data-deck-id="look-slot-Hands"]').click();
    await page.locator('.deck-editor [data-deck-id="look-part-Hands-7f00be03"]').focus();
    await shot(page, `deck-${look}-add-parts`);
    await page.locator('.deck-editor [data-deck-id="look-tab-shape"]').click();
    await page.locator('.deck-editor [data-deck-id="look-size-height-110"]').focus();
    await shot(page, `deck-${look}-add-size`);
  });
}

// ---------------------------------------------------------------- a server character profile's look

const dialog = (page: Page) => page.getByRole("dialog");
const button = (page: Page, name: string) => page.getByRole("button", { name, exact: true });
const useRule = (page: Page, part: string, mode: string) =>
  dialog(page).getByRole("radiogroup", { name: part, exact: true }).getByRole("radio", { name: mode, exact: true }).click();
const select = (page: Page, name: string) => page.getByRole("combobox", { name, exact: true });

async function openServer(page: Page, look: Look, query = "") {
  await art(page);
  await page.goto(`/?${lookParam(look, query)}${query ? `&${query}` : ""}#/servers/lab/overview`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as Partial<W>).__kilnMock);
  await page.evaluate(() => {
    (window as unknown as W).__kilnMock.setServer({ running: false });
    location.hash = "/servers/lab/characters";
  });
  await expect(page.getByRole("switch", { name: /Use server characters/ })).toBeVisible({ timeout: 30_000 });
}
async function seed(page: Page, values: unknown) {
  await page.evaluate((values) => (window as unknown as W).__kilnMock.addSnapshot({ server: "lab" }, { file: "character-profiles/starter-1.json", entries: [] }, values), values);
  await button(page, "Refresh").click();
}

for (const look of LOOKS) {
  test(`server profiles ${look}: the look's summary, the whole-dialog editor and its tabs`, async ({ page }) => {
    await openServer(page, look);
    await seed(page, { name: "starter-1", revision: 1, displayName: "Tieflings", parts: { appearance: { set: {
      preset: "Preset 07", skin: "character-looks:ember-skin", hair: "Hair: Pony Bun",
      parts: { chest: "character-looks:elder-chest", hands: "none" }, shape: { height: 1.1 } } } } });
    await select(page, "Starting profiles").selectOption("starter-1");
    await button(page, "Edit profile").click();
    await dialog(page).getByRole("button", { name: "Appearance", exact: true }).click();
    await expect(page.getByTestId("profile-look-summary")).toBeVisible();
    await shot(page, `profiles-${look}-summary`);
    await button(page, "Edit look").click();
    await expect(dialog(page).getByTestId("look-viewport")).toBeVisible();
    for (const id of ["body", "skin", "hair", "voice", "shape", "parts", "mods"]) {
      await lookTab(page, id).click();
      await shot(page, `profiles-${look}-${id}`);
    }
    await lookTab(page, "body").click();
    await hero(page, `profiles-${look}-body`);
  });

  test(`server profiles ${look}: an empty look over the player's own`, async ({ page }) => {
    await openServer(page, look);
    await button(page, "Customize fresh").click();
    await useRule(page, "Appearance", "Set");
    await shot(page, `profiles-${look}-empty-summary`);
    await button(page, "Edit look").click();
    await shot(page, `profiles-${look}-empty-body`);
    await lookTab(page, "hairColor").click();
    await shot(page, `profiles-${look}-empty-hairColor`);
  });
}

/** A seeded server profile's look in the dialog's whole editor. */
async function openProfileLook(page: Page, look: Look, query = "") {
  await openServer(page, look, query);
  await seed(page, { name: "starter-1", revision: 1, displayName: "Tieflings", parts: { appearance: { set: {
    preset: "Preset 07", skin: "character-looks:ember-skin", parts: { chest: "character-looks:elder-chest" }, shape: { height: 1.1 } } } } });
  await select(page, "Starting profiles").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await dialog(page).getByRole("button", { name: "Appearance", exact: true }).click();
  await button(page, "Edit look").click();
  await expect(dialog(page).getByTestId("look-viewport")).toBeVisible();
}

// ---------------------------------------------------------------- 200% zoom: the smallest layout the launcher draws
// (theme/base.css .k-app: 1024x640 CSS px, a 2048x1280 window at 200%; below it the whole launcher keeps that size)

test.describe("200% zoom", () => {
  test.use({ viewport: { width: 1024, height: 640 }, deviceScaleFactor: 2 });
  for (const look of LOOKS) {
    test(`zoom ${look}: the save editor and a profile's look`, async ({ page }) => {
      await openEditor(page, look);
      await tab(page).click();
      await shot(page, `zoom-${look}-editor-body`);
      await lookTab(page, "hair").click();
      await shot(page, `zoom-${look}-editor-hair`);
      await page.locator(".ke-le-panel").scrollIntoViewIfNeeded();
      await shot(page, `zoom-${look}-editor-hair-scrolled`);
    });
    test(`zoom ${look}: putting mod looks on in the save editor`, async ({ page }) => {
      await openEditor(page, look, NEW_KILN, pickerModLooks());
      await tab(page).click();
      await lookTab(page, "mods").click();
      await page.locator('[data-look-add="character-looks:tiefling"]').click();
      await shot(page, `zoom-${look}-editor-add-mods`);
      await lookTab(page, "parts").click();
      await page.locator('[data-look-slot="Hands"]').click();
      await shot(page, `zoom-${look}-editor-add-parts`);
      await lookTab(page, "shape").click();
      await shot(page, `zoom-${look}-editor-add-size`);
    });
    test(`zoom ${look}: a profile's look in the dialog`, async ({ page }) => {
      await openProfileLook(page, look);
      await shot(page, `zoom-${look}-profile-body`);
      await lookTab(page, "mods").click();
      await shot(page, `zoom-${look}-profile-mods`);
    });
    test(`zoom ${look}: the 3D view making the character (the sentence and Cancel on one row, the bar under them)`, async ({ page }) => {
      test.skip(!!CHAR, "mock states only");
      await synthetic(page);
      await openStates(page, look, "charArt=missing");
      await state(page, "missing");
      await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "make" }));
      await note(page).getByRole("button").click();
      await state(page, "extracting");
      await expect(note(page).getByRole("progressbar")).toBeVisible();
      await shot(page, `zoom-${look}-editor-extracting`);
    });
    test(`zoom ${look}: outdated art, the sentence above the drawn 3D character (the editor and a profile's look)`, async ({ page }) => {
      test.skip(!!CHAR, "mock states only (the real art's run shoots its own outdated state)");
      await synthetic(page);
      await openStates(page, look, "charArt=outdated");
      await state(page, "outdated");
      await shot(page, `zoom-${look}-editor-outdated`);
      await openProfileLook(page, look, "charArt=outdated");
      await expect(dialog(page).getByTestId("look-viewport")).toHaveAttribute("data-preview", "outdated", { timeout: 30_000 });
      await shot(page, `zoom-${look}-profile-outdated`);
    });
  }
});

// ---------------------------------------------------------------- the 3D view's states (mock; the synthetic art where it draws)

const viewport = (page: Page) => page.getByTestId("look-viewport").first();
const note = (page: Page) => page.getByTestId("look-viewport-note").first();
type Mock = W["__kilnMock"] & { holdTasks: (kind: string, hold: { gate: string; fail?: string } | null) => void; openGate: (name: string) => void };
const mock = (page: Page, f: (m: Mock) => void) => page.evaluate(`(${f.toString()})(window.__kilnMock)`);
async function openStates(page: Page, look: Look | "deck", query: string) {
  await art(page);
  if (look === "deck") {
    await page.setViewportSize(DECK);
    await page.goto(`/?ui=deck${charParam(query)}&${query}#/deck/editor`);
    await expect(page.locator(".dke-name")).toContainText("Aldric", { timeout: FIRST_LOAD });
    await page.waitForFunction(() => !!(window as unknown as Partial<W>).__kilnMock);
    await page.locator('[data-deck-id="ed-tab-look"]').click();
  } else {
    await page.goto(`/?${lookParam(look, query)}&${query}#/editor`);
    await expect(page.locator(".k-page-title")).toContainText("Aldric", { timeout: FIRST_LOAD });
    await page.waitForFunction(() => !!(window as unknown as Partial<W>).__kilnMock);
    await tab(page).click();
  }
}
const state = (page: Page, s: string) => expect(viewport(page)).toHaveAttribute("data-preview", s, { timeout: 30_000 });

for (const look of [...LOOKS, "deck"] as const) {
  test(`3D view states ${look}: no art, making it, failed, outdated, updating, no client, software, no WebGL, the game running`, async ({ page }) => {
    test.skip(!!CHAR, "mock states only (the real art's run shoots the character itself)");
    await synthetic(page);
    // no art yet: Make it now; then making it (held at the mock's gate: the progress bar and Cancel)
    await openStates(page, look, "charArt=missing");
    await state(page, "missing");
    await shot(page, `states-${look}-missing`);
    await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "make" }));
    await note(page).getByRole("button").click();
    await state(page, "extracting");
    await expect(note(page).getByRole("progressbar")).toBeVisible();
    await shot(page, `states-${look}-extracting`);
    if (look !== "deck") await hero(page, `states-${look}-extracting`);
    // a failure: Try again
    await note(page).getByRole("button").click();
    await state(page, "missing");
    await mock(page, (m) => { m.holdTasks("app_assets_import", null); m.openGate("make"); });
    await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "fail", fail: "The game's archive could not be read." }));
    await note(page).getByRole("button").click();
    await state(page, "extracting");
    await mock(page, (m) => m.openGate("fail"));
    await state(page, "failed");
    await shot(page, `states-${look}-failed`);
    await mock(page, (m) => m.holdTasks("app_assets_import", null));
    // outdated art still draws (the cube-man here), with Update it; updating keeps drawing the old art
    await openStates(page, look, "charArt=outdated");
    await state(page, "outdated");
    await shot(page, `states-${look}-outdated`);
    await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "update" }));
    await note(page).getByRole("button").click();
    await state(page, "updating");
    await shot(page, `states-${look}-updating`);
    await mock(page, (m) => { m.holdTasks("app_assets_import", null); m.openGate("update"); });
    await state(page, "ready");
    await shot(page, `states-${look}-ready-synthetic`);
    // the game running: the view is off
    await mock(page, (m) => m.externalStart("client-steam"));
    await state(page, "game");
    // the editor's own banner comes from the session's 3 s poll, not the view's state: wait for it too
    await expect(page.getByText("Close Enshrouded to save").first()).toBeVisible({ timeout: 15_000 });
    await shot(page, `states-${look}-game`);
    await mock(page, (m) => m.stopGame());
    // no client, the launcher drawing without the GPU, a window without WebGL
    await openStates(page, look, "charArt=none");
    await state(page, "no-client");
    await shot(page, `states-${look}-noclient`);
    await openStates(page, look, "charArt=ready&render=software");
    await state(page, "software");
    await shot(page, `states-${look}-software`);
    await openStates(page, look, "charArt=ready&webgl=0");
    await state(page, "no-webgl");
    await shot(page, `states-${look}-nowebgl`);
  });
}

// ---------------------------------------------------------------- the real character art: a few creator presets (PC only)

// 01 light-skinned man (Aldric), 02 woman, 03 dark-skinned man, 07 hair + full beard, 12 dark-skinned woman (bald),
// 19 / 21 / 23 the warm-lit short-hair men whose hair top lane 6 found too cool (OWNER-LOOK.md)
const PRESETS = [1, 2, 3, 7, 12, 19, 21, 23];
for (const look of [...LOOKS, "deck"] as const) {
  test(`real art ${look}: creator presets`, async ({ page }) => {
    test.skip(!CHAR, NO_CHAR);
    await openStates(page, look, "");
    for (const n of PRESETS) {
      const nn = String(n).padStart(2, "0");
      if (look === "deck") await page.locator('.deck-editor [data-deck-id^="look-preset-"]').nth(n - 1).click();
      else await page.locator('.ke-lg[data-look-field="preset"]').first().getByRole("button", { name: `Preset ${nn}`, exact: true }).click();
      await shot(page, `real-${look}-p${nn}`);
      if (look === "hd" && [7, 19, 21, 23].includes(n)) {
        await lookTab(page, "hair").click();
        await shot(page, `real-${look}-p${nn}-head`);
        await viewport(page).screenshot({ path: join(DIR!, `real-${look}-p${nn}-head-crop.png`) });
        await lookTab(page, "body").click();
      }
    }
    // outdated art over the real character: the sentence and Update it stand above it, never over its head
    await openStates(page, look, "charArt=outdated");
    await state(page, "outdated");
    await shot(page, `real-${look}-outdated`);
    await viewport(page).screenshot({ path: join(DIR!, `real-${look}-outdated-crop.png`) });
    if (look !== "deck") {
      await openProfileLook(page, look, "charArt=outdated");
      await expect(dialog(page).getByTestId("look-viewport")).toHaveAttribute("data-preview", "outdated", { timeout: 30_000 });
      await shot(page, `real-${look}-profile-outdated`);
    }
  });
}

// ---------------------------------------------------------------- the new texts in German and Japanese (mock)

async function pageIn(browser: Browser, tag: string, viewport = SIZE, deviceScaleFactor = 1) {
  const context = await browser.newContext({ locale: tag, viewport, deviceScaleFactor });
  const page = await context.newPage();
  await page.addInitScript((l) => Object.defineProperty(navigator, "languages", { get: () => [l] }), tag);
  return page;
}
const APPEARANCE: Record<string, string> = { de: "Aussehen", ja: "外見" };  // editor.tabs.appearance
const CLOSE_GAME: Record<string, string> = { de: "Zum Speichern Enshrouded schließen", ja: "保存するにはEnshroudedを閉じてください" };  // editor.look.closeGame
const ZOOM = { width: 1024, height: 640 };
/** The editor's Appearance tab in `tag` (`deck`: the Deck's editor). A fresh context's first load can take a while on a
 *  busy runner (the dev server's first transforms): 45 s for the page. */
async function openIn(page: Page, tag: string, query: string, deck = false, size = SIZE) {
  if (deck) {
    await page.setViewportSize(DECK);
    await page.goto(`/?ui=deck&look=new&${query}#/deck/editor`);
    await expect(page.locator(".dke-name")).toContainText("Aldric", { timeout: FIRST_LOAD });
    await page.locator('[data-deck-id="ed-tab-look"]').click();
  } else {
    await page.setViewportSize(size);
    await page.goto(`/?look=new&${query}#/editor`);
    await expect(page.locator(".k-page-title")).toContainText("Aldric", { timeout: FIRST_LOAD });
    await page.getByRole("tab", { name: APPEARANCE[tag], exact: true }).click();
  }
  await page.waitForFunction(() => !!(window as unknown as Partial<W>).__kilnMock);
  await expect(viewport(page)).toBeVisible({ timeout: 20_000 });
}
/** A failure and its Try again (the mock's make task fails at its gate). */
async function makeFail(page: Page) {
  await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "fail", fail: "The game's archive could not be read." }));
  await note(page).getByRole("button").click();
  await state(page, "extracting");
  await mock(page, (m) => m.openGate("fail"));
  await state(page, "failed");
}
for (const tag of ["de", "ja"]) {
  test(`language ${tag}: the 3D view's sentences and buttons`, async ({ browser }) => {
    test.skip(!!CHAR, "mock only");
    test.setTimeout(300_000);  // eight states
    const page = await pageIn(browser, tag);
    await synthetic(page);
    await art(page);
    const open = (query: string, deck = false) => openIn(page, tag, query, deck);
    await open("charArt=missing");
    await state(page, "missing");
    await shot(page, `lang-${tag}-missing`);
    await mock(page, (m) => m.holdTasks("app_assets_import", { gate: "make" }));
    await note(page).getByRole("button").click();
    await state(page, "extracting");
    await shot(page, `lang-${tag}-extracting`);
    await open("charArt=outdated");
    await state(page, "outdated");
    await shot(page, `lang-${tag}-outdated`);
    await open("charArt=ready&render=software");
    await state(page, "software");
    await shot(page, `lang-${tag}-software`);
    // the other sentences with a button or over the drawn character: failed, no client, the game running
    await open("charArt=missing");
    await state(page, "missing");
    await makeFail(page);
    await shot(page, `lang-${tag}-failed`);
    await open("charArt=none");
    await state(page, "no-client");
    await shot(page, `lang-${tag}-noclient`);
    await open("charArt=ready");
    await state(page, "ready");
    await mock(page, (m) => m.externalStart("client-steam"));
    await state(page, "game");
    await expect(page.getByText(CLOSE_GAME[tag]).first()).toBeVisible({ timeout: 15_000 });
    await shot(page, `lang-${tag}-game`);
    await mock(page, (m) => m.stopGame());
    await open("charArt=missing", true);
    await state(page, "missing");
    await shot(page, `lang-${tag}-deck-missing`);
    await page.context().close();
  });
  // putting mod looks on: the Runtime sentence with its button and the one naming a mod not read yet, the mods' tiles, the
  // slot strip's names (German's are the longest), the size tiles; at 200% zoom the Mod looks tab's two sentences
  test(`language ${tag}: putting mod looks on (the sentences, the slots, the tiles)`, async ({ browser }) => {
    test.skip(!!CHAR, "mock only");
    test.setTimeout(240_000);
    for (const [size, scale, name] of [[SIZE, 1, ""], [ZOOM, 2, "-zoom"]] as const) {
      const page = await pageIn(browser, tag, size, scale);
      await synthetic(page);
      await art(page);
      await modLooks(page, pickerModLooks());
      // a game Kiln too old for the mods' looks
      await openIn(page, tag, "charArt=ready&kilnRuntime=0.2.0-dev.33.17", false, size);
      await lookTab(page, "mods").click();
      await expect(page.getByTestId("look-runtime-old")).toBeVisible();
      await expect(page.getByTestId("look-pending")).toBeVisible();
      await shot(page, `lang-${tag}${name}-add-old-mods`);
      if (!name) {
        // one new enough: the tiles on, a race and a colour picked, a part, a size
        await openIn(page, tag, `charArt=ready&${NEW_KILN}`);
        await lookTab(page, "mods").click();
        await page.locator('[data-look-add="character-looks:tiefling"]').click();
        await page.locator('[data-look-add="hairColor:character-looks:frost"]').click();
        await shot(page, `lang-${tag}-add-mods-on`);
        await lookTab(page, "parts").click();
        await page.locator('[data-look-slot="Hands"]').click();
        await page.locator('[data-look-add="character-looks:claws"]').click();
        await shot(page, `lang-${tag}-add-parts`);
        await lookTab(page, "shape").click();
        await page.locator('[data-deck-id="look-size-height-110"]').click();
        await shot(page, `lang-${tag}-add-size`);
      }
      await page.context().close();
    }
  });
  // 200% zoom (the launcher's smallest layout): the longest sentence with its button, a failure, outdated over the character
  test(`language ${tag} at 200% zoom: the longest sentences in the smallest layout`, async ({ browser }) => {
    test.skip(!!CHAR, "mock only");
    const page = await pageIn(browser, tag, ZOOM, 2);
    await synthetic(page);
    await art(page);
    const open = (query: string) => openIn(page, tag, query, false, ZOOM);
    await open("charArt=none");
    await state(page, "no-client");
    await shot(page, `lang-${tag}-zoom-noclient`);
    await open("charArt=missing");
    await state(page, "missing");
    await makeFail(page);
    await shot(page, `lang-${tag}-zoom-failed`);
    await open("charArt=outdated");
    await state(page, "outdated");
    await shot(page, `lang-${tag}-zoom-outdated`);
    await page.context().close();
  });
}

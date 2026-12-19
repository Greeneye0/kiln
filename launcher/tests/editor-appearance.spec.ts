// The save editor's Appearance tab on the browser mock's synthetic saves (api/mockEditor.ts): Aldric was made from the
// creator's Preset 01, Brienne from Preset 02 and wears a mod's hairstyle (Kiln's look layer in her carried data), Mordred
// is read-only. Nothing here starts the game or touches a real save.
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

// KILN_LOOK_SHOTS=<dir>: screenshots of the tab for a look at the layout (off by default)
const SHOTS = process.env.KILN_LOOK_SHOTS;
async function shot(page: Page, name: string) {
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await page.waitForTimeout(300);
  await page.screenshot({ path: join(SHOTS, `appearance-${name}.png`) });
}

type W = Window & { editorSession: any; editorCommands: any; __kilnMockEditor: { sidecar: (f: string) => string | null; save: (f: string) => number[] } };

async function open(page: Page, deck = false) {
  await page.goto(deck ? "/?ui=deck#/deck/editor" : "/#/editor");
  await expect(page.locator(deck ? ".dke-name" : ".k-page-title")).toContainText("Aldric", { timeout: 15000 });
  await page.evaluate(async () => {
    const session = "/src/editor/kiln/session.js", commands = "/src/api/commands.ts";
    Object.assign(window, { editorSession: await import(session), editorCommands: await import(commands) });
  });
}
const tab = (page: Page) => page.getByRole("tab", { name: "Appearance", exact: true });
const section = (page: Page, field: string) => page.locator(`.ke-look-section[data-look-field="${field}"]`);
const tile = (page: Page, field: string, name: string | RegExp) => section(page, field).getByRole("button", { name, exact: typeof name === "string" });
const model = (page: Page) => page.evaluate(() => (window as unknown as W).editorSession.useSession.getState().model);
const save = (page: Page) => page.getByRole("button", { name: "Save", exact: true });
// the look in the save's bytes on disk, read with the editor's own codec
const lookOnDisk = (page: Page, file: string) => page.evaluate(async (file) => {
  const load = (p: string) => import(/* @vite-ignore */ p);
  const [sv2c, look] = await Promise.all([load("/src/editor/shared/sv2c-web.mjs"), load("/src/editor/shared/character-look.mjs")]);
  await sv2c.init();
  const bytes = new Uint8Array((window as unknown as W).__kilnMockEditor.save(file));
  const s = await sv2c.parse(bytes, async (b: Uint8Array) => b, ["player_character"]);
  const pc = s.blocks.find((b: { name: string }) => b.name === "player_character");
  return look.readLook(pc.payload, pc.head.readUInt32LE(10));
}, file);

const fileOnDisk = (page: Page, file: string) => page.evaluate((file) => (window as unknown as W).__kilnMockEditor.save(file), file);
/** The byte positions in which two copies of a save differ outside the look: the player_character block's look bytes
 *  (S2BH head 14 bytes, then the 38 bytes of a revision-5 look) and that block's hash in the directory may change;
 *  every other byte of the file (header, directory, other blocks, the rest of the character) must be the same. */
function outsideTheLook(before: number[], after: number[]) {
  const b = Buffer.from(before), a = Buffer.from(after);
  expect(a.length).toBe(b.length);
  const dir = b.readUInt32LE(0x28) + 40;
  let look = [-1, -1], hash = -1;
  for (let i = 0; i < b.readUInt32LE(0x2c); i++) {
    const e = dir + 20 * i, at = e + b.readUInt32LE(e);
    if (b.toString("utf8", at, at + b.readUInt32LE(e + 4)) !== "player_character") continue;
    const off = b.readUInt32LE(e + 8);
    expect(b.readUInt32LE(off + 10)).toBe(5);
    look = [off + 14, off + 14 + 38];
    hash = e + 16;
  }
  expect(hash).toBeGreaterThan(0);
  const changed = [...a.keys()].filter((i) => a[i] !== b[i]);
  expect(changed.length).toBeGreaterThan(0);
  return changed.filter((i) => !(i >= look[0] && i < look[1]) && !(i >= hash && i < hash + 4));
}

async function switchTo(page: Page, name: string) {
  await page.locator(".ke-who-btn").click();
  await page.locator('[role="option"]').filter({ hasText: name }).click();
  await expect(page.locator(".k-page-title")).toContainText(name);
}

test("the creator's choices as tiles: a swatch, a preset and a style are written to the save's look bytes", async ({ page }) => {
  await open(page);
  await tab(page).click();
  await expect(page.getByRole("textbox")).toHaveCount(0);
  const fileBefore = await fileOnDisk(page, "character0.ksd");
  for (const f of ["body", "preset", "skin", "hair", "hairColor", "beard", "beardColor", "eyeBrows", "eyes", "voice"]) await expect(section(page, f)).toBeVisible();
  await expect(tile(page, "preset", "Preset 01")).toHaveAttribute("aria-pressed", "true");
  await expect(tile(page, "body", "Male")).toHaveAttribute("aria-pressed", "true");
  // only the creator's 25 presets, 15 skin colours, 40 hairstyles
  await expect(section(page, "preset").getByRole("button")).toHaveCount(25);
  await expect(section(page, "skin").getByRole("button")).toHaveCount(15);
  await expect(section(page, "hair").getByRole("button")).toHaveCount(40);
  await expect(section(page, "hairColor").locator(".ke-look-lock").first()).toBeVisible();
  await shot(page, "desktop");
  const before = await model(page);
  const skin = section(page, "skin").getByRole("button").nth(4);
  await skin.click();
  await expect(skin).toHaveAttribute("aria-pressed", "true");
  const picked = (await model(page)).look;
  expect(picked.skin).not.toBe(before.look.skin);
  expect({ ...picked, skin: 0 }).toEqual({ ...before.look, skin: 0 });
  await expect(page.locator('[data-testid="editor-undo"]')).toHaveAttribute("title", /Undo: Change appearance/);
  // a preset sets every part, as the creator's preset tile does
  await tile(page, "preset", "Preset 02").click();
  await expect(tile(page, "body", "Female")).toHaveAttribute("aria-pressed", "true");
  await expect(page.locator(".ke-look-sum")).toContainText("Female");
  await tile(page, "hair", /Pony Bun/).first().click();
  const want = (await model(page)).look;
  await save(page).click();
  await expect(save(page)).toBeDisabled();
  expect(await lookOnDisk(page, "character0.ksd")).toEqual(want);
  // the rest of the save is untouched, byte for byte
  expect(outsideTheLook(fileBefore, await fileOnDisk(page, "character0.ksd"))).toEqual([]);
  const after = await model(page);
  expect(after.main).toEqual(before.main);
  expect(after.level).toBe(before.level);
});

test("a mod's look from Kiln's layer shows, and picking a game look takes it off in the carried data", async ({ page }) => {
  await open(page);
  await switchTo(page, "Brienne");
  await tab(page).click();
  await expect(section(page, "hair").locator(".ke-look-mod")).toContainText("Mod look (7f00beef)");
  await expect(page.locator(".ke-look-sum")).toContainText("Mod look (7f00beef)");
  await expect(page.getByRole("button", { name: "Remove mod looks" })).toBeVisible();
  await shot(page, "layer");
  const sidecarBefore = await page.evaluate(() => (window as unknown as W).__kilnMockEditor.sidecar("character1.ksd"));
  const fileBefore = await fileOnDisk(page, "character1.ksd");
  expect(JSON.parse(sidecarBefore!).mods["kiln-looks"].look.Hair).toBe(0x7f00beef);
  await tile(page, "hair", /Bun$/).first().click();
  await expect(section(page, "hair").locator(".ke-look-mod")).toHaveCount(0);
  expect((await model(page)).lookLayer).toBeNull();
  await save(page).click();
  await expect(save(page)).toBeDisabled();
  const calls = await page.evaluate(() => (window as any).__kilnMock.calls());
  expect(calls).toContain("editor_look_write");
  const sidecar = JSON.parse((await page.evaluate(() => (window as unknown as W).__kilnMockEditor.sidecar("character1.ksd")))!);
  expect(sidecar.revision).toBe(5);
  expect(sidecar.mods["kiln-looks"]).toBeUndefined();
  expect(sidecar.mods["other-mod"]).toEqual({ keep: 1 });
  expect((await lookOnDisk(page, "character1.ksd")).hair).toBe((await model(page)).look.hair);
  expect(outsideTheLook(fileBefore, await fileOnDisk(page, "character1.ksd"))).toEqual([]);
  await expect(page.getByRole("button", { name: "Remove mod looks" })).toHaveCount(0);
});

test("Remove takes every mod look off; read-only saves and a running game keep the look as it is", async ({ page }) => {
  await open(page);
  await switchTo(page, "Brienne");
  await tab(page).click();
  const look = (await model(page)).look;
  await page.getByRole("button", { name: "Remove mod looks" }).click();
  expect((await model(page)).lookLayer).toBeNull();
  expect((await model(page)).look).toEqual(look);
  await page.locator('[data-testid="editor-undo"]').click();
  expect((await model(page)).lookLayer).toMatchObject({ hair: 0x7f00beef });
  await page.evaluate(() => (window as unknown as W).editorSession.useSession.setState({ running: true }));
  await expect(page.locator(".ke-look-side")).toContainText("Close Enshrouded to save");
  await page.evaluate(() => (window as unknown as W).editorSession.useSession.setState({ running: false }));
  await page.evaluate(() => (window as unknown as W).editorSession.discard());
  await switchTo(page, "Mordred");
  await tab(page).click();
  await expect(tile(page, "preset", "Preset 03")).toHaveAttribute("aria-pressed", "true");
  await expect(section(page, "skin").getByRole("button").first()).toBeDisabled();
  await expect(page.locator(".ke-look button:enabled")).toHaveCount(0);
});

test("the save refuses a look the game cannot draw", async ({ page }) => {
  await open(page);
  const error = await page.evaluate(async () => {
    const w = window as unknown as W;
    const { api } = await import(/* @vite-ignore */ "/src/editor/src/platform.js");
    const m = w.editorSession.useSession.getState().model;
    try { await api.writeSave(m.path, { ...m, look: { ...m.look, hair: 0x7f00beef } }); return null; } catch (e) { return (e as Error).message; }
  });
  expect(error).toContain("can't draw this look without a mod (Hairstyle)");
  expect(await page.evaluate(() => (window as any).__kilnMock.calls())).not.toContain("editor_write_save");
});

test("Deck: the Appearance tab's tiles are focus stops and a pick works with the pad", async ({ page }) => {
  await open(page, true);
  await page.locator('[data-deck-id="ed-tab-look"]').click();
  await expect(page.locator('[data-deck-id="ed-tab-look"]')).toHaveClass(/on/);
  const preset = page.locator('.deck-editor [data-deck-id^="look-preset-"]');
  await expect(preset).toHaveCount(25);
  await shot(page, "deck");
  const skin = page.locator('.deck-editor [data-deck-id^="look-skin-"]').nth(2);
  await skin.focus();
  await page.keyboard.press("Enter");
  await expect(skin).toHaveAttribute("aria-pressed", "true");
  expect((await model(page)).look.skin).not.toBe(0);
});

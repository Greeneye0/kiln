// The save editor's Appearance tab on the browser mock's synthetic saves (api/mockEditor.ts): Aldric was made from the
// creator's Preset 01, Brienne from Preset 02 and wears a mod's hairstyle (Kiln's look layer in her carried data), Mordred
// is read-only. Nothing here starts the game or touches a real save. Screenshots: tests/char-editor-shots.spec.ts.
import { expect, test, type Page } from "@playwright/test";
import { MOD, gradientFile, syntheticIndex, syntheticModLooks } from "../unit/char-index-fixture";

type W = Window & { editorSession: any; editorCommands: any; __kilnMockEditor: { sidecar: (f: string) => string | null; save: (f: string) => number[];
  setSidecar: (f: string, text: string) => Promise<void> } };

async function open(page: Page, deck = false) {
  await page.goto(deck ? "/?ui=deck#/deck/editor" : "/#/editor");
  await expect(page.locator(deck ? ".dke-name" : ".k-page-title")).toContainText("Aldric", { timeout: 15000 });
  await page.evaluate(async () => {
    const session = "/src/editor/kiln/session.js", commands = "/src/api/commands.ts";
    Object.assign(window, { editorSession: await import(session), editorCommands: await import(commands) });
  });
}
const tab = (page: Page) => page.getByRole("tab", { name: "Appearance", exact: true });
const section = (page: Page, field: string) => page.locator(`.ke-lg[data-look-field="${field}"]`);
// the creator's tab of a field (body and preset share the body type tab); `lookTab(page, "mods")` Kiln's own
const tabOf = (field: string) => (field === "preset" ? "body" : field);
const lookTab = (page: Page, id: string) => page.locator(`[data-look-tab="${id}"]`);
async function show(page: Page, field: string) {
  await lookTab(page, tabOf(field)).click();
  await expect(lookTab(page, tabOf(field))).toHaveAttribute("aria-selected", "true");
}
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

test("the creator's tabs and pictures: a swatch, a preset and a style are written to the save's look bytes", async ({ page }) => {
  await open(page);
  await tab(page).click();
  await expect(page.getByRole("textbox")).toHaveCount(0);
  const fileBefore = await fileOnDisk(page, "character0.ksd");
  // the creator's tabs in its order, then Kiln's
  await expect(page.locator("[data-look-tab]")).toHaveCount(12);
  expect(await page.locator("[data-look-tab]").evaluateAll((l) => l.map((e) => e.getAttribute("data-look-tab")))).toEqual(
    ["body", "skin", "hair", "hairColor", "beard", "beardColor", "eyes", "eyeBrows", "voice", "shape", "parts", "mods"]);
  // the character's view: the stand-in until a renderer registers, the whole body for the body type tab
  const view = page.getByTestId("look-viewport");
  await expect(view).toHaveAttribute("data-renderer", "placeholder");
  await expect(view).toHaveAttribute("data-view", "body");
  await expect(tile(page, "preset", "Preset 01")).toHaveAttribute("aria-pressed", "true");
  await expect(tile(page, "body", "Male")).toHaveAttribute("aria-pressed", "true");
  // only the creator's 25 presets, 15 skin colours, 40 hairstyles; pictures, no numbered names on show
  await expect(section(page, "preset").getByRole("button")).toHaveCount(25);
  await show(page, "skin");
  await expect(section(page, "skin").getByRole("button")).toHaveCount(15);
  await show(page, "hair");
  await expect(view).toHaveAttribute("data-view", "head");
  await expect(section(page, "hair").getByRole("button")).toHaveCount(40);
  await expect(page.locator(".ke-le-panel")).not.toContainText(/\d\d · |Colour \d|Voice \d|Preset \d/);
  await show(page, "hairColor");
  await expect(section(page, "hairColor").locator(".ke-lt-lock").first()).toBeVisible();
  await show(page, "eyes");
  await expect(view).toHaveAttribute("data-view", "eyes");
  // the camera views switch by hand too, and the view turns by drag
  await page.getByRole("radio", { name: "Whole body" }).click();
  await expect(view).toHaveAttribute("data-view", "body");
  const stage = view.locator(".ke-lv-stage");
  const box = (await stage.boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width / 2 + 140, box.y + box.height / 2, { steps: 4 });
  await page.mouse.up();
  await expect(view.locator(".ke-lv-fig")).toHaveAttribute("style", /scale\(-?0\.\d/);
  const before = await model(page);
  await show(page, "skin");
  const skin = section(page, "skin").getByRole("button").nth(4);
  await skin.click();
  await expect(skin).toHaveAttribute("aria-pressed", "true");
  const picked = (await model(page)).look;
  expect(picked.skin).not.toBe(before.look.skin);
  expect({ ...picked, skin: 0 }).toEqual({ ...before.look, skin: 0 });
  await expect(page.locator('[data-testid="editor-undo"]')).toHaveAttribute("title", /Undo: Change appearance/);
  // a preset sets every part, as the creator's preset tile does
  await show(page, "preset");
  await tile(page, "preset", "Preset 02").click();
  await expect(tile(page, "body", "Female")).toHaveAttribute("aria-pressed", "true");
  await show(page, "hair");
  await tile(page, "hair", /Pony Bun/).first().click();
  await expect(page.locator(".ke-le-now")).toHaveText("Pony Bun");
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

test("a mod's look from Kiln's layer shows by name, and picking a game look takes it off in the carried data", async ({ page }) => {
  await open(page);
  await switchTo(page, "Brienne");
  await tab(page).click();
  // the tab a mod changes has a mark; its card names what it is, never a raw id
  await expect(lookTab(page, "hair").locator(".ke-le-mark")).toBeVisible();
  await expect(lookTab(page, "mods").locator(".ke-le-mark")).toBeVisible();
  await show(page, "hair");
  await expect(page.locator('.ke-le-panel [data-look-mod="hair"]')).toContainText("A mod's hairstyle");
  await expect(page.locator(".ke-look")).not.toContainText(/7f00beef/i);
  await lookTab(page, "mods").click();
  await expect(page.getByRole("button", { name: "Remove mod looks" })).toBeVisible();
  const sidecarBefore = await page.evaluate(() => (window as unknown as W).__kilnMockEditor.sidecar("character1.ksd"));
  const fileBefore = await fileOnDisk(page, "character1.ksd");
  expect(JSON.parse(sidecarBefore!).mods["kiln-looks"].look.Hair).toBe(0x7f00beef);
  await show(page, "hair");
  await tile(page, "hair", /Bun$/).first().click();
  await expect(page.locator('[data-look-mod="hair"]')).toHaveCount(0);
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
  await lookTab(page, "mods").click();
  await expect(page.getByRole("button", { name: "Remove mod looks" })).toHaveCount(0);
  await expect(page.locator(".ke-le-empty")).toContainText("No mod looks.");
});

test("Kiln's tabs: a mod race's body parts come off alone, its size shows and stays", async ({ page }) => {
  await open(page);
  // a mod race in Brienne's carried data: a skin colour, body parts and a size (mock ids: no game list has them)
  await page.evaluate(() => (window as unknown as W).__kilnMockEditor.setSidecar("character1.ksd", JSON.stringify({ format: 1,
    character: "01010101-0101-0101-0101-010101010101", revision: 6, mods: { "kiln-looks": { look: { Body: null, Voice: 0, Preset: 0,
      Hair: 0, Beard: 0, HairColor: 0, BeardColor: 0, Skin: 0x7f00a002, EyeBrows: 0, Eyes: 0, Parts: { Chest: 0x7f00a010, Hands: 0 },
      Shape: { Height: 1.08, Width: null } } } } })));
  await switchTo(page, "Brienne");
  await tab(page).click();
  await expect(lookTab(page, "skin").locator(".ke-le-mark")).toBeVisible();
  await lookTab(page, "shape").click();
  await expect(page.getByTestId("look-size")).toContainText("108%");
  await expect(page.getByTestId("look-size").locator(".ke-lv-ghost")).toHaveCount(1);
  await lookTab(page, "parts").click();
  const parts = page.getByTestId("look-layer-parts");
  await expect(parts.locator("[data-look-part]")).toHaveCount(2);
  await expect(parts.locator('[data-look-part="Chest"]')).toContainText("Chest");
  await expect(parts.locator('[data-look-part="Chest"]')).toContainText("A mod's body part");
  await expect(parts.locator('[data-look-part="Hands"]')).toContainText("Hidden");
  const sidecar = async () => JSON.parse((await page.evaluate(() => (window as unknown as W).__kilnMockEditor.sidecar("character1.ksd")))!);
  // one part comes off by its own card; the layer's size (a member the editor doesn't edit) stays byte for byte
  await parts.locator('[data-look-part="Hands"]').getByRole("button", { name: "Take off" }).click();
  expect((await model(page)).lookLayer).toMatchObject({ skin: 0x7f00a002, parts: { Chest: 0x7f00a010 } });
  await save(page).click();
  await expect(save(page)).toBeDisabled();
  expect((await sidecar()).mods["kiln-looks"].look).toMatchObject({ Skin: 0x7f00a002, Parts: { Chest: 0x7f00a010 }, Shape: { Height: 1.08, Width: null } });
  // then all of them; the colour and the size stay
  await page.getByRole("button", { name: "Take off body parts" }).click();
  expect((await model(page)).lookLayer).toMatchObject({ skin: 0x7f00a002, parts: null });
  await save(page).click();
  await expect(save(page)).toBeDisabled();
  const after = (await sidecar()).mods["kiln-looks"].look;
  expect(after.Skin).toBe(0x7f00a002);
  expect(after.Parts).toBeUndefined();
  expect(after.Shape).toEqual({ Height: 1.08, Width: null });
  await lookTab(page, "shape").click();
  await expect(page.getByTestId("look-size")).toContainText("108%");
});

test("a preset sets the game's look beneath and keeps the mod looks", async ({ page }) => {
  await open(page);
  await switchTo(page, "Brienne");
  await tab(page).click();
  // the body type tab says what a preset does when mod looks are on
  await expect(page.locator(".ke-le-line")).toHaveText("A preset sets every part. Mod looks stay on.");
  const before = await model(page);
  expect(before.lookLayer).toMatchObject({ hair: 0x7f00beef });
  await tile(page, "preset", "Preset 05").click();
  await expect(tile(page, "preset", "Preset 05")).toHaveAttribute("aria-pressed", "true");
  const after = await model(page);
  expect(after.look.preset).not.toBe(before.look.preset);
  expect(after.lookLayer).toEqual(before.lookLayer);
  await show(page, "hair");
  await expect(page.locator('.ke-le-panel [data-look-mod="hair"]')).toContainText("A mod's hairstyle");
  await save(page).click();
  await expect(save(page)).toBeDisabled();
  const sidecar = JSON.parse((await page.evaluate(() => (window as unknown as W).__kilnMockEditor.sidecar("character1.ksd")))!);
  expect(sidecar.mods["kiln-looks"].look.Hair).toBe(0x7f00beef);
  expect((await lookOnDisk(page, "character1.ksd")).preset).toBe(after.look.preset);
});

test("a picked tile keeps its ember ring while the mouse is still on it (right after the click)", async ({ page }) => {
  await open(page);
  await tab(page).click();
  const picked = tile(page, "preset", "Preset 05");
  await picked.click();
  await expect(picked).toHaveAttribute("aria-pressed", "true");
  await picked.hover();
  // the 2px ember ring on the tile and over its picture (::after), not hover's 1px line
  const rings = () => picked.evaluate((el) => [getComputedStyle(el).boxShadow, getComputedStyle(el, "::after").boxShadow]);
  await expect.poll(async () => (await rings()).every((s) => s.includes("0px 0px 0px 2px inset"))).toBe(true);
});

test("the viewport's renderer interface: mount, update, resize, ready, fail and dispose", async ({ page }) => {
  await open(page);
  type L = { log: unknown[][]; ctx: { ready: () => void; fail: (e: Error) => void; compact: boolean } | null; off?: () => void };
  await page.evaluate(async () => {
    const m = await import(/* @vite-ignore */ "/src/editor/kiln/LookViewport.jsx");
    const lr: L = { log: [], ctx: null };
    (window as unknown as { __lr: L }).__lr = lr;
    lr.off = m.registerLookRenderer({
      name: "test",
      mount(host: HTMLElement, scene: { view: string }, ctx: L["ctx"]) {
        lr.ctx = ctx;
        lr.log.push(["mount", scene.view, ctx!.compact]);
        const c = document.createElement("div");
        c.className = "test-canvas";
        host.appendChild(c);
        return {
          update: (s: { view: string; mods: unknown }) => lr.log.push(["update", s.view, JSON.stringify(s.mods)]),
          resize: (w: number, h: number, dpr: number) => lr.log.push(["resize", w > 100 && h > 100, dpr > 0]),
          active: (on: boolean) => lr.log.push(["active", on]),
          dispose: () => { lr.log.push(["dispose"]); c.remove(); },
        };
      },
    });
  });
  const log = () => page.evaluate(() => (window as unknown as { __lr: L }).__lr.log);
  await switchTo(page, "Brienne");
  await tab(page).click();
  const view = page.getByTestId("look-viewport");
  await expect(view).toHaveAttribute("data-renderer", "test");
  // the stand-in stays under the renderer until its first frame
  await expect(view.locator(".ke-lv-svg")).toHaveCount(1);
  await expect.poll(log).toEqual(expect.arrayContaining([["mount", "body", false], ["update", "body", JSON.stringify({ hair: 0x7f00beef })],
    ["resize", true, true], ["active", true]]));
  await page.evaluate(() => (window as unknown as { __lr: L }).__lr.ctx!.ready());
  await expect(view.locator(".ke-lv-svg")).toHaveCount(0);
  await expect(view.locator(".test-canvas")).toHaveCount(1);
  await show(page, "hair");
  await expect.poll(log).toContainEqual(["update", "head", JSON.stringify({ hair: 0x7f00beef })]);
  // a failure later (a lost context): disposed, and the stand-in is back
  await page.evaluate(() => (window as unknown as { __lr: L }).__lr.ctx!.fail(new Error("context lost")));
  await expect(view).toHaveAttribute("data-renderer", "placeholder");
  await expect(view.locator(".ke-lv-svg")).toHaveCount(1);
  await expect(view.locator(".test-canvas")).toHaveCount(0);
  expect(await log()).toContainEqual(["dispose"]);
  // a renderer that throws in mount never takes the stage
  await page.evaluate(async () => {
    const m = await import(/* @vite-ignore */ "/src/editor/kiln/LookViewport.jsx");
    (window as unknown as { __lr: L }).__lr.off!();
    (window as unknown as { __lr: L }).__lr.off = m.registerLookRenderer({ name: "broken", mount() { throw new Error("no WebGL2"); } });
  });
  await expect(view).toHaveAttribute("data-renderer", "placeholder");
  await expect(view.locator(".ke-lv-svg")).toHaveCount(1);
  await page.evaluate(() => (window as unknown as { __lr: L }).__lr.off!());
  // the stage is a turn slider: arrows turn, Home faces the creator's camera again
  const stage = view.getByRole("slider", { name: "Character preview" });
  await stage.focus();
  await page.keyboard.press("ArrowRight");
  await expect(stage).toHaveAttribute("aria-valuenow", "20");
  await page.keyboard.press("Home");
  await expect(stage).toHaveAttribute("aria-valuenow", "0");
});

test("Remove takes every mod look off; read-only saves and a running game keep the look as it is", async ({ page }) => {
  await open(page);
  await switchTo(page, "Brienne");
  await tab(page).click();
  const look = (await model(page)).look;
  await lookTab(page, "mods").click();
  await page.getByRole("button", { name: "Remove mod looks" }).click();
  expect((await model(page)).lookLayer).toBeNull();
  expect((await model(page)).look).toEqual(look);
  await page.locator('[data-testid="editor-undo"]').click();
  expect((await model(page)).lookLayer).toMatchObject({ hair: 0x7f00beef });
  await page.evaluate(() => (window as unknown as W).editorSession.useSession.setState({ running: true }));
  await expect(page.locator(".ke-le-side")).toContainText("Close Enshrouded to save");
  await page.evaluate(() => (window as unknown as W).editorSession.useSession.setState({ running: false }));
  await page.evaluate(() => (window as unknown as W).editorSession.discard());
  await switchTo(page, "Mordred");
  await tab(page).click();
  await expect(tile(page, "preset", "Preset 03")).toHaveAttribute("aria-pressed", "true");
  await show(page, "skin");
  await expect(section(page, "skin").getByRole("button").first()).toBeDisabled();
  await expect(page.locator(".ke-lg button:enabled")).toHaveCount(0);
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

test("Deck: the Appearance tab's tabs and tiles are focus stops and a pick works with the pad", async ({ page }) => {
  await open(page, true);
  await page.locator('[data-deck-id="ed-tab-look"]').click();
  await expect(page.locator('[data-deck-id="ed-tab-look"]')).toHaveClass(/on/);
  const preset = page.locator('.deck-editor [data-deck-id^="look-preset-"]');
  await expect(preset).toHaveCount(25);
  await expect(page.locator('.deck-editor [data-deck-id^="look-tab-"]')).toHaveCount(12);
  const skinTab = page.locator('.deck-editor [data-deck-id="look-tab-skin"]');
  // an icon tab has no tooltip on the Deck: the A hint names it
  await expect(skinTab).toHaveAttribute("data-deck-a", "Skin colour");
  await skinTab.focus();
  await page.keyboard.press("Enter");
  await expect(skinTab).toHaveAttribute("aria-selected", "true");
  const skin = page.locator('.deck-editor [data-deck-id^="look-skin-"]').nth(2);
  await skin.focus();
  await page.keyboard.press("Enter");
  await expect(skin).toHaveAttribute("aria-pressed", "true");
  expect((await model(page)).look.skin).not.toBe(0);
});

test("Deck: a focused tab's name never covers the panel's title, the style name or the play button", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  // the shown name's box against the panel and each part of its header; [] = nothing covered
  const covered = () => page.evaluate(() => {
    const shown = [...document.querySelectorAll(".deck-editor .ke-le-tab-name")].filter((el) => getComputedStyle(el).display !== "none");
    if (shown.length !== 1) return [`${shown.length} names shown`];
    const a = shown[0].getBoundingClientRect();
    const hit = (b: DOMRect) => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;
    const parts = [...document.querySelectorAll(".deck-editor .ke-le-panel, .deck-editor .ke-le-head > *")];
    return parts.filter((el) => hit(el.getBoundingClientRect())).map((el) => el.className || el.tagName);
  });
  const head = () => page.locator(".deck-editor .ke-le-head").boundingBox();
  // the voice clips, so the Voice tab shows its play button
  await page.route("**/assets-local/editor/looks/voice/*.wav", (route) => route.fulfill({ status: 200, contentType: "audio/wav", body: wav(0.3, 220) }));
  for (const look of ["new", "classic"]) {
    await page.goto(`/?ui=deck&look=${look}#/deck/editor`);
    await expect(page.locator(".dke-name")).toContainText("Aldric", { timeout: 15000 });
    await page.locator('[data-deck-id="ed-tab-look"]').click();
    const tabs = page.locator('.deck-editor [data-deck-id^="look-tab-"]');
    await expect(tabs).toHaveCount(12);
    // a long style name (Hair), a style name (Beard), the play button (Voice)
    for (const picked of ["hair", "beard", "voice"]) {
      await page.locator(`.deck-editor [data-deck-id="look-tab-${picked}"]`).click();
      await expect(page.locator(".deck-editor .ke-le-panel")).toHaveAttribute("data-look-panel", picked);
      if (picked === "voice") await expect(page.locator(".deck-editor .ke-le-play")).toBeVisible();
      else await expect(page.locator(".deck-editor .ke-le-now")).not.toBeEmpty();
      const at = await head();
      for (let i = 0; i < 12; i++) {
        const tab = tabs.nth(i);
        await tab.focus();
        await expect(tab.locator(".ke-le-tab-name")).toBeVisible();
        await expect(tab.locator(".ke-le-tab-name")).toHaveText((await tab.getAttribute("aria-label"))!);
        expect(await covered(), `${look}, ${picked} picked, tab ${i} focused`).toEqual([]);
      }
      // focus leaving the tab bar hides the name, and nothing moves either way
      await page.locator('.deck-editor [data-deck-id="look-view"]').focus();
      await expect(page.locator(".deck-editor .ke-le-tab-name:visible")).toHaveCount(0);
      expect(await head()).toEqual(at);
    }
  }
});

/** A WAV as the Game art's voice clips are (mono, 16-bit, 48 kHz): a tone, made here (no game data). */
function wav(seconds: number, hz: number): Buffer {
  const rate = 48000, n = Math.round(seconds * rate), data = Buffer.alloc(n * 2);
  for (let i = 0; i < n; i++) data.writeInt16LE(Math.round(Math.sin((2 * Math.PI * hz * i) / rate) * 8000), i * 2);
  const head = Buffer.alloc(44);
  head.write("RIFF", 0); head.writeUInt32LE(36 + data.length, 4); head.write("WAVE", 8); head.write("fmt ", 12);
  head.writeUInt32LE(16, 16); head.writeUInt16LE(1, 20); head.writeUInt16LE(1, 22); head.writeUInt32LE(rate, 24);
  head.writeUInt32LE(rate * 2, 28); head.writeUInt16LE(2, 32); head.writeUInt16LE(16, 34);
  head.write("data", 36); head.writeUInt32LE(data.length, 40);
  return Buffer.concat([head, data]);
}

test("Voice: the clips are fetched ahead and play from object URLs (WebKitGTK plays no media from kiln-asset://)", async ({ page }) => {
  const clip = wav(0.8, 220);
  const fetched: string[] = [];
  await page.route("**/assets-local/editor/looks/voice/*.wav", (route) => {
    fetched.push(new URL(route.request().url()).pathname.split("/").pop()!);
    return route.fulfill({ status: 200, contentType: "audio/wav", body: clip });
  });
  await open(page);
  // every play() is recorded and muted (the clip still decodes and its time runs)
  type Play = { src: string; state: string; t: number };
  await page.evaluate(() => {
    const w = window as unknown as { __plays: Play[] };
    w.__plays = [];
    const play = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function (this: HTMLMediaElement) {
      const rec: Play = { src: this.src, state: "pending", t: 0 };
      w.__plays.push(rec);
      this.muted = true;
      this.addEventListener("timeupdate", () => { rec.t = Math.max(rec.t, this.currentTime); });
      const p = play.call(this);
      p.then(() => { rec.state = "playing"; }, (e: Error) => { rec.state = `rejected: ${e.name}`; });
      return p;
    };
  });
  const plays = () => page.evaluate(() => (window as unknown as { __plays: Play[] }).__plays);
  await tab(page).click();
  await show(page, "voice");
  const button = page.locator(".ke-le-play");
  await expect(button).toBeVisible();
  // the tab's clips, fetched before any click (the dev build's StrictMode runs the first one's probe twice)
  const tiles = section(page, "voice").locator(".ke-lt");
  const count = await tiles.count();
  expect(count).toBeGreaterThan(2);
  await expect.poll(() => new Set(fetched).size).toBe(count);
  for (const f of fetched) expect(f).toMatch(/^[0-9a-f]{8}\.wav$/);
  const ahead = fetched.length;

  await button.click();
  await expect.poll(async () => (await plays())[0]?.state).toBe("playing");
  await expect.poll(async () => (await plays())[0].t).toBeGreaterThan(0);
  const first = (await plays())[0];
  expect(first.src).toMatch(/^blob:/);

  // picking another voice plays its own clip, with no new fetch
  await tiles.nth(2).click();
  await expect.poll(async () => (await plays()).length).toBe(2);
  await expect.poll(async () => (await plays())[1].state).toBe("playing");
  expect((await plays())[1].src).toMatch(/^blob:/);
  expect((await plays())[1].src).not.toBe(first.src);
  expect(fetched.length).toBe(ahead);
});

/** A SYNTHETIC character art index and mod looks (unit/char-index-fixture.ts), and a renderer that keeps every scene. */
async function sceneRig(page: Page) {
  await page.evaluate(async ({ index, mods }) => {
    const parts = await import(/* @vite-ignore */ "/src/editor/kiln/look-parts.js");
    parts.setLookData({ index, mods });
    const m = await import(/* @vite-ignore */ "/src/editor/kiln/LookViewport.jsx");
    const w = window as unknown as { __scenes: unknown[]; __off: () => void };
    w.__scenes = [];
    w.__off = m.registerLookRenderer({
      name: "scene",
      mount(_host: HTMLElement, scene: unknown, ctx: { ready: () => void }) {
        w.__scenes.push(scene);
        ctx.ready();
        return { update: (s: unknown) => w.__scenes.push(s), dispose() {} };
      },
    });
  }, { index: syntheticIndex(), mods: syntheticModLooks() });
  type Part = { slot: string; item: number; source: string; model: { kind: string; key?: string; url?: string }; morphs: string[] };
  type M = { gender: string; preset: { n: number }; mask: string[]; parts: Part[]; colors: Record<string, { id: number; gradient?: string; source: string }> };
  const scene = () => page.evaluate(() => {
    const s = (window as unknown as { __scenes: { model: unknown; modelState: string; view: string }[] }).__scenes.at(-1);
    return s ? { model: s.model as M | null, state: s.modelState, view: s.view } : null;
  });
  const drawn = async () => (await scene())?.model as M;
  const partOf = async (slot: string) => (await drawn()).parts.find((p) => p.slot === slot);
  const pick = (field: string, id: number) => page.locator(`.ke-lg[data-look-field="${field}"] [data-deck-id="look-${field}-${(id >>> 0).toString(16).padStart(8, "0")}"]`).click();
  const off = () => page.evaluate(() => (window as unknown as { __off: () => void }).__off());
  return { scene, drawn, partOf, pick, off };
}

test("the 3D view's scene: each pick changes the parts, colours and morphs the renderer is given (synthetic character art)", async ({ page }) => {
  await open(page);
  const { scene, drawn, partOf, pick, off } = await sceneRig(page);
  await tab(page).click();
  await expect(page.getByTestId("look-viewport")).toHaveAttribute("data-renderer", "scene");
  await expect.poll(async () => (await scene())?.state).toBe("ready");
  // Aldric: Preset 01, male, the creator look (bare body and the starter clothes), the head's jaw
  let m = await drawn();
  expect(m.preset.n).toBe(1);
  expect(m.gender).toBe("male");
  expect(m.mask).toEqual(["Jaw01"]);
  expect(m.parts.map((p) => p.slot)).toEqual(expect.arrayContaining(["head", "hair", "armourUpperBody", "armourLowerBody", "armourFeet"]));
  // a hairstyle tile: the hair part follows
  await show(page, "hair");
  await pick("hair", 0x01d5f450);
  await expect.poll(async () => (await partOf("hair"))?.item).toBe(0x01d5f450);
  expect((await partOf("hair"))!.model).toEqual({ kind: "game", key: "m:hair:2" });
  expect((await scene())!.view).toBe("head");
  // a hair colour: the gradient follows
  await show(page, "hairColor");
  await pick("hairColor", 0x8f99f3a8);
  await expect.poll(async () => (await drawn()).colors.hair.gradient).toBe(gradientFile("8f99f3a8"));
  // a skin colour
  await show(page, "skin");
  await pick("skin", 0x1e70734c);
  await expect.poll(async () => (await drawn()).colors.skin.id).toBe(0x1e70734c);
  // a preset: its body parts, its beard on its head's jaw (Preset 05: Jaw05)
  await show(page, "preset");
  await pick("preset", 0x2054739d);
  await expect.poll(async () => (await drawn()).preset.n).toBe(5);
  expect((await partOf("beard"))!.morphs).toEqual(["Jaw05"]);
  // the female body: Female raised, the female body parts and the beard's Female morph
  await pick("body", 0);
  await expect.poll(async () => (await drawn()).gender).toBe("female");
  expect((await drawn()).mask).toEqual(["Female", "Jaw05"]);
  expect((await partOf("beard"))!.morphs).toEqual(["Female", "Jaw05"]);
  expect((await partOf("neck"))!.model.key).toBe("m:neck:female");
  await off();
});

test("the 3D view's scene: a mod's hairstyle from Kiln's layer is its glTF; taken off, the game's style (synthetic character art)", async ({ page }) => {
  await open(page);
  const { scene, partOf, off } = await sceneRig(page);
  // Brienne wears a mod's hairstyle (Kiln's look layer): its glTF, with the Female morph; taken off, the game's style
  await switchTo(page, "Brienne");
  await tab(page).click();
  await expect.poll(async () => (await scene())?.state).toBe("ready");
  await expect.poll(async () => (await partOf("hair"))?.item).toBe(MOD.hairGltf);
  expect(await partOf("hair")).toMatchObject({ source: "mod", model: { kind: "gltf", url: "modded/looks/character-looks/models/braids.glb" }, morphs: ["Female"] });
  await show(page, "hair");
  await page.locator('.ke-le-panel [data-look-mod="hair"]').getByRole("button", { name: "Take off" }).click();
  await expect.poll(async () => (await partOf("hair"))?.source).toBe("look");
  expect((await partOf("hair"))!.model.kind).toBe("game");
  await off();
});

test("the 3D view's scene: an editor re-render that changes no look gives the renderer nothing new (synthetic character art)", async ({ page }) => {
  await open(page);
  const { scene, off } = await sceneRig(page);
  await tab(page).click();
  await expect.poll(async () => (await scene())?.state).toBe("ready");
  type S = { __scenes: { model: unknown }[]; __m0: unknown };
  const before = await page.evaluate(() => { const w = window as unknown as S; w.__m0 = w.__scenes.at(-1)!.model; return w.__scenes.length; });
  // the editor draws again (the game-running banner comes and goes) and builds its look objects anew, with the same content
  await page.evaluate(() => (window as unknown as W).editorSession.useSession.setState({ running: true }));
  await expect(page.locator(".ke-le-side")).toContainText("Close Enshrouded to save");
  await page.evaluate(() => (window as unknown as W).editorSession.useSession.setState({ running: false }));
  await expect(page.locator(".ke-le-side")).not.toContainText("Close Enshrouded to save");
  expect(await page.evaluate(() => (window as unknown as S).__scenes.length)).toBe(before);
  expect(await page.evaluate(() => { const w = window as unknown as S; return w.__scenes.at(-1)!.model === w.__m0; })).toBe(true);
  await off();
});

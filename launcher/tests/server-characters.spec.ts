// The launcher's stopped-server file path and its connected Kiln.Admin path. Files are synthetic SV2C
// containers from mockEditor. No test here starts a game, launches a server or writes a local save.
import { expect, test, type Page } from "@playwright/test";

type Mock = {
  setServer: (opts: { running: boolean }) => void;
  configValues: (target: { server: string }, file: string) => unknown;
  calls: () => string[];
};
type Host = Window & { __kilnMock: Mock };
const file = (page: Page, name: string) => page.evaluate(f => (window as Host).__kilnMock.configValues({ server: "lab" }, f), name);
const opts = "server-characters.json";
const starter = "character-profiles/starter-1.json";
const load = { timeout: 30_000 };
const dialog = (page: Page) => page.getByRole("dialog");
const button = (page: Page, name: string) => page.getByRole("button", { name, exact: true });
const useRule = (page: Page, part: string, mode: string) =>
  dialog(page).getByRole("radiogroup", { name: part, exact: true }).getByRole("radio", { name: mode, exact: true }).click();
const upload = (page: Page) => button(page, "Upload profile");
const enable = (page: Page) => page.getByRole("switch", { name: /Use server characters/ });
const select = (page: Page, name: string) => page.getByRole("combobox", { name, exact: true });
async function open(page: Page, live = false) {
  await page.goto("/#/servers/lab/overview");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as Host).__kilnMock);
  await page.evaluate(running => {
    (window as Host).__kilnMock.setServer({ running });
    location.hash = "/servers/lab/characters";
  }, live);
  await expect(enable(page)).toBeVisible(load);
  await expect(enable(page)).toBeChecked({ checked: live, ...load });
}

async function captureLocal(page: Page, character: string, resolve = false) {
  await button(page, "Capture local character").click();
  await select(page, "Local character file").selectOption({ label: character });
  if (resolve) await dialog(page).getByRole("switch", { name: /Include quests/ }).press("Space");
  await button(page, "Preview profile").click();
  await expect(upload(page)).toBeVisible(load);
}

test("off by default, persist settings, explicit every-join warning, no writes before save", async ({ page }) => {
  await open(page);
  await expect(page.getByText(/Back up older saves first.*upgrade them before upload/)).toBeVisible();
  await expect(select(page, "Default profile")).toHaveValue("fresh");
  await expect(select(page, "Progress")).toHaveValue("persist");
  await expect(select(page, "One save per")).toHaveValue("character");
  await enable(page).press("Space");
  await select(page, "Progress").selectOption("everyJoin");
  await expect(page.getByText(/Every join replaces/)).toBeVisible();
  await select(page, "One save per").selectOption("account");
  expect(await file(page, opts)).toBeNull();
  await button(page, "Save settings").click();
  await expect.poll(() => file(page, opts)).toEqual({ enabled: true, mode: "everyJoin", key: "account", profile: { default: "fresh" } });
  await page.evaluate(() => { location.hash = "/servers/lab/overview"; });
  await expect(enable(page)).toHaveCount(0);
  await page.evaluate(() => { location.hash = "/servers/lab/characters"; });
  await expect(enable(page)).toBeChecked(load);
  await expect(select(page, "Progress")).toHaveValue("everyJoin");
});

test("visual part rules, skill tree, item icons and level slider create a named profile without overwriting fresh", async ({ page }) => {
  await open(page);
  await button(page, "Customize fresh").click();
  await expect(dialog(page).getByRole("radiogroup")).toHaveCount(10);
  await expect(dialog(page).getByRole("textbox")).toHaveCount(0);
  await useRule(page, "Appearance", "Set");
  await expect(upload(page)).toBeDisabled();
  await useRule(page, "Appearance", "Keep");
  await useRule(page, "Level", "Set");
  const level = dialog(page).getByRole("slider", { name: "Level", exact: true });
  await level.press("ArrowRight");
  await level.press("ArrowRight");
  await expect(level).toHaveValue("3");
  await useRule(page, "Skills", "Set");
  await dialog(page).locator("svg .ke-node.reach").first().press("Enter");
  await expect(dialog(page).getByRole("spinbutton")).toHaveCount(0);
  await useRule(page, "Equipment", "Set");
  await dialog(page).locator(".kc-catalog button").first().click();
  await useRule(page, "Inventory", "Set");
  await expect(dialog(page).locator(".kc-catalog .ka-tile").first()).toBeVisible();
  await dialog(page).locator(".kc-catalog button").first().click();
  await upload(page).click();
  await expect(dialog(page)).toHaveCount(0);
  const result = await file(page, starter);
  expect(result).toMatchObject({ name: "starter-1", revision: 1, parts: {
    appearance: "keep", buffs: "reset", quests: "reset", level: { set: { level: 3, xp: 0 } },
    inventory: { set: { main: [{ name: expect.any(String), slot: 0, count: 1 }] } },
    equipment: { set: { slots: { ArmourHead: { name: expect.any(String) } } } },
    skills: { set: { nodes: [{ name: expect.stringMatching(/@-?\d+,-?\d+$/), level: 1 }] } },
  } });
  expect(JSON.stringify(result)).not.toMatch(/"(itemId|flags|id)":/);
  const equipment = (result as { parts: { equipment: unknown } }).parts.equipment;
  expect(JSON.stringify(equipment)).not.toContain('"slot":');
  expect(await file(page, "character-profiles/fresh.json")).toBeNull();
  await select(page, "Default profile").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await useRule(page, "Quests", "Keep");
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 2, parts: { quests: "keep" } });
});

test("local capture only reads the save and makes missing parts explicit", async ({ page }) => {
  await open(page);
  await captureLocal(page, "character0.ksd");
  await expect(dialog(page)).toContainText("Captured from Aldric");
  await expect(upload(page)).toBeDisabled();
  await expect(dialog(page)).toContainText("Connect to the server and include knowledge");
  await useRule(page, "Quests", "Keep");
  await dialog(page).getByRole("switch", { name: /I have reviewed/ }).press("Space");
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ parts: {
    level: { set: { level: 25, xp: 1200 } }, appearance: { set: { data: expect.any(String) } },
    inventory: { set: { main: expect.arrayContaining([expect.objectContaining({ slot: 0, count: 120 })]) } },
    quests: "keep", knowledge: "reset", modData: "reset", spawn: "reset",
  } });
  const json = JSON.stringify(await file(page, starter));
  expect(json).not.toMatch(/Aldric|character0|fogofwar|voiceover|itemId|characterId/);
  const calls = await page.evaluate(() => (window as Host).__kilnMock.calls());
  expect(calls).toContain("editor_read_file");
  expect(calls).not.toContain("editor_write_save");
  await captureLocal(page, "character2.ksd");
  await expect(dialog(page)).toContainText("An item has no known game name");
  await expect(upload(page)).toBeDisabled();
});

test("connected roster captures a preview, schedules a partial reset and confirms deletion", async ({ page }) => {
  await open(page, true);
  const a = page.locator(".kc-character").filter({ hasText: "Ysolde" });
  const b = page.locator(".kc-character").filter({ hasText: "Edric" });
  await expect(a).toContainText("Level 18");
  await expect(b).toContainText("Last seen");
  await a.getByRole("button", { name: "Capture profile" }).click();
  await expect(dialog(page).getByRole("slider", { name: "Level", exact: true })).toHaveValue("18");
  await useRule(page, "Quests", "Set");
  await expect(dialog(page)).toContainText("Arrival");
  await upload(page).click();
  await select(page, "Default profile").selectOption("starter-1");
  await button(page, "Save settings").click();
  await expect(select(page, "Default profile")).toHaveValue("starter-1");
  await a.getByRole("button", { name: "Reset" }).click();
  await expect(button(page, "Reset selected parts")).toBeDisabled();
  await dialog(page).getByRole("switch", { name: "Quests" }).press("Space");
  await button(page, "Reset selected parts").click();
  await expect(a).toContainText("Reset scheduled for next join");
  await expect(b).not.toContainText("Reset scheduled");
  await b.getByRole("button", { name: "Delete" }).click();
  await button(page, "Cancel").click();
  await expect(b).toBeVisible();
  await b.getByRole("button", { name: "Delete" }).click();
  await button(page, "Delete server character").click();
  await expect(b).toHaveCount(0);
  await expect(a).toBeVisible();
  expect(await file(page, opts)).toBeNull();
  expect(await file(page, starter)).toBeNull();
});

test("a connected local capture resolves knowledge only on request and uploads the selected named parts", async ({ page }) => {
  await open(page, true);
  await captureLocal(page, "character1.ksd", true);
  await useRule(page, "Knowledge", "Set");
  await expect(dialog(page)).toContainText("Recipe");
  await useRule(page, "Quests", "Set");
  await expect(dialog(page)).toContainText("Arrival");
  await dialog(page).getByRole("switch", { name: /I have reviewed/ }).press("Space");
  await upload(page).click();
  await expect(select(page, "Starting profiles")).toHaveValue("starter-1");
  await button(page, "Edit profile").click();
  await expect(dialog(page).getByRole("slider", { name: "Level", exact: true })).toHaveValue("3");
  await expect(dialog(page)).toContainText("Revision 2");
});

test("the level picker follows the connected server’s cap and XP table", async ({ page }) => {
  await open(page, true);
  await button(page, "Customize fresh").click();
  await useRule(page, "Level", "Set");
  const level = dialog(page).getByRole("slider", { name: "Level", exact: true });
  const xp = dialog(page).getByRole("slider", { name: "XP in level", exact: true });
  await expect(level).toHaveAttribute("max", "60");
  await expect(xp).toHaveAttribute("max", "4999");
  await xp.press("ArrowRight");
  await expect(xp).toHaveValue("1");
  await level.press("End");
  await expect(level).toHaveValue("60");
  await expect(xp).toBeDisabled();
  await expect(xp).toHaveValue("0");
  await upload(page).click();
  await expect(select(page, "Starting profiles")).toHaveValue("starter-1");
});

async function seed(page: Page, file: string, values: unknown) {
  await page.evaluate(({ file, values }) => {
    const mock = (window as Host).__kilnMock as Mock & {
      addSnapshot: (target: { server: string }, schema: { file: string; entries: [] }, values: unknown) => void;
    };
    mock.addSnapshot({ server: "lab" }, { file, entries: [] }, values);
  }, { file, values });
  await button(page, "Refresh").click();
}

test("profile guard checks disconnected skills and budgets without asking for a player's point total", async ({ page }) => {
  await open(page, true);
  await button(page, "Customize fresh").click();
  await useRule(page, "Skills", "Set");
  const reachable = dialog(page).locator("svg .ke-node.reach").first();
  await reachable.press("Enter");
  await expect(upload(page)).toBeDisabled();
  await useRule(page, "Level", "Keep");
  await expect(upload(page)).toBeEnabled();
  await button(page, "Skills").click();
  await expect(dialog(page).getByRole("spinbutton")).toHaveCount(0);
  await expect(dialog(page).getByRole("button", { name: /Enter total/ })).toHaveCount(0);
  const disconnected = dialog(page).locator("svg .ke-node.off").first();
  await disconnected.press("Enter");
  await useRule(page, "Appearance", "Keep");
  await expect(upload(page)).toBeDisabled();
  await useRule(page, "Skills", "Reset");
  await expect(upload(page)).toBeEnabled();
});

test("profile guard preserves custom backpack pages during an unrelated edit and catches a smaller pack", async ({ page }) => {
  await open(page);
  const bag = {
    mainPages: 5, main: [], backpackPages: 4,
    extra: [{ name: "Consumable_Potion_Mana_T5", count: 2, slot: 31 }],
    references: {}, actionbar: [2, 3, 0],
  };
  await seed(page, starter, { name: "starter-1", revision: 1, displayName: "Expedition", parts: {
    equipment: { set: { slots: { Backpack: { name: "Backpack_T0", count: 1 } } } },
    inventory: { set: bag },
  } });
  await select(page, "Starting profiles").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await useRule(page, "Quests", "Keep");
  await expect(upload(page)).toBeEnabled();
  await useRule(page, "Equipment", "Reset");
  await expect(upload(page)).toBeDisabled();
  await useRule(page, "Equipment", "Set");
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 2, parts: { inventory: { set: bag } } });
});

test("profile guard catches missing override profiles before enabling a stopped server", async ({ page }) => {
  await open(page);
  const settings = { enabled: false, profile: { default: "fresh", roles: { Builder: "retired" } } };
  await seed(page, opts, settings);
  await expect(page.getByText(/retired/)).toBeVisible();
  await enable(page).press("Space");
  await expect(button(page, "Save settings")).toBeDisabled();
  expect(await file(page, opts)).toEqual(settings);
});

test("profile validation identifies matching names on the roster and in destructive confirmations", async ({ page }) => {
  await open(page, true);
  const group = page.getByRole("group", { name: "Rhea · #2" });
  await expect(group).not.toContainText("server-d");
  await group.getByRole("button", { name: "Delete" }).click();
  await expect(dialog(page)).toContainText("Rhea · #2");
  await button(page, "Delete server character").click();
  await expect(group).toHaveCount(0);
  await expect(page.locator(".kc-character").filter({ hasText: "Rhea" })).toHaveCount(1);
  await expect(page.getByRole("group", { name: "Rhea" })).toContainText("Level 6");
});

test("profile guard keeps named perk slots and the upgraded level in sync", async ({ page }) => {
  await open(page);
  await seed(page, starter, { name: "starter-1", revision: 1, displayName: "Expedition", parts: {
    inventory: { set: { main: [{ name: "TestBlade", level: 10, perks: ["Speed", "Health"] }] } },
  } });
  await select(page, "Starting profiles").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await useRule(page, "Inventory", "Set");
  const upgrades = dialog(page).getByRole("slider", { name: "Upgrades" });
  await expect(upgrades).toHaveAttribute("max", "2");
  await upgrades.press("ArrowLeft");
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 2, parts: { inventory: { set: {
    main: [{ name: "TestBlade", level: 9, perks: ["Speed"], upgrades: 1, maxUpgrades: 2 }],
  } } } });
});

test("profile validation rejects noncanonical account overrides before writing", async ({ page }) => {
  await open(page);
  const settings = { profile: { default: "fresh", players: { "001": "fresh" } } };
  await seed(page, opts, settings);
  await expect(page.getByText("Check the server character settings file before editing.")).toBeVisible();
  await expect(enable(page)).toHaveCount(0);
  expect(await file(page, opts)).toEqual(settings);
});

test("profile validation stops a file write if the server starts during save", async ({ page }) => {
  await open(page);
  await enable(page).press("Space");
  // Start after the click dispatches the asynchronous file check, before a status poll.
  await button(page, "Save settings").evaluate(el => {
    (el as HTMLButtonElement).click();
    (window as Host).__kilnMock.setServer({ running: true });
  });
  await expect(page.getByRole("group", { name: "Ysolde" })).toBeVisible(load);
  expect(await file(page, opts)).toBeNull();
  expect(await page.evaluate(() => (window as Host).__kilnMock.calls())).not.toContain("config_write");
});

test("profile mod data cannot silently round an imported integer", async ({ page }) => {
  await open(page);
  await seed(page, starter, { name: "starter-1", revision: 1, displayName: "Expedition", parts: {
    modData: { set: { expedition: { counter: Number.MAX_SAFE_INTEGER + 1 } } },
  } });
  await select(page, "Starting profiles").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await upload(page).click();
  await expect(dialog(page)).toContainText("cannot preserve a large number in Mod data");
  expect(await file(page, starter)).toMatchObject({ revision: 1 });
  await useRule(page, "Mod data", "Reset");
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 2, parts: { modData: "reset" } });
});

test("appearance: the creator's tiles write names a server reads, over a capture or the player's own look", async ({ page }) => {
  const look = (field: string) => dialog(page).locator(`.ke-look-section[data-look-field="${field}"]`);
  const tile = (field: string, name: string | RegExp) => look(field).getByRole("button", { name, exact: typeof name === "string" });
  await open(page);
  await button(page, "Customize fresh").click();
  await useRule(page, "Appearance", "Set");
  // no capture: every part starts as the player's own, and the profile needs one name at least
  await expect(dialog(page).getByText("Pick at least one part, or capture a character first.")).toBeVisible();
  await expect(upload(page)).toBeDisabled();
  await expect(tile("preset", "Player's own")).toHaveAttribute("aria-pressed", "true");
  await expect(dialog(page).getByRole("textbox")).toHaveCount(0);
  await tile("preset", "Preset 07").click();
  // the preset decides the rest now; every style is offered, also each of the four "Pony Bun"s
  await expect(tile("skin", "From the preset")).toHaveAttribute("aria-pressed", "true");
  await expect(look("hair").getByRole("button", { name: /Pony Bun/ })).toHaveCount(4);
  await expect(look("hair").locator(".ke-look-tile.ghost")).toHaveCount(1);
  await look("skin").getByRole("button").nth(3).click();
  if (process.env.KILN_LOOK_SHOTS) await dialog(page).screenshot({ path: `${process.env.KILN_LOOK_SHOTS}/appearance-profile.png` });
  await tile("beard", "None").click();
  await tile("hair", "08 · Mohawk Bun").click();
  await expect(tile("hair", "08 · Mohawk Bun")).toHaveAttribute("aria-pressed", "true");
  // a later "Pony Bun" is written by its item id (FindStyle takes the first of a name, and reads ids too)
  await tile("hair", "05 · Pony Bun").click();
  await expect(tile("hair", "05 · Pony Bun")).toHaveAttribute("aria-pressed", "true");
  await expect(dialog(page).getByText(/Names this launcher doesn't know/)).toHaveCount(0);
  await expect(upload(page)).toBeEnabled();
  await upload(page).click();
  await expect(dialog(page)).toHaveCount(0);
  await expect.poll(() => file(page, starter)).toMatchObject({ parts: { appearance: { set: {
    preset: "Preset 07", skin: "Skin 03", beard: "none", hair: "910b2b2d" } } } });
  const set = ((await file(page, starter)) as { parts: { appearance: { set: Record<string, string> } } }).parts.appearance.set;
  expect(Object.keys(set).sort()).toEqual(["beard", "hair", "preset", "skin"]);
  // a preset tile takes the other names out; "as it is" takes one name out
  await select(page, "Default profile").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await dialog(page).getByRole("button", { name: "Appearance", exact: true }).click();
  await expect(tile("preset", "Preset 07")).toHaveAttribute("aria-pressed", "true");
  await tile("skin", "From the preset").click();
  await tile("preset", "Preset 02").click();
  await expect(tile("hair", "From the preset")).toHaveAttribute("aria-pressed", "true");
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 2, parts: { appearance: { set: { preset: "Preset 02" } } } });
  const again = ((await file(page, starter)) as { parts: { appearance: { set: Record<string, string> } } }).parts.appearance.set;
  expect(again).toEqual({ preset: "Preset 02" });
});

test("appearance: a profile's body parts and shape load, stay with a picked name, and a preset takes the parts out", async ({ page }) => {
  const look = (field: string) => dialog(page).locator(`.ke-look-section[data-look-field="${field}"]`);
  await open(page);
  await seed(page, starter, { name: "starter-1", revision: 1, displayName: "Elders", parts: { appearance: { set: {
    preset: "Preset 07", parts: { chest: "character-looks:elder-chest", hands: "none" }, shape: { height: 1.2, width: 1.1 } } } } });
  await select(page, "Starting profiles").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await dialog(page).getByRole("button", { name: "Appearance", exact: true }).click();
  await expect(look("preset").getByRole("button", { name: "Preset 07", exact: true })).toHaveAttribute("aria-pressed", "true");
  // a name picked keeps the rest of the file's appearance
  await look("skin").getByRole("button").nth(3).click();
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 2, parts: { appearance: { set: { preset: "Preset 07",
    skin: "Skin 03", parts: { chest: "character-looks:elder-chest", hands: "none" }, shape: { height: 1.2, width: 1.1 } } } } });
  // a preset resets the other names and the body parts; the body shape stays
  await select(page, "Default profile").selectOption("starter-1");
  await button(page, "Edit profile").click();
  await dialog(page).getByRole("button", { name: "Appearance", exact: true }).click();
  await look("preset").getByRole("button", { name: "Preset 02", exact: true }).click();
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ revision: 3 });
  const set = ((await file(page, starter)) as { parts: { appearance: { set: Record<string, unknown> } } }).parts.appearance.set;
  expect(set).toEqual({ preset: "Preset 02", shape: { height: 1.2, width: 1.1 } });
});

test("appearance over a capture keeps the captured bytes and adds only the picked names", async ({ page }) => {
  const look = (field: string) => dialog(page).locator(`.ke-look-section[data-look-field="${field}"]`);
  await open(page);
  await captureLocal(page, "character0.ksd");
  await useRule(page, "Quests", "Keep");
  await dialog(page).getByRole("switch", { name: /I have reviewed/ }).press("Space");
  await dialog(page).getByRole("button", { name: "Appearance", exact: true }).click();
  // Aldric was made from Preset 01 (male): the capture shows dimly behind "As captured"
  await expect(look("preset").getByRole("button", { name: "As captured", exact: true })).toHaveAttribute("aria-pressed", "true");
  await expect(look("preset").getByRole("button", { name: "Preset 01", exact: true })).toHaveClass(/ghost/);
  await expect(look("body").getByRole("button", { name: "Male", exact: true })).toHaveClass(/ghost/);
  await look("body").getByRole("button", { name: "Female", exact: true }).click();
  await upload(page).click();
  await expect.poll(() => file(page, starter)).toMatchObject({ parts: { appearance: { set: { data: expect.any(String), body: "female" } } } });
});

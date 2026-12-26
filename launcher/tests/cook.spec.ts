// Cooking mods from the launcher (docs/kiln/launcher/app.md "Cooking mods"): Play cooks the mods that need it before the
// game starts, as a task whose lines are the tools'; a mod whose cook fails is named with the tools' own text, the
// others are cooked and the game starts all the same; "Cook again" in a mod's menu, and Y on the Deck's Mods screen.
// Browser mock only (src/api/mock.ts: `__kilnMock.setCook(id, { reason, fails })`, `setCookPace(ms)`).
import { expect, test, type Page } from "@playwright/test";

type Mock = { __kilnMock: { setCook: (id: string, cook: unknown) => void; setCookPace: (ms: number) => void; renameMod: (id: string, name: string) => void; calls: () => string[]; stopGame: () => void; emit: (name: string, payload: unknown) => void } };

async function desktop(page: Page) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
/** The fake game's cook state for a mod; the page reads the plan again (as after any change of the game's state). */
const setCook = (page: Page, id: string, cook: unknown) => page.evaluate(([id, cook]) => {
  const m = (window as unknown as Mock).__kilnMock;
  m.setCook(id as string, cook);
  m.emit("kiln://game", { gameId: "client-steam", kind: "status" });
}, [id, cook] as const);
const calls = (page: Page) => page.evaluate(() => (window as unknown as Mock).__kilnMock.calls());
const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
const row = (page: Page, name: string) => page.locator(".k-hero").getByRole("list", { name: "Mods" }).getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });
const TOOL_TEXT = "kiln: cooking assets/cook.json (modelcook)\nmodelcook: input bronze_model: 9c38c7f0-fd0a-41a6-b91e-9a16287b8f59 is not in enshrouded.kfc (game update or wrong side?)";

test("Play cooks a mod that needs it first, and then the game starts", async ({ page }) => {
  await desktop(page);
  await setCook(page, "new-items", { reason: "notCooked" });
  expect((await api<{ id: string; reason?: string }[]>(page, "cookPlan", "client-steam")).map((j) => [j.id, j.reason])).toEqual([["new-items", "notCooked"]]);
  const play = page.locator(".k-door");
  await expect(play).toBeEnabled({ timeout: 10_000 });
  await play.click();
  // it says what it is doing, the task shows the tools' lines, and the start follows
  await expect(page.locator(".k-toast", { hasText: "Cooking New Items" })).toContainText("then the game starts");
  await expect.poll(async () => (await calls(page)).filter((c) => c === "cook_run" || c === "launch_play"), { timeout: 15_000 }).toEqual(["cook_run", "launch_play"]);
  await expect(page.locator(".k-head-state")).toHaveText(/Starting|Running/, { timeout: 10_000 });
  await expect(page.locator(".k-toast", { hasText: "was not cooked" })).toHaveCount(0);
  // cooked for this game: the next Play's cook (it always runs: it applies a changed profile first) cooks nothing
  expect((await api<{ reason?: string }[]>(page, "cookPlan", "client-steam"))[0].reason ?? null).toBeNull();
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.stopGame());
  await expect(page.locator(".k-head-state")).toHaveText("Stopped");
  const toasts = await page.locator(".k-toast", { hasText: "Cooking" }).count();
  await play.click();
  await expect.poll(async () => (await calls(page)).filter((c) => c === "launch_play").length, { timeout: 15_000 }).toBe(2);
  expect((await calls(page)).filter((c) => c === "cook_run").length).toBe(2);
  // no new "Cooking" toast for a cook that cooks nothing (the first Play's toast may still be up at the first count and
  // gone by now, on a slow first page: so "no more than before", not "the same number")
  expect(await page.locator(".k-toast", { hasText: "Cooking" }).count()).toBeLessThanOrEqual(toasts);
});

test("the cook shows its progress as a task: the mod and then each line the tools print", async ({ page }) => {
  await desktop(page);
  // each line shows for three seconds: on a loaded machine the tray opened after a 1.5 s line had gone ("Done")
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setCookPace(3000));
  await setCook(page, "new-items", { reason: "modChanged" });
  const play = page.locator(".k-door");
  await expect(play).toBeEnabled({ timeout: 10_000 });
  await play.click();
  await page.locator(".k-tray-btn").click();
  const task = page.getByRole("dialog", { name: "Tasks" }).locator(".k-task", { hasText: "Cooking mods" });
  await expect(task.locator(".k-task-msg")).toHaveText("Cooking New Items (1 of 1)", { timeout: 10_000 });
  await expect(task.locator(".k-task-msg")).toHaveText("New Items: kiln: cooking assets/cook.json (modelcook)", { timeout: 8_000 });
  // one mod: nothing to count, so no number (it said "0%" from the first line to the last)
  await expect(task.locator(".k-task-pct")).toHaveCount(0);
  // and the start follows the cook, not before it ends
  expect((await calls(page)).filter((c) => c === "launch_play")).toEqual([]);
  await expect.poll(async () => (await calls(page)).filter((c) => c === "launch_play").length, { timeout: 15_000 }).toBe(1);
});

test("a mod whose cook fails is named with the tools' own text; the others are cooked and the game starts all the same", async ({ page }) => {
  await desktop(page);
  await setCook(page, "new-items", { reason: "gameChanged", fails: TOOL_TEXT });
  await setCook(page, "weather-plus", { reason: "gameChanged" });
  const play = page.locator(".k-door");
  await expect(play).toBeEnabled({ timeout: 10_000 });
  await play.click();
  await expect(page.locator(".k-toast", { hasText: "Cooking 2 mods" })).toBeVisible();
  // the start is not held back
  await expect.poll(async () => (await calls(page)).filter((c) => c === "launch_play").length, { timeout: 15_000 }).toBe(1);
  await expect(page.locator(".k-head-state")).toHaveText(/Starting|Running/, { timeout: 10_000 });
  // the notice stays, names the mod and carries the tool's lines as they are
  const notice = page.locator(".k-toast", { hasText: "New Items was not cooked" });
  await expect(notice).toBeVisible();
  const showAll = notice.getByRole("button", { name: "Show all" });
  if (await showAll.count()) await showAll.click();
  await expect(notice).toContainText("modelcook: input bronze_model: 9c38c7f0-fd0a-41a6-b91e-9a16287b8f59 is not in enshrouded.kfc (game update or wrong side?)");
  await expect(notice).toContainText("1 other mod was cooked.");
  await expect(notice).toContainText("The game starts all the same, and a mod that could not be cooked keeps running on the files it has");
  // the record: one cooked, one to try again at the next start
  const plan = await api<{ id: string; reason?: string; last?: { ok: boolean; error?: string } }[]>(page, "cookPlan", "client-steam");
  expect(plan.map((j) => [j.id, j.reason ?? null, j.last?.ok])).toEqual([["new-items", "lastFailed", false], ["weather-plus", null, true]]);
  expect(plan[0].last?.error).toBe(TOOL_TEXT);
});

test("Cook again in a mod's menu cooks that mod, and says so or says why not", async ({ page }) => {
  await desktop(page);
  await setCook(page, "new-items", { reason: null });
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  // a mod with nothing to cook has no such entry
  await row(page, "Weather Plus").getByLabel("More for Weather Plus").click();
  await expect(page.getByRole("menuitem", { name: "Cook again" })).toHaveCount(0);
  await page.keyboard.press("Escape");
  await row(page, "New Items").getByLabel("More for New Items").click();
  await page.getByRole("menuitem", { name: "Cook again" }).click();
  // its cook is current: one press says so and cooks nothing; "Cook anyway" does
  const current = page.locator(".k-toast", { hasText: "New Items is already cooked" });
  await expect(current).toBeVisible();
  expect((await calls(page)).filter((c) => c === "cook_run").length).toBe(0);
  await current.getByRole("button", { name: "Cook anyway" }).click();
  await expect(page.locator(".k-toast", { hasText: "New Items cooked" })).toBeVisible();
  expect((await calls(page)).filter((c) => c === "cook_run").length).toBe(1);
  // and when the tools refuse: the mod's name, the tools' words, and that the game still runs it without them
  await setCook(page, "new-items", { fails: TOOL_TEXT });
  await row(page, "New Items").getByLabel("More for New Items").click();
  await page.getByRole("menuitem", { name: "Cook again" }).click();
  await current.getByRole("button", { name: "Cook anyway" }).click();
  const notice = page.locator(".k-toast", { hasText: "New Items was not cooked" });
  await expect(notice).toBeVisible();
  const showAll = notice.getByRole("button", { name: "Show all" });
  if (await showAll.count()) await showAll.click();
  await expect(notice).toContainText("is not in enshrouded.kfc (game update or wrong side?)");
});

test("nothing to cook: the cook ends at once, says nothing, and the game starts", async ({ page }) => {
  await desktop(page);
  const play = page.locator(".k-door");
  await expect(play).toBeEnabled({ timeout: 10_000 });
  await play.click();
  await expect(page.locator(".k-head-state")).toHaveText(/Starting|Running/, { timeout: 10_000 });
  await expect.poll(async () => (await calls(page)).filter((c) => c === "cook_run" || c === "launch_play"), { timeout: 15_000 }).toEqual(["cook_run", "launch_play"]);
  await expect(page.locator(".k-toast", { hasText: /Cooking|cooked/ })).toHaveCount(0);
});

test("a server's modpack: its Launch cooks first as Play does (the cook, then the boot game-data step), then the game starts", async ({ page }) => {
  await desktop(page);
  // a mod of the modpack (the mock's modpack_install imports ember-lanterns and isle-weather) has something to cook
  await setCook(page, "ember-lanterns", { reason: "notCooked" });
  await page.locator(".k-hero-banner .k-banner").getByRole("button", { name: "Get modpack" }).click();
  const offer = page.getByRole("dialog", { name: /uses mods$/ });
  await offer.getByText(/^I trust .* and want its mods$/).click();
  await offer.getByRole("button", { name: "Download and install" }).click();
  const installed = page.getByRole("dialog", { name: "Modpack installed" });
  await expect(installed).toBeVisible({ timeout: 8000 });
  expect((await calls(page)).filter((c) => c === "cook_run" || c === "launch_play")).toEqual([]);
  await installed.getByRole("button", { name: "Launch" }).click();
  await expect(page.locator(".k-toast", { hasText: "Cooking Ember Lanterns" })).toContainText("then the game starts");
  await expect.poll(async () => (await calls(page)).filter((c) => c === "cook_run" || c === "launch_play"), { timeout: 15_000 }).toEqual(["cook_run", "launch_play"]);
  await expect(installed).toHaveCount(0);
  await expect(page.locator(".k-head-state")).toHaveText(/Starting|Running/, { timeout: 10_000 });
});

type Ahead = { __kilnMock: {
  cookAhead: (gameId: string) => string | null;
  holdTasks: (kind: string, hold: { gate: string; stage?: string }) => void;
  openGate: (name: string) => void;
} };
// Keep the mock at the step being inspected even when opening the tray takes longer than a tool line.
const holdCook = (page: Page, stage?: string) => page.evaluate((stage) =>
  (window as unknown as Ahead).__kilnMock.holdTasks("cook_ahead", { gate: "cook", stage }), stage);
const resumeCook = (page: Page) => page.evaluate(() => (window as unknown as Ahead).__kilnMock.openGate("cook"));
/** A mod was installed: the backend cooks it in the background (the mock's part of commands/cook_ahead.rs). */
const cookAhead = (page: Page) => page.evaluate(() => (window as unknown as Ahead).__kilnMock.cookAhead("client-steam"));

test("a mod cooked in the background shows it on its row; Play stays usable, waits for it and cooks nothing twice", async ({ page }) => {
  await desktop(page);
  await holdCook(page);
  await setCook(page, "new-items", { reason: "notCooked" });
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await cookAhead(page);
  await expect(row(page, "New Items").getByTestId("mod-cooking")).toContainText("Cooking");
  await expect(row(page, "Weather Plus").getByTestId("mod-cooking")).toHaveCount(0);
  const tray = page.locator(".k-tray-btn");
  await tray.click();
  const cooks = page.getByRole("dialog", { name: "Tasks" }).locator(".k-task", { hasText: "Cooking mods" });
  await expect(cooks).toHaveCount(1);
  await expect(cooks).toContainText("Cooking mods in the background");
  await page.keyboard.press("Escape");
  // nothing in front, and Play can be pressed all the time: it joins the cook that runs
  const play = page.locator(".k-door");
  await expect(play).toBeEnabled();
  await play.click();
  await expect.poll(async () => (await calls(page)).filter((c) => c === "cook_run").length, { timeout: 10_000 }).toBe(1);
  expect((await calls(page)).filter((c) => c === "launch_play")).toEqual([]);
  // one cook, one entry: Play's stands for the background cook it waits for, also when both have ended
  await expect(tray).toHaveAttribute("title", "Cooking mods");
  await tray.click();
  await expect(cooks).toHaveCount(1);
  await expect(cooks).not.toContainText("in the background");
  await resumeCook(page);
  await expect.poll(async () => (await calls(page)).filter((c) => c === "launch_play").length, { timeout: 15_000 }).toBe(1);
  await expect(cooks).toHaveCount(1);
  await expect(cooks).toContainText("Done");
  // cooked once: the record says done, the row is quiet again, and Play said it, not the background cook as well
  const plan = await api<{ reason?: string }[]>(page, "cookPlan", "client-steam");
  expect(plan.map((j) => j.reason ?? null)).toEqual([null]);
  await expect(row(page, "New Items").getByTestId("mod-cooking")).toHaveCount(0);
  await expect(page.locator(".k-toast", { hasText: "was not cooked" })).toHaveCount(0);
});

test("a mod the background cook could not cook is said once, and its row says it until a cook goes through", async ({ page }) => {
  await desktop(page);
  await setCook(page, "new-items", { reason: "notCooked", fails: TOOL_TEXT });
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await cookAhead(page);
  const notice = page.locator(".k-toast", { hasText: "New Items was not cooked" });
  await expect(notice).toBeVisible({ timeout: 10_000 });
  await expect(row(page, "New Items").getByTestId("mod-not-cooked")).toHaveText("Not cooked");
  // not tried again by itself
  expect(await cookAhead(page)).toBeNull();
  await expect(notice).toHaveCount(1);
  // closed, it does not come back with the Deck view and the way back: the task list still has the ended cook
  await notice.getByRole("button", { name: /Dismiss|Close/ }).first().click();
  await expect(notice).toHaveCount(0);
  await page.evaluate(() => { location.hash = "#/deck/mods"; });
  await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible({ timeout: 10_000 });
  await page.waitForTimeout(1000);
  await expect(page.getByText("New Items was not cooked")).toHaveCount(0);
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(row(page, "New Items")).toBeVisible({ timeout: 10_000 });
  await page.waitForTimeout(1000);
  await expect(notice).toHaveCount(0);
  // "Cook again", with the tools willing this time: the row is quiet again
  await setCook(page, "new-items", { fails: null });
  await row(page, "New Items").getByLabel("More for New Items").click();
  await page.getByRole("menuitem", { name: "Cook again" }).click();
  await expect(row(page, "New Items").getByTestId("mod-not-cooked")).toHaveCount(0, { timeout: 10_000 });
});

test("several mods cook side by side in one task with steady progress, long names, and one failure", async ({ page }) => {
  await page.goto("/?longCookName=1#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const longName = "Ancient Citadel Expanded Crafting & Creature Overhaul Redux Edition";
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setCookPace(2500));
  await holdCook(page, "client-steam/new-items,more-hotbars,weather-plus");
  await setCook(page, "new-items", { reason: "notCooked" });
  await setCook(page, "more-hotbars", { reason: "notCooked", fails: TOOL_TEXT });
  await setCook(page, "weather-plus", { reason: "notCooked" });
  await expect(row(page, longName)).toBeVisible({ timeout: 10_000 });
  await cookAhead(page);
  await page.locator(".k-tray-btn").click();
  const task = page.getByRole("dialog", { name: "Tasks" }).locator(".k-task", { hasText: "Cooking mods in the background" });
  await expect(task.locator(".k-task-msg")).toHaveText("Cooking 3 mods (0 of 3 done)", { timeout: 10_000 });
  await expect(task.locator(".k-task-pct")).toHaveText("0%");
  await expect(row(page, longName).getByTestId("mod-cooking")).toContainText("Cooking");
  await expect(row(page, "More Hotbars").getByTestId("mod-cooking")).toContainText("Cooking");
  await expect(row(page, "Weather Plus").getByTestId("mod-cooking")).toContainText("Cooking");
  const shots = process.env.KILN_COOK_SHOTS;
  if (shots) await page.screenshot({ path: `${shots}/desktop-multi-cooking.png` });
  // Step 2: 1 of 3 done, 2 still cooking, percentage moves forward cleanly.
  await resumeCook(page);
  await expect(task.locator(".k-task-msg")).toHaveText("Cooking 2 mods (1 of 3 done)", { timeout: 10_000 });
  await expect(task.locator(".k-task-pct")).toHaveText("33%");
  // Wait for the batch to finish: failed mod is reported while the other two succeeded cleanly.
  const notice = page.locator(".k-toast", { hasText: "More Hotbars was not cooked" });
  await expect(notice).toBeVisible({ timeout: 15_000 });
  await expect(row(page, "More Hotbars").getByTestId("mod-not-cooked")).toHaveText("Not cooked");
  await expect(row(page, longName).getByTestId("mod-not-cooked")).toHaveCount(0);
  await expect(row(page, "Weather Plus").getByTestId("mod-not-cooked")).toHaveCount(0);
  if (shots) await page.screenshot({ path: `${shots}/desktop-one-failed.png` });
});

// The Deck view (1280×800, the pad): Play cooks first there too, and a mod that could not be cooked comes as the notice
// that stays, with the tools' lines on the screen and closed with B.
test.describe("in the Deck view", () => {
  test.use({ viewport: { width: 1280, height: 800 } });

  test("Play cooks first, and a failed cook is a notice with the tools' text that B closes", async ({ page }) => {
    const pad = async (button: string) => {
      const send = (pressed: boolean) => page.evaluate(([b, p]) => (window as unknown as Mock).__kilnMock
        .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
      await send(true);
      await send(false);
      await page.waitForTimeout(60);
    };
    await page.goto("/?deck=steamdeck#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await expect.poll(() => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null)).toBe("mouth");
    await setCook(page, "new-items", { reason: "notCooked", fails: TOOL_TEXT });
    await setCook(page, "weather-plus", { reason: "notCooked" });
    await pad("a");
    await expect.poll(async () => (await calls(page)).filter((c) => c === "cook_run" || c === "launch_play"), { timeout: 15_000 }).toEqual(["cook_run", "launch_play"]);
    await expect(page.getByTestId("deck-state")).toHaveText(/Starting|Running/, { timeout: 10_000 });
    // the notice: a dialog that holds all of the text, inside the screen
    const notice = page.getByRole("dialog").filter({ hasText: "New Items was not cooked" });
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("modelcook: input bronze_model: 9c38c7f0-fd0a-41a6-b91e-9a16287b8f59 is not in enshrouded.kfc (game update or wrong side?)");
    await expect(notice).toContainText("The game starts all the same");
    const box = await notice.boundingBox();
    expect(box && box.x >= 0 && box.y >= 0 && box.x + box.width <= 1280 && box.y + box.height <= 800, JSON.stringify(box)).toBeTruthy();
    await pad("b");
    await expect(notice).toHaveCount(0);
  });

  test("a mod's row says that it is cooked in the background, and that it was not", async ({ page }) => {
    await page.goto("/?deck=steamdeck#/deck/mods");
    const mod = page.getByRole("list", { name: "Mods" }).locator('[data-deck-id="mod-kiln-new-items"]');
    await expect(mod).toBeEnabled({ timeout: 10_000 });
    await page.evaluate(() => (window as unknown as Mock).__kilnMock.setCookPace(1500));
    await setCook(page, "new-items", { reason: "notCooked", fails: TOOL_TEXT });
    await cookAhead(page);
    await expect(mod).toContainText("Cooking");
    await expect(mod).toContainText("Not cooked", { timeout: 10_000 });
    await expect(mod).not.toContainText("Cooking");
  });

  test("several rows show Cooking side by side on Deck including long names and one failure", async ({ page }) => {
    await page.goto("/?deck=steamdeck&longCookName=1#/deck/mods");
    const list = page.getByRole("list", { name: "Mods" });
    const first = list.locator('[data-deck-id="mod-kiln-new-items"]');
    const second = list.locator('[data-deck-id="mod-kiln-more-hotbars"]');
    const third = list.locator('[data-deck-id="mod-kiln-weather-plus"]');
    await expect(first).toBeEnabled({ timeout: 10_000 });
    await expect(first).toContainText("Ancient Citadel Expanded Crafting & Creature Overhaul Redux Edition");
    await page.evaluate(() => (window as unknown as Mock).__kilnMock.setCookPace(2500));
    await setCook(page, "new-items", { reason: "notCooked" });
    await setCook(page, "more-hotbars", { reason: "notCooked", fails: TOOL_TEXT });
    await setCook(page, "weather-plus", { reason: "notCooked" });
    await cookAhead(page);
    await expect(first).toContainText("Cooking", { timeout: 10_000 });
    await expect(second).toContainText("Cooking");
    await expect(third).toContainText("Cooking");
    const shots = process.env.KILN_COOK_SHOTS;
    if (shots) await page.screenshot({ path: `${shots}/deck-multi-cooking.png` });
    await expect(second).toContainText("Not cooked", { timeout: 15_000 });
    await expect(first).not.toContainText("Cooking");
    await expect(third).not.toContainText("Cooking");
    if (shots) await page.screenshot({ path: `${shots}/deck-one-failed.png` });
  });

  test("Y on a mod that has something to cook cooks it again, and says so or says why not", async ({ page }) => {
    const pad = async (button: string) => {
      const send = (pressed: boolean) => page.evaluate(([b, p]) => (window as unknown as Mock).__kilnMock
        .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
      await send(true);
      await send(false);
      await page.waitForTimeout(60);
    };
    await page.goto("/?deck=steamdeck#/deck/mods");
    const mods = page.getByRole("list", { name: "Mods" });
    // the rows take the focus once the profile is read (until then they are off, and focus() on one does nothing)
    await expect(mods.locator('[data-deck-id="mod-kiln-new-items"]')).toBeEnabled({ timeout: 10_000 });
    // set once the page is up: right after the page loads, the game's status event that makes it read the cook plan
    // again can come before the page listens, and a plan read before this change never offers Y
    await setCook(page, "new-items", { reason: null });
    // a mod with nothing to cook offers no Y
    await mods.locator('[data-deck-id="mod-kiln-weather-plus"]').focus();
    await expect(page.locator('.deck-hint[data-hint="y"]')).toHaveCount(0);
    // a mod with something to cook: Y cooks it, whatever its record says
    await mods.locator('[data-deck-id="mod-kiln-new-items"]').focus();
    await expect(page.locator('.deck-hint[data-hint="y"]')).toContainText("Cook again");
    await pad("y");
    // its cook is current: the notice says so, and its first button cooks it all the same
    const current = page.getByRole("dialog").filter({ hasText: "New Items is already cooked" });
    await expect(current).toBeVisible({ timeout: 10_000 });
    expect((await calls(page)).filter((c) => c === "cook_run").length).toBe(0);
    await current.getByRole("button", { name: "Cook anyway" }).focus();
    await pad("a");
    await expect(page.locator(".deck-toast, .k-toast", { hasText: "New Items cooked" }).first()).toBeVisible({ timeout: 10_000 });
    expect((await calls(page)).filter((c) => c === "cook_run").length).toBe(1);
    // the tools refuse: the notice names the mod with their words, on the screen, and B closes it
    await setCook(page, "new-items", { fails: TOOL_TEXT });
    await mods.locator('[data-deck-id="mod-kiln-new-items"]').focus();
    await pad("y");
    await current.getByRole("button", { name: "Cook anyway" }).focus();
    await pad("a");
    const notice = page.getByRole("dialog").filter({ hasText: "New Items was not cooked" });
    await expect(notice).toBeVisible({ timeout: 10_000 });
    await expect(notice).toContainText("is not in enshrouded.kfc (game update or wrong side?)");
    const box = await notice.boundingBox();
    expect(box && box.x >= 0 && box.y >= 0 && box.x + box.width <= 1280 && box.y + box.height <= 800, JSON.stringify(box)).toBeTruthy();
    await pad("b");
    await expect(notice).toHaveCount(0);
    expect((await calls(page)).filter((c) => c === "cook_run").length).toBe(2);
  });
});

// Play once with another profile (launch mode once): no cook, but the boot game-data step Play runs after its cook, for
// the mods of that single start (boot_snapshot_run), then the start. Vanilla and without mods run neither step. Each
// start goes through the shell's own play control (usePlayControl's start path, `__kilnPlay` in browser-mock mode).
test("a single start with another profile makes the game data for its OnBoot mods first, and never cooks", async ({ page }) => {
  await desktop(page);
  type Shell = { __kilnPlay: (mode: string, profileId?: string) => void; __kilnMock: { setOnceBootSnapshot: (id: string, s: unknown) => void } };
  const play = (mode: string, profileId?: string) => page.evaluate(([m, p]) => (window as unknown as Shell).__kilnPlay(m as string, p ?? undefined), [mode, profileId ?? null] as const);
  const steps = async () => (await calls(page)).filter((c) => ["cook_run", "boot_snapshot_run", "launch_play"].includes(c));
  // the n-th start reached Steam and the game runs, as the shell sees it; then the game is stopped again
  const started = async (n: number) => {
    await expect.poll(async () => (await calls(page)).filter((c) => c === "launch_play").length, { timeout: 15_000 }).toBe(n);
    await expect.poll(async () => (await api<{ running: boolean }>(page, "gameStatus", "client-steam")).running, { timeout: 15_000 }).toBe(true);
    await expect(page.locator(".k-head-state")).toHaveText(/Starting|Running|Vanilla|No Kiln/, { timeout: 10_000 });
    await page.evaluate(() => (window as unknown as Mock).__kilnMock.stopGame());
    await expect(page.locator(".k-head-state")).toHaveText("Stopped", { timeout: 15_000 });
  };
  await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
  await play("once", "vanilla-plus");
  await started(1);
  expect(await steps()).toEqual(["boot_snapshot_run", "launch_play"]);
  // no OnBoot mod in that profile: the step is skipped, and says nothing
  await expect(page.locator(".k-toast", { hasText: "Game data for OnBoot mods" })).toHaveCount(0);
  // the producer failed: one line says so, and the game starts all the same
  await page.evaluate(() => (window as unknown as Shell).__kilnMock.setOnceBootSnapshot("vanilla-plus",
    { status: "unavailable", emptyKinds: [], reason: "no python3 was found" }));
  await play("once", "vanilla-plus");
  await expect(page.locator(".k-toast", { hasText: "Game data for OnBoot mods" })).toContainText("was not made (no python3 was found)");
  await started(2);
  expect(await steps()).toEqual(["boot_snapshot_run", "launch_play", "boot_snapshot_run", "launch_play"]);
  // vanilla and without mods: neither step
  await play("vanilla");
  await started(3);
  await play("no-mods");
  await started(4);
  expect((await steps()).slice(4)).toEqual(["launch_play", "launch_play"]);
});

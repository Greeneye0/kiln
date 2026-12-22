import { expect, test, type Page } from "@playwright/test";

test.use({ reducedMotion: "reduce", permissions: ["clipboard-read", "clipboard-write"] });
const popup = (page: Page) => page.locator(".k-action-menu[role=menu]");
const clipboard = (page: Page) => page.evaluate(() => navigator.clipboard.readText());
async function open(page: Page, route: string) {
  await page.goto("/?mock=1&look=new#" + route);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
test("a row, its More button and both keyboard shortcuts share actions and confirmation", async ({ page }) => {
  await open(page, "/profiles");
  const button = page.getByLabel("More for Vanilla plus");
  const row = page.locator(".k-list-item").filter({ has: button });
  const menu = popup(page);
  const entries = () => menu.getByRole("menuitem").evaluateAll(items => items.map(el => [el.textContent, el.className, el.matches(":disabled")]));
  await button.click();
  await expect(menu).toBeVisible();
  const original = await entries();
  await page.keyboard.press("Escape");
  await expect(button).toBeFocused();
  await row.locator(".k-item-title").click({ button: "right" });
  await expect(menu).toBeVisible();
  expect(await entries()).toEqual(original);
  await page.keyboard.press("Escape");
  await button.press("ContextMenu");
  await expect(menu).toBeVisible();
  expect(await entries()).toEqual(original);
  await page.keyboard.press("Escape");
  await expect(button).toBeFocused();
  await page.keyboard.press("Shift+F10");
  const del = menu.getByRole("menuitem", { name: "Delete" });
  await expect(del).toHaveClass(/danger/);
  await page.keyboard.press("ArrowUp");
  await expect(del).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(menu.getByRole("menuitem").first()).toBeFocused();
  await page.keyboard.press("End");
  await page.keyboard.press("Enter");
  const dialog = page.getByRole("dialog");
  await expect(dialog).toContainText("Delete Vanilla plus?");
  const word = dialog.locator("#k-confirm-word");
  await word.click({ button: "right" });
  await expect(menu.getByRole("menuitem").first()).toBeDisabled();
  await expect(menu.getByRole("menuitem").first()).toHaveAttribute("title", "Select some text first");
  await page.keyboard.press("Escape");
  await expect(menu).toHaveCount(0);
  await expect(word).toBeFocused();
  await page.locator(".k-modal-backdrop").click({ position: { x: 5, y: 5 }, button: "right" });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(button).toBeVisible();
  await page.getByLabel("More for Ember run").click({ button: "right" });
  const disabled = menu.getByRole("menuitem", { name: "Delete" });
  await expect(disabled).toBeDisabled();
  await expect(disabled).toHaveAttribute("title", "This profile is loaded");
});

test("editing a controlled filter preserves focus, selection, React updates and undo", async ({ page }) => {
  await open(page, "/logs");
  const filter = page.locator(".k-console-bar input");
  const menu = popup(page);
  await filter.fill("kiln-tail");
  await filter.evaluate((el: HTMLInputElement) => el.setSelectionRange(4, 9));
  await page.keyboard.press("Shift+F10");
  await expect(filter).toBeFocused();
  await expect(menu.getByRole("menuitem").first()).toHaveAttribute("data-highlight", "");
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("Enter");
  await expect.poll(() => clipboard(page)).toEqual("-tail");
  await filter.press("ContextMenu");
  await menu.getByText("Cut", { exact: true }).click();
  await expect(filter).toHaveValue("kiln");
  await expect(page.locator(".k-log-line").first()).toBeVisible();
  await filter.press("Shift+F10");
  await menu.getByText("Paste", { exact: true }).click();
  await expect(filter).toHaveValue("kiln-tail");
  await filter.press("ControlOrMeta+z"); // (Cmd+Z on a Mac)
  await expect(filter).toHaveValue("kiln");
  await filter.click({ button: "right" });
  await menu.getByText("Select all").click();
  expect(await filter.evaluate((el: HTMLInputElement) => [el.selectionStart, el.selectionEnd])).toEqual([0, 4]);
  await filter.evaluate((el: HTMLInputElement) => { el.readOnly = true; });
  await filter.press("Shift+F10");
  await expect(menu.getByRole("menuitem")).toHaveText(["Copy", "Select all"]);
  await page.keyboard.press("Enter");
  await expect.poll(() => clipboard(page)).toEqual("kiln");
  await filter.evaluate((el: HTMLInputElement) => { el.disabled = true; });
  expect(await filter.evaluate(el => el.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true })))).toBe(false);
  await expect(menu).toHaveCount(0);
});

test("copy uses just the selection, then the full value, and links use the existing browser action", async ({ page }) => {
  await open(page, "/about");
  const button = page.getByTestId("support-kiln-link");
  const link = await button.getAttribute("data-menu-link");
  expect(link).toMatch(/^https:/);
  const menu = popup(page);
  await button.click({ button: "right" });
  await menu.getByText("Copy link").click();
  await expect.poll(() => clipboard(page)).toEqual(link);
  await button.press("Shift+F10");
  await page.keyboard.press("Enter");
  await expect.poll(() => page.evaluate(() => (window as unknown as { __kilnMock: { opened: () => string[] } }).__kilnMock.opened())).toContain(link);
  const value = page.locator(".k-route .k-mono").first();
  const text = (await value.innerText()).trim();
  await value.evaluate(el => {
    const range = document.createRange();
    range.setStart(el.firstChild!, 0);
    range.setEnd(el.firstChild!, 3);
    const selection = window.getSelection()!;
    selection.removeAllRanges();
    selection.addRange(range);
  });
  await value.dispatchEvent("contextmenu", { button: 2, clientX: 200, clientY: 200 });
  await menu.getByText("Copy", { exact: true }).click();
  await expect.poll(() => clipboard(page)).toEqual(text.slice(0, 3));
  await page.evaluate(() => window.getSelection()!.removeAllRanges());
  await value.click({ button: "right" });
  await menu.getByText("Copy", { exact: true }).click();
  await expect.poll(() => clipboard(page)).toEqual(text);
});

test("the menu stays on screen and closes on outside click, scrolling or resize", async ({ page }) => {
  await open(page, "/profiles");
  const row = page.getByLabel("More for Vanilla plus");
  const menu = popup(page);
  const view = page.viewportSize()!;
  const show = async (x: number, y: number) => {
    await row.evaluate((el, point) => el.dispatchEvent(new MouseEvent("contextmenu", {
      clientX: point.x, clientY: point.y, button: 2, bubbles: true, cancelable: true,
    })), { x, y });
    await expect(menu).toBeVisible();
    return (await menu.boundingBox())!;
  };
  const edge = await show(view.width - 1, view.height - 1);
  expect(edge.x + edge.width).toBeLessThanOrEqual(view.width - 7);
  expect(edge.y + edge.height).toBeLessThanOrEqual(view.height - 7);
  await page.locator(".k-route .k-page-title").first().click();
  await expect(menu).toHaveCount(0);
  expect(await show(220, 260)).toMatchObject({ x: 220, y: 260 });
  await page.locator(".k-sheet .k-page").first().dispatchEvent("scroll");
  await expect(menu).toHaveCount(0);
  await show(220, 260);
  await page.setViewportSize({ width: 1100, height: 720 });
  await expect(menu).toHaveCount(0);
});

test("shell, palette, task tray and toast", async ({ page }) => {
  await open(page, "/");
  const menu = popup(page);
  for (const selector of [".k-logo", ".k-navb", "[data-testid=newlook-tools-btn]"]) {
    await page.locator(selector).first().click({ button: "right", timeout: 8000 });
    await expect(menu).toHaveCount(0);
  }
  await page.keyboard.press("Control+k");
  await page.locator(".k-cmd-input").click({ button: "right" });
  await expect(menu.getByRole("menuitem")).toHaveCount(4);
  await page.keyboard.press("Escape");
  await expect(page.locator(".k-cmd-input")).toBeVisible();
  await page.keyboard.press("Escape");
  await page.evaluate(async () => {
    const { useTasks } = await import("/src/ui/TaskProgress.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    useTasks.getState().upsert({ id: "copy", title: "Done", state: "done", message: "mods/example", kind: "runtime" });
    toast.info("Task finished", "A selectable detail", { ms: 0 });
  });
  await page.locator(".k-tray-btn").click();
  await page.locator(".k-task-msg").filter({ hasText: "mods/example" }).click({ button: "right", timeout: 8000 });
  await menu.getByRole("menuitem", { name: "Copy" }).click();
  await expect.poll(() => clipboard(page)).toBe("mods/example");
  const detail = page.locator(".k-toast-detail").filter({ hasText: "A selectable detail" });
  await detail.evaluate(el => window.getSelection()!.selectAllChildren(el));
  await detail.dispatchEvent("contextmenu", { button: 2, clientX: 300, clientY: 220 });
  await menu.getByText("Copy", { exact: true }).click();
  await expect.poll(() => clipboard(page)).toBe("A selectable detail");
});

test("skill tree keeps its own right-click level control", async ({ page }) => {
  await open(page, "/editor");
  await expect(page.locator(".ke .k-page-title")).toContainText("Aldric");
  await page.getByRole("tab", { name: "Skills", exact: true }).click();
  const node = page.getByRole("button", { name: /^Mage Apprentice/ });
  await node.press("Enter");
  await expect(node).toHaveAccessibleName(/Mage Apprentice.*3.*3/);
  await node.dispatchEvent("contextmenu", { button: 2 });
  await expect(node).toHaveAccessibleName(/Mage Apprentice.*2.*3/);
  await expect(popup(page)).toHaveCount(0);
});

test("Deck Start, keyboard, native A and B and tap-and-hold stay distinct", async ({ page }) => {
  const pad = (button: string) => page.evaluate((b) => {
    const mock = (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock;
    for (const pressed of [true, false]) mock.emit("kiln://gamepad", { kind: "button", button: b, pressed, repeat: false, device: "event9" });
  }, button);
  await open(page, "/deck/mods");
  const row = page.locator("[data-deck-id^=mod-]").first();
  // The list arrives before the loaded profile. A disabled mod cannot take focus yet.
  await expect(row).toBeEnabled();
  await row.focus();
  await expect(row).toBeFocused();
  await page.keyboard.press("ContextMenu");
  await expect(page.locator('[data-deck-dialog="menu"]')).toBeVisible();
  await expect(popup(page)).toHaveCount(0);
  await page.keyboard.press("Escape");
  await expect(page.locator('[data-deck-dialog="menu"]')).toHaveCount(0);
  await expect(row).toBeFocused();
  // the row's one action is its own A: right-click has nothing to add
  await row.click({ button: "right" });
  await expect(popup(page)).toHaveCount(0);
  await open(page, "/deck/help");
  const option = page.getByTestId("deck-launch-option");
  await option.click({ button: "right" });
  await expect(popup(page).getByRole("menuitem")).toHaveText(["Copy"]);
  await pad("down");
  await pad("b");
  await expect(popup(page)).toHaveCount(0);
  await option.click({ button: "right" });
  await expect(popup(page)).toBeVisible();
  await pad("a");
  await expect(popup(page)).toHaveCount(0);
  await open(page, "/deck/kiln");
  const hold = page.locator("[data-deck-hold]").first();
  await hold.dispatchEvent("pointerdown", { button: 2 });
  await expect(hold).not.toHaveClass(/holding/);
});

test("right-click never takes a console completion or submits the command", async ({ page }) => {
  await open(page, "/servers/lab/console");
  const text = page.locator("#k-cmd");
  await text.fill("/");
  await text.press("Tab");
  const suggestion = page.locator(".k-cmd-sugg [role=option]").first();
  await suggestion.locator(".k-mono").click({ button: "right", timeout: 10000 });
  await expect(text).toHaveValue("/");
  await expect(suggestion).toBeVisible();
  await expect(popup(page).getByRole("menuitem")).toHaveText(["Copy"]);
  await page.keyboard.press("Escape");
  await expect(suggestion).toBeVisible();
});

test("a card action reaches its original confirmation, and never runs after becoming disabled", async ({ page }) => {
  await open(page, "/servers/lab/characters");
  const character = page.locator(".kc-character").first();
  const name = character.locator("strong");
  const original = character.getByRole("button", { name: "Delete", exact: true });
  const del = popup(page).getByRole("menuitem", { name: "Delete", exact: true });
  await name.click({ button: "right" });
  await expect(del).toHaveClass(/danger/);
  await original.evaluate((el: HTMLButtonElement) => { el.disabled = true; });
  await del.click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await original.evaluate((el: HTMLButtonElement) => { el.disabled = false; });
  await name.click({ button: "right" });
  await del.click();
  const confirm = page.getByRole("dialog");
  await expect(confirm.getByRole("button", { name: "Delete server character" })).toBeVisible();
  await confirm.getByRole("button", { name: "Cancel" }).click();
  await expect(original).toBeVisible();
});

test("Paste reads the clipboard through the backend, and through the webview only when the backend cannot", async ({ page }) => {
  await open(page, "/logs");
  const filter = page.locator(".k-console-bar input");
  const menu = popup(page);
  await page.evaluate(() => {
    const w = window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void }; webviewReads: number };
    w.__kilnMock.planCommand("app_clipboard_text", { result: "from-os" });
    w.__kilnMock.planCommand("app_clipboard_text", { error: { code: "unsupported", message: "The clipboard could not be read" } });
    // a webview read is WebView2's permission prompt in the app: never while the backend answers
    w.webviewReads = 0;
    Object.defineProperty(navigator.clipboard, "readText", { value: async () => { w.webviewReads++; return "from-webview"; } });
  });
  const reads = () => page.evaluate(() => (window as unknown as { webviewReads: number }).webviewReads);
  await filter.fill("");
  await filter.press("Shift+F10");
  await menu.getByText("Paste", { exact: true }).click();
  await expect(filter).toHaveValue("from-os");
  expect(await reads()).toBe(0);
  await filter.fill("");
  await filter.press("Shift+F10");
  await menu.getByText("Paste", { exact: true }).click();
  await expect(filter).toHaveValue("from-webview");
  expect(await reads()).toBe(1);
});

test("a delayed clipboard read cannot overwrite a newer textarea edit", async ({ page }) => {
  await open(page, "/studio/ember-run/publish");
  const field = page.locator(".kst-body textarea");
  await field.fill("first");
  await page.evaluate(() => {
    Object.defineProperty(navigator.clipboard, "readText", { value: () => new Promise<string>(resolve =>
      window.addEventListener("clipboard-ready", () => resolve("stale"), { once: true })) });
  });
  await field.press("Shift+F10");
  await popup(page).getByText("Paste", { exact: true }).click();
  await field.fill("newer");
  await page.evaluate(() => window.dispatchEvent(new Event("clipboard-ready")));
  await expect(field).toHaveValue("newer");
});

test("a real wheel scroll outside the popup closes it", async ({ page }) => {
  await open(page, "/about");
  const button = page.getByTestId("support-kiln-link");
  await button.click({ button: "right" });
  await expect(popup(page)).toBeVisible();
  await page.locator(".k-route .k-hint").first().hover();
  await page.mouse.wheel(0, 380);
  await expect(popup(page)).toHaveCount(0);
});

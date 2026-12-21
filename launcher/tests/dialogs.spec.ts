// Dialogs over the page: while one is open the page behind it shows no scrollbars. WebKitGTK paints thin (overlay)
// scrollbars after everything else, so the mods list's scrollbar was drawn across a Remove confirmation (the owner's
// report of 13 Nov 2026, test build 6). ui/Modal.tsx useCoverPage sets <html data-covered>; theme/base.css hides the
// scrollbars of .k-app and of the Deck's screen under it. Chromium runs these tests: they check the attribute and the
// computed style, not WebKitGTK's painting.
import { expect, test, type Page } from "@playwright/test";

const covered = (page: Page) => page.evaluate(() => document.documentElement.hasAttribute("data-covered"));
const listScrollbar = (page: Page) =>
  page.evaluate(() => {
    const el = document.querySelector<HTMLElement>(".k-hero .k-mods-list");
    return el ? getComputedStyle(el).scrollbarWidth : null;
  });

test("a dialog hides the page's scrollbars while it is open, and only then", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const list = page.locator(".k-hero").getByRole("list", { name: "Mods" });
  await expect(list).toBeVisible({ timeout: 10_000 });
  await expect.poll(() => covered(page)).toBe(false);
  await expect.poll(() => listScrollbar(page)).toBe("thin");
  const row = list.getByRole("listitem").filter({ has: page.getByText("Night Sky", { exact: true }) });
  await row.getByRole("button", { name: "More for Night Sky" }).click({ timeout: 10_000 });
  await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Remove Night Sky?" });
  await expect(dialog).toBeVisible();
  await expect.poll(() => covered(page)).toBe(true);
  await expect.poll(() => listScrollbar(page)).toBe("none");
  // the dialog's own content keeps its scrollbars (it is outside the page's root)
  expect(await dialog.evaluate((el) => getComputedStyle(el).scrollbarWidth)).toBe("thin");
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(dialog).toBeHidden();
  await expect.poll(() => covered(page)).toBe(false);
  await expect.poll(() => listScrollbar(page)).toBe("thin");
});

test("on the Deck a dialog covers the screen the same way", async ({ page }) => {
  await page.goto("/?deck=steamdeck#/deck/mods");
  const row = page.locator('[data-deck-id="mod-kiln-new-items"]');
  await expect(row).toBeVisible({ timeout: 10_000 });
  await row.focus();
  expect(await covered(page)).toBe(false);
  await page.evaluate(() => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: "x", pressed: true, repeat: false, device: "event9" }));
  await page.evaluate(() => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: "x", pressed: false, repeat: false, device: "event9" }));
  const dialog = page.locator('[data-deck-dialog="remove"]');
  await expect(dialog).toBeVisible();
  await expect.poll(() => covered(page)).toBe(true);
  expect(await page.evaluate(() => getComputedStyle(document.querySelector("[data-deck-screen] *")!).scrollbarWidth)).toBe("none");
  await page.evaluate(() => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: "b", pressed: true, repeat: false, device: "event9" }));
  await page.evaluate(() => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: "b", pressed: false, repeat: false, device: "event9" }));
  await expect(dialog).toHaveCount(0);
  await expect.poll(() => covered(page)).toBe(false);
});

test("a menu left open on the page closes when a dialog opens over it", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const list = page.locator(".k-hero").getByRole("list", { name: "Mods" });
  await expect(list).toBeVisible({ timeout: 10_000 });
  const rows = list.getByRole("listitem");
  const first = rows.nth(0).getByRole("button", { name: /^More for / });
  const second = rows.nth(1).getByRole("button", { name: /^More for / });
  await first.click({ timeout: 10_000 });
  await expect(page.getByRole("menu")).toHaveCount(1);
  // a menu lives on the body, outside what a dialog's cover hides: a dialog that opens sends k-covered
  // (ui/Modal.tsx useCoverPage) and the menu left open closes. A start's "No profile loaded" question
  // (shell/sfiWarnings.ts) is a real dialog that opens with no click or key, so nothing else closes the menu
  await page.evaluate(async () => {
    const { confirmProfileChoice } = await import("/src/shell/sfiWarnings.ts");
    void confirmProfileChoice({ mode: "profile" } as never, true).catch(() => {});
  });
  const ask = page.getByRole("dialog", { name: "No profile loaded" });
  await expect(ask).toBeVisible();
  await expect(page.getByRole("menu")).toHaveCount(0);
  await ask.getByRole("button", { name: "Cancel" }).click();
  await expect(ask).toHaveCount(0);
  // while a menu is open the keyboard is that menu's (ui/Menu.tsx menuKeys, one menu at a time since a573460b97):
  // Escape closes it, and then the keyboard opens another row's menu
  await first.click();
  await expect(page.getByRole("menu")).toHaveCount(1);
  await page.keyboard.press("Escape");
  await expect(page.getByRole("menu")).toHaveCount(0);
  await second.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("menu")).toHaveCount(1);
  await expect(page.getByRole("menu")).toHaveAccessibleName((await second.getAttribute("aria-label"))!);
  // Remove in that menu, by the keyboard: its dialog covers the page and no menu is left over it
  await page.getByRole("menu").getByRole("menuitem", { name: "Remove", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("dialog")).toBeVisible();
  await expect(page.getByRole("menu")).toHaveCount(0);
  await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
});

test.describe("on Windows", () => {
  test.use({ userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.0.0" });
  test("a dialog leaves the page's scrollbars alone: they take room there, and hiding them would shift the rows", async ({ page }) => {
    await page.goto("/#/");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const list = page.locator(".k-hero").getByRole("list", { name: "Mods" });
    await expect(list).toBeVisible({ timeout: 10_000 });
    const row = list.getByRole("listitem").filter({ has: page.getByText("Night Sky", { exact: true }) });
    const width = () => row.evaluate((el) => el.getBoundingClientRect().width);
    const before = await width();
    await row.getByRole("button", { name: "More for Night Sky" }).click({ timeout: 10_000 });
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    await expect(page.getByRole("dialog", { name: "Remove Night Sky?" })).toBeVisible();
    expect(await covered(page)).toBe(false);
    expect(await listScrollbar(page)).toBe("thin");
    expect(await width()).toBe(before);
    await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();
  });
});

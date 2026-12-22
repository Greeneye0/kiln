// Runtime's "Remove old runtimes" (src-tauri/src/pair.rs old_runtimes / remove_old over kiln_manage::runtime_cleanup):
// the button with its size, the dialog whose total follows the ticks, the reasons of what stays, a file another program
// holds, a server that cannot be read, and the Nexus Mods build's words. All of it in both looks (Classic Hearth, Hearth Dusk).
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";
import type { OldRuntime } from "../src/api/commands";

const SHOTS = process.env.SHOTS_DIR || join(import.meta.dirname, "..", "..", ".out", "launcher", "shots");
const MB = 1024 * 1024;
const GAME = { name: "Enshrouded", path: "/home/player/.local/share/Steam/steamapps/common/Enshrouded" };
const SERVER = { name: "My server", path: "/srv/enshrouded" };

const row = (n: number, date: string, size: number, o: Partial<OldRuntime> = {}): OldRuntime => {
  const version = `0.2.0-dev.33.${n}+${date.replaceAll("-", "")}.abcdef${n % 10}`;
  return { file: `kiln-runtime-${version}.zip`, stamp: `${n}`, version, created: `${date}T12:00:00Z`, size: size * MB, setAside: false, ticked: true, kept: null, ...o };
};
const ROWS: OldRuntime[] = [
  row(22, "2026-12-20", 142, { ticked: false, kept: { why: "launcher" } }),
  row(21, "2026-12-19", 142, { ticked: false }),
  row(20, "2026-12-17", 141, { ticked: false, kept: { why: "used", by: [GAME, SERVER] } }),
  row(18, "2026-12-12", 141),
  row(17, "2026-12-09", 140),
  row(16, "2026-12-07", 140, { setAside: true, file: "replaced/kiln-runtime-0.2.0-dev.33.16-20261208T101500Z.zip" }),
];

const mock = (page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Record<string, (...x: unknown[]) => unknown> }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const);

type Look = "classic" | "new";

/** The launcher in `look` on another page, where the mock is set up; then Runtime. */
async function openWith(page: Page, look: Look, query: string, ...setUp: [string, ...unknown[]]) {
  await page.goto(`/?look=${look}${query ? `&${query}` : ""}#/about`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (look === "new") await expect(page.locator("html")).toHaveAttribute("data-look", "new");
  else await expect(page.locator("html")).not.toHaveAttribute("data-look", /./);
  await mock(page, ...setUp);
  await page.evaluate(() => { location.hash = "#/runtime"; });
  await expect(page.getByRole("heading", { name: "Bundles in the launcher" })).toBeVisible();
}

const open = (page: Page, look: Look, rows: OldRuntime[], query = "") => openWith(page, look, query, "setOldRuntimes", rows);

/** The language, as Settings sets it (kept in the mock's settings) and at once (as tests/refresh-shots.spec.ts). */
async function language(page: Page, tag: string) {
  await page.evaluate(async (t) => {
    const api = (await import("/src/api/commands.ts")) as unknown as { appSettingsGet: () => Promise<Record<string, unknown>>; appSettingsSet: (s: unknown) => Promise<unknown> };
    await api.appSettingsSet({ ...(await api.appSettingsGet()), language: t });
    const i18n = (await import("/src/i18n/index.ts")) as unknown as { ensureLanguage: (p: string) => Promise<void>; setLanguage: (p: string) => void };
    await i18n.ensureLanguage(t);
    i18n.setLanguage(t);
    localStorage.setItem("kiln.language", t);
  }, tag);
  await expect.poll(() => page.evaluate(() => document.documentElement.lang.toLowerCase())).toBe(tag.toLowerCase());
}
const LANGUAGES = ["en", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"];

const button = (page: Page) => page.getByTestId("old-runtimes");
const dialog = (page: Page) => page.getByRole("dialog", { name: "Remove old runtimes" });
const offered = (page: Page) => dialog(page).getByTestId("old-runtimes-offered").locator("label");
const remove = (page: Page) => dialog(page).getByTestId("old-runtimes-remove");

for (const look of ["classic", "new"] as const) {
  const name = look === "new" ? "Hearth Dusk" : "Classic";

  test(`${name}: the button says how much, the dialog lists each runtime, and the total follows the ticks`, async ({ page }) => {
    await open(page, look, ROWS);
    await expect(button(page)).toHaveText("Remove old runtimes (421 MB)");
    await button(page).click();
    await expect(dialog(page).getByTestId("old-runtimes-about")).toHaveText(
      "Kiln can't tell a runtime an older launcher left from one you added yourself. A removed one can be downloaded or added again.");
    await expect(offered(page)).toHaveText([
      "0.2.0-dev.33.21+20261219.abcdef1One of the newest two, handy for a roll backDec 19, 2026142 MB",
      "0.2.0-dev.33.18+20261212.abcdef8Dec 12, 2026141 MB",
      "0.2.0-dev.33.17+20261209.abcdef7Dec 9, 2026140 MB",
      "0.2.0-dev.33.16+20261207.abcdef6An old copy Kiln no longer usesDec 7, 2026140 MB",
    ]);
    const ticks = () => offered(page).locator("input").evaluateAll((x) => x.map((i) => (i as HTMLInputElement).checked));
    expect(await ticks()).toEqual([false, true, true, true]);
    const kept = dialog(page).getByTestId("old-runtimes-kept");
    await expect(kept.locator(".k-list-item")).toHaveText([/33\.22.*Belongs to this launcher/, /33\.20.*Used by Enshrouded, My server/]);
    // room between the heading and the first that stays
    const [head, first] = [await kept.getByTestId("old-runtimes-stay").boundingBox(), await kept.locator(".k-list-item").first().boundingBox()];
    expect(first!.y - (head!.y + head!.height)).toBeGreaterThanOrEqual(8);
    await expect(kept.locator("input")).toHaveCount(0);
    // in line with the rows above, where the tick is. Both in one frame: the dialog scales in as it opens (k-pop)
    const [keptX, offeredX] = await dialog(page).evaluate((d) => ["old-runtimes-kept", "old-runtimes-offered"]
      .map((id) => d.querySelector(`[data-testid="${id}"] .k-list-item .k-mono`)!.getBoundingClientRect().left));
    expect(Math.abs(keptX - offeredX)).toBeLessThan(1);
    await expect(remove(page)).toHaveText("Remove 3 runtimes (421 MB)");
    if (process.env.SHOTS !== "0") {
      mkdirSync(SHOTS, { recursive: true });
      await page.waitForTimeout(400);
      await page.screenshot({ path: join(SHOTS, look === "new" ? "mock-old-runtimes-dusk.png" : "mock-old-runtimes.png") });
    }

    await offered(page).nth(0).click();
    await expect(remove(page)).toHaveText("Remove 4 runtimes (563 MB)");
    for (const i of [0, 1, 2]) await offered(page).nth(i).click();
    await expect(remove(page)).toHaveText("Remove 1 runtime (140 MB)");
    await offered(page).nth(3).click();
    await expect(remove(page)).toHaveText("Remove");
    await expect(remove(page)).toBeDisabled();
    // Close removes nothing, and the next time it opens as it did
    await dialog(page).getByRole("button", { name: "Close" }).click();
    await expect(dialog(page)).toHaveCount(0);
    await button(page).click();
    await expect(remove(page)).toHaveText("Remove 3 runtimes (421 MB)");
    await remove(page).click();
    await expect(page.locator(".k-toast", { hasText: "3 runtimes removed, 421 MB freed" })).toBeVisible();
    await expect(dialog(page)).toHaveCount(0);
    // what is left is the player's to decide on: no number
    await expect(button(page)).toHaveText("Remove old runtimes");
  });

  test(`${name}: a file another program holds is named, the others go, and the size freed is the real one`, async ({ page }) => {
    await open(page, look, ROWS);
    await mock(page, "lockRuntime", ROWS[3].file);
    await button(page).click();
    await remove(page).click();
    const result = dialog(page).getByTestId("old-runtimes-result");
    await expect(result).toHaveText(`${ROWS[3].file} could not be removed. An antivirus or another program may have it open.280 MB freed.`);
    // the pressed button was disabled meanwhile: the focus is back in the dialog, and Tab stays in it
    await expect(dialog(page).getByRole("button", { name: "Close" })).toBeFocused();
    await page.keyboard.press("Shift+Tab");
    expect(await page.evaluate(() => !!document.activeElement?.closest("[role=dialog]"))).toBe(true);
    await expect(offered(page)).toHaveCount(2);
    await expect(remove(page)).toHaveText("Remove 1 runtime (141 MB)");
    // it let go of it
    await mock(page, "lockRuntime", ROWS[3].file, false);
    await remove(page).click();
    await expect(page.locator(".k-toast", { hasText: "1 runtime removed, 141 MB freed" })).toBeVisible();
    await expect(dialog(page)).toHaveCount(0);
  });

  test(`${name}: the bundle list is right after a removal, and the button goes with the last one`, async ({ page }) => {
    const bundles = page.getByRole("table", { name: "Runtime bundles" });
    await openWith(page, look, "", "setRuntimeBundles", ["0.2.0-dev.33.22+20261220.a", "0.2.0-dev.33.21+20261219.b", "0.2.0-dev.33.20+20261217.c"], "0.2.0-dev.33.21+20261219.b");
    await expect(button(page)).toHaveText("Remove old runtimes (136 MB)");
    await expect(bundles).toContainText("33.20");
    await button(page).click();
    await remove(page).click();
    await expect(button(page)).toHaveCount(0);
    await expect(bundles).not.toContainText("33.20");
    await expect(bundles).toContainText("33.21");
  });

  test(`${name}: a server that cannot be read is named, and nothing that could be its is offered`, async ({ page }) => {
    const unknown = { ticked: false, kept: { why: "unknown" as const, by: [SERVER] } };
    await open(page, look, [ROWS[0], { ...ROWS[3], ...unknown }, { ...ROWS[4], ...unknown }]);
    await expect(button(page)).toHaveText("Remove old runtimes");
    await button(page).click();
    await expect(dialog(page).getByTestId("old-runtimes-unread")).toHaveText("Kiln can't read which runtime these use: My server. Nothing that could be theirs is offered.");
    await expect(dialog(page).locator("input")).toHaveCount(0);
    await expect(dialog(page).getByTestId("old-runtimes-kept").locator(".k-list-item")).toHaveText([/Belongs to this launcher/, /Could be used by My server/, /Could be used by My server/]);
    await expect(remove(page)).toBeDisabled();
  });

  test(`${name}: while the files go, the dialog stays, and so does the focus`, async ({ page }) => {
    await open(page, look, ROWS);
    await mock(page, "planCommand", "runtime_remove_old", { gate: "old-runtimes" });
    await button(page).click();
    await remove(page).click();
    await expect(dialog(page).getByRole("button", { name: "Close" })).toBeDisabled();
    await expect(offered(page).locator("input").first()).toBeDisabled();
    // nothing behind the dialog takes the focus, not with Tab either
    const inDialogOrNowhere = () => page.evaluate(() => document.activeElement === document.body || !!document.activeElement?.closest("[role=dialog]"));
    expect(await inDialogOrNowhere()).toBe(true);
    await page.keyboard.press("Tab");
    expect(await inDialogOrNowhere()).toBe(true);
    await page.keyboard.press("Escape");
    await page.mouse.click(4, 4);
    await expect(dialog(page)).toBeVisible();
    await mock(page, "openGate", "old-runtimes");
    await expect(page.locator(".k-toast", { hasText: "3 runtimes removed, 421 MB freed" })).toBeVisible();
    await expect(dialog(page)).toHaveCount(0);
  });

  test(`${name}: every language fits at the Steam Deck's size`, async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width: 1280, height: 800 });
    const far = { ticked: false, kept: { why: "unknown" as const, by: [{ name: "Server of the Northern Shroud", path: "/mnt/games/northern" }] } };
    await open(page, look, [...ROWS.slice(0, 3), { ...row(19, "2026-12-15", 141), ...far }, ...ROWS.slice(3)]);
    for (const lang of LANGUAGES) {
      await language(page, lang);
      expect(await button(page).evaluate((b) => b.scrollWidth <= b.clientWidth + 1), `${lang}: the page's button`).toBe(true);
      await button(page).click();
      const box = page.getByRole("dialog");
      await expect(box.getByTestId("old-runtimes-offered")).toBeVisible();
      const fit = await box.evaluate((d) => {
        const lines = (e: Element) => { const r = document.createRange(); r.selectNodeContents(e); return new Set([...r.getClientRects()].map((x) => Math.round(x.top))).size; };
        return {
          wider: d.scrollWidth > d.clientWidth + 1,
          cut: [...d.querySelectorAll("button, .k-list-item .k-ellipsis")].filter((e) => e.scrollWidth > e.clientWidth + 1).map((e) => e.textContent),
          long: [...d.querySelectorAll(".k-list-item .k-hint")].filter((e) => lines(e) > 2).map((e) => e.textContent),
        };
      });
      expect(fit, lang).toEqual({ wider: false, cut: [], long: [] });
      await page.keyboard.press("Escape");
      await expect(box).toHaveCount(0);
    }
  });

  test(`${name}: Nexus build: the same, and nothing about a download`, async ({ page }) => {
    await open(page, look, ROWS, "dist=nexus");
    await expect(button(page)).toHaveText("Remove old runtimes (421 MB)");
    await button(page).click();
    await expect(dialog(page).getByTestId("old-runtimes-about")).toHaveText(
      "Kiln can't tell a runtime an older launcher left from one you added yourself. A removed one can be added again.");
    await expect(dialog(page)).not.toContainText(/download/i);
    await remove(page).click();
    await expect(page.locator(".k-toast", { hasText: "3 runtimes removed, 421 MB freed" })).toBeVisible();
  });
}

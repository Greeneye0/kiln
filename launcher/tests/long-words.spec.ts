// Languages with longer words than English, in the smallest window (1024 x 640): a page's name stays whole beside its
// buttons, the server list's names are whole and its buttons stay in their own column, a dialog's buttons stay inside the
// dialog, and the editor's level box keeps its label inside and room for a number.
//   KILN_DEV_PORT=1521 bun x playwright test tests/long-words.spec.ts
import { expect, test, type Page } from "@playwright/test";
import { readFileSync } from "node:fs";

const LANGS = ["de", "es", "fr", "pl", "pt-BR", "ru"];
test.use({ viewport: { width: 1024, height: 640 } });

async function open(page: Page, lang: string, url: string) {
  await page.addInitScript((l) => Object.defineProperty(navigator, "languages", { get: () => [l, "en"] }), lang);
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator("html")).toHaveAttribute("lang", lang);
}

/** The page's name is on one line, and its sentence has room for more than a word or two. */
async function wholeName(page: Page) {
  // the page's own head: a server's page has the server's above it. Measured until it holds: the heads fill in as the page loads
  const head = page.locator(".k-page-head").last();
  await expect(async () => {
    const at = await head.evaluate((h) => {
      const lines = (el: Element | null) => {
        if (!el) return 0;
        const r = document.createRange(); r.selectNodeContents(el);
        return new Set([...r.getClientRects()].filter((q) => q.width > 1).map((q) => Math.round(q.top))).size;
      };
      const text = h.firstElementChild!.getBoundingClientRect(), acts = h.querySelector(".k-page-actions")!.getBoundingClientRect(), box = h.getBoundingClientRect();
      return { name: lines(h.querySelector(".k-page-title")), text: text.width, inside: acts.left >= box.left - 1 && acts.right <= box.right + 1 };
    });
    expect(at.name).toBe(1);
    expect(at.text).toBeGreaterThanOrEqual(239);
    expect(at.inside).toBe(true);
  }).toPass({ timeout: 10_000 });
}

for (const look of ["new", "classic"]) for (const lang of LANGS) {
  test(`${look} look, ${lang}: the server list's name and buttons have their room`, async ({ page }) => {
    await open(page, lang, `/?look=${look}&servers=3#/servers`);
    await expect(page.locator(".k-srow-actions .k-btn").first()).toBeVisible();
    await wholeName(page);
    // every cell keeps to its own column: nothing of the quick actions lies over the cell before them
    const over = await page.locator(".k-srow-actions").evaluateAll((all) => all.map((a) => {
      const cell = a.closest("[role=cell]")!, before = cell.previousElementSibling!.getBoundingClientRect();
      return Math.round(before.right - Math.min(...[...a.children].map((b) => b.getBoundingClientRect().left)));
    }));
    expect(over).toHaveLength(3);
    for (const px of over) expect(px).toBeLessThanOrEqual(0);
    const names = await page.locator(".k-srow-actions").evaluateAll((all) => all.map((a) => {
      const name = a.closest("[role=row]")!.querySelector(".k-name-id > :first-child")!;
      return [name.textContent, name.scrollWidth - name.clientWidth];
    }));
    expect(names).toEqual([["Ember Isles", 0], ["Hollow Lab", 0], ["Frostwood", 0]]);
  });

  test(`${look} look, ${lang}: the editor's level box holds its label and a number`, async ({ page }) => {
    await open(page, lang, `/?look=${look}#/editor`);
    await page.getByRole("tab").nth(3).click();
    const box = page.locator(".ke-know-level");
    await expect(box).toBeVisible({ timeout: 15_000 });
    const room = await box.evaluate((b) => {
      const label = b.querySelector(".k-label")!, input = b.querySelector("input")!.getBoundingClientRect(), all = b.getBoundingClientRect();
      return { over: label.scrollWidth - label.clientWidth, gap: input.left - label.getBoundingClientRect().right, input: input.width, inside: input.right <= all.right };
    });
    expect(room.over).toBeLessThanOrEqual(0);
    expect(room.gap).toBeGreaterThanOrEqual(0);
    expect(room.input).toBeGreaterThanOrEqual(95);
    expect(room.inside).toBe(true);
  });

  test(`${look} look, ${lang}: a server's Mods page keeps its name whole`, async ({ page }) => {
    await open(page, lang, `/?look=${look}#/servers/lab/mods`);
    await expect(page.locator(".k-page-head .k-page-actions .k-btn").nth(3)).toBeVisible({ timeout: 15_000 });
    await wholeName(page);
  });

  test(`${look} look, ${lang}: the buttons of "Leave without saving?" are inside it`, async ({ page }) => {
    const words = JSON.parse(readFileSync(`src/i18n/${lang}.json`, "utf8"));
    await open(page, lang, `/?look=${look}#/servers/lab/settings`);
    const name = page.locator(".k-field", { hasText: words.servers.settings.serverName ?? "" }).locator("input").first();
    await expect(name).toBeVisible({ timeout: 15_000 });
    await name.fill("Renamed lab");
    await page.locator("header nav a").first().click();
    const dialog = page.getByRole("dialog");
    await expect(dialog).toBeVisible();
    await expect(dialog.locator(".k-modal-foot .k-btn")).toHaveCount(3);
    const out = await dialog.evaluate((d) => {
      const box = (d.querySelector(".k-modal") ?? d).getBoundingClientRect();
      return [...d.querySelectorAll(".k-modal-foot .k-btn")].map((b) => b.getBoundingClientRect()).filter((b) => b.left < box.left || b.right > box.right).length;
    });
    expect(out).toBe(0);
  });
}

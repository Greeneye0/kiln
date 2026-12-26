// Pre-Play memory notice and profile memory breakdown in mock mode (Kiln 1.0).
// Covers:
// - Profiles page (/profiles): always shows Kiln + mods memory, expands "What uses it", handles no-record state.
// - Play page (Hearth Dusk & Classic): passive inline note for RAM and graphics shortages (never blocks Play),
//   dismiss ("Got it") and "Don't show again" switch (also toggleable in Settings > Game & Kiln).
// - Windows commit limit shortage: warns inline and asks to confirm before Play; Cancel stops start, Start anyway launches.
// - Steam Deck Home: shows unified shared-memory note.
// - Optional visual review captures when KILN_MEMORY_SHOTS_DIR is set (dark, light color-scheme, and longest languages).
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

test.beforeEach(async ({ context }) => {
  await context.route(/^https?:\/\//, (route) =>
    ["localhost", "127.0.0.1"].includes(new URL(route.request().url()).hostname) ? route.continue() : route.abort(),
  );
});

async function open(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

type Mock = Record<string, (...x: unknown[]) => unknown>;
const mock = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const) as Promise<T>;
const running = (page: Page) => mock<boolean>(page, "gameRunning");

async function setLang(page: Page, tag: string) {
  await page.evaluate(async (t) => {
    const api = (await import("/src/api/commands.ts")) as unknown as {
      appSettingsGet: () => Promise<Record<string, unknown>>;
      appSettingsSet: (s: unknown) => Promise<unknown>;
    };
    await api.appSettingsSet({ ...(await api.appSettingsGet()), language: t });
    const i18n = (await import("/src/i18n/index.ts")) as unknown as {
      ensureLanguage: (p: string) => Promise<void>;
      setLanguage: (p: string) => void;
    };
    await i18n.ensureLanguage(t);
    i18n.setLanguage(t);
    localStorage.setItem("kiln.language", t);
  }, tag);
  await expect.poll(() => page.evaluate(() => document.documentElement.lang.toLowerCase())).toBe(tag.toLowerCase());
}

test("Profiles page always shows Kiln + mod memory and expands What uses it", async ({ page }) => {
  await open(page, "/?look=new&memoryNotice=norecord#/profiles");
  const card = page.getByTestId("profile-memory-card");
  await expect(card).toBeVisible();
  await expect(card.getByTestId("profile-memory-headline")).toContainText("Kiln and your mods use about");
  await expect(card.getByTestId("profile-memory-no-record")).toContainText("recorded after your first session");

  await expect(card.getByTestId("memory-breakdown-list")).toHaveCount(0);
  await card.getByTestId("profile-memory-toggle").click();
  const list = card.getByTestId("memory-breakdown-list");
  await expect(list).toBeVisible();
  await expect(list.getByTestId("memory-row-kiln")).toContainText("Kiln");
  await expect(list.getByTestId("memory-row-mod").first()).toContainText("Highland Mounts");
  await expect(list).toContainText("before first use");

  await card.getByTestId("profile-memory-toggle").click();
  await expect(card.getByTestId("memory-breakdown-list")).toHaveCount(0);
});

test("Play page shows passive RAM note without blocking Play, expands details, and supports Got it", async ({ page }) => {
  await open(page, "/?look=new&memoryNotice=ram#/");
  const note = page.getByTestId("play-memory-note");
  await expect(note).toBeVisible();
  await expect(note).toHaveAttribute("data-tone", "info");
  await expect(note.getByTestId("memory-note-ram")).toContainText("9.1 GB of memory free");
  await expect(note.getByTestId("memory-note-ram")).toContainText("Closing other programs helps");

  // Expand "What uses it" inside the inline note
  await note.getByTestId("memory-note-details").click();
  await expect(note.getByTestId("memory-breakdown-list")).toBeVisible();
  await expect(note.getByTestId("memory-row-mod").first()).toContainText("Highland Mounts");

  // Clicking Play starts the game directly without a commit confirm modal
  await page.locator(".k-d6-play").click();
  await expect(page.getByTestId("memory-commit-dialog")).toHaveCount(0);
  await expect.poll(() => running(page)).toBe(true);
  await mock(page, "stopGame");
});

test("Play page passive note can be dismissed with Got it or muted via Don't show again", async ({ page }) => {
  await open(page, "/?look=new&memoryNotice=video#/");
  const note = page.getByTestId("play-memory-note");
  await expect(note).toBeVisible();
  await expect(note.getByTestId("memory-note-video")).toContainText("5.2 GB of graphics memory");

  // Dismiss with "Got it" hides the note for this mod set and gap
  await note.getByTestId("memory-note-dismiss").click();
  await expect(note).toHaveCount(0);

  // Reset acks -> note returns -> mute via "Don't show again"
  await page.evaluate(() => (window as unknown as { __kilnMemoryMock: { resetAcks: () => void } }).__kilnMemoryMock.resetAcks());
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(note).toBeVisible();
  await note.getByTestId("memory-note-dont-show").click();
  await expect(note).toHaveCount(0);

  // Settings > Game & Kiln reflects the switch and can re-enable it
  await page.goto("/?look=new&memoryNotice=video#/settings/game");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const toggle = page.getByRole("switch", { name: "Warn before Play when memory is short" });
  await expect(toggle).toBeVisible();
  await expect(toggle).not.toBeChecked();
});

test("Windows commit limit shortage warns inline and asks to confirm before Play (never refuses start)", async ({ page }) => {
  await open(page, "/?look=new&memoryNotice=commit#/");
  const note = page.getByTestId("play-memory-note");
  await expect(note).toBeVisible();
  await expect(note).toHaveAttribute("data-tone", "warn");
  await expect(note.getByTestId("memory-note-commit")).toContainText("page file");

  // Clicking Play opens the commit confirm dialog; Cancel keeps the game stopped
  await page.locator(".k-d6-play").click();
  const dlg = page.getByTestId("memory-commit-dialog");
  await expect(dlg).toBeVisible();
  await expect(dlg.getByTestId("memory-commit-text")).toContainText("9.1 GB");
  await dlg.getByTestId("memory-commit-details").click();
  await expect(dlg.getByTestId("memory-breakdown-list")).toBeVisible();
  await page.getByTestId("memory-commit-cancel").click();
  await expect(dlg).toHaveCount(0);
  expect(await running(page)).toBe(false);

  // Clicking Play again and choosing Start anyway starts the game cleanly
  await page.locator(".k-d6-play").click();
  await expect(dlg).toBeVisible();
  await page.getByTestId("memory-commit-continue").click();
  await expect(dlg).toHaveCount(0);
  await expect.poll(() => running(page)).toBe(true);
  await mock(page, "stopGame");
});

test("Classic Play look and Steam Deck Home show their memory notice cleanly", async ({ page }) => {
  await open(page, "/?look=classic&memoryNotice=ram#/");
  await expect(page.getByTestId("play-memory-note")).toBeVisible();
  await expect(page.getByTestId("play-memory-stat")).toBeVisible();

  await page.goto("/?deck=steamdeck&look=new&memoryNotice=deck#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible({ timeout: 15_000 });
  const deckNote = page.getByTestId("deck-memory-note");
  await expect(deckNote).toBeVisible();
  await expect(deckNote).toContainText("shared memory");
});

test("page file help keeps the note and confirmation in place on Escape", async ({ page }) => {
  const help = page.getByTestId("memory-page-help");
  for (const look of ["classic", "new"]) {
    await open(page, "/?look=" + look + "&memoryNotice=commit#/");
    const note = page.getByTestId("play-memory-note");
    await note.getByTestId("memory-note-details").click();
    const link = note.getByRole("button", { name: "page file", exact: true });
    await link.focus();
    await page.keyboard.press("Enter");
    await expect(help).toContainText("Automatically manage paging file size for all drives");
    await expect(help).toContainText("Windows 10");
    await expect(help).toContainText("11");
    await page.keyboard.press("Escape");
    await expect(help).toHaveCount(0);
    await expect(link).toBeFocused();
    await expect(note.getByTestId("memory-breakdown-list")).toBeVisible();
  }
  await page.locator(".k-d6-play").click();
  const dlg = page.getByTestId("memory-commit-dialog");
  await dlg.getByTestId("memory-commit-details").click();
  const link = dlg.getByRole("button", { name: "page file", exact: true });
  await link.click();
  await expect(help).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(help).toHaveCount(0);
  await expect(link).toBeFocused();
  await expect(dlg.getByTestId("memory-breakdown-list")).toBeVisible();
  expect(await running(page)).toBe(false);
  await page.keyboard.press("Escape");
  await expect(dlg).toHaveCount(0);
});

test("page file help on a Windows handheld uses the gamepad's own dialog layer", async ({ page }) => {
  await open(page, "/?deck=steamdeck&look=new&memoryNotice=commit#/");
  const link = page.getByTestId("deck-memory-note").getByRole("button", { name: "page file", exact: true });
  const pad = async (button: string) => {
    for (const pressed of [true, false]) {
      await mock(page, "emit", "kiln://gamepad", { kind: "button", button, pressed, repeat: false, device: "event9" });
    }
  };
  await expect(link).toBeVisible();
  for (let i = 0; i < 12 && !await link.evaluate(el => el === document.activeElement); i++) await pad("down");
  await expect(link).toBeFocused();
  await pad("a");
  await expect(page.getByTestId("memory-page-help")).toBeVisible();
  await pad("b");
  await expect(link).toBeFocused();
});

test("Expand stays under the open list until the last row is in view, and opens the whole list", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await open(page, "/?look=new&memoryNotice=ram#/");
  const note = page.getByTestId("play-memory-note");
  await note.getByTestId("memory-note-details").click();
  const expand = note.getByTestId("memory-expand");
  await expect(expand).toHaveText("Expand");
  await expect(note.getByTestId("memory-page-link")).toHaveCount(0);
  // The command card can fit fewer rows while the other Play controls are visible.
  const body = note.locator(".k-mem-note-body");
  await body.evaluate(el => el.scrollTo(0, el.scrollHeight));
  await expect(expand).toBeHidden();
  await expect(note.getByTestId("memory-row-mod").last()).toBeInViewport({ ratio: 0.95 });
  await body.evaluate(el => el.scrollTo(0, 0));

  await expand.focus();
  await page.keyboard.press("Enter");
  const all = page.getByTestId("memory-dialog");
  await expect(all.getByTestId("memory-row-mod")).toHaveCount(await note.getByTestId("memory-row-mod").count());
  await expect(all.getByTestId("memory-row-mod").last()).toBeInViewport({ ratio: 0.95 });
  await page.keyboard.press("Escape");
  await expect(all).toHaveCount(0);
  await expect(expand).toBeFocused();
  await expect(note.getByTestId("memory-breakdown-list")).toBeVisible();
});

// ---------------------------------------------------------------- visual review captures

const SHOTS_DIR = process.env.KILN_MEMORY_SHOTS_DIR;

test.describe("visual review screenshots", () => {
  test.skip(!SHOTS_DIR, "set KILN_MEMORY_SHOTS_DIR to capture visual review screenshots");

  async function snap(page: Page, file: string, target: Page | Locator = page) {
    mkdirSync(SHOTS_DIR!, { recursive: true });
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(350);
    await target.screenshot({ path: join(SHOTS_DIR!, file), animations: "disabled", caret: "hide" });
  }

  async function openFresh(page: Page, url: string) {
    await page.goto("about:blank");
    await open(page, url);
  }

  for (const scheme of ["dark", "light"] as const) {
    for (const lang of ["en", "de"] as const) {
      test(`page file panel and scroll cue · ${scheme} · ${lang}`, async ({ page }) => {
        await page.setViewportSize({ width: 1280, height: 800 });
        // Both Hearth layouts normally use dark colors. Exercise the system's light
        // contrast palette too, so the second capture really has a light background.
        await page.emulateMedia({ colorScheme: scheme, forcedColors: scheme === "light" ? "active" : "none" });
        await openFresh(page, "/?look=new&memoryNotice=commit#/settings/game");
        await setLang(page, lang);
        await page.evaluate(() => {
          // The review pictures travel outside the launcher. Use numbered samples only.
          const memory = (window as unknown as { __kilnMemoryMock: { set: (next: unknown) => void } }).__kilnMemoryMock;
          memory.set({ mode: "commit", mods: [1180, 340, 86, 42, 18].map((mb, i) => ({
            id: String(i), name: "Mod " + (i + 1), kind: "kiln", ramBytes: mb * 1024 ** 2, videoBytes: 0,
          })) });
          location.hash = "/";
        });
        const note = page.getByTestId("play-memory-note");
        await note.getByTestId("memory-note-details").click();
        await expect(note.getByTestId("memory-expand")).toBeVisible();
        await expect(note.getByTestId("memory-row-mod").first()).toContainText("Mod 1");
        await snap(page, `list-${scheme}-${lang}.png`, note);
        await note.getByTestId("memory-expand").click();
        await expect(page.getByTestId("memory-dialog").getByTestId("memory-row-mod").last()).toBeInViewport({ ratio: 0.95 });
        await snap(page, `expanded-${scheme}-${lang}.png`, page.getByRole("dialog").filter({ has: page.getByTestId("memory-dialog") }));
        await page.keyboard.press("Escape");
        await note.getByTestId("memory-page-link").click();
        await expect(page.getByTestId("memory-page-help")).toBeVisible();
        const panel = page.getByRole("dialog").filter({ has: page.getByTestId("memory-page-help") });
        if (scheme === "light") await expect(panel).toHaveCSS("background-color", "rgb(255, 255, 255)");
        await snap(page, `page-file-${scheme}-${lang}.png`, panel);
      });
    }
  }

  test("capture profile page, before-Play note, and commit dialog in dark, light, and longest languages", async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width: 1280, height: 800 });

    // 1. Profiles page (expanded breakdown): dark en, light en, dark de, dark ru
    for (const [label, scheme, lang] of [
      ["profile-dark-en.png", "dark", "en"],
      ["profile-light-en.png", "light", "en"],
      ["profile-dark-de.png", "dark", "de"],
      ["profile-dark-ru.png", "dark", "ru"],
    ] as const) {
      await page.emulateMedia({ colorScheme: scheme });
      await openFresh(page, "/?look=new&memoryNotice=ram#/profiles");
      await setLang(page, lang);
      await expect(page.getByTestId("profile-memory-card")).toBeVisible();
      await page.getByTestId("profile-memory-toggle").click();
      await expect(page.getByTestId("memory-breakdown-list")).toBeVisible();
      await snap(page, label);
    }

    // 2. Play page (Hearth Dusk) memory note:
    //    - Typical RAM shortage with breakdown expanded (dark en), light en, dark de, dark ru
    //    - Multi-pool stress view (?memoryNotice=all, dark en) verifying header + actions stay pinned
    for (const [label, scheme, lang, mode, expand] of [
      ["play-note-dark-en.png", "dark", "en", "ram", true],
      ["play-note-light-en.png", "light", "en", "ram", false],
      ["play-note-dark-de.png", "dark", "de", "ram", false],
      ["play-note-dark-ru.png", "dark", "ru", "ram", false],
      ["play-note-all-dark-en.png", "dark", "en", "all", false],
    ] as const) {
      await page.emulateMedia({ colorScheme: scheme });
      await openFresh(page, `/?look=new&memoryNotice=${mode}#/`);
      await setLang(page, lang);
      await expect(page.getByTestId("play-memory-note")).toBeVisible();
      if (expand) {
        await page.getByTestId("memory-note-details").click();
        await expect(page.getByTestId("memory-breakdown-list")).toBeVisible();
      }
      await snap(page, label);
    }

    // 3. Windows commit confirm dialog: dark en (with breakdown), light en, dark de
    for (const [label, scheme, lang, expand] of [
      ["commit-dialog-dark-en.png", "dark", "en", true],
      ["commit-dialog-light-en.png", "light", "en", false],
      ["commit-dialog-dark-de.png", "dark", "de", false],
    ] as const) {
      await page.emulateMedia({ colorScheme: scheme });
      await openFresh(page, "/?look=new&memoryNotice=commit#/");
      await setLang(page, lang);
      await expect(page.getByTestId("play-memory-note")).toBeVisible();
      await page.locator(".k-d6-play").click();
      await expect(page.getByTestId("memory-commit-dialog")).toBeVisible();
      if (expand) {
        await page.getByTestId("memory-commit-details").click();
        await expect(page.getByTestId("memory-breakdown-list")).toBeVisible();
      }
      await snap(page, label);
    }

    // 4. Classic Play look and Steam Deck Home
    await page.emulateMedia({ colorScheme: "dark" });
    await openFresh(page, "/?look=classic&memoryNotice=ram#/");
    await setLang(page, "en");
    await expect(page.getByTestId("play-memory-note")).toBeVisible();
    await snap(page, "play-note-classic-dark-en.png");

    await page.goto("about:blank");
    await page.goto("/?deck=steamdeck&look=new&memoryNotice=deck#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible({ timeout: 15_000 });
    await expect(page.getByTestId("deck-memory-note")).toBeVisible();
    await snap(page, "deck-note-dark-en.png");
  });
});

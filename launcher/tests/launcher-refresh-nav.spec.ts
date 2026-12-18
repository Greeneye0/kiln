// 0.2.0-dev.33.12 Launcher Refresh, Round 2 Lane B, in Hearth Dusk (?look=new), browser mock: the Mods bar keeps
// "Check for updates" while the inspector is open (R4), the inspector's Open folder (R7), a long list's keyboard reach
// and density (R16), a profile switch that moves saves asks once and backs up (R12/O4), the Command Palette's localized
// badges, marked hits and Recent (O4), shortcut hygiene (O5), the grouped Tools menu, and Deck Help (§2.8).
// The seeded launcher (src/api/mock.ts) has "Ember run" active in the Steam game, with Better Chests (ShroudForge,
// installed in the game's mods folder).
import { expect, test, type Page } from "@playwright/test";

type Mock = {
  openedPaths: () => string[];
  calls: () => string[];
  addLibraryMod: (kind: string, m: Record<string, unknown>) => unknown;
  profileMod: (profile: string, ref: unknown, enabled?: boolean) => void;
  emit: (n: string, v: unknown) => void;
  externalStart: (id: string) => void;
};
const GAME = "/home/player/.local/share/Steam/steamapps/common/Enshrouded";

async function hd(page: Page, route = "/") {
  await page.goto(`/?look=new#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: Mock }).__kilnMock);
}
const mock = <T,>(page: Page, f: (m: Mock) => T) => page.evaluate((src) =>
  (new Function("m", `return (${src})(m)`))((window as unknown as { __kilnMock: Mock }).__kilnMock), f.toString()) as Promise<T>;
const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
const calls = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: Mock }).__kilnMock.calls());
const list = (page: Page) => page.locator(".k-d6-load").getByRole("list", { name: "Mods" });
const row = (page: Page, name: string) => list(page).getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });
const bar = (page: Page) => page.locator(".k-d6-subbar");
const palette = (page: Page) => page.getByTestId("command-palette");
const focusedRow = (page: Page) => page.evaluate(() => {
  const li = document.activeElement?.closest("li.k-mod");
  return li ? { pos: Number(li.getAttribute("aria-posinset")), size: Number(li.getAttribute("aria-setsize")) } : null;
});

test.describe("Hearth Dusk Mods list (R4, R7, R16)", () => {
  test("with the inspector open, Check for updates stays on the bar; the inspector has Open folder", async ({ page }) => {
    await hd(page);
    await expect(row(page, "Better Chests")).toBeVisible({ timeout: 10_000 });
    await row(page, "Better Chests").locator("button.k-mod-name").click();
    const details = page.getByTestId("mod-details");
    await expect(details).toBeVisible();

    // R4: an icon button with its full name, never folded into More
    const check = bar(page).getByRole("button", { name: "Check for updates", exact: true });
    await expect(check).toBeVisible();
    await expect(check).toBeInViewport();
    await expect(check).toHaveAttribute("title", /.+/);
    const more = bar(page).getByRole("button", { name: /^More/ });
    if (await more.count()) expect(await more.first().getAttribute("aria-label") ?? "").not.toContain("Check for updates");

    // R7: Open folder in the action row opens the installed copy; the Library copy stays in ⋯
    const open = page.getByTestId("mod-details-open-folder");
    await expect(open).toBeVisible();
    await expect(open).toHaveText("Open folder");
    await open.click();
    await expect.poll(() => mock(page, (m) => m.openedPaths())).toEqual([`${GAME}/mods/better-chests`]);
    await details.getByRole("button", { name: "More for Better Chests" }).click();
    const menu = page.getByRole("menu");
    await expect(menu.getByRole("menuitem", { name: "Open library copy", exact: true })).toBeVisible();
    await expect(menu.getByRole("menuitem", { name: "Open folder", exact: true })).toHaveCount(0);
    await page.keyboard.press("Escape");

    // the header medallion is decoration: the row and the action row hold the switch
    const medal = page.getByTestId("mod-details-medallion");
    await expect(medal).toHaveAttribute("aria-hidden", "true");
    await expect(medal).toHaveAttribute("tabindex", "-1");
  });

  test("60 more mods: a virtual list whose every row the keyboard reaches; compact rows are kept", async ({ page }) => {
    await hd(page, "/about");
    await page.evaluate(() => {
      const m = (window as unknown as { __kilnMock: Mock }).__kilnMock;
      for (let i = 0; i < 60; i++) {
        const n = String(i).padStart(2, "0");
        m.profileMod("ember-run", m.addLibraryMod("kiln", { id: `bulk-${n}`, name: `Bulk Mod ${n}`, version: "1.0.0", side: "both" }));
      }
      location.hash = "#/";
    });
    const first = list(page).locator('li.k-mod[aria-posinset="1"]');
    await expect(first).toBeVisible({ timeout: 10_000 });
    const size = Number(await first.getAttribute("aria-setsize"));
    expect(size).toBeGreaterThanOrEqual(60);
    await expect(list(page).locator(".k-mods-virtual")).toHaveAttribute("role", "presentation");
    // fewer rows drawn than there are: the rest come as the list scrolls
    expect(await list(page).locator("li.k-mod").count()).toBeLessThan(size);

    await first.locator("button.k-mod-switch").focus();
    await page.keyboard.press("End");
    await expect.poll(() => focusedRow(page)).toEqual({ pos: size, size });
    await page.keyboard.press("Home");
    await expect.poll(() => focusedRow(page)).toEqual({ pos: 1, size });
    for (let i = 0; i < 30; i++) await page.keyboard.press("ArrowDown");
    await expect.poll(() => focusedRow(page)).toEqual({ pos: 31, size });
    expect(await page.evaluate(() => (document.activeElement as HTMLElement).matches("button.k-mod-switch"))).toBe(true);
    for (let i = 0; i < 3; i++) await page.keyboard.press("ArrowUp");
    await expect.poll(() => focusedRow(page)).toEqual({ pos: 28, size });

    // density: Compact rows from the bar's ⋯ menu, one 48 px line, kept across a reload
    await page.keyboard.press("Escape");
    await bar(page).getByRole("button", { name: /^More/ }).first().click();
    await page.getByRole("menu").getByRole("menuitem", { name: "Compact rows" }).click();
    await expect(page.locator('.k-mods[data-density="compact"]')).toBeVisible();
    await expect.poll(() => list(page).locator("li.k-mod").first().evaluate((el) => Math.round(el.getBoundingClientRect().height))).toBe(48);
    expect(await page.evaluate(() => localStorage.getItem("kiln.modDensity"))).toBe("compact");
  });
});

test.describe("profile switch on Play (R12/O4)", () => {
  test("loading a profile with its own saves asks once, backs up, then says what swapped", async ({ page }) => {
    await hd(page);
    await page.evaluate(() => sessionStorage.setItem("kiln.mock.persist", "1"));
    await page.reload();
    await page.locator(".k-splash").waitFor({ state: "detached" });
    await api(page, "savesProfileSetIsolation", "vanilla-plus", "client-steam", true, "empty");
    await page.reload();
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const before = (await api<unknown[]>(page, "savesBackups", "client-steam")).length;

    const group = page.getByRole("radiogroup", { name: "Profiles" });
    const ember = group.getByRole("radio", { name: "Ember run" });
    const vanilla = group.getByRole("radio", { name: "Vanilla plus" });
    await expect(ember).toHaveAttribute("aria-checked", "true", { timeout: 10_000 });
    await expect(vanilla).toHaveAttribute("title", /Own saves/);

    // arrow keys move between the segments; nothing loads until asked
    await ember.focus();
    await page.keyboard.press("ArrowRight");
    await expect(ember).not.toBeFocused();
    await expect(group.getByRole("radio").nth(1)).toBeFocused();
    await page.keyboard.press("End");
    await expect(vanilla).toBeFocused();
    await page.keyboard.press("Enter");
    const ask = page.getByTestId("profile-swap-ask");
    await expect(ask).toContainText("Load Vanilla plus?");
    await expect(ask).toContainText("This profile has its own worlds. Kiln backs them up first. Load?");
    await expect(ask.getByRole("button", { name: "Load" })).toBeFocused();
    // Escape: no load, focus back on the segment
    await page.keyboard.press("Escape");
    await expect(ask).toHaveCount(0);
    await expect(vanilla).toBeFocused();
    expect((await calls(page)).filter((c) => c === "profile_activate")).toHaveLength(0);

    await vanilla.click();
    await expect(ask).toHaveCount(1);
    await ask.getByRole("button", { name: "Load" }).click();
    await expect(ask).toHaveCount(0);
    await expect(vanilla).toHaveAttribute("aria-checked", "true", { timeout: 10_000 });
    await expect(page.locator(".k-toasts")).toContainText("Vanilla plus is loaded");
    await expect(page.locator(".k-toasts")).toContainText("backed up first");
    expect((await calls(page)).filter((c) => c === "profile_activate")).toHaveLength(1);
    await expect.poll(async () => (await api<unknown[]>(page, "savesBackups", "client-steam")).length).toBe(before + 1);
    await expect(ask).toHaveCount(0);
  });

  test("Manage profiles goes to the Profiles page; Launch options has no Classic look", async ({ page }) => {
    await hd(page);
    await page.getByRole("button", { name: "Launch options" }).click();
    const menu = page.getByRole("menu");
    await expect(menu.getByRole("menuitem", { name: /Classic look/ })).toHaveCount(0);
    await menu.getByRole("menuitem", { name: "Manage profiles" }).click();
    await expect(page).toHaveURL(/#\/profiles$/);
  });
});

test.describe("Command Palette (O4, O5)", () => {
  test("localized badges, marked hits, a live count, Recent by id and Clear recent", async ({ page }) => {
    await hd(page);
    await page.evaluate(() => localStorage.removeItem("kiln.palette.recent"));
    // a translator's file for a language Kiln does not ship: the palette's words come from it
    await page.evaluate(async () => {
      const i18n = (await import("/src/i18n/index.ts")) as unknown as {
        setUserLocales: (f: { tag: string; file: unknown }[]) => void; setLanguage: (p: string) => void };
      i18n.setUserLocales([{ tag: "eo", file: { newLook: { palette: {
        esc: "Eskapi", active: "aktiva", groupRecent: "Lastaj", clearRecent: "Forviŝi lastajn",
        results: { one: "{count} trafo", other: "{count} trafoj" },
        badges: { page: "paĝo", action: "ago", folder: "dosierujo", theme: "etoso", profile: "profilo", server: "servilo", setting: "agordo", play: "ludi", mod: "modo" },
      } } } }]);
      i18n.setLanguage("eo");
    });
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    await page.keyboard.press("Control+k");
    const pal = palette(page);
    await expect(pal).toBeVisible();
    await expect(pal.locator(".k-cmd-esc")).toHaveText("Eskapi");
    await expect(pal.getByTestId("command-palette-count")).toHaveText(/^\d+ trafoj?$/);

    // the badge word is the translated one, and search finds by it
    await pal.locator(".k-cmd-input").fill("paĝo logs");
    await expect(pal.locator('[data-command-id="page:logs"]')).toBeVisible();
    await expect(pal.locator('[data-command-id="act:open-logs"]')).toHaveCount(0);
    await pal.locator(".k-cmd-input").fill("ember");
    await expect(pal.locator('[data-command-id="profile:ember-run"] .k-cmd-badge.on')).toHaveText("aktiva");

    // accents fold and the hit is marked
    await pal.locator(".k-cmd-input").fill("dôctor");
    await expect(pal.locator('[data-command-id="page:doctor"] mark.k-cmd-hit')).toHaveText("Doctor");
    await pal.locator(".k-cmd-input").fill("logs");
    await expect(pal.locator('[data-command-id="page:logs"] mark.k-cmd-hit')).toHaveText("Logs");
    await expect(pal.getByTestId("command-palette-count")).toHaveAttribute("aria-live", "polite");
    await pal.locator('[data-command-id="page:logs"]').click();
    await expect(pal).toHaveCount(0);
    await expect(page).toHaveURL(/#\/logs$/);
    expect(await page.evaluate(() => localStorage.getItem("kiln.palette.recent"))).toBe('["page:logs"]');

    // Recent with an empty query, then Clear recent
    await page.keyboard.press("Control+k");
    const recent = pal.getByRole("group", { name: "Lastaj" });
    await expect(recent.locator('[data-command-id="page:logs"]')).toBeVisible();
    await recent.locator('[data-command-id="act:clear-recent"]').click();
    await expect(pal.getByRole("group", { name: "Lastaj" })).toHaveCount(0);
    expect(await page.evaluate(() => localStorage.getItem("kiln.palette.recent"))).toBeNull();
  });

  test("everyday actions are there; a mod opens on Play with its inspector", async ({ page }) => {
    await hd(page, "/about");
    await page.keyboard.press("Control+k");
    const pal = palette(page);
    for (const id of ["act:check-updates", "act:backup-saves", "act:open-logs", "act:doctor-scan"]) {
      await expect(pal.locator(`[data-command-id="${id}"]`)).toHaveCount(1);
    }
    await pal.locator(".k-cmd-input").fill("profiles");
    await expect(pal.locator('[data-command-id="page:profiles"]')).toBeVisible();
    await pal.locator(".k-cmd-input").fill("copy this profile");
    await expect(pal.locator('[data-command-id="act:copy-profile"]')).toBeVisible();
    await pal.locator(".k-cmd-input").fill("turn off better chests");
    await expect(pal.locator('[data-command-id^="toggle:"]').first()).toBeVisible();

    await pal.locator(".k-cmd-input").fill("better chests");
    await pal.locator('[data-command-id^="mod:"]').first().click();
    await expect(page).toHaveURL(/#\/(\?filter=[^&]*)?$/);
    await expect(page.getByTestId("mod-details")).toBeVisible({ timeout: 10_000 });
    await expect(page.getByTestId("mod-details")).toContainText("Better Chests");
  });

  test("O5: typing in the mod filter never opens the palette; outside it / does, with one key-free trace line", async ({ page }) => {
    const lines: string[] = [];
    page.on("console", (m) => { if (m.text().includes("[kiln] shortcut")) lines.push(m.text()); });
    await hd(page);
    const filter = page.getByPlaceholder("Search mods");
    await filter.click();
    await page.keyboard.type("a/b");
    await page.keyboard.press("Control+k");
    await expect(palette(page)).toHaveCount(0);
    await expect(filter).toHaveValue("a/b");
    expect(lines).toEqual([]);

    await filter.fill("");
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    await page.keyboard.press("/");
    await expect(palette(page)).toBeVisible();
    // the palette's own field: "/" is just a character, Ctrl+K closes
    await page.keyboard.type("x/y");
    await expect(palette(page).locator(".k-cmd-input")).toHaveValue("x/y");
    await page.keyboard.press("Control+k");
    await expect(palette(page)).toHaveCount(0);
    expect(lines).toHaveLength(2);
    for (const l of lines) expect(l).not.toMatch(/x\/y|a\/b/);
  });

  test("while the game runs, profiles stay listed but switched off", async ({ page }) => {
    await hd(page);
    await mock(page, (m) => m.externalStart("client-steam"));
    await expect(page.locator("[data-game-active]")).toHaveCount(1, { timeout: 15_000 });
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    await page.keyboard.press("Control+k");
    await palette(page).locator(".k-cmd-input").fill("vanilla");
    const item = palette(page).locator('[data-command-id="profile:vanilla-plus"]');
    await expect(item).toHaveAttribute("aria-disabled", "true");
    await expect(item).toContainText("Close the game first");
    await item.click({ force: true });
    await expect(palette(page)).toBeVisible();
    expect((await calls(page)).filter((c) => c === "profile_activate")).toHaveLength(0);
  });
});

test.describe("Tools menu", () => {
  test("grouped two-line items, Profiles always there, keyboard and focus return; Deck mode moves into it", async ({ page }) => {
    await hd(page);
    // no gamepad, not a Deck: the header has no Deck button, Tools has it
    await expect(page.getByTestId("newlook-deck-btn")).toHaveCount(0);
    const trigger = page.getByTestId("newlook-tools-btn");
    await trigger.click();
    const menu = page.getByTestId("newlook-tools-menu");
    await expect(menu).toHaveAttribute("role", "menu");
    for (const g of ["Fix & inspect", "Kiln", "Profiles", "More"]) await expect(menu.getByRole("group", { name: g })).toBeVisible();
    const fix = menu.getByRole("group", { name: "Fix & inspect" });
    await expect(fix.getByRole("menuitem")).toHaveCount(5);
    await expect(fix.getByRole("menuitem").first()).toContainText("Check your game and repair issues");
    await expect(menu.getByTestId("newlook-tools-profiles")).toContainText("Switch, copy and share mod profiles");
    await expect(menu.getByTestId("newlook-tools-deck")).toBeVisible();

    await page.keyboard.press("End");
    await expect(menu.getByTestId("newlook-tools-deck")).toBeFocused();
    await page.keyboard.press("Home");
    await expect(fix.getByRole("menuitem").first()).toBeFocused();
    await page.keyboard.press("l");
    await expect(menu.getByRole("menuitem", { name: /^Logs/ })).toBeFocused();
    await page.keyboard.press("Escape");
    await expect(menu).toHaveCount(0);
    await expect(trigger).toBeFocused();

    await trigger.click();
    await menu.getByTestId("newlook-tools-profiles").click();
    await expect(page).toHaveURL(/#\/profiles$/);
    await expect(trigger).toBeFocused();
  });
});

test.describe("Deck Help in Hearth Dusk (§2.8)", () => {
  test.use({ viewport: { width: 1280, height: 800 } });
  const focused = (page: Page) => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null);

  test("Help & support heads the Start menu and the Home hint bar; All mods follows the preview", async ({ page }) => {
    await page.goto("/?deck=steamdeck&look=new#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await expect.poll(() => focused(page)).toBe("mouth");
    await expect(page.getByText("Help & support").first()).toBeVisible();
    // the last of the 12 previewed mods, then Down: All N mods…
    const rows = page.locator('[data-deck-id^="home-mod-"]');
    await expect(rows.first()).toBeVisible({ timeout: 10_000 });
    // the list settles first (a re-sort moves the focused row, and the Deck puts focus back on Play)
    await expect(async () => {
      await rows.last().focus();
      await page.waitForTimeout(300);
      expect(await focused(page)).toBe(await rows.last().getAttribute("data-deck-id"));
    }).toPass({ timeout: 10_000 });
    await page.keyboard.press("ArrowDown");
    await expect.poll(() => focused(page)).toBe("home-all-mods");

    await page.evaluate(() => (window as unknown as { __kilnMock: Mock }).__kilnMock
      .emit("kiln://gamepad", { kind: "button", button: "start", pressed: true, repeat: false, device: "event9" }));
    await page.evaluate(() => (window as unknown as { __kilnMock: Mock }).__kilnMock
      .emit("kiln://gamepad", { kind: "button", button: "start", pressed: false, repeat: false, device: "event9" }));
    const help = page.locator('[data-deck-id="menu-help"]');
    await expect(help).toBeVisible();
    const firstRow = await page.locator('[role="dialog"] .deck-row').first().getAttribute("data-deck-id");
    expect(firstRow).toBe("menu-help");
    await help.click();
    await expect(page).toHaveURL(/#\/deck\/help$/);
  });
});

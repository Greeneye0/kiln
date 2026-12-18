// 0.2.0-dev.33.12 Launcher Refresh, Round 5's visual inspection matrix (the refresh plan §5.1): the launcher's states
// across both looks, the desktop sizes, the Steam Deck, four languages and the accessibility modes, saved as PNGs with a
// contact sheet (index.html: a dark grid, file names and captions) for reviewers who read every picture, not just the
// results. A capture run only: it asserts only what it needs to reach each state, and it is skipped (no browser, no
// page) unless KILN_REFRESH_SHOTS_DIR names the folder to write to.
//   KILN_REFRESH_SHOTS_DIR=$KILN_OUT/shots bun x playwright test tests/refresh-shots.spec.ts
// Names: <look>-<W>x<H>-<lang>-<state>[-<mod>].png (look hd | classic | deck; state as the plan's table: S1 Play idle,
// S3/S4 starting/running, S5-S7 toasts, S9-S10 palette, S11 Tools, S12-S14 profiles and saves, S15-S17 inspector and
// density, S18 update strip, S19 Look picker, S21 Doctor, S22-S24 the eggs, S25 Servers > Mods, D1-D6 the Deck; mod rm
// reduced motion, hc forced colours, light a light colour scheme, live a mid-motion review frame).
// The fixture is HTR-sized: the seeded mock (src/api/mock.ts) with ?companions=1 (Air Time and its Kiln settings found
// in the game folder), the paired Greeneye companions (Radiance, Map, Embervale Teleport) put in Ember run, Kiln mods
// topped up to 52 rows (servers, both sides, clients, unknown), Vanilla plus with its own saves, ?doctorQuick (a Doctor
// finding: Tools' dot), the mock's two mod updates.
// Goldens are captured with animations disabled; the -live shots are review frames of motion (not goldens).
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const DIR = process.env.KILN_REFRESH_SHOTS_DIR;
test.skip(!DIR, "a capture run only: set KILN_REFRESH_SHOTS_DIR to a folder");
test.describe.configure({ mode: "parallel" });

type Look = "hd" | "classic";
type Size = readonly [number, number];
const DESKTOP: readonly Size[] = [[1024, 640], [1280, 800], [1440, 900], [1920, 1080]];
const MODS_TARGET = 52;

interface Mock {
  addLibraryMod: (kind: string, m: Record<string, unknown>) => unknown;
  profileMod: (profile: string, ref: unknown, enabled?: boolean) => void;
  externalStart: (id: string) => void;
  serverMods: { put: (rows: Record<string, unknown>[]) => void };
}
type W = { __kilnMock: Mock; __kilnUpdateMock: { offer: (v: string) => void } };

// ---------------------------------------------------------------- capture

/** One picture: `<name>.png` and its caption (meta/<name>.txt, for the contact sheet). */
async function shot(page: Page, name: string, caption: string, live = false) {
  mkdirSync(join(DIR!, "meta"), { recursive: true });
  await page.evaluate(() => document.fonts.ready);
  // the last transitions settle (a golden waits for them; a live frame is taken where it is)
  if (!live) await page.waitForTimeout(350);
  await page.screenshot({ path: join(DIR!, `${name}.png`), animations: live ? "allow" : "disabled", caret: "hide" });
  writeFileSync(join(DIR!, "meta", `${name}.txt`), caption);
}
const nameOf = (look: Look | "deck", [w, h]: Size, lang: string, state: string, mod?: string) =>
  `${look}-${w}x${h}-${lang}-${state}${mod ? `-${mod}` : ""}`;

// ---------------------------------------------------------------- the launcher, seeded

/** The seeded launcher's address; `doctor` = ?doctorQuick (a Doctor finding: Tools' dot, and an ask before Play). */
const urlFor = (look: Look, extra = "", doctor = true) => `/?look=${look === "hd" ? "new" : "classic"}&companions=1${doctor ? "&doctorQuick=1" : ""}${extra}`;

async function ready(page: Page) {
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as Partial<W>).__kilnMock);
}
async function open(page: Page, look: Look, route = "/", extra = "", doctor = true) {
  await page.goto(`${urlFor(look, extra, doctor)}#${route}`);
  await ready(page);
}
const go = (page: Page, route: string) => page.evaluate((r) => { location.hash = `#${r}`; }, route);
const commands = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
// by its class: the list's accessible name is translated ("Моды", "MOD")
const modList = (page: Page, look: Look) => page.locator(look === "hd" ? ".k-d6-load .k-mods-list" : ".k-hero .k-mods-list");

/** The rows Play's list counts ("All N"). */
async function rowCount(page: Page, look: Look) {
  await expect(modList(page, look).locator("li.k-mod").first()).toBeVisible({ timeout: 15_000 });
  // the side chips' All number (Hearth Dusk draws a long list in part); Classic draws every row
  const all = page.locator(".k-side-chips .k-side-chips-n").first();
  if (await all.count()) {
    const n = Number(((await all.textContent()) ?? "").replace(/\D+/g, ""));
    if (n > 0) return n;
  }
  return modList(page, look).locator("li.k-mod").count();
}

/** The HTR-sized fixture: kept across reloads (the mock's persist switch), so every page after it reads it. */
async function seed(page: Page, look: Look, extra = "", doctor = true) {
  await open(page, look, "/about", extra, doctor);
  await page.evaluate(() => sessionStorage.setItem("kiln.mock.persist", "1"));
  await page.reload();
  await ready(page);
  // ?companions=1 already has Map paired, Worst Map HD, the orphan Deshrouded and Embervale Teleport settings and Legacy
  // Map in Ember run; the Radiance pair joins them from the Library. Then Vanilla plus with its own saves (O4).
  await page.evaluate(async () => {
    const m = (window as unknown as W).__kilnMock;
    const api = (await import("/src/api/commands.ts")) as unknown as { libraryList: () => Promise<{ kind: string; id: string; versions: { version: string; hash: string }[] }[]> };
    const lib = await api.libraryList();
    for (const id of ["radiance", "radiance-controls"]) {
      const e = lib.find((x) => x.id === id);
      if (e) m.profileMod("ember-run", { kind: e.kind, id: e.id, version: e.versions[0].version, hash: e.versions[0].hash });
    }
  });
  await commands(page, "savesProfileSetIsolation", "vanilla-plus", "client-steam", true, "empty");
  await go(page, "/");
  const have = await rowCount(page, look);
  await go(page, "/about");
  await page.evaluate(([add]) => {
    const m = (window as unknown as W).__kilnMock;
    const names = ["Hearth Keeper", "Glider Tuning", "Deep Storage", "Forge Recipes", "Shroud Timer", "Farm Helpers", "Bigger Backpack",
      "Altar Tweaks", "Torch Plus", "Quiet Mobs", "Fast Travel QoL", "Trophy Wall", "Night Lights", "Builder Grid", "Smelter Speed",
      "Loot Glow", "Pet Tamer", "Water Wheel", "Map Markers+", "Skill Respec", "Chest Labels", "Hunter's Lodge", "Ember Lanterns",
      "Fishing Tweaks", "Weather Control", "Camp Fires", "Rune Forge", "Stamina Plus", "Bee Hives", "Raft Builder"];
    for (let i = 0; i < add; i++) {
      const side = i < 3 ? "server" : "both";
      const name = names[i % names.length] + (i >= names.length ? ` ${Math.floor(i / names.length) + 1}` : "");
      const id = `htr-${String(i).padStart(2, "0")}`;
      m.profileMod("ember-run", m.addLibraryMod("kiln", { id, name, version: `1.${i % 7}.${i % 3}`, side, clients: side === "server" ? "none" : undefined }), i % 5 !== 4);
    }
  }, [Math.max(0, MODS_TARGET - have)] as const);
  // the mock saves its state for the reload on a command, not on its test hooks
  await commands(page, "libraryList");
  await page.reload();
  await ready(page);
}

async function playIdle(page: Page, look: Look) {
  await go(page, "/");
  await expect(modList(page, look).locator("li.k-mod").first()).toBeVisible({ timeout: 15_000 });
  if (look === "hd") {
    await expect(page.locator(".k-d6-play")).toBeEnabled({ timeout: 10_000 });
    await expect(page.locator(".k-d6-hero .k-d6-arch")).toHaveAttribute("data-pose", "idle", { timeout: 10_000 });
  }
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur?.());
  await page.mouse.move(0, 0);
}

/** The language, as Settings sets it (kept in the mock's settings, so a later settings read keeps it) and at once. */
async function language(page: Page, tag: string) {
  if (tag === "en") return;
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

const pushToasts = (page: Page, n: number) => page.evaluate(async (count) => {
  const { toast } = await import("/src/ui/Toast.tsx");
  const items: [string, string][] = [
    ["Some mod folders were kept", "mods/edited-addon: player-settings.json was added by the player. These mods may still run through Kiln or another loader."],
    ["Radiance updated", "1.4.0 → 1.5.0, with its Kiln settings."],
    ["Profile copied", "Ember run (copy) has the same 52 mods."],
    ["Backed up your saves", "3 worlds and 2 characters, before the mods changed."],
    ["Could not reach Nexus", "The catalog shows what it read last. Kiln tries again in a minute."],
    ["Air Time found in the game folder", "With its Kiln settings: they turn on and off together."],
    ["Doctor found 1 problem", "Steam's copy of the game data differs: Verify in Steam fixes it."],
    ["Server: Ember Isles is running", "5 of 7 Kiln mods loaded, 2 other engine mods enabled."],
    ["Kiln 0.2.0-dev.33.12 is ready", "Restart the launcher to use it."],
  ];
  for (let i = 0; i < count; i++) toast.info(items[i % items.length][0], items[i % items.length][1], { ms: 0 });
}, n);
const tray = (page: Page) => page.locator(".k-toast-tray");
async function traySettled(page: Page) {
  await expect(tray(page)).toBeVisible();
  await expect.poll(() => tray(page).evaluate((e) => getComputedStyle(e).transform)).toBe("none");
}

async function paletteOpen(page: Page, query = "") {
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur?.());
  await page.keyboard.press("Control+k");
  const p = page.getByTestId("command-palette");
  await expect(p).toBeVisible();
  if (query) await page.keyboard.type(query);
  await p.evaluate((e) => Promise.all(e.getAnimations({ subtree: true }).filter((a) => a.effect?.getComputedTiming().iterations !== Infinity).map((a) => a.finished)));
  return p;
}

async function toolsOpen(page: Page) {
  await page.getByTestId("newlook-tools-btn").click();
  const menu = page.getByTestId("newlook-tools-menu");
  await expect(menu).toBeVisible();
  await menu.evaluate((e) => Promise.all(e.getAnimations().map((a) => a.finished)));
}

async function inspector(page: Page) {
  const list = modList(page, "hd");
  for (const name of ["Radiance", "Map", "Better Chests"]) {
    const row = list.getByRole("listitem").filter({ has: page.getByText(name, { exact: true }) });
    if (await row.count()) {
      await row.first().locator("button.k-mod-name").click();
      break;
    }
  }
  await expect(page.getByTestId("mod-details")).toBeVisible();
}

// ---------------------------------------------------------------- the contact sheet

test.afterAll(() => {
  if (!DIR) return;
  // every worker writes it at its end: the last one sees every picture
  const meta = join(DIR, "meta");
  let names: string[] = [];
  try { names = readdirSync(meta).filter((f) => f.endsWith(".txt")).map((f) => f.slice(0, -4)); } catch { return; }
  const state = (n: string) => n.split("-").find((p) => /^(S|D)\d+$/.test(p)) ?? "Z";
  const order = (n: string) => { const s = state(n); return (s[0] === "S" ? 0 : 1000) + Number(s.slice(1)) || 9999; };
  names.sort((a, b) => order(a) - order(b) || a.localeCompare(b));
  const esc = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
  const cards = names.map((n) => {
    const caption = readFileSync(join(meta, `${n}.txt`), "utf8");
    return `<figure id="${esc(n)}"><a href="${esc(n)}.png"><img src="${esc(n)}.png" loading="lazy" alt="${esc(caption)}"></a>` +
      `<figcaption><b>${esc(n)}.png</b><span>${esc(caption)}</span></figcaption></figure>`;
  }).join("\n");
  writeFileSync(join(DIR, "index.html"), `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>Kiln 33.12 refresh: visual inspection matrix (${names.length} shots)</title>
<style>
  :root { color-scheme: dark; }
  body { margin: 0; padding: 24px; background: #12100e; color: #eadfd2; font: 14px/1.4 system-ui, sans-serif; }
  h1 { font-size: 18px; margin: 0 0 4px; } p.sub { margin: 0 0 20px; color: #a99886; }
  main { display: grid; grid-template-columns: repeat(auto-fill, minmax(420px, 1fr)); gap: 18px; }
  figure { margin: 0; background: #1c1814; border: 1px solid #3a3029; border-radius: 10px; overflow: hidden; }
  figure img { display: block; width: 100%; height: auto; background: #000; }
  figcaption { padding: 8px 10px; display: grid; gap: 2px; }
  figcaption b { font: 600 12.5px/1.3 ui-monospace, monospace; color: #ffcf91; word-break: break-all; }
  figcaption span { color: #c9b9a7; font-size: 12.5px; }
</style></head><body>
<h1>Kiln 0.2.0-dev.33.12 Launcher Refresh: visual inspection matrix</h1>
<p class="sub">${names.length} shots · looks hd/classic/deck · en de ru ja · rm reduced motion · hc forced colours · light colour scheme · live = mid-motion review frame (not a golden)</p>
<main>
${cards}
</main></body></html>
`);
});

// ---------------------------------------------------------------- S1 Play idle: both looks, every desktop size

for (const look of ["hd", "classic"] as const) {
  for (const size of DESKTOP) {
    test(`S1 ${look} Play idle ${size.join("x")}`, async ({ page }) => {
      test.setTimeout(120_000);
      await page.setViewportSize({ width: size[0], height: size[1] });
      await seed(page, look);
      await playIdle(page, look);
      await shot(page, nameOf(look, size, "en", "S1", "play"), `Play idle, ${MODS_TARGET} mods, paired companions, Doctor finding`);
    });
  }
}

// ---------------------------------------------------------------- S3 / S4 a game starting and running (Hearth Dusk)

test("S3 S4 hd Play starting and running", async ({ page }) => {
  test.setTimeout(120_000);
  const size: Size = [1280, 800];
  await page.setViewportSize({ width: size[0], height: size[1] });
  // no ?doctorQuick here: its finding asks before Play ("Kiln Doctor found something before this start")
  await seed(page, "hd", "", false);
  await playIdle(page, "hd");
  await page.locator(".k-d6-play").click();
  // the start's stages (StepTrack) while the mock's game boots
  await expect(page.locator("[data-game-active]")).toHaveCount(1, { timeout: 15_000 });
  await expect(page.locator(".k-boot .k-step.active").first()).toBeVisible({ timeout: 8000 }).catch(() => undefined);
  await page.mouse.move(0, 0);
  await shot(page, nameOf("hd", size, "en", "S3", "ga"), "Play starting: the boot stages (StepTrack), the hearth flaring");
  await expect(page.locator(".k-head-state")).toHaveText(/^Running/, { timeout: 60_000 });
  await page.waitForTimeout(1500);
  await shot(page, nameOf("hd", size, "en", "S4", "ga"), "Play running: the still embers pose, ElapsedClock");
  // 1024: the header's state dot
  await page.setViewportSize({ width: 1024, height: 640 });
  await shot(page, nameOf("hd", [1024, 640], "en", "S4", "ga"), "Running at 1024 x 640: the header's state dot ladder");
});

// ---------------------------------------------------------------- S5-S7 notices and Close all, both looks

for (const look of ["hd", "classic"] as const) {
  test(`S5 S6 S7 ${look} toasts`, async ({ page }) => {
    test.setTimeout(120_000);
    const size: Size = [1280, 800];
    await page.setViewportSize({ width: size[0], height: size[1] });
    await seed(page, look);
    await playIdle(page, look);
    await pushToasts(page, 2);
    await expect(page.locator(".k-toast")).toHaveCount(2);
    await expect(tray(page)).toBeHidden();
    await shot(page, nameOf(look, size, "en", "S5", "toasts2"), "Two notices: no Close all tray (O1 threshold)");
    await page.evaluate(async () => {
      const { toast } = await import("/src/ui/Toast.tsx");
      toast.info("Ember Isles is running", "5 of 7 Kiln mods loaded, 2 other engine mods enabled.", { ms: 0 });
    });
    await traySettled(page);
    await shot(page, nameOf(look, size, "en", "S6", "closeall"), "Three notices: the Close all tray out, tucked behind the top card (bottom-right in Hearth Dusk)");
    await page.locator(".k-toast-tray").hover();
    await shot(page, nameOf(look, size, "en", "S6", "closeall-hover"), "Close all, hovered");
    // nine at 1024 x 640: the stack scrolls, the tray stays whole
    await page.mouse.move(0, 0);
    await page.setViewportSize({ width: 1024, height: 640 });
    await pushToasts(page, 6);
    await traySettled(page);
    await shot(page, nameOf(look, [1024, 640], "en", "S7", "toasts9"), "Nine notices at 1024 x 640: the stack scrolls, the tray is never clipped");
  });
}

// ---------------------------------------------------------------- S8 a notice with detail (O3)

test("S8 hd toast with detail", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await open(page, "hd");
  await playIdle(page, "hd");
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    toast.info("Some mod folders were kept", "mods/edited-addon: player-settings.json was added by the player. These mods may still run through Kiln or another loader. With the game closed, review or move the listed folders to stop them; your settings have not been deleted.", { ms: 0 });
    toast.info("Profile copied", undefined, { ms: 0 });
  });
  await expect(page.locator(".k-toast")).toHaveCount(2);
  await shot(page, nameOf("hd", [1280, 800], "en", "S8", "detail"), "O3: a card with a detail has its buttons under the text; one without keeps them beside the title");
});

// ---------------------------------------------------------------- S9 / S10 the command palette

test("S9 S10 hd command palette", async ({ page }) => {
  test.setTimeout(120_000);
  const size: Size = [1280, 800];
  await page.setViewportSize({ width: size[0], height: size[1] });
  await page.addInitScript(() => localStorage.setItem("kiln.palette.recent", JSON.stringify(["page:logs", "act:backup-saves", "profile:vanilla-plus"])));
  await seed(page, "hd");
  await playIdle(page, "hd");
  await paletteOpen(page);
  await shot(page, nameOf("hd", size, "en", "S9", "palette"), "Palette, empty query: Recent, then Actions, Pages, Profiles, Servers; localized badges");
  await page.keyboard.type("upd");
  await page.waitForTimeout(250);
  await shot(page, nameOf("hd", size, "en", "S10", "upd"), "Palette, fuzzy \"upd\": marked hits, the active bar, the live count");
  await page.locator(".k-cmd-input").fill("bellows");
  await expect(page.getByTestId("command-palette").getByRole("option").filter({ hasText: "Work the bellows" })).toBeVisible();
  await shot(page, nameOf("hd", size, "en", "S10", "bellows"), "Palette, the hidden forge word \"bellows\" (E2)");
});

// ---------------------------------------------------------------- S11 Tools ▾ in four languages at 1024 x 640

for (const lang of ["en", "de", "ru", "ja"]) {
  test(`S11 hd Tools menu ${lang}`, async ({ page }) => {
    const size: Size = [1024, 640];
    await page.setViewportSize({ width: size[0], height: size[1] });
    await open(page, "hd");
    await language(page, lang);
    await playIdle(page, "hd");
    await toolsOpen(page);
    await shot(page, nameOf("hd", size, lang, "S11", "tools"), `Tools menu (${lang}): two-line items, groups, the Doctor dot; widths at 1024`);
  });
}

// ---------------------------------------------------------------- S12-S14 profiles and saves

test("S12 S13 S14 hd profiles, own-saves ask, saves", async ({ page }) => {
  test.setTimeout(120_000);
  await page.setViewportSize({ width: 1280, height: 800 });
  await seed(page, "hd");
  await go(page, "/profiles");
  await expect(page.locator("main, .k-page").first()).toBeVisible();
  await page.waitForTimeout(800);
  await shot(page, nameOf("hd", [1280, 800], "en", "S12", "profiles"), "Profiles page");
  await playIdle(page, "hd");
  const vanilla = page.getByRole("radiogroup", { name: "Profiles" }).getByRole("radio", { name: "Vanilla plus" });
  await vanilla.click();
  await expect(page.getByTestId("profile-swap-ask")).toBeVisible();
  await shot(page, nameOf("hd", [1280, 800], "en", "S13", "ownsaves"), "O4: loading a profile with its own saves asks first");
  await page.keyboard.press("Escape");
  await page.setViewportSize({ width: 1024, height: 640 });
  await go(page, "/saves");
  await page.waitForTimeout(1000);
  await shot(page, nameOf("hd", [1024, 640], "en", "S14", "saves"), "Saves at 1024 x 640: Back up now at the top, no Archive/size overlap");
});

// ---------------------------------------------------------------- S15-S17 the inspector and density

test("S15 S16 S17 hd inspector and compact rows", async ({ page }) => {
  test.setTimeout(120_000);
  await page.setViewportSize({ width: 1440, height: 900 });
  await seed(page, "hd");
  await playIdle(page, "hd");
  await inspector(page);
  await shot(page, nameOf("hd", [1440, 900], "en", "S15", "inspector"), "Inline Mod Inspector on a paired mod: beside the list, Open folder, Check for updates on the bar");
  await page.setViewportSize({ width: 1024, height: 640 });
  await page.waitForTimeout(400);
  await shot(page, nameOf("hd", [1024, 640], "en", "S16", "inspector"), "Inspector at 1024 x 640: stacked");
  await page.evaluate(() => localStorage.setItem("kiln.modDensity", "compact"));
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.reload();
  await ready(page);
  await playIdle(page, "hd");
  await expect(page.locator('.k-mods[data-density="compact"]')).toBeVisible();
  await shot(page, nameOf("hd", [1280, 800], "en", "S17", "compact"), "Compact rows (R16)");
});

// ---------------------------------------------------------------- S18 the update strip

test("S18 hd update strip", async ({ page }) => {
  const size: Size = [1440, 900];
  await page.setViewportSize({ width: size[0], height: size[1] });
  await open(page, "hd");
  await playIdle(page, "hd");
  await page.evaluate(() => (window as unknown as W).__kilnUpdateMock.offer("0.2.0-dev.43"));
  await expect(page.getByTestId("live-update-strip").first()).toBeVisible({ timeout: 10_000 });
  await page.waitForTimeout(2600); // the offer's flight into the strip ends
  await shot(page, nameOf("hd", size, "en", "S18", "update"), "Update strip: one strip (deduplicated), the forged copper Download button");
});

// ---------------------------------------------------------------- S19 Settings: the rail and the Look picker

for (const size of [[1280, 800], [1600, 900]] as const) {
  test(`S19 hd Settings look picker ${size.join("x")}`, async ({ page }) => {
    await page.setViewportSize({ width: size[0], height: size[1] });
    await open(page, "hd", "/settings");
    const picker = page.getByTestId("look-picker");
    await expect(picker).toBeVisible({ timeout: 10_000 });
    await picker.scrollIntoViewIfNeeded();
    await shot(page, nameOf("hd", size, "en", "S19", "look"), "Settings: the rail and Look & feel's visual picker (Hearth Dusk / Classic Hearth), Animated hearth, Festive touches");
  });
}

// ---------------------------------------------------------------- S21 Doctor with a finding

test("S21 hd Doctor finding", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await open(page, "hd", "/doctor");
  await page.waitForTimeout(1500);
  await shot(page, nameOf("hd", [1280, 800], "en", "S21", "doctor"), "Doctor with one finding (Tools' dot in the header)");
});

// ---------------------------------------------------------------- S22-S24 the eggs (live review frames)

test("S23 hd E1 Masterwork Flame", async ({ page }) => {
  const size: Size = [1280, 800];
  await page.setViewportSize({ width: size[0], height: size[1] });
  await open(page, "hd");
  await playIdle(page, "hd");
  const box = (await page.getByTestId("hearth-hit").boundingBox())!;
  for (let i = 0; i < 7; i++) await page.mouse.click(box.x + box.width / 2, box.y + box.height * .22);
  await expect(page.locator(".k-d6-hero .k-d6-arch[data-masterwork]")).toHaveCount(1);
  await page.mouse.move(0, 0);
  await page.waitForTimeout(700);
  await shot(page, nameOf("hd", size, "en", "S23", "masterwork-live"), "E1 Masterwork Flame mid-shower (stoke x7): blue-white core, the whisper", true);
});

test("S22 hd E5 Maker's Mark", async ({ page }) => {
  const size: Size = [1280, 800];
  await page.setViewportSize({ width: size[0], height: size[1] });
  await open(page, "hd", "/about");
  const ver = page.getByTestId("about-version");
  await expect(ver).toBeVisible();
  for (let i = 0; i < 5; i++) await ver.click();
  await expect(page.getByTestId("maker-mark")).toBeVisible();
  await page.mouse.move(0, 0);
  await page.waitForTimeout(1200);
  await shot(page, nameOf("hd", size, "en", "S22", "maker-live"), "E5 About: the brass Maker's Mark colophon", true);
});

for (const look of ["hd", "classic"] as const) {
  test(`S24 ${look} E7 festive`, async ({ page }) => {
    const size: Size = [1280, 800];
    await page.setViewportSize({ width: size[0], height: size[1] });
    await open(page, look, "/", "&theme=festive");
    await playIdle(page, look);
    if (look === "hd") {
      await expect(page.getByTestId("nav-garland")).toBeVisible();
      await expect(page.getByTestId("hearth-snow").locator("i")).toHaveCount(3);
    }
    await page.waitForTimeout(1500);
    await shot(page, nameOf(look, size, "en", "S24", "festive-live"),
      look === "hd" ? "E7 festive: the garland on the capsule, snow settled on the arch's crown" : "Festive in Classic: the mantel as it was", true);
  });
}

// ---------------------------------------------------------------- S25 Servers > Mods with other engines' mods (MokahTGS)

test("S25 hd Servers > Mods, Kiln and other engines", async ({ page }) => {
  const size: Size = [1440, 900];
  await page.setViewportSize({ width: size[0], height: size[1] });
  await open(page, "hd", "/about");
  await page.evaluate(() => (window as unknown as W).__kilnMock.serverMods.put([
    { id: "loot-tables-x", name: "Loot Tables X", version: "1.2.0", folder: "loot-tables-x", enabled: true, source: null, clients: "none", state: null, kind: "eml" },
    { id: "better-chests", name: "Better Chests", version: "2.0.1", folder: "better-chests", enabled: true, source: null, clients: "none", state: null, kind: "shroudforge" },
    { id: "creative-build", name: "Creative Build", version: "0.9.0", folder: "creative-build", enabled: false, source: null, clients: "none", state: null, kind: "flame" },
  ]));
  await go(page, "/servers/lab/mods");
  await expect(page.locator(".k-page-sub").filter({ hasText: "other engine" })).toBeVisible({ timeout: 15_000 });
  await shot(page, nameOf("hd", size, "en", "S25", "servermods"), "Servers > Mods: Kiln's count apart from the other engines' enabled mods, their badges, Enabled with why");
});

// ---------------------------------------------------------------- D1-D6 the Steam Deck (Hearth Dusk), three languages

for (const lang of ["en", "de", "ja"]) {
  test(`D deck ${lang}`, async ({ page }) => {
    test.setTimeout(120_000);
    const size: Size = [1280, 800];
    await page.setViewportSize({ width: size[0], height: size[1] });
    await page.goto("/?deck=steamdeck&look=new&companions=1#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible({ timeout: 15_000 });
    await language(page, lang);
    await expect(page.locator('[data-deck-id^="home-mod-"]').first()).toBeVisible({ timeout: 10_000 });
    await page.waitForTimeout(800);
    await shot(page, nameOf("deck", size, lang, "D1", "home"), `Deck Home (${lang}): hearth, Play's focus ring, profiles, 12 mods + All N mods`);
    for (const [state, route, what] of [["D2", "/deck/mods", "Deck Mods: paired rows, switches, hint bar"], ["D4", "/deck/settings", "Deck Settings: the look cards"],
      ["D6", "/deck/help", "Deck Help & support"]] as const) {
      await go(page, route);
      await page.waitForTimeout(1000);
      if (state === "D4") {
        const picker = page.getByTestId("look-picker");
        if (await picker.count()) await picker.first().scrollIntoViewIfNeeded();
        await page.waitForTimeout(300);
      }
      await shot(page, nameOf("deck", size, lang, state, route.split("/").pop()), `${what} (${lang})`);
    }
  });
}

// ---------------------------------------------------------------- accessibility modes: rm, hc, light

for (const mode of ["rm", "hc"] as const) {
  test(`modifier ${mode}: S1 S6 S9 S11 S15`, async ({ page }) => {
    test.setTimeout(150_000);
    const size: Size = [1280, 800];
    await page.setViewportSize({ width: size[0], height: size[1] });
    await page.emulateMedia(mode === "rm" ? { reducedMotion: "reduce" } : { forcedColors: "active" });
    const what = mode === "rm" ? "reduced motion" : "Windows High Contrast (forced colours)";
    await seed(page, "hd");
    await playIdle(page, "hd");
    await shot(page, nameOf("hd", size, "en", "S1", mode), `Play idle, ${what}`);
    await pushToasts(page, 3);
    await expect(tray(page)).toBeVisible();
    await page.waitForTimeout(500);
    await shot(page, nameOf("hd", size, "en", "S6", mode), `Close all tray, ${what}`);
    await page.locator(".k-toast-tray").click();
    await expect(page.locator(".k-toast")).toHaveCount(0);
    await paletteOpen(page);
    await shot(page, nameOf("hd", size, "en", "S9", mode), `Palette, ${what}`);
    await page.keyboard.press("Escape");
    await toolsOpen(page);
    await shot(page, nameOf("hd", size, "en", "S11", mode), `Tools menu, ${what}`);
    await page.keyboard.press("Escape");
    await inspector(page);
    await shot(page, nameOf("hd", size, "en", "S15", mode), `Inspector, ${what}`);
  });
}

test("modifier rm/hc: D1 deck home", async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1280, height: 800 });
  for (const mode of ["rm", "hc"] as const) {
    await page.emulateMedia(mode === "rm" ? { reducedMotion: "reduce", forcedColors: "none" } : { reducedMotion: "no-preference", forcedColors: "active" });
    await page.goto("/?deck=steamdeck&look=new#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible({ timeout: 15_000 });
    await page.waitForTimeout(1000);
    await shot(page, nameOf("deck", [1280, 800], "en", "D1", mode), `Deck Home, ${mode === "rm" ? "reduced motion" : "forced colours"}`);
  }
});

test("modifier light: native controls stay dark", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.emulateMedia({ colorScheme: "light" });
  await open(page, "hd");
  await playIdle(page, "hd");
  await shot(page, nameOf("hd", [1280, 800], "en", "S1", "light"), "colorScheme light: the launcher declares color-scheme dark, so it stays dark");
  await go(page, "/settings");
  await expect(page.getByTestId("look-picker")).toBeVisible({ timeout: 10_000 });
  await page.waitForTimeout(500);
  await shot(page, nameOf("hd", [1280, 800], "en", "S19", "light"), "Settings under colorScheme light: selects, inputs and scrollbars stay dark");
});

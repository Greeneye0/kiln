// 0.2.0-dev.33.12 Launcher Refresh, Round 4: Hearth Dusk's seven forge eggs (shell/forgeEggs.ts, ui/forgeFx.ts), in the
// browser mock (?look=new). Each fires and reverts by itself; none draws a particle under reduced motion or without the
// GPU; none starts while a client game runs, and one that runs then stops in the same frame; and none keeps anything
// (local and session storage unchanged, no settings written, no log line).
//   E1 the hearth's mouth clicked (Play), E2 the palette's hidden commands, E3 the forge chord, E4 the forge streak (Mods),
//   E5 the maker's mark (About), E6 the Deck's L3 + R3, E7 the season's touches (garland, snow, the Thanksgiving leaf).
import { expect, test, type Page } from "@playwright/test";

interface W {
  __kilnMock: { emit: (n: string, v: unknown) => void; externalStart: (g: string) => void; calls: () => string[] };
  /** Particles drawn so far, by kind (k-fx-spark, k-fx-gold...), and whether the leaf ever showed. */
  __fx: Record<string, number>;
  __leaf: number;
  /** WAAPI animations: the target's tag and class, and the keyframes. */
  __anims: { tag: string; cls: string; kf: string }[];
}

/** Counts every particle drawn (by its animation) and the leaf as it shows, and records every WAAPI animation, from the
 *  first script on. */
async function watch(page: Page) {
  await page.addInitScript(() => {
    const w = window as unknown as W;
    w.__fx = {};
    w.__leaf = 0;
    w.__anims = [];
    // a leaf is a new element each time it shows (particles are pooled: they are counted by their animations)
    const leaves = new WeakSet<Element>();
    const leaf = (el: Element) => { if (!leaves.has(el)) { leaves.add(el); w.__leaf++; } };
    new MutationObserver((ms) => {
      for (const m of ms) for (const n of m.addedNodes) {
        if (!(n instanceof Element)) continue;
        if (n.classList.contains("k-arch-leaf")) leaf(n);
        n.querySelectorAll(".k-arch-leaf").forEach(leaf);
      }
    }).observe(document, { childList: true, subtree: true });
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (this: Element, kf: Keyframe[] | PropertyIndexedKeyframes | null, opts?: number | KeyframeAnimationOptions) {
      w.__anims.push({ tag: this.tagName.toLowerCase(), cls: this.getAttribute("class") ?? "", kf: JSON.stringify(kf) });
      for (const c of this.classList) if (c.startsWith("k-fx-")) w.__fx[c] = (w.__fx[c] ?? 0) + 1;
      return animate.call(this, kf, opts);
    } as typeof animate;
  });
}
const fx = (page: Page) => page.evaluate(() => ({ ...(window as unknown as W).__fx }));
const fxTotal = async (page: Page) => Object.values(await fx(page)).reduce((a, n) => a + n, 0);
const anims = (page: Page) => page.evaluate(() => [...(window as unknown as W).__anims]);

async function hearthDusk(page: Page, query = "", route = "/") {
  await page.goto(`/?look=new${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await expect(page.locator("html")).toHaveAttribute("data-look", "new");
}
async function playReady(page: Page, query = "") {
  await hearthDusk(page, query);
  await expect(page.locator(".k-d6-play")).toBeEnabled({ timeout: 10_000 });
  await expect(page.locator(".k-d6-hero .k-d6-arch")).toHaveAttribute("data-pose", "idle");
}

/** To another page as the address bar does. */
const go = (page: Page, route: string) => page.evaluate((r) => { location.hash = `#${r}`; }, route);
const arch = (page: Page) => page.locator(".k-d6-hero .k-d6-arch");
const hit = (page: Page) => page.getByTestId("hearth-hit");
const whisper = (page: Page) => page.locator(".k-d6-hero").getByTestId("hearth-whisper");
/** A click on the hearth's mouth, in its upper part (the title sits over its foot). */
async function stoke(page: Page, times = 1) {
  const box = (await hit(page).boundingBox())!;
  for (let i = 0; i < times; i++) await page.mouse.click(box.x + box.width / 2, box.y + box.height * .22);
}
const stokeStep = (page: Page) => arch(page).evaluate((el) => (el as HTMLElement).style.getPropertyValue("--k-arch-stoke"));

async function palette(page: Page, query: string) {
  await page.keyboard.press("Control+k");
  const p = page.getByTestId("command-palette");
  await expect(p).toBeVisible();
  if (query) await page.keyboard.type(query);
  return p;
}
const secret = (page: Page, title: string) => page.getByTestId("command-palette").getByRole("option").filter({ hasText: title });

const CHORD = ["ArrowUp", "ArrowUp", "ArrowDown", "ArrowDown", "ArrowLeft", "ArrowRight", "ArrowLeft", "ArrowRight", "b", "a"];
async function chord(page: Page) {
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur?.());
  for (const k of CHORD) await page.keyboard.press(k);
}

test.describe("E1: stoking the hearth", () => {
  test("clicks heat it a step each; the 7th lights the Masterwork Flame; one more click quenches it", async ({ page }) => {
    await watch(page);
    await playReady(page);
    // invisible and out of the tab order: the overlay is aria-hidden, the hit area no button
    await expect(page.locator(".k-arch-over")).toHaveAttribute("aria-hidden", "true");
    expect(await hit(page).evaluate((el) => el.tabIndex)).toBe(-1);
    await stoke(page);
    await expect.poll(() => stokeStep(page)).toBe("1");
    expect((await fx(page))["k-fx-spark"]).toBeGreaterThanOrEqual(6);
    await stoke(page, 3);
    await expect.poll(() => stokeStep(page)).toBe("4");
    await stoke(page, 3);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await expect(whisper(page)).toHaveAttribute("data-on", "masterwork");
    await expect(whisper(page)).toHaveText("Masterwork flame. The forge sings.");
    await expect(whisper(page)).toHaveAttribute("aria-live", "polite");
    // the anvil shower: gold and blue-white sparks from the diamond
    await expect.poll(async () => ((await fx(page))["k-fx-gold"] ?? 0) + ((await fx(page))["k-fx-blue"] ?? 0)).toBeGreaterThanOrEqual(20);
    // the whisper goes after 4 s; the flame burns on
    await expect(whisper(page)).not.toHaveAttribute("data-on", /.*/, { timeout: 5_000 });
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await stoke(page);
    await expect(arch(page)).not.toHaveAttribute("data-masterwork", /.*/);
    await expect(whisper(page)).toHaveText("Quenched. The steel holds.");
    await expect.poll(async () => (await fx(page))["k-fx-steam"] ?? 0).toBe(8);
    await expect.poll(() => stokeStep(page)).toBe("0");
    // every particle went back to the pool
    await expect(page.locator(".k-forge-fx")).toHaveCount(0, { timeout: 2_000 });
  });

  test("the Masterwork Flame quenches by itself within 12 s, and leaving Play puts it out", async ({ page }) => {
    await playReady(page);
    await stoke(page, 7);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await expect(arch(page)).not.toHaveAttribute("data-masterwork", /.*/, { timeout: 13_500 });
    await expect(whisper(page)).toHaveAttribute("data-on", "quenched");
    // lit again, then another page: back on Play the hearth is as it was
    await stoke(page, 7);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await go(page, "/profiles");
    await expect(arch(page)).toHaveCount(0);
    await go(page, "/");
    await expect(arch(page)).toBeVisible();
    await expect(arch(page)).not.toHaveAttribute("data-masterwork", /.*/);
    expect(await stokeStep(page)).toBe("0");
  });
});

test.describe("E2: the palette's hidden commands", () => {
  test("never in the empty list or for a partial word; the exact word reveals it", async ({ page }) => {
    await playReady(page);
    const p = await palette(page, "");
    // the empty state's dim tip: an everyday one, or the forge's
    await expect(page.getByTestId("command-palette-tip")).toHaveText(
      /^(Type a mod's name to switch it on or off\.|Settings show up here too: type the one you need\.|Tab jumps to the next group\.|Try 'bellows'\.)$/);
    await expect(p.getByRole("option").filter({ hasText: /Stoke the hearth|Quench the flame|Work the bellows|The smith's mark|Temper the steel/ })).toHaveCount(0);
    for (const partial of ["sto", "k"]) {
      await page.keyboard.type(partial);
      await expect(secret(page, "Stoke the hearth")).toHaveCount(0);
    }
    await page.keyboard.type("e");
    await expect(secret(page, "Stoke the hearth")).toBeVisible();
    await expect(page.getByTestId("command-palette-tip")).toHaveCount(0);
    await page.keyboard.type("d");
    await expect(secret(page, "Stoke the hearth")).toHaveCount(0);
    await page.keyboard.press("Escape");
  });

  test("stoke opens Play and lights the flame; quench puts it out; bellows works the embers; temper spins the diamond; smith shows the mark", async ({ page }) => {
    await watch(page);
    await hearthDusk(page, "", "/profiles");
    await palette(page, "STOKE");
    await secret(page, "Stoke the hearth").click();
    await expect(page.getByTestId("command-palette")).toHaveCount(0);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "", { timeout: 10_000 });
    await palette(page, "quench");
    await secret(page, "Quench the flame").click();
    await expect(arch(page)).not.toHaveAttribute("data-masterwork", /.*/);

    await palette(page, "bellows");
    await secret(page, "Work the bellows").click();
    await expect.poll(() => page.evaluate(() => [...document.querySelectorAll(".k-d6-hero .k-arch-embers > i")]
      .flatMap((e) => e.getAnimations()).some((a) => a.playbackRate === 2)), { intervals: [50] }).toBe(true);
    // 1.2 s later, back to their own pace
    await expect.poll(() => page.evaluate(() => [...document.querySelectorAll(".k-d6-hero .k-arch-embers > i")]
      .flatMap((e) => e.getAnimations()).every((a) => a.playbackRate === 1)), { timeout: 3_000 }).toBe(true);

    const gold = (await fx(page))["k-fx-gold"] ?? 0;
    await palette(page, "temper");
    await secret(page, "Temper the steel").click();
    await expect.poll(async () => (await anims(page)).some((a) => a.cls.split(" ").includes("k-dia") && a.kf.includes("360deg"))).toBe(true);
    await expect.poll(async () => (await fx(page))["k-fx-gold"] ?? 0).toBe(gold + 10);

    await palette(page, "smith");
    await secret(page, "The smith's mark").click();
    await expect(page).toHaveURL(/#\/about$/);
    await expect(page.getByTestId("maker-mark")).toBeVisible({ timeout: 10_000 });
  });
});

test.describe("E3: the forge chord", () => {
  test("↑↑↓↓←→←→ B A: a gilded cascade from the capsule, the mark spins, a whisper for 3 s; not inside a dialog", async ({ page }) => {
    await watch(page);
    await playReady(page);
    const head = page.getByTestId("head-whisper");
    await expect(head).not.toHaveAttribute("data-on", /.*/);
    await chord(page);
    await expect(head).toHaveAttribute("data-on", "true");
    await expect(head).toHaveText("The old smiths remember.");
    await expect.poll(async () => (await fx(page))["k-fx-gold"] ?? 0).toBe(24);
    expect((await anims(page)).some((a) => a.tag === "img" && a.kf.includes("360deg"))).toBe(true);
    await expect(head).not.toHaveAttribute("data-on", /.*/, { timeout: 4_000 });
    // an interruption breaks it
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur?.());
    for (const k of CHORD.slice(0, 6)) await page.keyboard.press(k);
    await page.keyboard.press("x");
    for (const k of CHORD.slice(6)) await page.keyboard.press(k);
    await page.waitForTimeout(200);
    await expect(head).not.toHaveAttribute("data-on", /.*/);
    // the palette has the keys: nothing
    await palette(page, "");
    for (const k of CHORD) await page.keyboard.press(k);
    await page.waitForTimeout(200);
    await expect(head).not.toHaveAttribute("data-on", /.*/);
  });
});

test.describe("E4: the forge streak", () => {
  test("five mods on within 6 s: a glint down the medallions and the lit count gleams; ten: it says so", async ({ page }) => {
    await watch(page);
    await playReady(page);
    await expect(page.locator(".k-d6-load li.k-mod").first()).toBeVisible({ timeout: 10_000 });
    const count = page.getByTestId("lit-count");
    // everything off first (switching off counts nothing)
    await page.locator(".k-d6-more-btn").click();
    await page.getByRole("menu").getByRole("menuitem", { name: /^All off \(\d+\)$/ }).click();
    const off = page.locator(".k-d6-load .k-mods-list button.k-mod-switch.off");
    await expect.poll(() => off.count(), { timeout: 10_000 }).toBeGreaterThanOrEqual(10);
    await expect(count).not.toHaveAttribute("data-gleam", /.*/);
    for (let i = 0; i < 5; i++) await off.first().click();
    await expect(count).toHaveAttribute("data-gleam", "");
    await expect.poll(async () => (await fx(page))["k-fx-glint"] ?? 0).toBe(1);
    await expect(count).not.toHaveAttribute("data-gleam", /.*/, { timeout: 3_000 });
    // the rest at once (the bulk switch counts every mod it turns on): past ten, the count says so for 2 s
    await page.locator(".k-d6-more-btn").click();
    await page.getByRole("menu").getByRole("menuitem", { name: /^All on \(\d+\)$/ }).click();
    await expect(count).toHaveText(/^Forge streak ×\d+!$/);
    await expect(count).toHaveText(/^\d+ of \d+ on$/, { timeout: 4_000 });
  });
});

test.describe("E5: the maker's mark", () => {
  test("the version activated 5 times within 3 s turns into the mark; a click or leaving About turns it back", async ({ page }) => {
    await watch(page);
    await hearthDusk(page, "", "/about");
    const ver = page.getByTestId("about-version");
    await expect(ver).toHaveText("0.2.0-dev");
    await expect(page.getByTestId("about-egg-hint")).toHaveText("Smiths know the old chord.");
    for (let i = 0; i < 4; i++) await ver.click();
    await expect(page.getByTestId("maker-mark")).toHaveCount(0);
    await ver.click();
    await expect(page.getByTestId("maker-mark")).toHaveText("Forged in Kiln · 0.2.0-dev");
    // the flip and the stamp's sparks
    await expect.poll(async () => (await anims(page)).some((a) => a.cls === "k-egg-ver" && a.kf.includes("rotateX"))).toBe(true);
    await expect.poll(async () => (await fx(page))["k-fx-gold"] ?? 0).toBe(6);
    await ver.click();
    await expect(page.getByTestId("maker-mark")).toHaveCount(0);
    await expect(ver).toHaveText("0.2.0-dev");
    // the keyboard too, then away and back
    await ver.focus();
    for (let i = 0; i < 5; i++) await page.keyboard.press("Enter");
    await expect(page.getByTestId("maker-mark")).toBeVisible();
    await go(page, "/");
    await expect(page.getByTestId("about-version")).toHaveCount(0);
    await go(page, "/about");
    await expect(ver).toHaveText("0.2.0-dev");
  });
});

test.describe("E6: the Deck's secret chord", () => {
  test.use({ viewport: { width: 1280, height: 800 } });
  const pad = (page: Page, button: string, pressed: boolean) => page.evaluate(([b, p]) => (window as unknown as W).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
  async function sticks(page: Page) {
    await pad(page, "ls", true);
    await pad(page, "rs", true);
    await pad(page, "ls", false);
    await pad(page, "rs", false);
    await page.waitForTimeout(60);
  }

  test("L3 + R3 on Home stoke the hearth, three chords light the Masterwork Flame, B quenches it", async ({ page }) => {
    await page.goto("/?deck=steamdeck&look=new#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await expect(page.getByTestId("deck-profile")).toBeVisible();
    const deckArch = page.locator(".deck .deck-d6-hero .k-d6-arch");
    const step = () => deckArch.evaluate((el) => (el as HTMLElement).style.getPropertyValue("--k-arch-stoke"));
    // one stick alone does nothing
    await pad(page, "ls", true);
    await pad(page, "ls", false);
    expect(await step()).toBe("0");
    await sticks(page);
    await expect.poll(step).toBe("1");
    await expect(page.getByTestId("deck-forge-hint")).toHaveText("Stoked");
    await sticks(page);
    await sticks(page);
    await expect(deckArch).toHaveAttribute("data-masterwork", "");
    await expect(page.locator(".deck").getByTestId("hearth-whisper")).toHaveText("Masterwork flame. The forge sings.");
    await expect(page.locator('.deck-hints [data-hint="b"]')).toHaveText(/Quench/);
    await pad(page, "b", true);
    await pad(page, "b", false);
    await expect(deckArch).not.toHaveAttribute("data-masterwork", /.*/);
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await expect(page.locator('.deck-hints [data-hint="b"]')).toHaveCount(0);
  });
});

test.describe("E7: the season's touches", () => {
  test("festive: a garland on the capsule and snow on the arch's crown, nothing infinite", async ({ page }) => {
    await playReady(page, "&theme=festive");
    const garland = page.getByTestId("nav-garland");
    await expect(garland).toBeVisible();
    await expect(garland.locator("b")).toHaveCount(6);
    await expect(page.getByTestId("hearth-snow").locator("i")).toHaveCount(3);
    const infinite = await page.evaluate(() => document.getAnimations().filter((a) => {
      const t = (a.effect as KeyframeEffect | null)?.target as Element | null;
      return !!t?.closest(".k-nl-garland, .k-arch-snow") && a.effect?.getComputedTiming().iterations === Infinity;
    }).length);
    expect(infinite).toBe(0);
  });

  test("Thanksgiving: one leaf drifts past the hearth on the first Play view only", async ({ page }) => {
    await watch(page);
    await playReady(page, "&turkey=1");
    await expect.poll(() => page.evaluate(() => (window as unknown as W).__leaf)).toBe(1);
    await expect(page.getByTestId("hearth-leaf")).toHaveCount(0, { timeout: 5_000 });
    await go(page, "/profiles");
    await expect(arch(page)).toHaveCount(0);
    await go(page, "/");
    await expect(arch(page)).toBeVisible();
    await page.waitForTimeout(500);
    expect(await page.evaluate(() => (window as unknown as W).__leaf)).toBe(1);
  });
});

test.describe("the eggs' safety envelope", () => {
  test("reduced motion: the eggs still answer, with no particle and no flip", async ({ page }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    await watch(page);
    await playReady(page);
    await stoke(page, 7);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await chord(page);
    await expect(page.getByTestId("head-whisper")).toHaveAttribute("data-on", "true");
    await go(page, "/about");
    const ver = page.getByTestId("about-version");
    for (let i = 0; i < 5; i++) await ver.click();
    await expect(page.getByTestId("maker-mark")).toBeVisible();
    await page.waitForTimeout(300);
    expect(await fxTotal(page)).toBe(0);
    expect((await anims(page)).filter((a) => /k-egg-ver|k-maker|k-dia/.test(a.cls) || a.tag === "img")).toEqual([]);
  });

  test("drawing without the GPU: no particle", async ({ page }) => {
    await watch(page);
    await playReady(page, "&render=software");
    await expect(page.locator(".k-app")).toHaveAttribute("data-render", "software");
    await stoke(page, 7);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await chord(page);
    await page.waitForTimeout(300);
    expect(await fxTotal(page)).toBe(0);
  });

  test("a client game: a running egg stops within a frame, and none starts", async ({ page }) => {
    await watch(page);
    await playReady(page);
    await stoke(page, 7);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await expect(page.locator(".k-forge-fx")).toHaveCount(1);
    // one frame after the shell marks the game, the flame, the whisper and every particle are gone
    await page.evaluate(() => {
      const app = document.querySelector(".k-app")!;
      const w = window as unknown as { __frameAfter?: { masterwork: boolean; whisper: boolean; fx: number } };
      const mo = new MutationObserver(() => {
        if (!app.hasAttribute("data-game-active")) return;
        mo.disconnect();
        requestAnimationFrame(() => {
          w.__frameAfter = {
            masterwork: !!document.querySelector(".k-d6-hero .k-d6-arch[data-masterwork]"),
            whisper: !!document.querySelector(".k-d6-hero [data-testid='hearth-whisper'][data-on]"),
            fx: document.querySelectorAll(".k-forge-fx .k-fx").length,
          };
        });
      });
      mo.observe(app, { attributes: true, attributeFilter: ["data-game-active"] });
    });
    await page.evaluate(() => (window as unknown as W).__kilnMock.externalStart("client-steam"));
    await expect(page.locator(".k-app")).toHaveAttribute("data-game-active", /.*/, { timeout: 15_000 });
    await expect.poll(() => page.evaluate(() => (window as unknown as { __frameAfter?: unknown }).__frameAfter)).toEqual({ masterwork: false, whisper: false, fx: 0 });
    const before = await fxTotal(page);
    // nothing starts: the mouth takes no clicks, the chord and the palette's words do nothing
    await expect(hit(page)).toHaveCount(0);
    await chord(page);
    await expect(page.getByTestId("head-whisper")).not.toHaveAttribute("data-on", /.*/);
    await palette(page, "stoke");
    if (await secret(page, "Stoke the hearth").count()) await secret(page, "Stoke the hearth").click();
    else await page.keyboard.press("Escape");
    await page.waitForTimeout(300);
    await expect(arch(page)).not.toHaveAttribute("data-masterwork", /.*/);
    expect(await fxTotal(page)).toBe(before);
  });

  test("nothing is kept: storage unchanged, no setting written, no log line", async ({ page }) => {
    await playReady(page);
    // the render report's one frame sample (1.5 s after Play shows, 2 s long) goes to launcher.log first: that is the start's
    await page.waitForTimeout(4_500);
    const snap = () => page.evaluate(() => {
      const all = (s: Storage) => Object.fromEntries(Array.from({ length: s.length }, (_, i) => s.key(i)!).sort().map((k) => [k, s.getItem(k)]));
      return { local: all(localStorage), session: all(sessionStorage) };
    });
    const calls = () => page.evaluate(() => (window as unknown as W).__kilnMock.calls());
    const before = await snap();
    const from = (await calls()).length;
    // E1, E2 (every command), E3, E5
    await stoke(page, 7);
    await expect(arch(page)).toHaveAttribute("data-masterwork", "");
    await page.waitForTimeout(800);
    await stoke(page);
    await chord(page);
    for (const [word, title] of [["bellows", "Work the bellows"], ["temper", "Temper the steel"], ["stoke", "Stoke the hearth"], ["quench", "Quench the flame"], ["smith", "The smith's mark"]]) {
      await palette(page, word);
      await secret(page, title).click();
    }
    await expect(page.getByTestId("maker-mark")).toBeVisible();
    await page.getByTestId("about-version").click();
    for (let i = 0; i < 5; i++) await page.getByTestId("about-version").click();
    await expect(page.getByTestId("maker-mark")).toBeVisible();
    await page.waitForTimeout(500);
    expect(await snap()).toEqual(before);
    const written = (await calls()).slice(from).filter((c) => /settings_set|_save$|_write|_note$|_log$|render_report/.test(c));
    expect(written).toEqual([]);
  });
});

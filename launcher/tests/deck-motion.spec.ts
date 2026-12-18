// Deck mode's Round 3 motion (0.2.0-dev.33.12, brief §3.4 / §3.5 / Appendix A), Hearth Dusk at the Steam Deck's 1280×800
// in mock mode: the traveling focus ring (src/deck/focusRing.ts), the LB/RB capsule pill and directional slide, the
// hearth warming while Play has the focus, A/X/Y press feedback and the disabled shake (src/deck/deckMotion.ts), and the
// envelope: reduced motion, software drawing, and nothing animating 1 s after a client game starts.
import { expect, test, type Page } from "@playwright/test";

test.use({ viewport: { width: 1280, height: 800 } });

const DECK = "/?deck=steamdeck&look=new#/";

interface Rec { id: string; duration: number | undefined; easing: string | undefined; kf: string; cls: string; hint: string | null; deckId: string | null; at: number }
interface W {
  __anims: Rec[];
  __pillRuns: string[];
  __raf: number;
  __kilnMock: { emit: (n: string, v: unknown) => void; externalStart: (g: string) => void; stopGame: () => void };
}

/** Records every WAAPI animation (Element.animate) with its id and target, the pill's CSS transitions, and rAF calls. */
async function record(page: Page) {
  await page.addInitScript(() => {
    const w = window as unknown as W;
    w.__anims = [];
    w.__pillRuns = [];
    w.__raf = 0;
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (this: Element, kf: Keyframe[] | PropertyIndexedKeyframes | null, opts?: number | KeyframeAnimationOptions) {
      const o = typeof opts === "object" ? opts : { duration: opts };
      w.__anims.push({
        id: o?.id ?? "", duration: typeof o?.duration === "number" ? o.duration : undefined, easing: o?.easing, kf: JSON.stringify(kf),
        cls: this.getAttribute("class") ?? "", hint: this.closest("[data-hint]")?.getAttribute("data-hint") ?? null,
        deckId: (this as HTMLElement).dataset?.deckId ?? null, at: performance.now(),
      });
      return animate.call(this, kf, opts);
    } as typeof animate;
    document.addEventListener("transitionrun", (e) => {
      if ((e.target as Element).classList?.contains("deck-tab-pill")) w.__pillRuns.push(e.propertyName);
    }, true);
    const raf = window.requestAnimationFrame.bind(window);
    window.requestAnimationFrame = (cb) => { w.__raf++; return raf(cb); };
  });
}

/** A press and release on the native reader's event (src-tauri/src/deck/gamepad.rs), as deck.spec.ts sends them. */
async function pad(page: Page, button: string) {
  const send = (pressed: boolean) => page.evaluate(([b, p]) => (window as unknown as W).__kilnMock
    .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
  await send(true);
  await send(false);
  await page.waitForTimeout(60);
}

const focused = (page: Page) => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null);
const anims = (page: Page, id?: string) => page.evaluate((id) => (window as unknown as W).__anims.filter((a) => !id || a.id === id), id);

async function openDeck(page: Page, url = DECK) {
  await page.goto(url);
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  await expect.poll(() => focused(page)).toBe("mouth");
  // Home has read the game, Kiln and the profile (the controls under Play exist): the pad has somewhere to go
  await expect(page.getByTestId("deck-profile")).toBeVisible();
}

/** How far the ring is from the focused control's box grown by 3 px (its largest edge error, px); null: no ring shown. */
const ringError = (page: Page) => page.evaluate(() => {
  const ring = document.querySelector<HTMLElement>(".deck-focus-ring");
  const a = document.activeElement as HTMLElement | null;
  if (!ring || !a || a === document.body || ring.hasAttribute("data-hidden")) return null;
  const r = ring.getBoundingClientRect(), e = a.getBoundingClientRect();
  return Math.max(Math.abs(r.left - (e.left - 3)), Math.abs(r.top - (e.top - 3)), Math.abs(r.right - (e.right + 3)), Math.abs(r.bottom - (e.bottom + 3)));
});
const ringFits = async (page: Page) => expect.poll(() => ringError(page), { timeout: 5_000 }).toBeLessThan(1.5);

/** The pill's box against the current tab's (largest edge error, px); null: no pill shown. */
const pillError = (page: Page) => page.evaluate(() => {
  const p = document.querySelector<HTMLElement>(".deck-tab-pill");
  const on = document.querySelector<HTMLElement>(".deck-tab.on");
  if (!p || !on || getComputedStyle(p).opacity === "0") return null;
  const a = p.getBoundingClientRect(), b = on.getBoundingClientRect();
  return Math.max(Math.abs(a.left - b.left), Math.abs(a.right - b.right), Math.abs(a.top - b.top), Math.abs(a.bottom - b.bottom));
});

/** Infinite animations running on the page (loops), named. */
const loops = (page: Page) => page.evaluate(() => document.getAnimations()
  .filter((a) => a.playState === "running" && a.effect?.getComputedTiming().endTime === Infinity)
  .map((a) => `${(a as CSSAnimation).animationName ?? a.id} on ${((a.effect as KeyframeEffect | null)?.target as Element | null)?.getAttribute("class") ?? "?"}`));

/** Running animations on the page: CSS animations, transitions and WAAPI ones, named. */
const running = (page: Page) => page.evaluate(() => document.getAnimations().filter((a) => a.playState === "running").map((a) => {
  const t = (a.effect as KeyframeEffect | null)?.target as Element | null;
  const name = (a as CSSAnimation).animationName ?? (a as CSSTransition).transitionProperty ?? a.id;
  return `${name || "?"} on ${t?.getAttribute("class") ?? t?.tagName ?? "?"}`;
}));

test.describe("the focus ring", () => {
  test("follows gamepad and keyboard focus on Home and Mods, traveling within a screen and appearing in place on a new one", async ({ page }) => {
    await record(page);
    await openDeck(page);
    const deck = page.locator(".deck");
    await expect(deck).toHaveAttribute("data-focus-ring", "");
    await expect(deck).not.toHaveAttribute("data-window-blurred", /.*/);
    await expect(page.locator(".deck-focus-ring")).toHaveCount(1);
    await ringFits(page);
    // the ring is the focus mark: the control's own outline steps aside
    expect(await page.evaluate(() => getComputedStyle(document.activeElement as Element).outlineStyle)).toBe("none");

    // the D-pad: the ring travels (FLIP, 140 ms) to the next control
    const before = (await anims(page, "deck-ring")).length;
    await pad(page, "down");
    await expect.poll(() => focused(page)).not.toBe("mouth");
    await ringFits(page);
    const travels = await anims(page, "deck-ring");
    expect(travels.length).toBeGreaterThan(before);
    const t = travels.at(-1)!;
    expect(t.duration).toBe(140);
    expect(t.easing).toBe("cubic-bezier(.22, 1, .36, 1)");
    expect(t.kf).toMatch(/translate3d\(.*\) scale\(/);

    // the keyboard (Steam Input templates): the same ring
    const id = await focused(page);
    await page.keyboard.press("ArrowUp");
    await expect.poll(() => focused(page)).not.toBe(id);
    await ringFits(page);

    // R1 to Mods: the ring does not fly across from Home's control; it appears on the Mods screen's
    const home = await page.evaluate(() => document.querySelector<HTMLElement>(".deck-focus-ring")!.getBoundingClientRect().toJSON());
    const mark = await page.evaluate(() => performance.now());
    await pad(page, "rb");
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();
    await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('[data-deck-screen="mods"]'))).toBe(true);
    await ringFits(page);
    const across = (await anims(page, "deck-ring")).filter((a) => a.at > mark)
      .map((a) => /translate3d\(([-\d.]+)px, ([-\d.]+)px/.exec(a.kf)).filter((m): m is RegExpExecArray => !!m)
      .filter((m) => Math.abs(Number(m[1]) - home.left) < 2 && Math.abs(Number(m[2]) - home.top) < 2);
    expect(across).toEqual([]);

    // within Mods it travels again, and follows a right-stick scroll at once
    const n = (await anims(page, "deck-ring")).length;
    await pad(page, "down");
    await ringFits(page);
    expect((await anims(page, "deck-ring")).length).toBeGreaterThan(n);
    await page.evaluate(() => (window as unknown as W).__kilnMock.emit("kiln://gamepad", { kind: "axis", axis: "ry", value: 1, device: "event9" }));
    await ringFits(page);
  });

  test("software drawing keeps the plain outline and draws no ring element", async ({ page }) => {
    await openDeck(page, "/?deck=steamdeck&look=new&render=software#/");
    const deck = page.locator(".deck");
    await expect(deck).toHaveAttribute("data-render", "software");
    await expect(deck).not.toHaveAttribute("data-focus-ring", /.*/);
    await expect(page.locator(".deck-focus-ring")).toHaveCount(0);
    expect(await page.evaluate(() => getComputedStyle(document.activeElement as Element).outlineStyle)).toBe("solid");
    // nothing loops without the GPU, the idle hearth's breathing included
    await page.keyboard.press("ArrowDown");
    await expect(page.getByTestId("deck-hearth")).toHaveAttribute("data-heat", "idle");
    await page.waitForTimeout(500);
    expect(await loops(page)).toEqual([]);
  });
});

test.describe("L1 / R1", () => {
  test("the capsule pill slides to the tab and the screen comes in from the shoulder's side", async ({ page }) => {
    await record(page);
    await openDeck(page);
    // the first layout: the pill is on Play, put there without a transition
    await expect.poll(() => pillError(page)).toBeLessThan(1.5);
    await page.waitForTimeout(400);
    expect(await page.evaluate(() => (window as unknown as W).__pillRuns)).toEqual([]);
    await expect(page.locator(".deck-tabs .deck-tab.on")).toHaveCSS("background-image", "none");

    // R1: the pill travels (260 ms spring-soft) and Mods slides in from the right. The frame itself never moves: the
    // screen's overhang while it slides is clipped, not scrolled to (the bars used to jump 8 px and back)
    const shifts = page.evaluate(() => new Promise<number[]>((done) => {
      const deck = document.querySelector<HTMLElement>(".deck")!;
      const logo = document.querySelector<HTMLElement>(".deck-logo")!;
      const x0 = logo.getBoundingClientRect().left;
      const seen: number[] = [];
      const t0 = performance.now();
      const step = () => {
        seen.push(deck.scrollLeft, logo.getBoundingClientRect().left - x0);
        if (performance.now() - t0 < 450) setTimeout(step, 16); else done(seen);
      };
      step();
    }));
    await pad(page, "rb");
    expect((await shifts).every((v) => Math.abs(v) < .5)).toBe(true);
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();
    await expect(page.locator(".deck-main")).toHaveAttribute("data-slide", "next");
    await expect(page.locator(".deck-screen")).toHaveCSS("animation-name", "deck-slide-next");
    await expect(page.locator(".deck-screen")).toHaveCSS("animation-duration", "0.2s");
    expect(await page.evaluate(() => (window as unknown as W).__pillRuns)).toContain("transform");
    await expect(page.locator(".deck-tab-pill")).toHaveCSS("transition-duration", /0\.26s/);
    await expect.poll(() => pillError(page)).toBeLessThan(1.5);

    // L1: back, from the left
    await pad(page, "lb");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await expect(page.locator(".deck-main")).toHaveAttribute("data-slide", "prev");
    await expect(page.locator(".deck-screen")).toHaveCSS("animation-name", "deck-slide-prev");
    await expect.poll(() => pillError(page)).toBeLessThan(1.5);

    // B (not a shoulder): no slide
    await pad(page, "rb");
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();
    await pad(page, "b");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await expect(page.locator(".deck-main")).not.toHaveAttribute("data-slide", /.*/);

    // a resize moves the pill without a transition
    await expect.poll(() => pillError(page)).toBeLessThan(1.5);
    await page.waitForTimeout(400);
    const runs = (await page.evaluate(() => (window as unknown as W).__pillRuns)).length;
    await page.setViewportSize({ width: 1100, height: 700 });
    await expect.poll(() => pillError(page)).toBeLessThan(1.5);
    await page.waitForTimeout(300);
    expect((await page.evaluate(() => (window as unknown as W).__pillRuns)).length).toBe(runs);
  });
});

test.describe("the Deck hearth", () => {
  test("Play's focus warms it to hover; away from Play it idles; a running game cools it", async ({ page }) => {
    await openDeck(page);
    const hearth = page.getByTestId("deck-hearth");
    await expect(hearth).toHaveAttribute("data-heat", "hover");
    await expect(page.locator(".deck-d6-hero .k-d6-arch")).toHaveClass(/heat-hover/);
    await expect(page.locator(".deck-hearth-glow")).toHaveCSS("--hg-o", "0.92");
    // warmer and still while Play has the focus; idle (below) breathes
    await expect.poll(async () => (await loops(page)).some((r) => r.startsWith("deck-hearth-breathe"))).toBe(false);
    await pad(page, "down");
    await expect.poll(() => focused(page)).not.toBe("mouth");
    await expect(hearth).toHaveAttribute("data-heat", "idle");
    await expect(page.locator(".deck-d6-hero .k-d6-arch")).not.toHaveClass(/heat-hover/);
    await expect(page.locator(".deck-hearth-glow")).toHaveCSS("--hg-o", "0.78");
    await expect.poll(async () => (await loops(page)).some((r) => r.startsWith("deck-hearth-breathe"))).toBe(true);
    await pad(page, "up");
    await expect.poll(() => focused(page)).toBe("mouth");
    await expect(hearth).toHaveAttribute("data-heat", "hover");

    // a client game: Play parks (it would not start one) and the hearth follows the game, not the focus
    await page.evaluate(() => (window as unknown as W).__kilnMock.externalStart("client-steam"));
    await expect(page.locator(".deck")).toHaveAttribute("data-game-active", "1", { timeout: 15_000 });
    await expect(hearth).toHaveAttribute("data-heat", /^(flare|embers)$/);
    await expect(page.locator(".deck-hearth-glow")).toHaveCSS("opacity", "0.32", { timeout: 3_000 });
    await page.evaluate(() => (window as unknown as W).__kilnMock.stopGame());
  });
});

test.describe("A / X / Y", () => {
  test("a press sinks the control and flashes its glyph; a disabled action shakes and dims", async ({ page }) => {
    await record(page);
    await openDeck(page);
    // X on Home (Play once): the focused control sinks to .97 in 90 ms, X's glyph flashes .6 → 1 in 120 ms
    await expect(page.locator('.deck-hints [data-hint="x"]')).toBeEnabled();
    await pad(page, "x");
    const pressX = (await anims(page, "deck-press")).filter((a) => a.deckId === "mouth");
    expect(pressX.length).toBeGreaterThan(0);
    expect(pressX[0].duration).toBe(90);
    expect(pressX[0].kf).toContain("scale(0.97)");
    const flashX = (await anims(page, "deck-glyph")).filter((a) => a.hint === "x");
    expect(flashX.length).toBe(1);
    expect(flashX[0].duration).toBe(120);
    expect(JSON.parse(flashX[0].kf)).toEqual([{ opacity: .6 }, { opacity: 1 }]);
    // the dialog it opened; B closes it
    await expect(page.locator(".deck-dialog")).toBeVisible();
    await pad(page, "b");
    await expect(page.locator(".deck-dialog")).toHaveCount(0);
    await expect.poll(() => focused(page)).toBe("mouth");
    // the control comes back up: nothing left holding it down
    await expect.poll(() => page.evaluate(() => getComputedStyle(document.activeElement as Element).transform)).toBe("none");

    // A on Play: the same press and A's glyph, and the hearth's one bellows breath (finite, 420 ms) as the start begins
    await page.evaluate(() => { (window as unknown as W).__anims.length = 0; });
    await pad(page, "a");
    expect((await anims(page, "deck-press")).some((a) => a.deckId === "mouth")).toBe(true);
    expect((await anims(page, "deck-glyph")).some((a) => a.hint === "a")).toBe(true);
    const ignite = await anims(page, "deck-ignite");
    expect(ignite.length).toBe(1);
    expect(ignite[0].duration).toBe(420);

    // the game starts: Play parks; A on it shakes it twice by 3 px and dims A's glyph
    await expect(page.locator(".deck")).toHaveAttribute("data-game-active", "1", { timeout: 15_000 });
    await expect(page.locator('.deck-d6-play[data-deck-id="mouth"]')).toHaveAttribute("aria-disabled", "true");
    await expect.poll(() => focused(page)).toBe("mouth");
    await page.evaluate(() => { (window as unknown as W).__anims.length = 0; });
    await pad(page, "a");
    const shake = (await anims(page, "deck-shake")).filter((a) => a.deckId === "mouth");
    expect(shake.length).toBe(1);
    expect(shake[0].duration).toBeLessThanOrEqual(240);
    expect((JSON.parse(shake[0].kf) as { transform: string }[]).map((k) => k.transform))
      .toEqual(["none", "translateX(-3px)", "translateX(3px)", "translateX(-3px)", "translateX(3px)", "none"]);
    expect((await anims(page, "deck-press")).length).toBe(0);

    // X (Play once) is off mid-game: X shakes the focused control and dims X's glyph instead of running
    await expect(page.locator('.deck-hints [data-hint="x"]')).toBeDisabled();
    await page.evaluate(() => { (window as unknown as W).__anims.length = 0; });
    await pad(page, "x");
    expect((await anims(page, "deck-shake")).length).toBe(1);
    const dim = (await anims(page, "deck-glyph")).filter((a) => a.hint === "x");
    expect(dim.length).toBe(1);
    expect(dim[0].kf).toContain("0.3");
    await expect(page.locator(".deck-dialog")).toHaveCount(0);

    // a profile that cannot load mid-game stays on the pad's path, parked: A shakes it
    const parked = page.locator('.deck-d6-profile-seg[aria-disabled="true"]').first();
    if (await parked.count()) {
      await parked.focus();
      await page.evaluate(() => { (window as unknown as W).__anims.length = 0; });
      await pad(page, "a");
      expect((await anims(page, "deck-shake")).length).toBe(1);
      await expect(page.locator(".deck-dialog")).toHaveCount(0);
    }
    await page.evaluate(() => (window as unknown as W).__kilnMock.stopGame());
  });
});

test.describe("the envelope", () => {
  test("reduced motion: the ring jumps, screens do not slide, nothing presses or shakes", async ({ page }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    await record(page);
    await openDeck(page);
    await ringFits(page);
    await pad(page, "down");
    await ringFits(page);
    await pad(page, "up");
    await ringFits(page);
    expect(await anims(page, "deck-ring")).toEqual([]);
    await pad(page, "rb");
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();
    await expect(page.locator(".deck-screen")).toHaveCSS("animation-name", "none");
    await expect(page.locator(".deck-tab-pill")).toHaveCSS("transition-duration", "0s");
    expect(await anims(page, "deck-ring")).toEqual([]);
    await pad(page, "lb");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    await page.locator('.deck-d6-play[data-deck-id="mouth"]').focus();
    await pad(page, "x");
    expect(await anims(page, "deck-press")).toEqual([]);
    await pad(page, "b");
    await page.evaluate(() => (window as unknown as W).__kilnMock.externalStart("client-steam"));
    await expect(page.locator(".deck")).toHaveAttribute("data-game-active", "1", { timeout: 15_000 });
    await page.locator('.deck-d6-play[data-deck-id="mouth"]').focus();
    await pad(page, "a");
    expect(await anims(page, "deck-shake")).toEqual([]);
    // the glyph's opacity cue stays, at its shortest
    const dims = (await anims(page, "deck-glyph")).filter((a) => a.hint === "a");
    expect(dims.every((a) => (a.duration ?? 0) <= 120)).toBe(true);
    await page.evaluate(() => (window as unknown as W).__kilnMock.stopGame());
  });

  test("1 s after a client game starts nothing on the Deck animates, and the running clock schedules no frame work", async ({ page }) => {
    await record(page);
    await openDeck(page);
    // the idle hearth breathes beforehand (the one loop)
    await pad(page, "down");
    await expect.poll(async () => (await loops(page)).some((r) => r.startsWith("deck-hearth-breathe"))).toBe(true);
    await page.evaluate(() => (window as unknown as W).__kilnMock.externalStart("client-steam"));
    await expect(page.locator(".deck")).toHaveAttribute("data-game-active", "1", { timeout: 15_000 });
    await page.waitForTimeout(1_000);
    expect(await running(page)).toEqual([]);
    // the ring is still the focus mark, and jumps rather than travels
    await ringFits(page);
    await expect(page.locator(".deck-focus-ring")).toHaveCSS("transition-duration", "0s");
    const travels = (await anims(page, "deck-ring")).length;
    await pad(page, "up");
    await ringFits(page);
    expect((await anims(page, "deck-ring")).length).toBe(travels);
    // the pill does not slide either
    await expect(page.locator(".deck-tab-pill")).toHaveCSS("transition-duration", "0s");

    // the clock on Play ticks each second (ElapsedClock: text changed in place), and no animation frame is asked for
    await expect(page.getByTestId("deck-state")).toHaveText(/\d:\d\d/, { timeout: 10_000 });
    await page.evaluate(() => { (window as unknown as W).__raf = 0; });
    const t0 = await page.getByTestId("deck-state").textContent();
    await page.waitForTimeout(2_500);
    expect(await page.getByTestId("deck-state").textContent()).not.toBe(t0);
    expect(await page.evaluate(() => (window as unknown as W).__raf)).toBe(0);
    expect(await loops(page)).toEqual([]);
    await page.evaluate(() => (window as unknown as W).__kilnMock.stopGame());
  });
});

// 0.2.0-dev.33.12 Launcher Refresh, Round 3 (§3.5, Appendix A): the performance and safety envelope of Hearth Dusk's
// motion, in the browser mock (?look=new). Every round runs it:
//   (a) the idle Play page, focused, 5 s: ≤3 running infinite animations, no requestAnimationFrame callbacks after load;
//   (b) a client game (data-game-active): no running animation 1 s in, and no WebGL context, live or ever;
//   (c) the window in the background (data-window-blurred, from useWindowActive) 1 s: no infinite animation runs;
//   (d) reduced motion: no animation longer than 120 ms, Play hovered and pressed, Mods, a menu and the palette;
//   (e) drawing without the GPU (data-render="software"): no SVG filter, no backdrop-filter;
//   (f) the 1 Hz clock re-renders ElapsedClock alone (React's commits over 3 s: ≤ 4 outside it, none of them the tick's).
import { expect, test, type Page } from "@playwright/test";

type Mock = Record<string, (...args: unknown[]) => unknown>;
const mock = <T = unknown>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const) as Promise<T>;

interface Probe {
  /** requestAnimationFrame callbacks run so far. */
  rafs: number;
  /** Every WebGL context asked for, on any canvas (Hearth Dusk asks for none, not even the render report's probe). */
  gl: { cls: string; ctx: WebGLRenderingContext | WebGL2RenderingContext }[];
}

/** Counts rAF callbacks and WebGL contexts from the first script on. */
async function installProbe(page: Page) {
  await page.addInitScript(() => {
    const probe: Probe = { rafs: 0, gl: [] };
    (window as unknown as { __perf: Probe }).__perf = probe;
    const raf = window.requestAnimationFrame.bind(window);
    window.requestAnimationFrame = (cb: FrameRequestCallback) => raf((t) => { probe.rafs += 1; cb(t); });
    const orig = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, type: string, ...rest: unknown[]) {
      const ctx = orig.apply(this, [type, ...rest] as Parameters<typeof orig>);
      if (ctx && /webgl/i.test(type)) probe.gl.push({ cls: this.className || "(no class)", ctx: ctx as WebGLRenderingContext });
      return ctx;
    } as typeof orig;
  });
}

const rafs = (page: Page) => page.evaluate(() => (window as unknown as { __perf: Probe }).__perf.rafs);
const liveGl = (page: Page) => page.evaluate(() => (window as unknown as { __perf: Probe }).__perf.gl.map((g) => `${g.cls}${g.ctx.isContextLost() ? " (lost)" : ""}`));

/** The running animations (CSS animations, transitions and WAAPI), described for a failure message. */
const running = (page: Page, infiniteOnly: boolean) => page.evaluate((inf) => document.getAnimations()
  .filter((a) => a.playState === "running" && (!inf || a.effect?.getComputedTiming().iterations === Infinity))
  .map((a) => {
    const t = (a.effect as KeyframeEffect | null)?.target as Element | null;
    const name = (a as CSSAnimation).animationName ?? (a as CSSTransition).transitionProperty ?? "waapi";
    return `${name} on ${t ? t.tagName.toLowerCase() + (t.className && typeof t.className === "string" ? "." + t.className.trim().split(/\s+/).join(".") : "") : "?"}`;
  }), infiniteOnly);

async function hearthDusk(page: Page, query = "", route = "/") {
  await page.goto(`/?look=new${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await expect(page.locator("html")).toHaveAttribute("data-look", "new");
}

async function playReady(page: Page, query = "") {
  await hearthDusk(page, query);
  await expect(page.locator(".k-d6-play")).toBeEnabled({ timeout: 10_000 });
  await expect(page.locator(".k-d6-arch")).toHaveAttribute("data-pose", "idle");
}

test.describe("Hearth Dusk's motion envelope", () => {
  test("(a) the idle Play page, focused: at most 3 infinite animations and no rAF loop", async ({ page }) => {
    await installProbe(page);
    await playReady(page);
    const app = page.locator(".k-app");
    // focused and visible: motion is allowed, so the bound is a real one
    await expect(app).not.toHaveAttribute("data-window-blurred", /.*/);
    expect(await page.evaluate(() => document.hasFocus() && !document.hidden)).toBe(true);
    // the one frame sample of the render report (1.5 s after Play shows, 2 s long) ends first: that is "load"
    await page.waitForTimeout(4_500);
    const before = await rafs(page);
    let most: string[] = [];
    for (let i = 0; i < 5; i++) {
      await page.waitForTimeout(1_000);
      const now = await running(page, true);
      if (now.length > most.length) most = now;
    }
    expect(await rafs(page), "requestAnimationFrame callbacks in 5 idle seconds").toBe(before);
    expect(most.length, most.join("\n")).toBeLessThanOrEqual(3);
    // ... and the hearth is alive (the breath and the convection), not merely stopped
    expect(most.length, "the hearth's own loops").toBeGreaterThan(0);
  });

  test("(b) a client game: no running animation after 1 s and no WebGL context, live or ever", async ({ page }) => {
    await installProbe(page);
    await playReady(page);
    // the render report's facts go out 1 s after the shell is ready: in Hearth Dusk they ask WebGL nothing
    await page.waitForTimeout(1_500);
    await mock(page, "externalStart", "client-steam");
    await expect(page.locator(".k-app")).toHaveAttribute("data-game-active", /.*/, { timeout: 15_000 });
    await page.waitForTimeout(1_000);
    expect(await running(page, false)).toEqual([]);
    // still none a moment later (nothing restarts under the game)
    await page.waitForTimeout(1_000);
    expect(await running(page, false)).toEqual([]);
    expect(await liveGl(page)).toEqual([]);
    expect(await page.locator("canvas.k-stage-gl, canvas.deck-fire-gl").count()).toBe(0);
    // the hearth stands static: cooled to .32 once the game runs (a start still under way holds its flare, .6)
    const arch = page.locator(".k-d6-arch");
    const pose = await arch.getAttribute("data-pose");
    const glow = await arch.locator(".k-arch-glow").evaluate((el) => Number(getComputedStyle(el).opacity));
    expect(glow, `pose ${pose}`).toBeCloseTo(pose === "flare-hold" ? .6 : pose === "unlit" ? 0 : .32, 2);
  });

  test("(c) the window in the background: no infinite animation runs, and they come back with the focus", async ({ page }) => {
    await playReady(page);
    expect((await running(page, true)).length).toBeGreaterThan(0);
    await page.evaluate(() => {
      Object.defineProperty(document, "hasFocus", { value: () => false, configurable: true });
      window.dispatchEvent(new Event("blur"));
    });
    await expect(page.locator(".k-app")).toHaveAttribute("data-window-blurred", /.*/);
    await page.waitForTimeout(1_000);
    expect(await running(page, true)).toEqual([]);
    await page.evaluate(() => {
      delete (document as unknown as { hasFocus?: unknown }).hasFocus;
      window.dispatchEvent(new Event("focus"));
    });
    await expect(page.locator(".k-app")).not.toHaveAttribute("data-window-blurred", /.*/);
    await expect.poll(async () => (await running(page, true)).length).toBeGreaterThan(0);
  });

  test("(d) reduced motion: no animation longer than 120 ms anywhere", async ({ page }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    // every animation that exists at any moment (sampled every 30 ms: one longer than 120 ms is always seen)
    await page.addInitScript(() => {
      const seen = new Set<string>();
      (window as unknown as { __long: Set<string> }).__long = seen;
      const look = () => {
        for (const a of document.getAnimations()) {
          const d = Number(a.effect?.getComputedTiming().duration ?? 0);
          if (d > 120) {
            const t = (a.effect as KeyframeEffect | null)?.target as Element | null;
            seen.add(`${(a as CSSAnimation).animationName ?? (a as CSSTransition).transitionProperty ?? "waapi"} ${d}ms on ${t?.className ?? "?"}`);
          }
        }
      };
      setInterval(look, 30);
    });
    await playReady(page);
    const play = page.locator(".k-d6-play");
    await play.hover();
    await page.mouse.down();
    await page.waitForTimeout(150);
    await page.mouse.up();
    await page.mouse.move(5, 5);
    // the Mods page (the loadout's entrance, the chips), a menu, the palette
    await page.goto("/?look=new#/mods");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    await expect(page.locator(".k-d6-load li.k-mod").first()).toBeVisible({ timeout: 10_000 });
    await page.keyboard.press("Control+k");
    await expect(page.getByTestId("command-palette")).toBeVisible();
    await page.keyboard.press("ArrowDown");
    await page.keyboard.press("Escape");
    await page.waitForTimeout(300);
    expect([...await page.evaluate(() => [...(window as unknown as { __long: Set<string> }).__long])]).toEqual([]);
  });

  test("(e) drawing without the GPU: no SVG filter and no backdrop-filter, the palette open too", async ({ page }) => {
    await playReady(page, "&render=software");
    await expect(page.locator(".k-app")).toHaveAttribute("data-render", "software");
    const filters = () => page.evaluate(() => {
      const bad: string[] = [];
      if (document.querySelectorAll("filter, feTurbulence, feGaussianBlur").length) bad.push("an SVG <filter> element");
      for (const el of document.querySelectorAll("*")) {
        for (const pseudo of [null, "::before", "::after"]) {
          const cs = getComputedStyle(el, pseudo);
          const name = `${el.tagName.toLowerCase()}.${typeof el.className === "string" ? el.className : ""}${pseudo ?? ""}`;
          if (cs.backdropFilter && cs.backdropFilter !== "none") bad.push(`backdrop-filter on ${name}`);
          if (cs.filter.includes("url(")) bad.push(`SVG filter on ${name}`);
        }
      }
      return bad;
    });
    expect(await filters()).toEqual([]);
    await page.keyboard.press("Control+k");
    await expect(page.getByTestId("command-palette")).toBeVisible();
    await page.waitForTimeout(250);
    expect(await filters()).toEqual([]);
  });

  test("(f) while a game runs the 1 Hz clock re-renders ElapsedClock alone", async ({ page }) => {
    // the dev build's React reports every commit to the DevTools hook (React Refresh's own hook is chained to it)
    await page.addInitScript(() => {
      const w = window as unknown as { __REACT_DEVTOOLS_GLOBAL_HOOK__?: Record<string, unknown> };
      if (w.__REACT_DEVTOOLS_GLOBAL_HOOK__) return;
      let next = 1;
      const renderers = new Map();
      w.__REACT_DEVTOOLS_GLOBAL_HOOK__ = {
        renderers, supportsFiber: true, isDisabled: false,
        inject(r: unknown) { const id = next++; renderers.set(id, r); return id; },
        onScheduleFiberRoot() {}, onCommitFiberRoot() {}, onCommitFiberUnmount() {}, onPostCommitFiberRoot() {}, checkDCE() {},
      };
    });
    await playReady(page);
    await mock(page, "externalStart", "client-steam");
    await expect(page.locator(".k-app")).toHaveAttribute("data-game-active", /.*/, { timeout: 15_000 });
    // the start settles (the mock's boot report comes 2.6 s in)
    await page.waitForTimeout(4_000);
    await page.evaluate(() => {
      type Fiber = { tag: number; type: unknown; elementType: unknown; flags: number; alternate: Fiber | null; child: Fiber | null; sibling: Fiber | null };
      const nameOf = (f: Fiber): string => {
        const t = (f.tag === 14 ? (f.type as { type?: unknown }).type : f.type) as { displayName?: string; name?: string; render?: { name?: string } } | null;
        return t?.displayName || t?.name || t?.render?.name || "(anonymous)";
      };
      // components that ran in this commit: mounted now, or did work (PerformedWork); a bailed-out subtree is skipped
      const rendered = (root: Fiber) => {
        const out: string[] = [];
        const walk = (f: Fiber | null) => {
          for (; f; f = f.sibling) {
            if ([0, 1, 11, 14, 15].includes(f.tag) && (!f.alternate || (f.flags & 1) === 1)) out.push(nameOf(f));
            if (f.alternate && f.child === f.alternate.child) continue;
            walk(f.child);
          }
        };
        walk(root);
        return out;
      };
      const log: string[][] = [];
      (window as unknown as { __commits: string[][] }).__commits = log;
      const hook = (window as unknown as { __REACT_DEVTOOLS_GLOBAL_HOOK__: { onCommitFiberRoot: (...a: unknown[]) => unknown } }).__REACT_DEVTOOLS_GLOBAL_HOOK__;
      const prev = hook.onCommitFiberRoot;
      hook.onCommitFiberRoot = function (this: unknown, ...a: unknown[]) {
        try { log.push(rendered((a[1] as { current: Fiber }).current)); } catch { log.push(["(unreadable)"]); }
        return prev.apply(this, a);
      };
    });
    await page.waitForTimeout(3_000);
    const commits = await page.evaluate(() => (window as unknown as { __commits: string[][] }).__commits);
    const ticks = commits.filter((c) => c.includes("ElapsedClock"));
    const outside = commits.filter((c) => c.some((n) => n !== "ElapsedClock"));
    expect(ticks.length, "the clock ticks while the game runs").toBeGreaterThanOrEqual(2);
    for (const t of ticks) expect(t.filter((n) => n !== "ElapsedClock"), "a tick renders the clock alone").toEqual([]);
    expect(outside.length, JSON.stringify(outside)).toBeLessThanOrEqual(4);
  });
});

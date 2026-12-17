// KR-PQ84: WebGL "Animated fire" teardown while a game starts or runs (desktop Stage.tsx and Deck deck/Fire.tsx),
// pre-handoff ordering before launch_begin / launch_play, clean restore after preflight cancel/error and after game
// exit + ~3 s grace, festive mantel stillness during runs, and pageHidden (tray/minimized) pause + resume.
import { expect, test, type Page } from "@playwright/test";

test.use({ viewport: { width: 1280, height: 800 } });

interface LoseRecord {
  className: string;
  callsAtLose: string[];
}

interface FireProbe {
  canvases: HTMLCanvasElement[];
  loses: LoseRecord[];
  draws: number;
  contexts: string[];
  festSets: number;
}

async function installFireProbe(page: Page) {
  await page.addInitScript(() => {
    const w = window as unknown as { __fireProbe: FireProbe };
    const probe: FireProbe = { canvases: [], loses: [], draws: 0, contexts: [], festSets: 0 };
    w.__fireProbe = probe;

    const origGetContext = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, type: string, ...rest: unknown[]) {
      const ctx = origGetContext.apply(this, [type, ...rest] as Parameters<typeof origGetContext>);
      if (ctx && (type === "webgl" || type === "experimental-webgl") && (this.className === "k-stage-gl" || this.className === "deck-fire-gl")) {
        probe.canvases.push(this);
        probe.contexts.push(this.className);
        const gl = ctx as WebGLRenderingContext;
        const origGetExt = gl.getExtension.bind(gl);
        const canvas = this;
        gl.getExtension = ((name: string) => {
          const ext = origGetExt(name);
          if (name === "WEBGL_lose_context" && ext) {
            const loseExt = ext as WEBGL_lose_context;
            const origLose = loseExt.loseContext.bind(loseExt);
            return {
              restoreContext: loseExt.restoreContext.bind(loseExt),
              loseContext: () => {
                const mock = (window as unknown as { __kilnMock?: { calls?: () => string[] } }).__kilnMock;
                const calls = mock?.calls?.() ?? [];
                probe.loses.push({
                  className: canvas.className,
                  callsAtLose: calls.filter((c) => c === "launch_begin" || c === "launch_play"),
                });
                origLose();
              },
            };
          }
          return ext;
        }) as WebGLRenderingContext["getExtension"];
      }
      return ctx;
    } as typeof origGetContext;

    const origDraw = WebGLRenderingContext.prototype.drawArrays;
    WebGLRenderingContext.prototype.drawArrays = function (this: WebGLRenderingContext, ...args: Parameters<typeof origDraw>) {
      probe.draws += 1;
      return origDraw.apply(this, args);
    };

    const origSetAttr = Element.prototype.setAttribute;
    Element.prototype.setAttribute = function (this: Element, name: string, value: string) {
      if (this instanceof SVGElement && this.closest(".k-fest-mantel, .k-fest-rim")) probe.festSets += 1;
      return origSetAttr.call(this, name, value);
    };
  });
}

const hasWebGl = (page: Page) => page.evaluate(() => !!document.createElement("canvas").getContext("webgl"));

const readProbe = (page: Page) =>
  page.evaluate(() => {
    const p = (window as unknown as { __fireProbe: FireProbe }).__fireProbe;
    return {
      canvasCount: p.canvases.length,
      canvasSizes: p.canvases.map((c) => ({ cls: c.className, w: c.width, h: c.height, connected: c.isConnected })),
      loses: p.loses.slice(),
      draws: p.draws,
      contexts: p.contexts.slice(),
      festSets: p.festSets,
    };
  });

type Mock = Record<string, (...args: unknown[]) => unknown>;
const mock = <T = unknown>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const) as Promise<T>;

async function openDesktop(page: Page, query = "", route = "/") {
  await page.goto(`/${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
}

test("Play tears down Stage WebGL (loseContext + 1x1 + unmount) BEFORE launch_begin/launch_play, with zero layout jump, and restores across repeated cycles", async ({ page }) => {
  const warnings: string[] = [];
  page.on("console", (m) => { if (m.type() === "warning") warnings.push(m.text()); });

  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toBeVisible();
  const doorBefore = (await page.locator(".k-door").boundingBox())!;

  for (const cycle of [1, 2]) {
    const before = await readProbe(page);
    const gate = `begin-${cycle}`;
    await mock(page, "planCommand", "launch_begin", { gate });

    // Press Play: launch_begin is gated, so we can assert teardown completed BEFORE launch_begin finishes or launch_play runs.
    await page.locator(".k-door").click();
    await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length).toBe(cycle);

    const atGate = await readProbe(page);
    expect(atGate.loses.length).toBeGreaterThan(before.loses.length);
    const latestLose = atGate.loses.at(-1)!;
    expect(latestLose.className).toBe("k-stage-gl");
    // Intentional loseContext() fired BEFORE this cycle's launch_begin / launch_play ran!
    expect(latestLose.callsAtLose.filter((c) => c === "launch_begin").length).toBe(cycle - 1);
    expect(latestLose.callsAtLose.filter((c) => c === "launch_play").length).toBe(cycle - 1);

    // Canvas was shrunk to 1x1 and detached; data-gl was removed; Play mouth kept its exact position.
    const latestCanvas = atGate.canvasSizes.at(-1)!;
    expect(latestCanvas).toEqual({ cls: "k-stage-gl", w: 1, h: 1, connected: false });
    await expect(app).not.toHaveAttribute("data-gl", "1");
    await expect(page.locator(".k-stage-gl")).toHaveCount(0);
    const doorAfter = (await page.locator(".k-door").boundingBox())!;
    expect(Math.abs(doorAfter.x - doorBefore.x)).toBeLessThan(2);
    expect(Math.abs(doorAfter.y - doorBefore.y)).toBeLessThan(2);
    expect(Math.abs(doorAfter.width - doorBefore.width)).toBeLessThan(2);
    expect(Math.abs(doorAfter.height - doorBefore.height)).toBeLessThan(2);

    // Let the launch proceed and run.
    await mock(page, "openGate", gate);
    await expect.poll(() => mock<boolean>(page, "gameRunning")).toBe(true);
    const runningDraws = (await readProbe(page)).draws;
    await page.waitForTimeout(500);
    expect((await readProbe(page)).draws).toBe(runningDraws);
    await expect(app).not.toHaveAttribute("data-gl", "1");

    // Stop the game: stays off during ~3 s grace, then remounts cleanly.
    await mock(page, "stopGame");
    await page.waitForTimeout(1000);
    await expect(app).not.toHaveAttribute("data-gl", "1");

    await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
    await expect(page.locator(".k-stage-gl")).toBeVisible();
    const afterRestoreDraws = (await readProbe(page)).draws;
    await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(afterRestoreDraws + 2);
  }

  // Intentional teardown must NEVER log a spurious "context lost" warning.
  expect(warnings.filter((w) => w.includes("context lost"))).toEqual([]);
});

test("preflight cancel and launch error restore the fire cleanly (never stuck off)", async ({ page }) => {
  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");

  // 1. Cancel in preflight warning dialog restores the fire promptly.
  await mock(page, "setStartWarnings", [{
    kind: "package-skipped", code: "dependency-skipped", message: "mod needs dep", severity: "warning",
    package: { id: "needy", version: "1.0.0", root: "mods/needy", saveSensitive: false, data: false, lua: true, dlls: [],
      reasons: [{ code: "dependency-skipped", message: "needs dep", severity: "warning" }] },
  }], []);
  await page.locator(".k-door").click();
  const dialog = page.getByRole("dialog", { name: "Some mods will not run this start" });
  await expect(dialog).toBeVisible();
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);

  await dialog.getByTestId("sfi-warning-cancel").click();
  await expect(dialog).toHaveCount(0);
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 3_000 });
  await expect(page.locator(".k-stage-gl")).toBeVisible();

  // Clear warnings and simulate an IPC error on launch_play.
  await mock(page, "setStartWarnings", [], []);
  await mock(page, "planCommand", "launch_play", { error: { code: "io", message: "simulated launch error" } });
  await page.locator(".k-door").click();
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 3_000 });
  const d0 = (await readProbe(page)).draws;
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(d0 + 2);
});

test("external Steam start (even on a secondary client install) tears down fire + stops festive mantel mutations, and restores after 3 s grace without thrashing", async ({ page }) => {
  await installFireProbe(page);
  await openDesktop(page, "?theme=festive");
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-fest-mantel").first()).toBeVisible();

  // Confirm festive mantel is animating before game start.
  const f0 = (await readProbe(page)).festSets;
  await expect.poll(async () => (await readProbe(page)).festSets).toBeGreaterThan(f0 + 5);

  // Add a second (non-selected) client install and start it externally from Steam.
  const otherId = await mock<string>(page, "addSfGame", "/alt/Steam/Enshrouded");
  const losesBefore = (await readProbe(page)).loses.length;
  await mock(page, "externalStart", otherId);

  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);
  const afterStart = await readProbe(page);
  expect(afterStart.loses.length).toBeGreaterThan(losesBefore);
  expect(afterStart.canvasSizes.at(-1)).toEqual({ cls: "k-stage-gl", w: 1, h: 1, connected: false });

  // Zero WebGL draws and zero festive DOM/SVG mutations while the game runs.
  await page.waitForTimeout(250);
  const mid = await readProbe(page);
  await page.waitForTimeout(750);
  const mid2 = await readProbe(page);
  expect(mid2.draws).toBe(mid.draws);
  expect(mid2.festSets).toBe(mid.festSets);

  // Stop -> brief restart inside the 3 s grace window -> stop again: zero WebGL context thrash in between!
  const contextsDuringRun = mid2.contexts.length;
  await mock(page, "stopGame", otherId);
  await page.waitForTimeout(800);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await mock(page, "externalStart", otherId);
  await page.waitForTimeout(300);
  expect((await readProbe(page)).contexts.length).toBe(contextsDuringRun);

  await mock(page, "stopGame", otherId);
  await page.waitForTimeout(1000);
  await expect(app).not.toHaveAttribute("data-gl", "1");

  // After the ~3 s grace window: Stage remounts and festive mantel resumes smoothly!
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await expect(page.locator(".k-stage-gl")).toBeVisible();
  const afterRestore = await readProbe(page);
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(afterRestore.draws + 2);
  await expect.poll(async () => (await readProbe(page)).festSets).toBeGreaterThan(afterRestore.festSets + 5);
});

test("Deck mode (deck/Fire.tsx) performs loseContext + 1x1 teardown before launch_begin and restores after exit grace", async ({ page }) => {
  const warnings: string[] = [];
  page.on("console", (m) => { if (m.type() === "warning") warnings.push(m.text()); });

  await installFireProbe(page);
  await page.goto("/?deck=steamdeck#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const deck = page.locator(".deck");
  await expect(deck).toHaveAttribute("data-gl", "1");
  await expect(page.locator(".deck-fire-gl")).toBeVisible();

  const before = await readProbe(page);
  await mock(page, "planCommand", "launch_begin", { gate: "deck-begin" });

  await page.locator(".deck-mouth").click();
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length).toBe(1);

  const atGate = await readProbe(page);
  expect(atGate.loses.length).toBeGreaterThan(before.loses.length);
  const latestLose = atGate.loses.at(-1)!;
  expect(latestLose.className).toBe("deck-fire-gl");
  expect(latestLose.callsAtLose).toEqual([]);
  expect(atGate.canvasSizes.at(-1)).toEqual({ cls: "deck-fire-gl", w: 1, h: 1, connected: false });
  await expect(deck).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".deck-fire-gl")).toHaveCount(0);
  await expect(page.locator(".deck-mouth-fire")).toBeVisible();

  await mock(page, "openGate", "deck-begin");
  await expect.poll(() => mock<boolean>(page, "gameRunning")).toBe(true);
  await mock(page, "stopGame");

  await page.waitForTimeout(1000);
  await expect(deck).not.toHaveAttribute("data-gl", "1");

  await expect(deck).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await expect(page.locator(".deck-fire-gl")).toBeVisible();
  const d0 = (await readProbe(page)).draws;
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(d0 + 2);
  expect(warnings.filter((w) => w.includes("context lost"))).toEqual([]);
});

test("pageHidden (kiln://tray hidden/shown) pauses WebGL rendering in Desktop and Deck and resumes cleanly", async ({ page }) => {
  // Desktop Stage
  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  await expect(page.locator(".k-app")).toHaveAttribute("data-gl", "1");
  const dStart = (await readProbe(page)).draws;
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(dStart + 3);

  await mock(page, "emit", "kiln://tray", { kind: "hidden" });
  await page.waitForTimeout(200);
  const hiddenA = (await readProbe(page)).draws;
  await page.waitForTimeout(700);
  expect((await readProbe(page)).draws).toBe(hiddenA);

  await mock(page, "emit", "kiln://tray", { kind: "shown" });
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(hiddenA + 3);

  // Deck Fire
  await page.goto("/?deck=steamdeck#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  await expect(page.locator(".deck")).toHaveAttribute("data-gl", "1");
  const deckStart = (await readProbe(page)).draws;
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(deckStart + 3);

  await mock(page, "emit", "kiln://tray", { kind: "hidden" });
  await page.waitForTimeout(200);
  const deckHiddenA = (await readProbe(page)).draws;
  await page.waitForTimeout(700);
  expect((await readProbe(page)).draws).toBe(deckHiddenA);

  await mock(page, "emit", "kiln://tray", { kind: "shown" });
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(deckHiddenA + 3);
});

// KR-PQ84: WebGL "Animated fire" teardown while a game starts or runs (desktop Stage.tsx and Deck deck/Fire.tsx),
// pre-handoff ordering before launch_begin / launch_play, clean restore after preflight cancel/error and after game
// exit + ~3 s grace, festive mantel stillness during runs, and pageHidden (tray/minimized) pause + resume.
// The WebGL fire is Classic Hearth's own: the mock's player chose Classic (`newLook: false`), so the tests below run there.
// Hearth Dusk, the default look since 0.2.0-dev.33.12, never creates a WebGL context at all (the last test).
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

test("Play tears down Stage WebGL (loseContext + 1x1 + unmount) BEFORE launch_begin/launch_play, with zero layout jump, pauses CSS flare animation, and restores across repeated cycles", async ({ page }) => {
  const warnings: string[] = [];
  const errors: string[] = [];
  page.on("console", (m) => {
    if (m.type() === "warning") warnings.push(m.text());
    if (m.type() === "error") errors.push(m.text());
  });

  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");
  await expect(app).not.toHaveAttribute("data-game-active", "1");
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

    // Canvas was shrunk to 1x1 and detached; data-gl was removed; data-game-active paused .k-door-fire animation; Play mouth kept its exact position.
    const latestCanvas = atGate.canvasSizes.at(-1)!;
    expect(latestCanvas).toEqual({ cls: "k-stage-gl", w: 1, h: 1, connected: false });
    await expect(app).not.toHaveAttribute("data-gl", "1");
    await expect(app).toHaveAttribute("data-game-active", "1");
    await expect(page.locator(".k-stage-gl")).toHaveCount(0);
    await expect(page.locator(".k-door-fire")).toHaveCSS("animation-name", "none");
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
    await expect(app).toHaveAttribute("data-game-active", "1");

    // Stop the game: stays off during ~3 s grace, then remounts cleanly.
    await mock(page, "stopGame");
    await page.waitForTimeout(1000);
    await expect(app).not.toHaveAttribute("data-gl", "1");

    await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
    await expect(app).not.toHaveAttribute("data-game-active", "1");
    await expect(page.locator(".k-stage-gl")).toBeVisible();
    const afterRestoreDraws = (await readProbe(page)).draws;
    await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(afterRestoreDraws + 2);
  }

  // Intentional teardown must NEVER log a spurious "context lost" warning or React flushSync/lifecycle error.
  expect(warnings.filter((w) => w.includes("context lost"))).toEqual([]);
  expect(errors).toEqual([]);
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

test("Deck mode (deck/Fire.tsx) performs loseContext + 1x1 teardown before launch_begin, pauses CSS mouth animation, and restores after exit grace", async ({ page }) => {
  const warnings: string[] = [];
  const errors: string[] = [];
  page.on("console", (m) => {
    if (m.type() === "warning") warnings.push(m.text());
    if (m.type() === "error") errors.push(m.text());
  });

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
  await expect(deck).toHaveAttribute("data-game-active", "1");
  await expect(page.locator(".deck-fire-gl")).toHaveCount(0);
  await expect(page.locator(".deck-mouth-fire")).toBeVisible();
  await expect(page.locator(".deck-mouth-fire")).toHaveCSS("animation-name", "none");

  await mock(page, "openGate", "deck-begin");
  await expect.poll(() => mock<boolean>(page, "gameRunning")).toBe(true);
  await mock(page, "stopGame");

  await page.waitForTimeout(1000);
  await expect(deck).not.toHaveAttribute("data-gl", "1");

  await expect(deck).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await expect(deck).not.toHaveAttribute("data-game-active", "1");
  await expect(page.locator(".deck-fire-gl")).toBeVisible();
  const d0 = (await readProbe(page)).draws;
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(d0 + 2);
  expect(warnings.filter((w) => w.includes("context lost"))).toEqual([]);
  expect(errors).toEqual([]);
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

test("survives 12 consecutive teardown/restore cycles without exhausting WebGL contexts or logging context-lost warnings", async ({ page }) => {
  const warnings: string[] = [];
  const errors: string[] = [];
  page.on("console", (m) => {
    if (m.type() === "warning") warnings.push(m.text());
    if (m.type() === "error") errors.push(m.text());
  });

  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");

  for (let i = 1; i <= 12; i += 1) {
    const before = await readProbe(page);
    await mock(page, "planCommand", "launch_play", { error: { code: "io", message: `cycle-${i}` } });
    await page.locator(".k-door").click();
    // Wait for teardown to happen and then immediate restore after error.
    await expect.poll(async () => (await readProbe(page)).loses.length).toBeGreaterThan(before.loses.length);
    await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
    await expect(page.locator(".k-stage-gl")).toHaveCount(1);
    // Verify previous canvas was shrunk to 1x1 and detached, and only the current canvas is connected.
    const after = await readProbe(page);
    const connected = after.canvasSizes.filter((c) => c.connected);
    expect(connected).toHaveLength(1);
    const detached = after.canvasSizes.filter((c) => !c.connected);
    for (const c of detached) expect({ w: c.w, h: c.h }).toEqual({ w: 1, h: 1 });
  }

  // Final context still draws frames cleanly after 12 cycles.
  const d0 = (await readProbe(page)).draws;
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(d0 + 2);
  expect(warnings.filter((w) => w.includes("context lost"))).toEqual([]);
  expect(errors).toEqual([]);
});

test("external Steam start while hidden in tray immediately tears down WebGL and restores cleanly on exit + show", async ({ page }) => {
  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");

  // Hide to tray: WebGL pauses while still mounted.
  await mock(page, "emit", "kiln://tray", { kind: "hidden" });
  await page.waitForTimeout(200);
  const beforeStart = await readProbe(page);

  // External Steam start while still hidden in tray: MUST unmount & loseContext immediately!
  await mock(page, "externalStart", "client-steam");
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(app).toHaveAttribute("data-game-active", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);
  const afterStart = await readProbe(page);
  expect(afterStart.loses.length).toBeGreaterThan(beforeStart.loses.length);
  expect(afterStart.canvasSizes.at(-1)).toEqual({ cls: "k-stage-gl", w: 1, h: 1, connected: false });

  // Game stops while still hidden; after grace, show from tray -> fire draws again.
  await mock(page, "stopGame", "client-steam");
  await expect(app).not.toHaveAttribute("data-game-active", "1", { timeout: 5_000 });
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  const drawsHidden = (await readProbe(page)).draws;
  await mock(page, "emit", "kiln://tray", { kind: "shown" });
  await expect.poll(async () => (await readProbe(page)).draws).toBeGreaterThan(drawsHidden + 2);
});

test("dedicated server installs never tear down the fire, and stale game_status replies never stick the fire off or remount mid-run", async ({ page }) => {
  await page.addInitScript(() => {
    const serverInstall = {
      id: "server-local",
      kind: "server",
      path: "/home/player/EnshroudedServer",
      exe: "enshrouded_server.exe",
      appId: 2278520,
      library: null,
      platform: "proton",
      prefix: null,
      buildId: "26404966",
      exeSha256: null,
      steamFlavor: null,
      pathMode: "z",
      source: "manual",
    };
    const clientInstall = {
      id: "client-steam",
      kind: "client",
      path: "/home/player/.local/share/Steam/steamapps/common/Enshrouded",
      exe: "enshrouded.exe",
      appId: 1203620,
      library: "/home/player/.local/share/Steam",
      platform: "proton",
      prefix: "/home/player/.local/share/Steam/steamapps/compatdata/1203620/pfx",
      buildId: "26404966",
      exeSha256: "ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618",
      steamFlavor: "native",
      pathMode: "z",
      source: "steam",
    };
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = {
      game_list: [{ result: [clientInstall, serverInstall] }],
    };
  });

  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");

  // 1. Dedicated server running events on kiln://game must NEVER tear down the fire.
  const losesBeforeServer = (await readProbe(page)).loses.length;
  await mock(page, "emit", "kiln://game", {
    gameId: "server-local",
    kind: "status",
    pid: 9999,
    status: { id: "server-local", running: true, pid: 9999, runtime: { installed: true, modified: [] }, newerMods: [], playOncePending: false, steamUpdating: false },
  });
  await mock(page, "emit", "kiln://game", {
    gameId: "server-local",
    kind: "started",
    pid: 9999,
    status: { id: "server-local", running: true, pid: 9999, runtime: { installed: true, modified: [] }, newerMods: [], playOncePending: false, steamUpdating: false },
  });
  await page.waitForTimeout(300);
  await expect(app).toHaveAttribute("data-gl", "1");
  await expect(app).not.toHaveAttribute("data-game-active", "1");
  expect((await readProbe(page)).loses.length).toBe(losesBeforeServer);

  // 2. Stale game_status { running: true } resolving AFTER stopGame must NOT leave the fire stuck off.
  await mock(page, "externalStart", "client-steam");
  await expect(app).not.toHaveAttribute("data-gl", "1");
  const statusCallsBefore = (await mock<string[]>(page, "calls")).filter((c) => c === "game_status").length;
  await mock(page, "planCommand", "game_status", {
    gate: "stale-running-true",
    result: { id: "client-steam", running: true, pid: 4101, runtime: { installed: true, modified: [] }, newerMods: [], playOncePending: false, steamUpdating: false },
  });
  // Trigger a status refetch while running via a non-stop event, wait for game_status to hit the gate, then stopGame!
  await mock(page, "emit", "kiln://game", { gameId: "client-steam", kind: "boot", pid: 4101, status: null });
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "game_status").length).toBeGreaterThan(statusCallsBefore);
  await mock(page, "stopGame", "client-steam");
  // Now resolve the stale running:true status reply AFTER stopped!
  await mock(page, "openGate", "stale-running-true");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await expect(app).not.toHaveAttribute("data-game-active", "1");

  // 3. Stale game_status { running: false } resolving AFTER externalStart must NOT remount the fire mid-run.
  const statusCallsBefore2 = (await mock<string[]>(page, "calls")).filter((c) => c === "game_status").length;
  await mock(page, "planCommand", "game_status", {
    gate: "stale-running-false",
    result: { id: "client-steam", running: false, pid: null, runtime: { installed: true, modified: [] }, newerMods: [], playOncePending: false, steamUpdating: false },
  });
  await mock(page, "emit", "kiln://game", { gameId: "client-steam", kind: "status", pid: null, status: null });
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "game_status").length).toBeGreaterThan(statusCallsBefore2);
  await mock(page, "externalStart", "client-steam");
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await mock(page, "openGate", "stale-running-false");
  // Wait beyond GAME_EXIT_GRACE_MS (3 s): fire must stay torn down because the game is still running!
  await page.waitForTimeout(3_400);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);
  await mock(page, "stopGame", "client-steam");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
});

test("Just once (Without mods / Vanilla) and ModpackOffer launch tear down WebGL before launch_begin, and toggling Animated fire during run/grace behaves cleanly", async ({ page }) => {
  await installFireProbe(page);
  await openDesktop(page);
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  await expect(app).toHaveAttribute("data-gl", "1");

  // 1. "Just once -> Without mods" tears down WebGL BEFORE launch_begin.
  const beforeNoMods = await readProbe(page);
  await mock(page, "planCommand", "launch_begin", { gate: "nomods-begin" });
  await page.getByRole("button", { name: "Without mods" }).click();
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length).toBe(1);
  const atNoMods = await readProbe(page);
  expect(atNoMods.loses.length).toBeGreaterThan(beforeNoMods.loses.length);
  expect(atNoMods.loses.at(-1)!.callsAtLose).toEqual([]);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await mock(page, "openGate", "nomods-begin");
  await expect.poll(() => mock<boolean>(page, "gameRunning")).toBe(true);

  // 2. Toggle Animated fire OFF in Settings while the game is running: stays off after game stops + grace.
  await page.locator(".k-head-link", { hasText: "Settings" }).click();
  const fireSwitch = page.getByRole("switch", { name: /^Animated fire/ });
  await expect(fireSwitch).toBeChecked();
  await page.getByText("Animated fire", { exact: true }).click();
  await expect(fireSwitch).not.toBeChecked();
  await mock(page, "stopGame", "client-steam");
  await page.waitForTimeout(3_400);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);

  // 3. Start game externally, toggle Animated fire ON while running: MUST NOT mount WebGL until after stop + grace.
  await mock(page, "externalStart", "client-steam");
  await expect(app).toHaveAttribute("data-game-active", "1");
  await page.getByText("Animated fire", { exact: true }).click();
  await expect(fireSwitch).toBeChecked();
  await page.waitForTimeout(300);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);
  await mock(page, "stopGame", "client-steam");
  await page.waitForTimeout(1_000);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await expect(page.locator(".k-stage-gl")).toBeVisible();

  // 4. "Just once -> Vanilla" tears down WebGL BEFORE launch_begin.
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play" }).click();
  await page.getByRole("button", { name: "Vanilla", exact: true }).click();
  const vanillaDlg = page.getByRole("dialog");
  await expect(vanillaDlg).toBeVisible();
  const beforeVanilla = await readProbe(page);
  const beginsBeforeVanilla = (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length;
  await mock(page, "planCommand", "launch_begin", { gate: "vanilla-begin" });
  await vanillaDlg.getByRole("button", { name: "Play vanilla" }).click();
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length).toBe(beginsBeforeVanilla + 1);
  const atVanilla = await readProbe(page);
  expect(atVanilla.loses.length).toBeGreaterThan(beforeVanilla.loses.length);
  expect(atVanilla.loses.at(-1)!.callsAtLose.filter((c) => c === "launch_begin").length).toBe(beginsBeforeVanilla);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await mock(page, "openGate", "vanilla-begin");
  await expect.poll(() => mock<boolean>(page, "gameRunning")).toBe(true);
  await mock(page, "stopGame", "client-steam");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });

  // 5. ModpackOffer Launch tears down WebGL BEFORE launch_begin.
  await page.getByRole("button", { name: "Get modpack" }).click();
  const offer = page.getByRole("dialog");
  await expect(offer).toBeVisible();
  await offer.locator(".k-toggle").click();
  await offer.getByRole("button", { name: "Download and install" }).click();
  const launchBtn = offer.getByRole("button", { name: "Launch" });
  await expect(launchBtn).toBeVisible({ timeout: 10_000 });
  const beforeOffer = await readProbe(page);
  const beginsBeforeOffer = (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length;
  await mock(page, "planCommand", "launch_begin", { gate: "offer-begin" });
  await launchBtn.click();
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "launch_begin").length).toBe(beginsBeforeOffer + 1);
  const atOffer = await readProbe(page);
  expect(atOffer.loses.length).toBeGreaterThan(beforeOffer.loses.length);
  expect(atOffer.loses.at(-1)!.callsAtLose.filter((c) => c === "launch_begin").length).toBe(beginsBeforeOffer);
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await mock(page, "openGate", "offer-begin");
  await expect.poll(() => mock<boolean>(page, "gameRunning")).toBe(true);
  await mock(page, "stopGame", "client-steam");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
});

test("reportFacts defers while game is active at startup, fires once after exit, and never re-fires; stopWaiting racing with game start never calls launch_end or remounts fire", async ({ page }) => {
  await page.addInitScript(() => {
    const runningStatus = {
      id: "client-steam",
      running: true,
      pid: 4242,
      runtime: { installed: true, modified: [] },
      newerMods: [],
      playOncePending: false,
      steamUpdating: false,
    };
    (window as unknown as { __kilnMockPlans: Record<string, unknown[]> }).__kilnMockPlans = {
      game_status: [{ result: runningStatus }],
    };
  });

  await installFireProbe(page);
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  test.skip(!(await hasWebGl(page)), "no WebGL in this browser");

  const app = page.locator(".k-app");
  // Game was already running on startup: fire stays off and reportFacts does NOT probe WebGL while running.
  await expect(app).toHaveAttribute("data-game-active", "1");
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await page.waitForTimeout(1_300);
  const reportsWhileRunning = (await mock<string[]>(page, "calls")).filter((c) => c === "app_render_report").length;
  expect(reportsWhileRunning).toBe(0);

  // Stop the game: after 3 s exit grace + 1 s reportFacts timer, facts report fires ONCE (and frames sample at most once -> <= 2 calls total).
  await mock(page, "stopGame", "client-steam");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "app_render_report").length, { timeout: 5_000 }).toBeGreaterThanOrEqual(1);
  // Let the single frame sample (if running) finish so we can verify zero extra app_render_report calls on later cycles.
  await page.waitForTimeout(4_000);
  const reportsAfterFirstExit = (await mock<string[]>(page, "calls")).filter((c) => c === "app_render_report").length;
  expect(reportsAfterFirstExit).toBeLessThanOrEqual(2);

  // Another start/stop cycle must NEVER re-fire reportFacts (or reportFrames).
  await mock(page, "externalStart", "client-steam");
  await expect(app).toHaveAttribute("data-game-active", "1");
  await mock(page, "stopGame", "client-steam");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
  await page.waitForTimeout(1_500);
  expect((await mock<string[]>(page, "calls")).filter((c) => c === "app_render_report").length).toBe(reportsAfterFirstExit);

  // stopWaiting racing with externalStart: click Stop waiting while its game_status is gated with stale running:false,
  // fire externalStart before the gate opens -> must stay active, never remount WebGL, and never call launch_end!
  await mock(page, "scriptStart", { scale: 0.05, noProcess: true });
  await page.locator(".k-door").click();
  const stopBtn = page.getByRole("button", { name: "Stop waiting" });
  await expect(stopBtn).toBeVisible({ timeout: 15_000 });
  await expect(app).toHaveAttribute("data-game-active", "1");

  const statusBeforeStopWait = (await mock<string[]>(page, "calls")).filter((c) => c === "game_status").length;
  const launchEndBefore = (await mock<string[]>(page, "calls")).filter((c) => c === "launch_end").length;
  await mock(page, "planCommand", "game_status", {
    gate: "stop-wait-race",
    result: { id: "client-steam", running: false, pid: null, runtime: { installed: true, modified: [] }, newerMods: [], playOncePending: false, steamUpdating: false },
  });
  await stopBtn.click();
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "game_status").length).toBeGreaterThan(statusBeforeStopWait);

  // Game starts BEFORE stopWaiting's stale running:false resolves!
  await mock(page, "externalStart", "client-steam");
  await mock(page, "openGate", "stop-wait-race");
  await page.waitForTimeout(400);
  await expect(app).toHaveAttribute("data-game-active", "1");
  await expect(app).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator(".k-stage-gl")).toHaveCount(0);
  expect((await mock<string[]>(page, "calls")).filter((c) => c === "launch_end").length).toBe(launchEndBefore);

  await mock(page, "stopGame", "client-steam");
  await expect(app).toHaveAttribute("data-gl", "1", { timeout: 5_000 });
});

test("Hearth Dusk (the default for a player who never chose) creates no WebGL context on the desktop or the Deck, Play included", async ({ page }) => {
  // every WebGL context the page asks for on a canvas that is drawn (in the page, or classed for it as the fires'
  // are). The render report's one throwaway probe (renderReport.ts webglName: a bare canvas, never in the page,
  // released at once) only reads the renderer's name for launcher.log, in either look, so it is not counted.
  await page.addInitScript(() => {
    const w = window as unknown as { __glContexts: string[] };
    w.__glContexts = [];
    const orig = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, type: string, ...rest: unknown[]) {
      if (/webgl/i.test(type) && (this.isConnected || this.className)) w.__glContexts.push(`${type}:${this.className || "(no class)"}`);
      return orig.apply(this, [type, ...rest] as Parameters<typeof orig>);
    } as typeof orig;
  });
  const contexts = () => page.evaluate(() => (window as unknown as { __glContexts: string[] }).__glContexts.slice());

  // the desktop: never chose (?lookChoice=none), Animated fire on in the file, Animated hearth on
  await page.goto("/?lookChoice=none#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator("html")).toHaveAttribute("data-look", "new");
  const play = page.locator(".k-d6-play");
  await expect(play).toBeEnabled({ timeout: 10_000 });
  await expect(page.locator(".k-app")).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator("canvas.k-stage-gl, canvas.deck-fire-gl")).toHaveCount(0);
  await play.click();
  await expect.poll(async () => (await mock<string[]>(page, "calls")).filter((c) => c === "launch_play").length, { timeout: 10_000 }).toBe(1);
  await page.waitForTimeout(300);
  await expect(page.locator(".k-app")).not.toHaveAttribute("data-gl", "1");
  expect(await contexts()).toEqual([]);

  // the Deck in Hearth Dusk
  await page.goto("/?deck=steamdeck&lookChoice=none#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible({ timeout: 10_000 });
  await expect(page.locator("html")).toHaveAttribute("data-look", "new");
  await page.waitForTimeout(300);
  await expect(page.locator(".deck")).not.toHaveAttribute("data-gl", "1");
  await expect(page.locator("canvas.deck-fire-gl")).toHaveCount(0);
  expect(await contexts()).toEqual([]);
});

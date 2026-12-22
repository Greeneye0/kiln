// All on / All off on the main list (HadToRegister 12-01: "All off (35)" wrapped right above "Add mods", one misclick
// switched every mod off, and the Undo came too late, after "All on" had switched on the mods he kept off): the bulk
// switches live only in the list's More menu, the bar's links never wrap one by one (what does not fit goes into the
// menu, Add mods never), the Undo shows at once right under the bar and only there (HadToRegister 12-01: no toast, its
// button beside Undo is "OK"), it waits for the switch's own save, another profile loaded ends it, and the
// profile keeps the set from before each bulk switch, so "Restore the mod set from before …" works after another bulk
// switch and after a restart. HadToRegister 12-02: Check for updates is the last link to go into the menu (at the window's
// smallest width it stays, with Notes and Last adds beside it), and the More button names the bar links in its menu, with
// a dot; a link that leaves the bar flies into the button and back out (the genie), drawn under the links in their row,
// never as the list opens, never under reduced motion, never twice.
// Browser mock (src/api/mock.ts): "Ember run" loaded, 12 mods on, 15 off.
import { expect, test, type Page } from "@playwright/test";

async function desktop(page: Page, route = "/") {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
type Mods = Record<string, { id: string; enabled: boolean }[]>;
type Prof = { generation: number; mods: Mods; modSets?: { action: string; scope?: string; count?: number; on?: string[]; off?: string[] }[] };
const profile = (page: Page) => api<Prof>(page, "profileGet", "ember-run");
/** Every listed mod that is on, as "<kind>/<id>". */
const onSet = (mods: Mods) => Object.entries(mods).flatMap(([k, l]) => l.filter((m) => m.enabled).map((m) => `${k}/${m.id}`)).sort();
const say = (page: Page) => page.locator(".k-hero .k-hero-say");
const bar = (page: Page) => page.locator(".k-hero .k-mods-bar");
/** The More button's name: plain, or naming the bar links in its menu ("More: Catalog", HadToRegister 12-02). */
const MORE = /^More( list actions$|: )/;
async function more(page: Page) {
  await bar(page).getByRole("button", { name: MORE }).click();
  const menu = page.getByRole("menu");
  await menu.waitFor();
  return menu;
}
const item = async (page: Page, name: string | RegExp) => (await more(page)).getByRole("menuitem", { name });

test("All on and All off are in the More menu only, and the bar's actions stay on one line at any width", async ({ page }) => {
  for (const width of [1360, 900]) {
    await page.setViewportSize({ width, height: 860 });
    await desktop(page);
    await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
    await expect(bar(page).getByRole("button", { name: /^(All|Shown) (on|off)/ })).toHaveCount(0);
    // the actions group: one line (every action at the same height), Add mods and More at its end
    const tops = await page.locator(".k-hero .k-mods-acts > *").evaluateAll((els) => els.map((e) => Math.round(e.getBoundingClientRect().top + e.getBoundingClientRect().height / 2)));
    expect(Math.max(...tops) - Math.min(...tops), `width ${width}: ${tops}`).toBeLessThanOrEqual(3);
    const names = await page.locator(".k-hero .k-mods-acts").evaluate((el) => [...el.children].map((c) => c.textContent || c.querySelector("[aria-label]")?.getAttribute("aria-label")));
    expect(names.slice(-2), `width ${width}`).toEqual(["Add mods", width === 1360 ? "More list actions" : "More: Catalog"]);
    const menu = await more(page);
    await expect(menu.getByRole("menuitem", { name: "All on (11)" })).toBeEnabled();
    await expect(menu.getByRole("menuitem", { name: "All off (11)" })).toBeEnabled();
    // what did not fit on the bar is in the menu, and only then
    const inline = await bar(page).getByRole("link", { name: "Catalog", exact: true }).count();
    await expect(menu.getByRole("menuitem", { name: "Catalog", exact: true })).toHaveCount(inline ? 0 : 1);
    if (width === 1360) expect(inline).toBe(1);
    else expect(inline).toBe(0);
    // the More button's dot: only with a bar link in its menu
    await expect(bar(page).locator(".k-more-dot")).toHaveCount(inline ? 0 : 1);
    await page.keyboard.press("Escape");
  }
  // from the menu, Catalog still goes to the Catalog
  await (await item(page, "Catalog")).click();
  await expect(page).toHaveURL(/#\/catalog/);
});

test("links go into the menu Catalog first and Check for updates last: at 1024 it stays, with Notes and Last adds beside it", async ({ page }) => {
  // HadToRegister 12-02: the window's minimum stays 1024 (Deck-safe); Check for updates is kept longest instead
  // the two buttons that come and go on the bar, both there: Last adds (kept across starts) and Notes, with two digits
  await page.addInitScript(() => localStorage.setItem("kiln.recentAdds", JSON.stringify([
    { when: "2026-12-02T12:00:00Z", heading: "Added Night Sky", summary: { taken: ["Night Sky"], left: [], notes: [] } }])));
  const acts = page.locator(".k-hero .k-mods-acts");
  const shown = () => acts.locator("[data-link]").evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.link));
  for (const height of [640, 800, 1200]) {
    await page.setViewportSize({ width: 1024, height });
    // a new page each time (the same address again would keep the page, Notes and all)
    await page.goto("about:blank");
    await desktop(page);
    await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
    // Last adds there, no Notes yet: Catalog went first, then Engines
    await expect(acts.getByRole("button", { name: "Last adds" })).toBeVisible();
    expect(await shown(), `1024x${height}`).toEqual(["updates", "order"]);
    await page.evaluate(async () => {
      const games = await (await import("/src/api/commands.ts")).gameList();
      const { useFolderNotes } = await import("/src/shell/notices.ts");
      const notes = { retained: [], keptFiles: Array.from({ length: 12 }, (_, i) => `mods/kept-${i}`), warnings: [], safetyNotes: [], activated: "9999-12-31T00:00:00Z" };
      useFolderNotes.setState({ byGame: Object.fromEntries(games.map((g) => [g.id, notes])) });
    });
    await expect(acts.getByRole("button", { name: "Notes (12)" })).toBeVisible();
    await expect(acts.getByRole("button", { name: "Last adds" })).toBeVisible();
    // Notes came without a resize (Sol 12-02: the bar fitted itself only when its width changed, and Check for updates
    // stayed cut off): Load order went too, Check for updates stays, all of it inside the bar
    await expect(bar(page).getByRole("button", { name: MORE })).toHaveAttribute("aria-label", "More: Load order, Engines, Catalog");
    expect(await shown(), `1024x${height}`).toEqual(["updates"]);
    const check = acts.getByRole("button", { name: "Check for updates" });
    await expect(check, `1024x${height}`).toBeVisible();
    await expect.poll(async () => {
      const [c, b] = [await check.boundingBox(), await bar(page).boundingBox()];
      return !!c && !!b && c.x >= b.x - 0.5 && c.x + c.width <= b.x + b.width + 0.5;
    }, { message: `1024x${height}: Check for updates inside the bar` }).toBe(true);
  }
});

/** One frame of the bar, as `watchBar` notes it. */
interface BarFrame {
  /** The genie's canvas: shown, its box, its backing store's size, how many of its pixels have ink. */
  fx: { shown: boolean; box: Edges; w: number; h: number; ink: number };
  acts: Edges;
  find: Edges | null;
  /** Animations on the More button (the arrival's nudge and glow) and on the Check for updates link (its glide). */
  moreAnims: number;
  glides: number;
  dotWaits: boolean;
  /** Each link on the bar: its computed opacity and its own style's. */
  links: Record<string, { opacity: number; style: string }>;
}
interface Edges { l: number; t: number; r: number; b: number }
/** Notes the bar every frame from now until the frames are taken (`frames`). */
async function watchBar(page: Page) {
  await page.evaluate(() => {
    const w = window as unknown as { __bar: BarFrame[]; __barOn: boolean };
    w.__bar = [];
    w.__barOn = true;
    const edges = (e: Element | null | undefined) => {
      if (!e) return null;
      const r = e.getBoundingClientRect();
      return { l: r.left, t: r.top, r: r.right, b: r.bottom };
    };
    const tick = () => {
      if (!w.__barOn) return;
      const bar = document.querySelector(".k-hero .k-mods-bar");
      const fx = bar?.querySelector<HTMLCanvasElement>(".k-mods-fx");
      if (bar && fx) {
        const shown = getComputedStyle(fx).visibility === "visible";
        let ink = 0;
        if (shown && fx.width && fx.height) {
          const d = fx.getContext("2d")!.getImageData(0, 0, fx.width, fx.height).data;
          for (let i = 3; i < d.length; i += 4) if (d[i]) ink++;
        }
        const links: BarFrame["links"] = {};
        for (const el of bar.querySelectorAll<HTMLElement>(".k-mods-acts [data-link]")) links[el.dataset.link!] = { opacity: +getComputedStyle(el).opacity, style: el.style.opacity };
        w.__bar.push({
          fx: { shown, box: edges(fx)!, w: fx.width, h: fx.height, ink },
          acts: edges(bar.querySelector(".k-mods-acts"))!,
          find: edges(bar.querySelector(".k-mods-find")),
          moreAnims: bar.querySelector(".k-mods-more")?.getAnimations().length ?? 0,
          glides: bar.querySelector('[data-link="updates"]')?.getAnimations().length ?? 0,
          dotWaits: !!bar.querySelector(".k-more-dot[data-wait]"),
          links,
        });
      }
      requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  });
}
const frames = (page: Page) => page.evaluate(() => {
  const w = window as unknown as { __bar: BarFrame[]; __barOn: boolean };
  w.__barOn = false;
  return w.__bar;
});
/** The genie's frame loops waiting to run (its own requestAnimationFrame calls, counted from the page's start). */
const genieLoops = (page: Page) => page.evaluate(() => (window as unknown as { __genieLoops: () => number }).__genieLoops());
async function countGenieLoops(page: Page) {
  await page.addInitScript(() => {
    const live = new Set<number>();
    const raf = window.requestAnimationFrame.bind(window), caf = window.cancelAnimationFrame.bind(window);
    window.requestAnimationFrame = (f) => {
      const mine = /\/src\/pages\/mods\/bar(Genie|More)\./.test(new Error().stack ?? "");
      const id: number = raf((t) => { live.delete(id); f(t); });
      if (mine) live.add(id);
      return id;
    };
    window.cancelAnimationFrame = (id) => { live.delete(id); caf(id); };
    (window as unknown as { __genieLoops: () => number }).__genieLoops = () => live.size;
  });
}
const twoFrames = (page: Page) => page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))));
/** No flight in the bar's next `ms`. */
async function noFlight(page: Page, ms: number, why: string) {
  await watchBar(page);
  await page.waitForTimeout(ms);
  const seen = await frames(page);
  expect(seen.length, why).toBeGreaterThan(3);
  expect(seen.filter((f) => f.fx.shown || f.fx.w || f.moreAnims), why).toEqual([]);
}
const fx = (page: Page) => bar(page).locator(".k-mods-fx");
/** Waits for a flight to show, looking every frame (so it is caught as it sets off). */
const flying = (page: Page) => page.evaluate(() => new Promise<void>((done, fail) => {
  const until = performance.now() + 3_000;
  const look = () => {
    const c = document.querySelector(".k-hero .k-mods-fx");
    if (c && getComputedStyle(c).visibility === "visible") return done();
    if (performance.now() > until) return fail(new Error("no flight"));
    requestAnimationFrame(look);
  };
  look();
}));
async function playAt(page: Page, width: number) {
  await page.setViewportSize({ width, height: 860 });
  await desktop(page);
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
}

test("the last link back takes the More button's room when the menu holds nothing else (Sol 12-02)", async ({ page }) => {
  // an empty library, no mods found, no mod sets to restore: the More menu holds only links, so with all of them on the
  // bar its button goes. Catalog stayed in it at 1060 to 1100 wide, where the whole row (442 px) fits in 454 to 478.
  await page.addInitScript(() => {
    const found = { gameId: "", profileId: "", kilnInstalled: true, mods: [], loaders: [], unreadable: [], truncated: false };
    (window as unknown as { __kilnMockPlans: unknown }).__kilnMockPlans = {
      library_list: Array.from({ length: 80 }, () => ({ result: [] })), found_scan: Array.from({ length: 80 }, () => ({ result: found })) };
    localStorage.setItem("kiln.recentAdds", JSON.stringify([
      { when: "2026-12-02T12:00:00Z", heading: "Added Night Sky", summary: { taken: ["Night Sky"], left: [], notes: [] } }]));
  });
  await page.setViewportSize({ width: 1024, height: 800 });
  await desktop(page);
  // "Ember run" with no mods (kept across the reload)
  await page.evaluate(() => sessionStorage.setItem("kiln.mock.persist", "1"));
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(async () => {
    const api = await import("/src/api/commands.ts");
    const p = await api.profileGet("ember-run");
    await api.profileSave({ ...p, mods: Object.fromEntries(Object.keys(p.mods).map((k) => [k, []])) as typeof p.mods, modSets: undefined });
  });
  // Notes there before Play opens (Sol 12-02: no flight before, so the genie had never seen the More button fly)
  await page.evaluate(() => { location.hash = "#/saves"; });
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(async () => {
    const games = await (await import("/src/api/commands.ts")).gameList();
    const { useFolderNotes } = await import("/src/shell/notices.ts");
    const notes = { retained: [], keptFiles: Array.from({ length: 12 }, (_, i) => `mods/kept-${i}`), warnings: [], safetyNotes: [], activated: "9999-12-31T00:00:00Z" };
    useFolderNotes.setState({ byGame: Object.fromEntries(games.map((g) => [g.id, notes])) });
  });
  // a Mac's scrollbars lie over the page, so its bar has that much more room and nothing goes into the menu at 1024: the
  // room of the others' scrollbars is taken here
  await page.evaluate(() => {
    const box = Object.assign(document.createElement("div"), { style: "position:absolute;top:-200px;width:99px;height:99px;overflow:scroll" });
    document.body.append(box);
    const over = box.offsetWidth === box.clientWidth;
    box.remove();
    if (over) document.head.append(Object.assign(document.createElement("style"), { textContent: ".k-hero .k-mods-bar { margin-right: 18px; }" }));
  });
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play", exact: true }).click();
  await expect(say(page)).toHaveText("No mods yet.", { timeout: 10_000 });
  const acts = page.locator(".k-hero .k-mods-acts");
  await expect(acts.getByRole("button", { name: "Notes (12)" })).toBeVisible();
  await expect(acts.getByRole("button", { name: "Last adds" })).toBeVisible();
  const button = bar(page).getByRole("button", { name: MORE });
  await expect(button).toHaveAttribute("aria-label", "More: Catalog");
  await noFlight(page, 600, "Play opened");
  // Catalog back, the button gone: its ember sets off from where the button was, and the link is never unseen with
  // nothing drawn (toBeVisible takes opacity 0 for seen)
  await watchBar(page);
  await page.setViewportSize({ width: 1060, height: 800 });
  await expect(button).toHaveCount(0);
  await page.waitForTimeout(1_000);
  const back = (await frames(page)).filter((f) => f.links.catalog);
  expect(back.length).toBeGreaterThan(2);
  // the ember sets off unseen (it fades in out of the button's place) and each sample reads the canvas before that
  // frame's own drawing: two frames at most with the link unseen and nothing drawn (Sol saw 34, ~0.56 s)
  const blank = back.filter((f) => f.links.catalog.opacity === 0 && !f.fx.ink);
  expect(blank.length, "unseen with nothing drawn").toBeLessThanOrEqual(2);
  expect(back.filter((f) => f.links.catalog.opacity === 0 && f.fx.ink > 0).length, "the flight out of where the button was").toBeGreaterThan(blank.length);
  expect(back.at(-1)!.links.catalog).toEqual({ opacity: 1, style: "" });
  for (const width of [1060, 1080, 1100]) {
    await page.setViewportSize({ width, height: 800 });
    await expect(bar(page).getByRole("link", { name: "Catalog", exact: true }), `${width}`).toBeVisible();
    await expect(button, `${width}`).toHaveCount(0);
  }
  // and narrower again: the button comes back with Catalog in it
  await page.setViewportSize({ width: 1024, height: 800 });
  await expect(button).toHaveAttribute("aria-label", "More: Catalog");
  await expect(bar(page).getByRole("link", { name: "Catalog", exact: true })).toHaveCount(0);
});

test("the More button names the links in its menu and shows a dot; nothing flies as the list opens or when the menu keeps its links", async ({ page }) => {
  // HadToRegister 12-02: a cue on the More button while bar links are in its menu
  const button = bar(page).getByRole("button", { name: MORE });
  const dot = bar(page).locator(".k-more-dot");
  // Play opened narrow from another page (its list paints before its mods, then Check for updates pushes Catalog in):
  // the dot, no flight
  await page.setViewportSize({ width: 1024, height: 860 });
  await desktop(page, "/settings");
  await page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Play", exact: true }).click();
  await watchBar(page);
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
  await expect(dot).toHaveCount(1);
  await page.waitForTimeout(800);
  expect((await frames(page)).filter((f) => f.fx.shown || f.fx.w || f.moreAnims), "Play opened").toEqual([]);
  await expect(button).toHaveAttribute("aria-label", "More: Catalog");
  await expect(button).toHaveAttribute("title", "More: Catalog");
  // the button: 32 px with its dot (the bar's fit counts on it)
  expect(await button.evaluate((b) => [(b as HTMLElement).offsetWidth, (b as HTMLElement).offsetHeight])).toEqual([32, 32]);
  // a resize that leaves the same links in the menu: nothing flies
  await page.setViewportSize({ width: 1040, height: 860 });
  await noFlight(page, 800, "1024 to 1040");
  await expect(button).toHaveAttribute("aria-label", "More: Catalog");
  // wide: nothing in the menu, nothing extra
  await page.setViewportSize({ width: 1360, height: 860 });
  await expect(button).toHaveAttribute("aria-label", "More list actions");
  await expect(button).toHaveAttribute("title", "More list actions");
  await expect(dot).toHaveCount(0);
  // under reduced motion: the dot and the name, nothing flies
  await expect(fx(page)).toHaveCSS("visibility", "hidden", { timeout: 2_000 });
  await page.emulateMedia({ reducedMotion: "reduce" });
  await watchBar(page);
  await page.setViewportSize({ width: 1024, height: 860 });
  await expect(button).toHaveAttribute("aria-label", "More: Catalog");
  await expect(dot).toHaveCount(1);
  await page.waitForTimeout(800);
  const reduced = await frames(page);
  expect(reduced.filter((f) => f.fx.shown || f.fx.w || f.moreAnims || f.glides || f.dotWaits), "reduced motion").toEqual([]);
});

test("a link that leaves the bar flies into the More button, and back out to its place, on a canvas under the links in their row only", async ({ page }) => {
  // HadToRegister 12-02 (the genie, mock dev32/out/mods-bar-mock/genie.html)
  await countGenieLoops(page);
  await playAt(page, 1360);
  const button = bar(page).getByRole("button", { name: MORE });
  await expect(button).toHaveAttribute("aria-label", "More list actions");
  // the canvas: one, the bar's first child, under the links (the actions group is above it), empty and hidden at rest
  expect(await page.locator(".k-mods-fx").count()).toBe(1);
  expect(await fx(page).evaluate((c) => {
    const acts = c.parentElement!.querySelector(".k-mods-acts")!, s = getComputedStyle(c), a = getComputedStyle(acts);
    return { first: c.parentElement!.firstElementChild === c, under: +s.zIndex < +a.zIndex && a.position !== "static", events: s.pointerEvents, w: (c as HTMLCanvasElement).width, h: (c as HTMLCanvasElement).height };
  })).toEqual({ first: true, under: true, events: "none", w: 0, h: 0 });
  await expect(fx(page)).toHaveCSS("visibility", "hidden");

  // narrower: Catalog flies into …
  await watchBar(page);
  await page.setViewportSize({ width: 1024, height: 860 });
  await expect(button).toHaveAttribute("aria-label", "More: Catalog");
  await expect(fx(page)).toHaveCSS("visibility", "hidden", { timeout: 3_000 });
  await page.waitForTimeout(1_300);
  let seen = await frames(page);
  let flight = seen.filter((f) => f.fx.shown);
  expect(flight.length, "frames of the flight into …").toBeGreaterThan(2);
  for (const f of flight) {
    // over the links' row only (3 px above and below it), never over the filter row
    expect(f.fx.box.l).toBeGreaterThanOrEqual(f.acts.l - 0.5);
    expect(f.fx.box.r).toBeLessThanOrEqual(f.acts.r + 0.5);
    expect(f.fx.box.t).toBeGreaterThanOrEqual(f.acts.t - 3.5);
    expect(f.fx.box.b).toBeLessThanOrEqual(f.acts.b + 3.5);
    if (f.find && f.find.b > f.fx.box.t && f.find.t < f.fx.box.b) expect(f.fx.box.l >= f.find.r || f.fx.box.r <= f.find.l, "beside the filter row").toBe(true);
    // exactly where the genie draws from (it works out the canvas's place without reading it back)
    expect(Math.abs(f.fx.box.l - f.acts.l)).toBeLessThan(0.05);
    expect(Math.abs(f.fx.box.t - (f.acts.t - 3))).toBeLessThan(0.05);
  }
  expect(flight.filter((f) => f.fx.ink > 0).length, "the flight draws").toBeGreaterThan(2);
  // the dot waits for the ember, which nudges the button and glows once; the other links glide to their places
  expect(flight[0].dotWaits).toBe(true);
  expect(seen.at(-1)!.dotWaits).toBe(false);
  expect(seen.some((f) => f.moreAnims > 0), "the arrival").toBe(true);
  expect(seen.some((f) => f.glides > 0), "Check for updates glides").toBe(true);
  // at rest again: the canvas takes no memory, the button keeps its dot, no frame loop waits
  expect(seen.at(-1)!.fx).toMatchObject({ shown: false, w: 0, h: 0 });
  await expect(bar(page).locator(".k-more-dot")).toHaveCount(1);
  expect(await genieLoops(page)).toBe(0);

  // wider: Catalog flies back out; the real link stays unseen until its copy lands, then shows as itself
  await watchBar(page);
  await page.setViewportSize({ width: 1360, height: 860 });
  await expect(button).toHaveAttribute("aria-label", "More list actions");
  await page.waitForTimeout(1_000);
  seen = await frames(page);
  flight = seen.filter((f) => f.fx.shown);
  expect(flight.length, "frames of the flight out of …").toBeGreaterThan(2);
  const catalog = seen.filter((f) => f.links.catalog).map((f) => f.links.catalog);
  expect(catalog[0]).toEqual({ opacity: 0, style: "0" });
  const unseen = catalog.findIndex((c) => c.opacity > 0);
  expect(unseen, "unseen for most of the flight").toBeGreaterThan(flight.length * 0.6);
  expect(catalog.at(-1)).toEqual({ opacity: 1, style: "" });
  expect(seen.at(-1)!.fx).toMatchObject({ shown: false, w: 0, h: 0 });
  await expect(bar(page).locator(".k-more-dot")).toHaveCount(0);
  expect(await genieLoops(page)).toBe(0);
});

test("the window jumping narrower: the links that stay show inside the bar at once (Sol 12-02)", async ({ page }) => {
  // the bar fits itself as the window is resized, before the frame is painted (its ResizeObserver came a frame late and
  // one frame showed the actions overflowing), and the links' glide starts inside the row
  await playAt(page, 1360);
  await expect(bar(page).getByRole("button", { name: MORE })).toHaveAttribute("aria-label", "More list actions");
  await page.evaluate(() => {
    const w = window as unknown as { __jump: { width: number; check: [number, number] | null; bar: [number, number] }[]; __jumpOn: boolean; __jumpErrors: string[] };
    w.__jump = [];
    w.__jumpOn = true;
    // a fit inside the resize event must not leave the ResizeObservers notifications they cannot deliver
    w.__jumpErrors = [];
    window.addEventListener("error", (e) => w.__jumpErrors.push(e.message));
    const tick = () => {
      if (!w.__jumpOn) return;
      const bar = document.querySelector(".k-hero .k-mods-bar")!, c = bar.querySelector('[data-link="updates"]');
      const b = bar.getBoundingClientRect(), r = c?.getBoundingClientRect();
      w.__jump.push({ width: window.innerWidth, check: r ? [r.left, r.right] : null, bar: [b.left, b.right] });
      requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  });
  await page.setViewportSize({ width: 1024, height: 860 });
  await expect(bar(page).getByRole("button", { name: MORE })).toHaveAttribute("aria-label", "More: Catalog");
  // past the flight and the glide
  await page.waitForTimeout(1_200);
  const [seen, errors] = await page.evaluate(() => {
    const w = window as unknown as { __jump: { width: number; check: [number, number] | null; bar: [number, number] }[]; __jumpOn: boolean; __jumpErrors: string[] };
    w.__jumpOn = false;
    return [w.__jump, w.__jumpErrors] as const;
  });
  expect(errors).toEqual([]);
  const narrow = seen.filter((f) => f.width === 1024);
  expect(narrow.length).toBeGreaterThan(10);
  // from the first frame at the new width on (the bar fits itself before that frame is painted): Check for updates whole,
  // inside the bar
  const out = narrow.filter((f) => !f.check || f.check[0] < f.bar[0] - 0.5 || f.check[1] > f.bar[1] + 0.5);
  expect(out, JSON.stringify(narrow.slice(0, 6))).toEqual([]);
});

test("reduced motion turned on mid-flight ends it at once: turned off again, nothing plays again", async ({ page }) => {
  // Sol 12-02 (for the pulse before it): the CSS stopped the animation but its state stayed, and came back with motion
  const dot = bar(page).locator(".k-more-dot");
  await countGenieLoops(page);
  await playAt(page, 1360);
  for (const [width, into] of [[1024, true], [1360, false]] as const) {
    await page.setViewportSize({ width, height: 860 });
    await flying(page);
    await page.emulateMedia({ reducedMotion: "reduce" });
    // within two frames, well inside the flight's 0.62 s
    await twoFrames(page);
    await expect(fx(page)).toHaveCSS("visibility", "hidden", { timeout: 1 });
    // every link as itself, the dot shown, nothing on the button
    const now = await bar(page).evaluate((b) => ({
      links: [...b.querySelectorAll<HTMLElement>(".k-mods-acts [data-link]")].map((l) => [l.style.opacity, l.getAnimations().length]),
      canvas: (b.querySelector(".k-mods-fx") as HTMLCanvasElement).width,
      more: b.querySelector(".k-mods-more")!.getAnimations().length,
      waits: !!b.querySelector(".k-more-dot[data-wait]"),
    }));
    expect(now.links.every(([style, anims]) => style === "" && anims === 0), `${width}: ${JSON.stringify(now.links)}`).toBe(true);
    expect([now.canvas, now.more, now.waits]).toEqual([0, 0, false]);
    await expect(dot).toHaveCount(into ? 1 : 0);
    expect(await genieLoops(page)).toBe(0);
    // past the flight's time and the glow's, then motion back: nothing plays
    await page.waitForTimeout(1_500);
    await page.emulateMedia({ reducedMotion: "no-preference" });
    await noFlight(page, 600, `${width}: motion back`);
    await expect(dot).toHaveCount(into ? 1 : 0);
  }
});

test("the list leaving mid-flight ends the flight: no frame loop, no canvas left", async ({ page }) => {
  // the page's clock at a quarter speed (another page takes ~0.5 s to open here, a flight 0.62 s)
  await page.addInitScript(() => {
    const real = performance.now.bind(performance), raf = window.requestAnimationFrame.bind(window), start = real();
    const slow = (t: number) => start + (t - start) / 4;
    performance.now = () => slow(real());
    window.requestAnimationFrame = (f) => raf((t) => f(slow(t)));
  });
  await countGenieLoops(page);
  await playAt(page, 1360);
  // Saves opened once before, so it opens at once below
  const nav = page.getByRole("navigation", { name: "Main" });
  await nav.getByRole("link", { name: "Saves", exact: true }).click();
  await expect(bar(page)).toHaveCount(0);
  await nav.getByRole("link", { name: "Play", exact: true }).click();
  await expect(bar(page).getByRole("button", { name: MORE })).toHaveAttribute("aria-label", "More list actions");
  await page.setViewportSize({ width: 1024, height: 860 });
  // another page opened as a flight sets off: the loop ends with the list, well inside the flight's time
  const left = await page.evaluate(() => new Promise<{ inFlight: number; after: number; ms: number }>((done, fail) => {
    const loops = (window as unknown as { __genieLoops: () => number }).__genieLoops;
    const until = performance.now() + 3_000;
    const look = () => {
      const c = document.querySelector(".k-hero .k-mods-fx");
      if (c && getComputedStyle(c).visibility === "visible") {
        const t0 = performance.now(), inFlight = loops();
        [...document.querySelectorAll<HTMLElement>(".k-nav a")].find((a) => a.textContent === "Saves")!.click();
        const gone = () => {
          if (document.querySelector(".k-mods-fx")) return void requestAnimationFrame(gone);
          requestAnimationFrame(() => done({ inFlight, after: loops(), ms: performance.now() - t0 }));
        };
        return gone();
      }
      if (performance.now() > until) return fail(new Error("no flight"));
      requestAnimationFrame(look);
    };
    look();
  }));
  expect(left.inFlight).toBe(1);
  expect(left.ms).toBeLessThan(450);
  expect(left.after).toBe(0);
  // back on Play at the same width: the bar as it opens, nothing flies
  await nav.getByRole("link", { name: "Play", exact: true }).click();
  await expect(bar(page).getByRole("button", { name: MORE })).toHaveAttribute("aria-label", "More: Catalog");
  await noFlight(page, 800, "Play again");
  expect(await genieLoops(page)).toBe(0);
});

test("All off's Undo shows at once under the bar (no toast), waits for the switch's own save, and puts every mod back", async ({ page }) => {
  type Mock = { __kilnMock: { planCommand: (c: string, p: unknown) => void; openGate: (g: string) => void } };
  await desktop(page);
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
  const before = await profile(page);
  // the save of All off is held: the Undo is there anyway, and pressing it waits for that save instead of refusing
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.planCommand("profile_save", { gate: "bulk-save" }));
  await (await item(page, "All off (11)")).click();
  const strip = page.locator(".k-hero .k-mods-undo");
  await expect(strip).toContainText("Switched 11 mods off", { timeout: 1_000 });
  // the strip is the one place: no toast says it again or offers another Undo
  await expect(page.locator(".k-toast").filter({ hasText: "Switched 11 mods off" })).toHaveCount(0);
  await strip.getByRole("button", { name: "Undo" }).click();
  // pressed: the strip goes
  await expect(strip).toHaveCount(0);
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.openGate("bulk-save"));
  await expect.poll(async () => onSet((await profile(page)).mods), { timeout: 15_000 }).toEqual(onSet(before.mods));
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./);
  await expect(page.locator(".k-toast").filter({ hasText: "Can't undo that" })).toHaveCount(0);
  // one save for the switch (with its mod set), one for the Undo
  const after = await profile(page);
  expect(after.generation).toBe(before.generation + 2);
  expect(after.modSets?.map((s) => [s.action, s.scope, s.count])).toEqual([["off", "all", 11]]);
  expect(after.modSets?.[0].on?.slice().sort()).toEqual(onSet(before.mods));
});

test("after All off and then All on, and a restart, the More menu restores the set from before All off", async ({ page }) => {
  await desktop(page);
  await page.evaluate(() => sessionStorage.setItem("kiln.mock.persist", "1"));
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
  const before = await profile(page);
  const wasOn = onSet(before.mods);
  // HadToRegister's evening: All off by mistake, then All on to get them back (which also switched on what was off)
  await (await item(page, "All off (11)")).click();
  await expect.poll(async () => onSet((await profile(page)).mods)).toEqual([]);
  await (await item(page, /^All on \(\d+\)$/)).click();
  await expect.poll(async () => onSet((await profile(page)).mods).length).toBeGreaterThan(wasOn.length);
  // the launcher closed and opened again
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(say(page)).not.toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
  const menu = await more(page);
  const restores = menu.getByRole("menuitem", { name: /^Restore the mod set from before/ });
  await expect(restores).toHaveCount(2);
  // newest first: before All on, then before All off, each with its time
  await expect(restores.nth(0)).toHaveText(/^Restore the mod set from before “All on \(\d+\)” at \d{1,2}:\d{2}/);
  await expect(restores.nth(1)).toHaveText(/^Restore the mod set from before “All off \(11\)” at \d{1,2}:\d{2}/);
  await restores.nth(1).click();
  await expect.poll(async () => onSet((await profile(page)).mods)).toEqual(wasOn);
  await expect(say(page)).toHaveText(/^12 mods on, /);
  // the restore is a bulk switch too: it has its Undo, and its own entry
  const strip = page.locator(".k-hero .k-mods-undo");
  await expect(strip).toContainText(/^Restored the earlier mod set: \d+ switches changed/);
  const sets = (await profile(page)).modSets ?? [];
  expect(sets.map((s) => s.action)).toEqual(["off", "on", "restore"]);
  // the set from before All off is the one now: restoring it again has nothing to change
  const again = (await more(page)).getByRole("menuitem", { name: /^Restore the mod set from before “All off \(11\)”/ });
  await expect(again).toBeDisabled();
  await expect(again).toHaveAttribute("title", "Your mods are on and off as they were then.");
  await page.keyboard.press("Escape");
  // Undo of the restore: back to everything on
  await strip.getByRole("button", { name: "Undo" }).click();
  await expect.poll(async () => onSet((await profile(page)).mods).length).toBeGreaterThan(wasOn.length);
});

test("the Undo under the bar has OK, and loading another profile ends it, even with the first one loaded again", async ({ page }) => {
  await desktop(page);
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
  await (await item(page, "All off (11)")).click();
  const strip = page.locator(".k-hero .k-mods-undo");
  await expect(strip.getByRole("button", { name: "Undo" })).toBeVisible();
  await expect(strip.getByRole("button", { name: "OK", exact: true })).toBeVisible();
  await expect(strip.getByRole("button", { name: "Dismiss" })).toHaveCount(0);
  await expect.poll(async () => onSet((await profile(page)).mods)).toEqual([]);
  await expect(say(page)).not.toHaveText(/^12 mods on/);
  const off = await profile(page);
  const offSay = await say(page).textContent();
  // Vanilla plus loaded, then Ember run again, all within the Undo's time
  await page.evaluate(() => { location.hash = "#/settings/mods"; });
  const sec = page.getByRole("region", { name: "Profiles" });
  for (const name of ["Vanilla plus", "Ember run"]) {
    await sec.getByRole("listitem").filter({ hasText: name }).getByRole("button", { name: "Load" }).click();
    await expect(sec.getByRole("listitem").filter({ hasText: name })).toContainText("Loaded", { timeout: 10_000 });
  }
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(say(page)).toHaveText(offSay ?? "", { timeout: 10_000 });
  // the strip, the one place with the Undo, stays gone with Ember run loaded again, and nothing was written
  await expect(strip).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Undo" })).toHaveCount(0);
  expect((await profile(page)).generation).toBe(off.generation);
});

test("the More menu takes the keyboard: the first item that can act gets focus, the arrows move, Escape goes back", async ({ page }) => {
  await desktop(page);
  await expect(say(page)).toHaveText(/^12 mods on, 15 off\./, { timeout: 10_000 });
  const gen = (await profile(page)).generation;
  await (await item(page, /^All on \(\d+\)$/)).click();
  await expect.poll(async () => (await profile(page)).generation).toBe(gen + 1);
  // every mod on: All on (0) is first and disabled, so All off takes the focus
  const trigger = bar(page).getByRole("button", { name: "More list actions" });
  await trigger.focus();
  await page.keyboard.press("Enter");
  const menu = page.getByRole("menu", { name: "More list actions" });
  await expect(menu.getByRole("menuitem", { name: "All on (0)" })).toBeDisabled();
  await expect(menu.getByRole("menuitem", { name: /^All off \(\d+\)$/ })).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(menu.getByRole("menuitem", { name: /^Restore the mod set from before “All on/ })).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(menu.getByRole("menuitem", { name: /^All off \(\d+\)$/ })).toBeFocused();
  await page.keyboard.press("End");
  await expect(menu.getByRole("menuitem", { name: /^Restore the mod set/ })).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(menu).toHaveCount(0);
  await expect(trigger).toBeFocused();
});

// HTR in #general (0.2.0-dev.33.16): "+ Add" beside Search mods took a while to find on Hearth Dusk, a muted edge on the
// dark card. It is the mods card's call to action now: the hearth's ember fill (--k-ember-400 to --k-ember-500) under
// its dark words (--k-text-on-ember), with its own hover, press and keyboard ring, and never moving on its own (nor on a
// press with reduced motion); switched off, it is the quiet tool button, dimmed like the others. Classic's
// Add mods is an ember link among the bar's cream ones (a button's padding would push Load order into More at 1024:
// mods-bulk-guard.spec.ts). At the window's smallest sizes, with the inspector open or not, it stays whole on its line.
// Browser mock (src/api/mock.ts): "Ember run" loaded with Better Chests; Nexus on, so Hearth Dusk's Add opens the Catalog
// (the desktop's file picker needs Tauri); Classic's Add mods is off without Tauri.
import { expect, test, type Locator, type Page } from "@playwright/test";

async function open(page: Page, look: "new" | "classic") {
  await page.goto(`/?look=${look}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

type Paint = { image: string; color: string; border: string; outline: string; outlineOffset: string; transform: string;
  animations: number; inkOnStops: number[] };
/** The button's computed paint and its words' contrast on every colour stop of its fill (WCAG 2). */
const paint = (b: Locator) => b.evaluate((el): Paint => {
  const s = getComputedStyle(el);
  const rgb = (v: string) => (v.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
  const lum = (c: number[]) => {
    const [r, g, b] = c.map((v) => { const x = v / 255; return x <= 0.03928 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4; });
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  };
  const ratio = (a: number[], b: number[]) => { const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x); return (hi + 0.05) / (lo + 0.05); };
  const stops = [...s.backgroundImage.matchAll(/rgba?\([^)]*\)/g)].map((m) => rgb(m[0]));
  if (!stops.length && !/rgba\(0, 0, 0, 0\)/.test(s.backgroundColor)) stops.push(rgb(s.backgroundColor));
  return {
    image: s.backgroundImage, color: s.color, border: s.borderTopColor,
    outline: `${s.outlineStyle} ${s.outlineWidth} ${s.outlineColor}`, outlineOffset: s.outlineOffset, transform: s.transform,
    animations: el.getAnimations({ subtree: true }).filter((a) => (a.effect as KeyframeEffect | null)?.getTiming().iterations === Infinity).length,
    inkOnStops: stops.map((st) => Math.round(ratio(rgb(s.color), st) * 100) / 100),
  };
});

/** `inner` whole inside `outer` (half a pixel of rounding), and its words on one line. */
async function whole(inner: Locator, outer: Locator, what: string) {
  const [i, o] = [await inner.boundingBox(), await outer.boundingBox()];
  expect(i && o, what).toBeTruthy();
  expect(i!.x, `${what}: left edge`).toBeGreaterThanOrEqual(o!.x - 0.5);
  expect(i!.x + i!.width, `${what}: right edge`).toBeLessThanOrEqual(o!.x + o!.width + 0.5);
  expect(await inner.evaluate((el) => el.scrollWidth <= el.clientWidth + 1 && el.scrollHeight <= el.clientHeight + 1), `${what}: nothing cut`).toBe(true);
}

test.describe("Hearth Dusk", () => {
  test("+ Add is ember-filled with dark words (4.5:1 and more on every stop), hover, press and a gold keyboard ring", async ({ page }) => {
    await open(page, "new");
    const add = page.getByTestId("mods-add");
    await expect(add).toBeVisible({ timeout: 10_000 });
    await expect(add).toHaveAccessibleName("Add mods");
    await expect(add).toHaveText("Add");
    await expect(add).toBeEnabled();
    await expect(page.locator(".k-d6-load-tools").getByTestId("mods-add")).toHaveCount(1);

    // at rest: --k-ember-400 (#ff984e) to --k-ember-500 (#ff701f) under --k-text-on-ember (#240e03)
    const rest = await paint(add);
    expect(rest.image).toBe("linear-gradient(rgb(255, 152, 78), rgb(255, 112, 31))");
    expect(rest.color).toBe("rgb(36, 14, 3)");
    expect(rest.inkOnStops).toHaveLength(2);
    expect(rest.inkOnStops[0]).toBeCloseTo(8.65, 1);
    expect(rest.inkOnStops[1]).toBeCloseTo(6.66, 1);
    expect(rest.animations, "nothing loops").toBe(0);
    // the other tool buttons keep their quiet edge: only Add is lit
    const others = page.locator(".k-d6-load-tools .k-d6-tool-btn:not(.k-d6-add)");
    for (const b of await others.all()) expect((await paint(b)).image).not.toContain("255, 152, 78");

    // hovered: brighter (--k-ember-300 to --k-ember-400), the words stay dark
    await add.hover();
    await expect.poll(async () => (await paint(add)).image).toBe("linear-gradient(rgb(255, 193, 125), rgb(255, 152, 78))");
    // (the rim and the words ease in over 0.16 s)
    await expect.poll(async () => (await paint(add)).border).toBe("rgb(255, 224, 138)");
    await expect.poll(async () => (await paint(add)).color).toBe("rgb(36, 14, 3)");
    expect(Math.min(...(await paint(add)).inkOnStops)).toBeGreaterThanOrEqual(4.5);

    // pressed: the deep ember, one pixel down
    await page.mouse.down();
    await expect.poll(async () => (await paint(add)).image).toBe("linear-gradient(rgb(255, 112, 31), rgb(255, 112, 31))");
    await expect.poll(async () => (await paint(add)).transform).toBe("matrix(1, 0, 0, 1, 0, 1)");
    expect(Math.min(...(await paint(add)).inkOnStops)).toBeGreaterThanOrEqual(4.5);
    await page.mouse.move(0, 0);
    await page.mouse.up();

    // the keyboard: the launcher's 2 px gold ring, off the fill
    await add.focus();
    await page.keyboard.press("Shift+Tab");
    await page.keyboard.press("Tab");
    await expect(add).toBeFocused();
    await expect.poll(async () => (await paint(add)).outline).toBe("solid 2px rgb(255, 203, 112)");
    expect((await paint(add)).outlineOffset).toBe("2px");

    // it still does its job: with Nexus on and no desktop file picker, the Catalog
    await add.click();
    await expect(page).toHaveURL(/#\/catalog/);
  });

  test("+ Add with reduced motion: a press deepens its fill, nothing moves", async ({ page }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    await open(page, "new");
    const add = page.getByTestId("mods-add");
    await expect(add).toBeEnabled({ timeout: 10_000 });
    await add.hover();
    await page.mouse.down();
    await expect.poll(async () => (await paint(add)).image).toBe("linear-gradient(rgb(255, 112, 31), rgb(255, 112, 31))");
    expect((await paint(add)).transform).toBe("none");
    await page.mouse.move(0, 0);
    await page.mouse.up();
  });

  test("+ Add switched off (no desktop file picker, no Nexus): the quiet tool button, dimmed, not a lit ember", async ({ page }) => {
    await page.goto("/?look=new&nexus=disabled#/");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const add = page.getByTestId("mods-add");
    await expect(add).toBeVisible({ timeout: 10_000 });
    await expect(add).toBeDisabled();
    const off = await paint(add);
    // the tool buttons' faint white (0.048 is kept as 0.047 in 8 bits), no ember stop
    expect(off.image).toMatch(/^linear-gradient\(rgba\(255, 255, 255, 0\.04[78]\), rgba\(255, 255, 255, 0\.016\)\)$/);
    expect(off.color).toBe("rgb(239, 223, 208)");
    await expect(add).toHaveCSS("opacity", "0.45");
    await expect(add).toHaveCSS("cursor", "not-allowed");
  });

  for (const [width, height] of [[1024, 640], [1280, 800]] as const) {
    test(`${width}×${height}: + Add stays whole on the card's line, the inspector open or not`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      await open(page, "new");
      const add = page.getByTestId("mods-add");
      const tools = page.locator(".k-d6-load-tools");
      const top = page.locator(".k-d6-load-top");
      await expect(add).toBeVisible({ timeout: 10_000 });
      await expect(add).toHaveText("Add");
      await whole(add, top, `${width}×${height}`);
      await whole(tools, top, `${width}×${height} tools`);
      // one line: the search, the kind and Add share a middle line
      const mids = await tools.locator(":scope > *").evaluateAll((els) => els.map((e) => { const r = e.getBoundingClientRect(); return Math.round(r.top + r.height / 2); }));
      expect(Math.max(...mids) - Math.min(...mids), `${width}×${height}: ${mids}`).toBeLessThanOrEqual(2);
      expect((await add.boundingBox())!.height).toBe(38);

      // the inspector open: Add is its icon, still lit, still whole
      const row = page.locator(".k-d6-load").getByRole("listitem").filter({ has: page.getByText("Better Chests", { exact: true }) });
      await row.locator("button.k-mod-name").click();
      await expect(page.getByTestId("mod-details")).toBeVisible();
      await expect(add).toHaveText("");
      await expect(add).toHaveAccessibleName("Add mods");
      await expect(add).toBeInViewport({ ratio: 1 });
      await whole(add, top, `${width}×${height} inspector`);
      const box = (await add.boundingBox())!;
      expect(box.width).toBeGreaterThanOrEqual(32);
      expect(box.height).toBeGreaterThanOrEqual(34);
      expect((await paint(add)).image).toBe("linear-gradient(rgb(255, 152, 78), rgb(255, 112, 31))");
    });
  }
});

test.describe("Classic Hearth", () => {
  for (const [width, height] of [[1024, 640], [1280, 800]] as const) {
    test(`${width}×${height}: Add mods is the bar's one ember link, at the end of its one line`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      await open(page, "classic");
      const acts = page.locator(".k-hero .k-mods-acts");
      const add = acts.getByTestId("mods-add");
      await expect(add).toBeVisible({ timeout: 10_000 });
      await expect(add).toHaveText("Add mods");
      // --k-ember-400 (#ff8f45) words and underline; the bar's other links stay cream (off here: no desktop file picker)
      await expect(add).toHaveCSS("color", "rgb(255, 143, 69)");
      await expect(add).toHaveCSS("text-decoration-color", "rgba(255, 143, 69, 0.7)");
      for (const l of await acts.locator(".k-link:not(.k-mods-add)").all()) await expect(l).not.toHaveCSS("color", "rgb(255, 143, 69)");
      // the actions stay on one line, Add mods and More at its end, all of it inside the bar
      const mids = await acts.locator(":scope > *").evaluateAll((els) => els.map((e) => { const r = e.getBoundingClientRect(); return Math.round(r.top + r.height / 2); }));
      expect(Math.max(...mids) - Math.min(...mids), `${width}×${height}: ${mids}`).toBeLessThanOrEqual(3);
      const names = await acts.evaluate((el) => [...el.children].map((c) => c.textContent || c.querySelector("[aria-label]")?.getAttribute("aria-label")));
      expect(names.at(-2)).toBe("Add mods");
      await whole(add, page.locator(".k-hero .k-mods-bar"), `${width}×${height}`);
    });
  }
});

// A player (Nexus, 0.2.0-dev.33.18): on Hearth Dusk the mod panel's × hid behind the title bar. The head sticks to the
// top of the panel once it scrolls, and lifts on an opaque backdrop (newLook-motion.css); the × was the pane's own child,
// under the sticky head's layer, so the backdrop painted over it and the head took its clicks. It is the head's child
// now, above the backdrop, and rides with the head into the lifted bar; the head keeps room for it on its right.
// Here, on both looks, at a narrow and a wide window: the point in the middle of the × is the ×, at the top, a little
// scrolled and (Hearth Dusk, where the head stays) far down, and the title and version end left of it.
// Browser mock (src/api/mock.ts): "Ember run" loaded, one long mod added to it.
import { expect, test, type Locator, type Page } from "@playwright/test";

type MockApi = {
  addLibraryMod: (kind: string, m: Record<string, unknown>) => { kind: string; id: string; version: string; hash: string };
  profileMod: (profileId: string, ref: unknown, enabled?: boolean) => void;
};

const NAME = "Flamebound Ledger of the Very Long Northern Relay Network";

/** Wait out the pane's slide-in, the backdrop's fade and the ×'s move instead of a fixed sleep: two frames (the
 *  IntersectionObserver reports between them), then every finite animation and transition in the pane. */
const settle = (pane: Locator) => pane.evaluate(async (el) => {
  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
  await Promise.all(el.getAnimations({ subtree: true })
    .filter((a) => a.effect?.getComputedTiming().endTime !== Infinity)
    .map((a) => a.finished.catch(() => undefined)));
});

async function openLongMod(page: Page, look: "new" | "classic") {
  await page.goto(`/?look=${look}#/about`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: MockApi }).__kilnMock);
  await page.evaluate((name) => {
    const m = (window as unknown as { __kilnMock: MockApi }).__kilnMock;
    const ref = m.addLibraryMod("kiln", {
      id: "flamebound-ledger-long",
      name,
      version: "0.10.0-very-long-build-tag",
      side: "both",
      authors: ["Ember"],
      description: Array.from({ length: 40 }, (_, i) => `Line ${i + 1}: bind chests to a ledger and move items through its relay.`).join("\n"),
      url: "https://example.org/flamebound-ledger",
      license: "MIT",
      changelog: Array.from({ length: 12 }, (_, i) => ({ version: `0.${10 - i}.0`, date: "2026-12-01", notes: ["Relay fixes", "More slots"] })),
    });
    m.profileMod("ember-run", ref, true);
  }, NAME);
  await page.evaluate(() => { location.hash = "#/"; });
  const name = page.locator("button.k-mod-name", { hasText: NAME });
  await expect(name).toBeVisible();
  await name.click();
  const pane = page.getByTestId("mod-details");
  await expect(pane).toBeVisible();
  await expect(pane.locator(".k-mod-detail-title")).toHaveText(NAME);
  // the pane slides in (220 ms) and must scroll for this test to mean anything
  await settle(pane);
  expect(await pane.evaluate((el) => el.scrollHeight - el.clientHeight), "the long mod scrolls the panel").toBeGreaterThan(200);
  return pane;
}

type Probe = { hit: boolean; hitWhat: string; inView: boolean; ringRoom: number; titleGap: number; verGap: number };
/** What is under the ×'s middle, whether that middle is in the panel's visible box, and how far left of the × the
 *  title's and version's right edges end (their boxes and every line of their words). */
const probe = (pane: Locator) => pane.evaluate((el): Probe => {
  const x = el.querySelector<HTMLElement>("[data-testid='mod-details-close']")!.getBoundingClientRect();
  const p = el.getBoundingClientRect();
  const cx = x.left + x.width / 2, cy = x.top + x.height / 2;
  const under = document.elementFromPoint(cx, cy);
  const right = (sel: string) => {
    const node = el.querySelector<HTMLElement>(sel)!;
    const range = document.createRange();
    range.selectNodeContents(node);
    return Math.max(node.getBoundingClientRect().right, ...[...range.getClientRects()].map((r) => r.right));
  };
  return {
    hit: !!under?.closest("[data-testid='mod-details-close']"),
    hitWhat: under ? `${under.tagName}.${String(under.className)}` : "nothing",
    inView: cy > p.top && cy < p.bottom,
    ringRoom: x.top - p.top,
    titleGap: x.left - right(".k-mod-detail-title"),
    verGap: x.left - right(".k-mod-detail-ver"),
  };
});

async function scrollTo(pane: Locator, top: number) {
  await pane.evaluate((el, y) => { el.scrollTop = y; }, top);
  // the backdrop and the ×'s move take 160 ms
  await settle(pane);
}

for (const look of ["new", "classic"] as const) {
  for (const [width, height] of [[1024, 640], [1920, 1080]] as const) {
    test(`${look === "new" ? "Hearth Dusk" : "Classic Hearth"} ${width}×${height}: the × is on top and clear of the title, at the top and scrolled`, async ({ page }) => {
      await page.setViewportSize({ width, height });
      const pane = await openLongMod(page, look);
      const where = `${look} ${width}×${height}`;

      const top = await probe(pane);
      expect(top.hit, `${where} at the top: under the × is ${top.hitWhat}`).toBe(true);
      expect(top.titleGap, `${where}: the title ends left of the ×`).toBeGreaterThanOrEqual(4);
      expect(top.verGap, `${where}: the version ends left of the ×`).toBeGreaterThanOrEqual(4);
      if (look === "new") await expect(pane).not.toHaveAttribute("data-scrolled");

      // a little scrolled: the head has not stuck yet, the × is still in sight and still the ×
      await scrollTo(pane, 6);
      const little = await probe(pane);
      expect(little.inView, `${where} scrolled 6px: the × is in sight`).toBe(true);
      expect(little.hit, `${where} scrolled 6px: under the × is ${little.hitWhat}`).toBe(true);
      if (look === "new") await expect(pane, "the bar lifts only once the head sticks").not.toHaveAttribute("data-scrolled");

      await scrollTo(pane, 400);
      const far = await probe(pane);
      if (look === "new") {
        // the head stays on the lifted bar, and the × with it, clickable, its focus ring clear of the panel's top edge
        await expect(pane).toHaveAttribute("data-scrolled", "");
        expect(far.inView, `${where} scrolled: the × stays in sight`).toBe(true);
        expect(far.hit, `${where} scrolled: under the × is ${far.hitWhat}`).toBe(true);
        expect(far.ringRoom, `${where} scrolled: room for the focus ring above the ×`).toBeGreaterThanOrEqual(4);
        expect(far.titleGap, `${where} scrolled: the title ends left of the ×`).toBeGreaterThanOrEqual(4);
        await page.getByTestId("mod-details-close").click();
        await expect(pane).toBeHidden();
      } else {
        // Classic's head is not sticky: it and the × leave together; whenever the × is in sight it is the ×
        if (far.inView) expect(far.hit, `${where} scrolled: under the × is ${far.hitWhat}`).toBe(true);
        await scrollTo(pane, 0);
        await page.getByTestId("mod-details-close").click();
        await expect(pane).toBeHidden();
      }
    });
  }
}

test("Hearth Dusk: the × keeps a visible keyboard ring on the lifted bar", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 640 });
  const pane = await openLongMod(page, "new");
  await scrollTo(pane, 400);
  const close = page.getByTestId("mod-details-close");
  // reach it from the keyboard (the ring is :focus-visible's)
  await close.focus();
  await page.keyboard.press("Tab");
  await page.keyboard.press("Shift+Tab");
  await expect(close).toBeFocused();
  // reaching it did not scroll the panel back up to find it: it was on the lifted bar all along
  expect(await pane.evaluate((el) => el.scrollTop)).toBeGreaterThan(300);
  await expect(pane).toHaveAttribute("data-scrolled", "");
  const ring = await close.evaluate((el) => {
    const s = getComputedStyle(el);
    return { style: s.outlineStyle, width: parseFloat(s.outlineWidth), offset: parseFloat(s.outlineOffset) || 0,
      top: el.getBoundingClientRect().top - el.closest(".k-mod-detail")!.getBoundingClientRect().top };
  });
  expect(ring.style).not.toBe("none");
  expect(ring.width).toBeGreaterThan(0);
  expect(ring.top, "the ring fits under the panel's top edge").toBeGreaterThanOrEqual(ring.width + Math.max(0, ring.offset));
  const hit = await probe(pane);
  expect(hit.hit, `under the focused × is ${hit.hitWhat}`).toBe(true);
});

/** The ×'s transitioned properties, and whether a move of its `top` is running now. */
const motion = (close: Locator) => close.evaluate((el) => ({
  props: getComputedStyle(el).transitionProperty.split(/,\s*/),
  sliding: el.getAnimations().some((a) => (a as CSSTransition).transitionProperty === "top"),
}));

test("Hearth Dusk: the × keeps the buttons' hover fades, and does not slide into the bar with reduced motion", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 640 });
  const pane = await openLongMod(page, "new");
  const close = page.getByTestId("mod-details-close");
  // its own move is added to Hearth Dusk's button fades (newLook.css .k-btn), never in place of them
  const normal = await motion(close);
  expect(normal.props).toEqual(expect.arrayContaining(["background", "color", "border-color", "transform", "top"]));

  // reduced motion: ui.css drops every transition (the buttons' fades too, as before), so nothing slides
  await page.emulateMedia({ reducedMotion: "reduce" });
  expect((await motion(close)).props, "reduced motion: no slide").not.toContain("top");
  await pane.evaluate((el) => { el.scrollTop = 400; });
  await expect(pane).toHaveAttribute("data-scrolled", "");
  expect((await motion(close)).sliding, "reduced motion: the × does not slide into the bar").toBe(false);
  expect((await probe(pane)).hit).toBe(true);
});

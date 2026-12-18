// The Deck's Round 3 motion (0.2.0-dev.33.12, brief §3.4 / Appendix A): the focus ring's FLIP numbers and clip, the LB/RB
// pill and slide direction, the hearth's heat and poses, A/X/Y feedback's shape, and the motion envelope's guards
// (src/deck/focusRing.ts, src/deck/deckMotion.ts). The browser side: tests/deck-motion.spec.ts.
import { describe, expect, test } from "bun:test";
import {
  clipBox, deckMotionAllowed, deckMotionEnv, flipFrom, KEEP_FOCUS_OBSERVE, RING_EASE, RING_GAP, RING_MS, ringBox, ringMode,
  ringTransform, sameBox, softRender, travelKeyframes, type Box, type DeckMotionEnv,
} from "../src/deck/focusRing";
import {
  archHeat, FLASH_MS, HEARTH_POSE, hearthHeat, inactive, PILL_EASE, PILL_MS, pillPlace, PRESS_MS, PRESS_SCALE, pressButton,
  SHAKE_MS, SHAKE_PX, SHAKE_STEPS, SLIDE_MS, SLIDE_PX, slideFor, slideFrom, tabSlide, type DeckHeat, type SlideAsk,
} from "../src/deck/deckMotion";

const box = (left: number, top: number, width: number, height: number): Box => ({ left, top, width, height });

/** Where a transform `translate3d(x, y, 0) scale(sx, sy)` (origin top-left) draws a box laid out as `b`. */
function drawn(t: string, b: Box): Box {
  const m = /translate3d\(([-\d.]+)px, ([-\d.]+)px, 0\)(?: scale\(([-\d.]+), ([-\d.]+)\))?/.exec(t);
  if (!m) throw new Error(`not a ring transform: ${t}`);
  const sx = m[3] ? Number(m[3]) : 1, sy = m[4] ? Number(m[4]) : 1;
  return box(Number(m[1]), Number(m[2]), b.width * sx, b.height * sy);
}

const close = (a: Box, b: Box, eps = 0.01) => {
  expect(Math.abs(a.left - b.left)).toBeLessThan(eps);
  expect(Math.abs(a.top - b.top)).toBeLessThan(eps);
  expect(Math.abs(a.width - b.width)).toBeLessThan(eps);
  expect(Math.abs(a.height - b.height)).toBeLessThan(eps);
};

describe("the focus ring's FLIP", () => {
  test("the ring stands RING_GAP px outside the control", () => {
    expect(ringBox(box(100, 50, 200, 40))).toEqual(box(100 - RING_GAP, 50 - RING_GAP, 200 + RING_GAP * 2, 40 + RING_GAP * 2));
    expect(ringBox(box(0, 0, 10, 10), 0)).toEqual(box(0, 0, 10, 10));
  });

  test("the invert step draws the new layout exactly over the old box, the play step lands on the new one", () => {
    const prev = box(40, 600, 420, 64), next = box(560, 120, 640, 72);
    const [from, to] = travelKeyframes(prev, next);
    close(drawn(String(from.transform), next), prev);
    close(drawn(String(to.transform), next), next);
    expect(to.transform).toBe(ringTransform(next));
  });

  test("flipFrom scales by old/new size and never divides by zero", () => {
    expect(flipFrom(box(0, 0, 100, 20), box(50, 50, 200, 40))).toEqual({ x: 0, y: 0, sx: .5, sy: .5 });
    expect(flipFrom(box(10, 10, 100, 20), box(0, 0, 0, 0))).toEqual({ x: 10, y: 10, sx: 1, sy: 1 });
  });

  test("travel is 140 ms on the out curve", () => {
    expect(RING_MS).toBe(140);
    expect(RING_EASE).toBe("cubic-bezier(.22, 1, .36, 1)");
  });

  test("a control half scrolled out keeps its visible part; one scrolled out (or empty) has no ring", () => {
    const list = box(0, 100, 500, 300);
    expect(clipBox(box(10, 80, 200, 60), [list])).toEqual(box(10, 100, 200, 40));
    expect(clipBox(box(10, 420, 200, 60), [list])).toBeNull();
    expect(clipBox(box(10, 120, 0, 60), [list])).toBeNull();
    // nested clips all apply
    expect(clipBox(box(0, 0, 1000, 1000), [box(100, 100, 400, 400), box(0, 300, 1000, 50)])).toEqual(box(100, 300, 400, 50));
  });

  test("sameBox tolerates sub-pixel noise only", () => {
    expect(sameBox(box(1, 1, 10, 10), box(1.2, 1.3, 10.1, 9.9))).toBe(true);
    expect(sameBox(box(1, 1, 10, 10), box(2, 1, 10, 10))).toBe(false);
    expect(sameBox(null, null)).toBe(true);
    expect(sameBox(null, box(0, 0, 1, 1))).toBe(false);
  });
});

describe("the envelope (Appendix A)", () => {
  const calm: DeckMotionEnv = { reduced: false, render: null, gameActive: false, blurred: false };

  test("a focused, GPU-drawn, calm window runs everything", () => {
    for (const k of ["travel", "slide", "press", "flash"] as const) expect(deckMotionAllowed(calm, k)).toBe(true);
  });

  test("software/flat drawing and a window in the background run nothing", () => {
    for (const k of ["travel", "slide", "press", "flash"] as const) {
      expect(deckMotionAllowed({ ...calm, render: "software" }, k)).toBe(false);
      expect(deckMotionAllowed({ ...calm, render: "flat" }, k)).toBe(false);
      expect(deckMotionAllowed({ ...calm, blurred: true }, k)).toBe(false);
    }
    expect(softRender("gpu")).toBe(false);
    expect(softRender(null)).toBe(false);
  });

  test("a client game starting or running: no travel or slide; the short press/shake feedback still answers", () => {
    const g = { ...calm, gameActive: true };
    expect(deckMotionAllowed(g, "travel")).toBe(false);
    expect(deckMotionAllowed(g, "slide")).toBe(false);
    expect(deckMotionAllowed(g, "press")).toBe(true);
    expect(deckMotionAllowed(g, "flash")).toBe(true);
  });

  test("reduced motion: the ring jumps, nothing slides, presses or shakes; the glyph's opacity cue stays", () => {
    const r = { ...calm, reduced: true };
    expect(deckMotionAllowed(r, "travel")).toBe(false);
    expect(deckMotionAllowed(r, "slide")).toBe(false);
    expect(deckMotionAllowed(r, "press")).toBe(false);
    expect(deckMotionAllowed(r, "flash")).toBe(true);
  });

  test("the env is read off the Deck root's attributes", () => {
    const attrs: Record<string, string> = { "data-render": "flat", "data-game-active": "1" };
    const root = { getAttribute: (n: string) => attrs[n] ?? null, hasAttribute: (n: string) => n in attrs } as unknown as Element;
    expect(deckMotionEnv(root)).toEqual({ reduced: false, render: "flat", gameActive: true, blurred: false });
    attrs["data-window-blurred"] = "1";
    delete attrs["data-render"];
    expect(deckMotionEnv(root)).toEqual({ reduced: false, render: null, gameActive: true, blurred: true });
  });

  test("the ring is Hearth Dusk's and needs the GPU; otherwise the plain outline", () => {
    expect(ringMode(true, undefined)).toBe("ring");
    expect(ringMode(true, "software")).toBe("outline");
    expect(ringMode(true, "flat")).toBe("outline");
    expect(ringMode(false, undefined)).toBe("outline");
  });

  test("the focus keeper watches nodes, never text: the running clock (characterData) schedules no work", () => {
    expect(KEEP_FOCUS_OBSERVE).toEqual({ childList: true, subtree: true });
    expect(KEEP_FOCUS_OBSERVE.characterData).toBeUndefined();
    expect(KEEP_FOCUS_OBSERVE.attributes).toBeUndefined();
    expect(Object.isFrozen(KEEP_FOCUS_OBSERVE)).toBe(true);
  });
});

describe("LB / RB", () => {
  test("the slide follows the shoulder: right comes in from the right, left from the left", () => {
    expect(tabSlide(0, 1)).toBe("next");
    expect(tabSlide(3, 1)).toBe("prev");
    expect(tabSlide(2, 2)).toBeNull();
    expect(tabSlide(-1, 0)).toBeNull();
    expect(slideFrom("next")).toBe(`translateX(${SLIDE_PX}px)`);
    expect(slideFrom("prev")).toBe(`translateX(-${SLIDE_PX}px)`);
    expect(SLIDE_PX).toBe(24);
    expect(SLIDE_MS).toBe(200);
    expect(PILL_MS).toBe(260);
    expect(PILL_EASE).toBe("cubic-bezier(.25, 1.18, .4, 1)");
  });

  test("the pill sits on the tab inside the strip's border and scroll, the diamond at its centre", () => {
    expect(pillPlace({ left: 400, clientLeft: 1, scrollLeft: 0 }, { left: 505, width: 90 })).toEqual({ x: 104, w: 90, dx: 149 });
    expect(pillPlace({ left: 400, clientLeft: 1, scrollLeft: 30 }, { left: 505, width: 90 })).toEqual({ x: 134, w: 90, dx: 179 });
  });

  test("a press's slide lasts while its screen is up; B or the menu afterwards gets none and forgets it", () => {
    let ask: SlideAsk | null = { from: "/deck", to: "/deck/mods", slide: "next" };
    // the router has not shown the tab yet
    let r = slideFor(ask, "/deck");
    expect(r.slide).toBeNull();
    expect(r.ask).toEqual(ask);
    ask = r.ask;
    // shown: it slides, and keeps sliding on this screen's re-renders
    r = slideFor(ask, "/deck/mods");
    expect(r.slide).toBe("next");
    r = slideFor(r.ask, "/deck/mods");
    expect(r.slide).toBe("next");
    // B back Home: no slide, forgotten, so the Start menu's way back to Mods later does not slide either
    r = slideFor(r.ask, "/deck");
    expect(r).toEqual({ slide: null, ask: null });
    expect(slideFor(r.ask, "/deck/mods").slide).toBeNull();
  });

  test("somewhere else before the asked tab showed (a route that sends the player on): forgotten", () => {
    const ask: SlideAsk = { from: "/deck", to: "/deck/editor", slide: "next" };
    expect(slideFor(ask, "/deck/help")).toEqual({ slide: null, ask: null });
  });
});

describe("the Deck hearth", () => {
  test("idle warms to hover while Play has the focus and would start; never otherwise", () => {
    expect(hearthHeat("idle", true, true)).toBe("hover");
    expect(hearthHeat("idle", false, true)).toBe("idle");
    expect(hearthHeat("idle", true, false)).toBe("idle");
    for (const h of ["unlit", "low", "flare", "embers"] as const) expect(hearthHeat(h, true, true)).toBe(h);
  });

  test("KilnArch gets its own heats (hover is idle plus the glow layer)", () => {
    expect(archHeat("hover")).toBe("idle");
    for (const h of ["unlit", "low", "idle", "flare", "embers"] as const) expect(archHeat(h)).toBe(h);
  });

  test("every heat has a pose, ordered by warmth; a running game is dimmer than a start", () => {
    const heats: DeckHeat[] = ["unlit", "low", "idle", "hover", "flare", "embers"];
    expect(Object.keys(HEARTH_POSE).sort()).toEqual([...heats].sort());
    const o = (h: DeckHeat) => HEARTH_POSE[h].opacity;
    expect(o("unlit")).toBe(0);
    expect(o("low")).toBeLessThan(o("idle"));
    expect(o("idle")).toBeLessThan(o("hover"));
    expect(HEARTH_POSE.hover.scale).toBeGreaterThan(HEARTH_POSE.idle.scale);
    expect(o("embers")).toBeLessThan(o("flare"));
    expect(HEARTH_POSE.embers).toEqual({ opacity: .32, scale: .96 });
    expect(Object.isFrozen(HEARTH_POSE)).toBe(true);
  });
});

describe("A / X / Y", () => {
  test("a press sinks to .97 in 90 ms; the glyph flashes in 120 ms", () => {
    expect(PRESS_MS).toBe(90);
    expect(PRESS_SCALE).toBe(.97);
    expect(FLASH_MS).toBe(120);
    expect(["a", "x", "y"].every(pressButton)).toBe(true);
    expect(["b", "lb", "start", "up"].some(pressButton)).toBe(false);
  });

  test("the disabled shake is two cycles of ±3 px that end at rest", () => {
    expect(SHAKE_PX).toBe(3);
    expect(SHAKE_MS).toBeLessThanOrEqual(240);
    expect(SHAKE_STEPS[0]).toBe(0);
    expect(SHAKE_STEPS.at(-1)).toBe(0);
    const swings = SHAKE_STEPS.filter((x) => x !== 0);
    expect(swings).toEqual([-3, 3, -3, 3]);
  });

  test("parked and disabled controls refuse", () => {
    const el = (disabled: boolean, aria: string | null) => ({ disabled, getAttribute: () => aria }) as unknown as Element;
    expect(inactive(el(false, "true"))).toBe(true);
    expect(inactive(el(true, null))).toBe(true);
    expect(inactive(el(false, null))).toBe(false);
    expect(inactive(el(false, "false"))).toBe(false);
  });
});

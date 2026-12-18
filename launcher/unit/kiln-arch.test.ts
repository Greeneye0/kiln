// (0.2.0-dev.33.12 R3 §3.1, §3.5) The Hearth Dusk hearth: its heat → pose map, the CSS poses held to the same numbers,
// the one motion gate (motionAllowed), and a drawing with no SVG filter and no WebGL.
import { afterEach, describe, expect, it } from "bun:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { readFileSync } from "node:fs";
import {
  ARCH_GAME_ACTIVE, ARCH_IGNITION, ARCH_POSES, ARCH_REKINDLE_MS, KILN_ARCH_EMBER_TILES, KILN_ARCH_GRAIN, KILN_ARCH_MASKS,
  KILN_ARCH_SPARKS, KilnArch, archPose, type ArchPose,
} from "../src/ui/KilnArch";
import { MOTION_STOPS, motionAllowed, prefersReducedMotion } from "../src/ui/motion";
import type { Heat } from "../src/shell/Stage";

const css = readFileSync(new URL("../src/theme/newLook-motion.css", import.meta.url), "utf8");
const main = readFileSync(new URL("../src/main.tsx", import.meta.url), "utf8");

describe("the hearth's heat → pose map", () => {
  it("maps every heat, with hover and the ignition hold on an idle hearth only", () => {
    const heats: [Heat, ArchPose][] = [["unlit", "unlit"], ["low", "low"], ["idle", "idle"], ["flare", "flare-hold"], ["embers", "embers"]];
    for (const [heat, pose] of heats) expect(archPose(heat)).toBe(pose);
    expect(archPose("idle", { hot: true })).toBe("hover");
    expect(archPose("idle", { ignited: true })).toBe("flare-hold");
    expect(archPose("idle", { hot: true, ignited: true })).toBe("flare-hold");
    // hover never wakes a cold, low or cooling hearth
    for (const heat of ["unlit", "low", "embers"] as Heat[]) expect(archPose(heat, { hot: true })).toBe(archPose(heat));
  });

  it("holds the plan's numbers (Appendix A)", () => {
    expect(ARCH_POSES.idle).toMatchObject({ glow: .78, scale: 1, embers: "both", breathes: true });
    expect(ARCH_POSES.hover).toMatchObject({ glow: .92, scale: 1.04, embers: "both" });
    expect(ARCH_POSES.unlit).toMatchObject({ glow: 0, embers: "none", gem: 0 });
    expect(ARCH_GAME_ACTIVE).toEqual({ glow: .32, scale: .96 });
    expect(ARCH_REKINDLE_MS).toBe(900);
    expect(ARCH_IGNITION).toMatchObject({ ms: 420, sparks: 16 });
  });

  it("the CSS poses are the same numbers (newLook-motion.css data-pose rules)", () => {
    const vars = (pose: string) => {
      const body = new RegExp(`\\.k-d6-arch\\[data-pose="${pose}"\\]\\s*\\{([^}]*)\\}`).exec(css)?.[1];
      expect(body, pose).toBeTruthy();
      const get = (name: string) => Number(new RegExp(`--pose-${name}:\\s*([\\d.]+)`).exec(body!)?.[1]);
      return { glow: get("glow") * get("fire"), scale: get("scale"), gem: get("gem"), far: get("far"), near: get("near") };
    };
    for (const [pose, spec] of Object.entries(ARCH_POSES)) {
      const v = vars(pose);
      expect(v.glow, pose).toBeCloseTo(spec.glow, 2);
      expect(v.scale, pose).toBe(spec.scale);
      expect(v.gem, pose).toBe(spec.gem);
      expect(v.far, pose).toBe(spec.embers === "none" ? 0 : 1);
      expect(v.near, pose).toBe(spec.embers === "both" ? 1 : 0);
    }
    // the cool-down while a game is active
    const cool = /\[data-game-active\] \.k-d6-arch:not\(\[data-pose="unlit"\], \[data-pose="flare-hold"\]\)\s*\{([^}]*)\}/.exec(css)?.[1] ?? "";
    expect(Number(/--pose-glow:\s*([\d.]+)/.exec(cool)?.[1])).toBe(ARCH_GAME_ACTIVE.glow);
    expect(Number(/--pose-scale:\s*([\d.]+)/.exec(cool)?.[1])).toBe(ARCH_GAME_ACTIVE.scale);
    // the breath: 5.6 s, on idle and hover only
    expect(css).toContain('.k-d6-arch:is([data-pose="idle"], [data-pose="hover"]) .k-arch-fire { animation: k-arch-breathe 5.6s');
  });
});

describe("the hearth draws cheaply", () => {
  it("has no SVG filter, no feTurbulence, no canvas", () => {
    for (const heat of ["unlit", "low", "idle", "flare", "embers"] as Heat[]) {
      const html = renderToStaticMarkup(createElement(KilnArch, { heat }));
      expect(html).not.toContain("<filter");
      expect(html).not.toContain("feTurbulence");
      expect(html).not.toMatch(/ filter="/);
      expect(html).not.toContain("<canvas");
    }
    for (const url of [KILN_ARCH_EMBER_TILES.near.url, KILN_ARCH_EMBER_TILES.far.url, KILN_ARCH_SPARKS, KILN_ARCH_MASKS.mouth, KILN_ARCH_MASKS.ring]) {
      expect(url.startsWith('url("data:image/svg+xml,')).toBe(true);
      expect(url).not.toContain("filter");
    }
  });

  it("keeps the wrapper the shell and the Deck size (k-d6-arch heat-*), with a pose and its four layers", () => {
    const idle = renderToStaticMarkup(createElement(KilnArch, { heat: "idle" }));
    expect(idle).toContain('class="k-d6-arch heat-idle"');
    expect(idle).toContain('data-pose="idle"');
    expect(idle).toContain('aria-hidden="true"');
    for (const layer of ["k-arch-frame", "k-arch-glow", "k-arch-embers", "k-arch-sheen", "k-arch-burst", "k-arch-masterwork", "k-d6-arch-stone"]) {
      expect(idle, layer).toContain(layer);
    }
    expect(renderToStaticMarkup(createElement(KilnArch, { heat: "unlit" }))).toContain('data-pose="unlit"');
    expect(renderToStaticMarkup(createElement(KilnArch, { heat: "idle", hot: true }))).toContain('data-pose="hover"');
  });

  it("the embers are two pre-drawn tiles (the 98 sparks of 33.11, split near and far), not DOM nodes", () => {
    expect(KILN_ARCH_EMBER_TILES.near.sparks + KILN_ARCH_EMBER_TILES.far.sparks).toBe(98);
    const html = renderToStaticMarkup(createElement(KilnArch, { heat: "idle" }));
    expect(html).not.toContain("<ellipse");
    expect(KILN_ARCH_GRAIN.startsWith("data:image/png;base64,")).toBe(true);
    expect(KILN_ARCH_GRAIN.length).toBeLessThan(4096);
    // convection: two planes at 9 s and 14 s
    expect(css).toMatch(/\.k-arch-embers > \.near\s*\{[^}]*9s/);
    expect(css).toMatch(/\.k-arch-embers > \.far\s*\{[^}]*14s/);
  });

  it("is memoized: a parent re-render with the same props does not redraw it", () => {
    expect((KilnArch as unknown as { $$typeof: symbol }).$$typeof).toBe(Symbol.for("react.memo"));
  });
});

// ---------------------------------------------------------------- motionAllowed (Appendix A's single gate)

type Doc = { hidden?: boolean; hasFocus?: () => boolean; querySelector: (s: string) => unknown };
const origDoc = Object.getOwnPropertyDescriptor(globalThis, "document");
const origMatch = Object.getOwnPropertyDescriptor(globalThis, "matchMedia");
function stub(doc: Partial<Doc> = {}, reduced = false) {
  const full: Doc = { hidden: false, hasFocus: () => true, querySelector: () => null, ...doc };
  Object.defineProperty(globalThis, "document", { value: full, configurable: true });
  Object.defineProperty(globalThis, "matchMedia", { value: () => ({ matches: reduced }), configurable: true });
}
afterEach(() => {
  if (origDoc) Object.defineProperty(globalThis, "document", origDoc);
  else delete (globalThis as { document?: unknown }).document;
  if (origMatch) Object.defineProperty(globalThis, "matchMedia", origMatch);
  else delete (globalThis as { matchMedia?: unknown }).matchMedia;
});

/** An element whose `closest` answers for the selectors it is "inside". */
const inside = (match: boolean) => ({ closest: (s: string) => (match && s === MOTION_STOPS ? {} : null) }) as unknown as Element;

describe("motionAllowed", () => {
  it("allows motion in a visible, focused window with nothing stopping it", () => {
    stub();
    expect(motionAllowed()).toBe(true);
    expect(motionAllowed(inside(false))).toBe(true);
  });

  it("stops for prefers-reduced-motion", () => {
    stub({}, true);
    expect(prefersReducedMotion()).toBe(true);
    expect(motionAllowed()).toBe(false);
  });

  it("stops while the page is hidden or the window has no focus", () => {
    stub({ hidden: true });
    expect(motionAllowed()).toBe(false);
    stub({ hasFocus: () => false });
    expect(motionAllowed()).toBe(false);
  });

  it("stops inside data-game-active, data-window-blurred and software/flat drawing", () => {
    stub();
    expect(MOTION_STOPS).toContain("[data-game-active]");
    expect(MOTION_STOPS).toContain("[data-window-blurred]");
    expect(MOTION_STOPS).toContain('[data-render="software"]');
    expect(MOTION_STOPS).toContain('[data-render="flat"]');
    expect(motionAllowed(inside(true))).toBe(false);
  });

  it("a stopped shell stops portalled layers too (the root is asked, not just the element's ancestors)", () => {
    let asked = "";
    stub({ querySelector: (s: string) => { asked = s; return s.includes("[data-game-active]") ? {} : null; } });
    expect(motionAllowed(inside(false))).toBe(false);
    expect(asked).toContain(".k-app");
    expect(asked).toContain(".deck");
  });

  it("without a document nothing moves", () => {
    delete (globalThis as { document?: unknown }).document;
    expect(motionAllowed()).toBe(false);
  });
});

describe("the CSS side of the gate", () => {
  it("is loaded right after the nav sheet", () => {
    const nav = main.indexOf('import "./theme/newLook-nav.css";');
    const motion = main.indexOf('import "./theme/newLook-motion.css";');
    expect(nav).toBeGreaterThan(-1);
    expect(motion).toBeGreaterThan(nav);
    expect(main.slice(nav, motion).split("\n").filter((l) => l.trim().startsWith("import")).length).toBe(1);
  });

  it("has one kill-switch block on the same stops, and a reduced-motion block", () => {
    const kill = ':is(.k-app, .deck):is([data-game-active], [data-window-blurred], [data-render="software"], [data-render="flat"])';
    expect(css).toContain(kill);
    expect(css).toContain("@media (prefers-reduced-motion: reduce)");
    for (const sel of [".k-arch-fire", ".k-arch-embers > i", ".k-arch-sheen > i", ".k-step.active > i::after"]) expect(css).toContain(sel);
  });

  it("animates only transform and opacity on the hearth (no animated filter, no backdrop-filter)", () => {
    expect(css).not.toContain("backdrop-filter");
    for (const kf of css.matchAll(/@keyframes (k-arch-[\w-]+)\s*\{([\s\S]*?)\}\s*\}/g)) {
      const props = [...kf[2].matchAll(/([a-z-]+)\s*:/g)].map((m) => m[1]);
      for (const p of props) expect(["opacity", "transform", "translate", "scale"], `${kf[1]}: ${p}`).toContain(p);
    }
  });
});
